namespace SSDWatch.Monitoring
{
    /// <summary>
    /// Correlates FileIO (Create, MapFile, Write, Flush, Close) and DiskIO events so that
    /// delayed Windows Cache Manager / Modified Page Writer writes (PID 4 System) are
    /// accurately attributed back to the originating application process.
    /// Designed to be used from the sequential ETW event loop (or synchronized externally).
    /// </summary>
    public sealed class CacheWriteAttributor
    {
        public const int IrpNoCache = 0x00000001;
        public const int IrpPagingIo = 0x00000002;
        public const int IrpSynchronousPagingIo = 0x00000040;

        private static readonly TimeSpan WriterTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MapOwnerTtl = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan FileObjectClosedGrace = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(30);

        private const int MaxEntries = 65536;

        private sealed class FileObjectState
        {
            public int ProcessId;
            public string? NormalizedPath;
            public ulong FileKey;
            public bool HasWriteIntent;
            public DateTime LastSeenUtc;
            public DateTime? ClosedUtc;
        }

        private sealed class PendingWriteBucket
        {
            public int ProcessId;
            public long RemainingBytes;
            public DateTime LastWriteUtc;
        }

        private sealed class FileKeyState
        {
            public string? NormalizedPath;
            public int LastWriterPid;
            public DateTime LastWriterUtc;
            public int MappedOwnerPid;
            public DateTime MappedOwnerUtc;
            public int OpenerPid;
            public bool OpenerWriteIntent;
            public DateTime OpenerUtc;
            public List<PendingWriteBucket> PendingWrites { get; } = new();
            public DateTime LastSeenUtc;
        }

        private sealed class PathState
        {
            public int LastWriterPid;
            public DateTime LastWriterUtc;
            public int MappedOwnerPid;
            public DateTime MappedOwnerUtc;
            public int OpenerPid;
            public bool OpenerWriteIntent;
            public DateTime OpenerUtc;
            public List<PendingWriteBucket> PendingWrites { get; } = new();
            public DateTime LastSeenUtc;
        }

        private readonly Dictionary<ulong, FileObjectState> _fileObjects = new();
        private readonly Dictionary<ulong, FileKeyState> _fileKeys = new();
        private readonly Dictionary<string, PathState> _paths = new(StringComparer.OrdinalIgnoreCase);

        private DateTime _lastPruneUtc = DateTime.MinValue;
        private int _eventsSincePrune;

        public void RecordFileName(ulong fileKey, string? rawPath, DateTime utcNow)
        {
            string? normPath = NormalizePath(rawPath);
            if (fileKey == 0 || normPath == null)
                return;

            var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
            keyState.NormalizedPath = normPath;
            MaybePrune(utcNow);
        }

        public void RecordFileCreate(
            int pid,
            ulong fileObject,
            string? rawPath,
            bool hasWriteIntent,
            DateTime utcNow)
        {
            string? normPath = NormalizePath(rawPath);
            if (pid > 4 && fileObject != 0)
            {
                _fileObjects[fileObject] = new FileObjectState
                {
                    ProcessId = pid,
                    NormalizedPath = normPath,
                    HasWriteIntent = hasWriteIntent,
                    LastSeenUtc = utcNow
                };
            }

            if (pid > 4 && normPath != null && !IsKernelOwnedPath(normPath))
            {
                var pathState = GetOrCreatePathState(normPath, utcNow);
                // Do not let a passive opener overwrite a recent explicit writer/mapper unless expired.
                if (hasWriteIntent || pathState.OpenerPid == 0 || (utcNow - pathState.OpenerUtc) > WriterTtl)
                {
                    pathState.OpenerPid = pid;
                    pathState.OpenerWriteIntent = hasWriteIntent;
                    pathState.OpenerUtc = utcNow;
                }
            }

            MaybePrune(utcNow);
        }

        public void RecordFileMap(int pid, ulong fileKey, string? rawPath, DateTime utcNow)
        {
            string? normPath = NormalizePath(rawPath);

            if (fileKey != 0)
            {
                var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
                if (normPath != null)
                    keyState.NormalizedPath = normPath;
                else
                    normPath = keyState.NormalizedPath;

                if (pid > 4 && !IsKernelOwnedPath(normPath))
                {
                    keyState.MappedOwnerPid = pid;
                    keyState.MappedOwnerUtc = utcNow;
                }
            }

            if (pid > 4 && normPath != null && !IsKernelOwnedPath(normPath))
            {
                var pathState = GetOrCreatePathState(normPath, utcNow);
                pathState.MappedOwnerPid = pid;
                pathState.MappedOwnerUtc = utcNow;
            }

            MaybePrune(utcNow);
        }

        public void RecordFileFlush(
            int pid,
            ulong fileObject,
            ulong fileKey,
            string? rawPath,
            DateTime utcNow)
        {
            string? normPath = BridgeLinks(pid, fileObject, fileKey, rawPath, utcNow, promoteOpener: false);

            if (pid > 4 && !IsKernelOwnedPath(normPath))
            {
                if (fileKey != 0)
                {
                    var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
                    keyState.LastWriterPid = pid;
                    keyState.LastWriterUtc = utcNow;
                }

                if (normPath != null)
                {
                    var pathState = GetOrCreatePathState(normPath, utcNow);
                    pathState.LastWriterPid = pid;
                    pathState.LastWriterUtc = utcNow;
                }
            }

            MaybePrune(utcNow);
        }

        public void RecordFileClose(ulong fileObject, ulong fileKey, DateTime utcNow)
        {
            if (fileObject != 0 && _fileObjects.TryGetValue(fileObject, out var foState))
            {
                foState.ClosedUtc = utcNow;
                if (fileKey != 0)
                {
                    foState.FileKey = fileKey;
                    BridgeFileObjectToKey(foState, fileKey, utcNow);
                }
            }

            MaybePrune(utcNow);
        }

        public void RecordFileRename(int pid, ulong fileObject, ulong fileKey, string? newRawPath, DateTime utcNow)
        {
            string? normPath = BridgeLinks(pid, fileObject, fileKey, newRawPath, utcNow, promoteOpener: true);
            if (pid > 4 && normPath != null && !IsKernelOwnedPath(normPath))
            {
                var pathState = GetOrCreatePathState(normPath, utcNow);
                pathState.LastWriterPid = pid;
                pathState.LastWriterUtc = utcNow;
            }
        }

        /// <summary>
        /// Processes a FileIOWrite event. Always updates cache-attribution state.
        /// Returns shouldEmit=true when running in FileApiWrites mode and the event should be counted
        /// without double-counting buffered + lazy-writer writes.
        /// </summary>
        public (int AttributedPid, bool AttributedFromSystem, string? ResolvedPath, bool ShouldEmitInFileApiMode)
            ProcessFileIoWrite(
                int pid,
                ulong fileObject,
                ulong fileKey,
                string? rawPath,
                long bytes,
                int ioFlags,
                DateTime utcNow)
        {
            bool isPagingIo = (ioFlags & (IrpPagingIo | IrpSynchronousPagingIo)) != 0;
            bool isNoCache = (ioFlags & IrpNoCache) != 0;

            string? normPath = BridgeLinks(pid, fileObject, fileKey, rawPath, utcNow, promoteOpener: !isPagingIo);

            // 1. Non-paging FileIOWrite from a real application PID (> 4)
            if (pid > 4 && !isPagingIo)
            {
                if (!IsKernelOwnedPath(normPath))
                {
                    if (fileKey != 0)
                    {
                        var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
                        keyState.LastWriterPid = pid;
                        keyState.LastWriterUtc = utcNow;
                        if (!isNoCache && bytes > 0)
                            AddPendingBytes(keyState.PendingWrites, pid, bytes, utcNow);
                    }

                    if (normPath != null)
                    {
                        var pathState = GetOrCreatePathState(normPath, utcNow);
                        pathState.LastWriterPid = pid;
                        pathState.LastWriterUtc = utcNow;
                        if (!isNoCache && bytes > 0)
                            AddPendingBytes(pathState.PendingWrites, pid, bytes, utcNow);
                    }
                }

                MaybePrune(utcNow);
                return (pid, false, normPath, true);
            }

            // 2. Paging IO (Lazy Writer / Modified Page Writer) or System write
            if (IsKernelOwnedPath(normPath))
            {
                MaybePrune(utcNow);
                return (pid <= 0 ? 4 : pid, false, normPath, true);
            }

            var (resolvedPid, attributed) = ResolveOwner(fileObject, fileKey, normPath, bytes, consumePending: false, utcNow);

            // In FileApiWrites mode: if this paging write corresponds to buffered writes we ALREADY counted
            // in step 1 (pending buffered bytes exist), do NOT emit a duplicate in FileApiWrites mode!
            bool hasPendingBuffered = HasPendingBufferedBytes(fileKey, normPath, utcNow);
            if (isPagingIo && hasPendingBuffered)
            {
                // Still consume pending in FileApi mode? No — DiskIOWrite will consume pending if in PhysicalDisk mode!
                // Wait: if the caller is in FileApiWrites mode, they don't consume via DiskIO, so let caller decide or
                // keep separate? Actually, DiskIOWrite runs unconditionally in EtwMonitor to consume pending!
                MaybePrune(utcNow);
                return (resolvedPid, attributed, normPath, false);
            }

            MaybePrune(utcNow);
            return (resolvedPid, attributed, normPath, true);
        }

        /// <summary>
        /// Resolves a physical DiskIOWrite event, attributing PID 4 (System) cache/mapped flushes
        /// back to the originating application PID while consuming pending buffered write balances.
        /// </summary>
        public (int AttributedPid, bool AttributedFromSystem, string? ResolvedPath)
            ResolvePhysicalDiskWrite(
                int pid,
                ulong fileKey,
                string? rawPath,
                long bytes,
                DateTime utcNow)
        {
            string? normPath = NormalizePath(rawPath);

            if (fileKey != 0 && _fileKeys.TryGetValue(fileKey, out var keyState))
            {
                if (normPath != null)
                    keyState.NormalizedPath = normPath;
                else
                    normPath = keyState.NormalizedPath;

                keyState.LastSeenUtc = utcNow;
            }

            if (IsKernelOwnedPath(normPath))
            {
                MaybePrune(utcNow);
                return (4, false, normPath);
            }

            // Direct/uncached write already carrying an application PID
            if (pid > 4)
            {
                if (fileKey != 0)
                {
                    var ks = GetOrCreateFileKeyState(fileKey, utcNow);
                    ks.LastWriterPid = pid;
                    ks.LastWriterUtc = utcNow;
                    ConsumePendingBytesForPid(ks.PendingWrites, pid, bytes);
                }
                if (normPath != null)
                {
                    var ps = GetOrCreatePathState(normPath, utcNow);
                    ps.LastWriterPid = pid;
                    ps.LastWriterUtc = utcNow;
                    ConsumePendingBytesForPid(ps.PendingWrites, pid, bytes);
                }

                MaybePrune(utcNow);
                return (pid, false, normPath);
            }

            // PID 4 (System) or unknown (-1/0): resolve via cache-attribution signals!
            var (resolvedPid, attributed) = ResolveOwner(
                fileObject: 0,
                fileKey: fileKey,
                normPath: normPath,
                bytes: bytes,
                consumePending: true,
                utcNow: utcNow);

            MaybePrune(utcNow);
            return (resolvedPid, attributed, normPath);
        }

        private (int Pid, bool AttributedFromSystem) ResolveOwner(
            ulong fileObject,
            ulong fileKey,
            string? normPath,
            long bytes,
            bool consumePending,
            DateTime utcNow)
        {
            // 1. Check FileObject directly if available
            if (fileObject != 0 && _fileObjects.TryGetValue(fileObject, out var foState) && foState.ProcessId > 4)
            {
                return (foState.ProcessId, true);
            }

            // 2. Pending buffered writes on FileKey (highest accuracy for Lazy Writer flushes)
            if (fileKey != 0 && _fileKeys.TryGetValue(fileKey, out var keyState))
            {
                int pendingPid = PickPendingWriter(keyState.PendingWrites, bytes, consumePending, utcNow);
                if (pendingPid > 4)
                {
                    if (consumePending && normPath != null && _paths.TryGetValue(normPath, out var ps))
                        ConsumePendingBytesForPid(ps.PendingWrites, pendingPid, bytes);

                    return (pendingPid, true);
                }
            }

            // 3. Pending buffered writes on NormalizedPath (handles reopen/replace)
            if (normPath != null && _paths.TryGetValue(normPath, out var pathState))
            {
                int pendingPid = PickPendingWriter(pathState.PendingWrites, bytes, consumePending, utcNow);
                if (pendingPid > 4)
                    return (pendingPid, true);
            }

            // 4. Recent explicit writer/flusher on FileKey (covers 4KB page-rounding excess)
            if (fileKey != 0 && _fileKeys.TryGetValue(fileKey, out keyState))
            {
                if (keyState.LastWriterPid > 4 && (utcNow - keyState.LastWriterUtc) <= WriterTtl)
                    return (keyState.LastWriterPid, true);

                // 5. Mapped file owner on FileKey (covers CreateFileMapping / MapViewOfFile)
                if (keyState.MappedOwnerPid > 4 && (utcNow - keyState.MappedOwnerUtc) <= MapOwnerTtl)
                    return (keyState.MappedOwnerPid, true);

                // 6. Opener with write intent on FileKey
                if (keyState.OpenerPid > 4 && keyState.OpenerWriteIntent && (utcNow - keyState.OpenerUtc) <= WriterTtl)
                    return (keyState.OpenerPid, true);
            }

            // 7. Fallback to NormalizedPath writer -> mapper -> write-intent opener -> any recent opener
            if (normPath != null && _paths.TryGetValue(normPath, out pathState))
            {
                if (pathState.LastWriterPid > 4 && (utcNow - pathState.LastWriterUtc) <= WriterTtl)
                    return (pathState.LastWriterPid, true);

                if (pathState.MappedOwnerPid > 4 && (utcNow - pathState.MappedOwnerUtc) <= MapOwnerTtl)
                    return (pathState.MappedOwnerPid, true);

                if (pathState.OpenerPid > 4 && pathState.OpenerWriteIntent && (utcNow - pathState.OpenerUtc) <= WriterTtl)
                    return (pathState.OpenerPid, true);

                if (pathState.OpenerPid > 4 && (utcNow - pathState.OpenerUtc) <= TimeSpan.FromSeconds(30))
                    return (pathState.OpenerPid, true);
            }

            // 8. Weakest fallback: FileKey opener even without explicit write flag
            if (fileKey != 0 && _fileKeys.TryGetValue(fileKey, out keyState) &&
                keyState.OpenerPid > 4 && (utcNow - keyState.OpenerUtc) <= TimeSpan.FromSeconds(30))
            {
                return (keyState.OpenerPid, true);
            }

            return (4, false);
        }

        private string? BridgeLinks(
            int pid,
            ulong fileObject,
            ulong fileKey,
            string? rawPath,
            DateTime utcNow,
            bool promoteOpener)
        {
            string? normPath = NormalizePath(rawPath);

            FileObjectState? foState = null;
            if (fileObject != 0 && _fileObjects.TryGetValue(fileObject, out foState))
            {
                foState.LastSeenUtc = utcNow;
                if (normPath == null)
                    normPath = foState.NormalizedPath;
                else if (foState.NormalizedPath == null)
                    foState.NormalizedPath = normPath;

                if (fileKey != 0)
                    foState.FileKey = fileKey;
            }

            if (fileKey != 0)
            {
                var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
                if (normPath != null)
                    keyState.NormalizedPath = normPath;
                else if (keyState.NormalizedPath != null)
                    normPath = keyState.NormalizedPath;

                if (foState != null)
                {
                    BridgeFileObjectToKey(foState, fileKey, utcNow);
                }
                else if (pid > 4 && promoteOpener && !IsKernelOwnedPath(normPath))
                {
                    keyState.OpenerPid = pid;
                    keyState.OpenerWriteIntent = true;
                    keyState.OpenerUtc = utcNow;
                }
            }

            return normPath;
        }

        private void BridgeFileObjectToKey(FileObjectState foState, ulong fileKey, DateTime utcNow)
        {
            if (foState.ProcessId <= 4 || fileKey == 0)
                return;

            string? path = foState.NormalizedPath;
            if (IsKernelOwnedPath(path))
                return;

            var keyState = GetOrCreateFileKeyState(fileKey, utcNow);
            if (path != null && keyState.NormalizedPath == null)
                keyState.NormalizedPath = path;

            if (foState.HasWriteIntent || keyState.OpenerPid == 0 || (utcNow - keyState.OpenerUtc) > WriterTtl)
            {
                keyState.OpenerPid = foState.ProcessId;
                keyState.OpenerWriteIntent = foState.HasWriteIntent;
                keyState.OpenerUtc = foState.LastSeenUtc;
            }
        }

        private bool HasPendingBufferedBytes(ulong fileKey, string? normPath, DateTime utcNow)
        {
            if (fileKey != 0 && _fileKeys.TryGetValue(fileKey, out var ks))
            {
                PrunePending(ks.PendingWrites, utcNow);
                if (ks.PendingWrites.Count > 0)
                    return true;
            }

            if (normPath != null && _paths.TryGetValue(normPath, out var ps))
            {
                PrunePending(ps.PendingWrites, utcNow);
                if (ps.PendingWrites.Count > 0)
                    return true;
            }

            return false;
        }

        private static void AddPendingBytes(List<PendingWriteBucket> list, int pid, long bytes, DateTime utcNow)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].ProcessId == pid)
                {
                    list[i].RemainingBytes += bytes;
                    list[i].LastWriteUtc = utcNow;
                    return;
                }
            }

            if (list.Count >= 8)
                list.RemoveAt(0);

            list.Add(new PendingWriteBucket
            {
                ProcessId = pid,
                RemainingBytes = bytes,
                LastWriteUtc = utcNow
            });
        }

        private static int PickPendingWriter(
            List<PendingWriteBucket> list,
            long bytes,
            bool consume,
            DateTime utcNow)
        {
            PrunePending(list, utcNow);
            if (list.Count == 0)
                return 0;

            // Pick the process with the largest pending buffered balance (or most recent on tie).
            int bestIdx = 0;
            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].RemainingBytes > list[bestIdx].RemainingBytes ||
                    (list[i].RemainingBytes == list[bestIdx].RemainingBytes &&
                     list[i].LastWriteUtc > list[bestIdx].LastWriteUtc))
                {
                    bestIdx = i;
                }
            }

            var chosen = list[bestIdx];
            int pid = chosen.ProcessId;

            if (consume)
            {
                chosen.RemainingBytes -= bytes;
                if (chosen.RemainingBytes <= 0)
                {
                    list.RemoveAt(bestIdx);
                }
            }

            return pid;
        }

        private static void ConsumePendingBytesForPid(List<PendingWriteBucket> list, int pid, long bytes)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].ProcessId == pid)
                {
                    list[i].RemainingBytes -= bytes;
                    if (list[i].RemainingBytes <= 0)
                        list.RemoveAt(i);
                    return;
                }
            }
        }

        private static void PrunePending(List<PendingWriteBucket> list, DateTime utcNow)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if ((utcNow - list[i].LastWriteUtc) > WriterTtl || list[i].RemainingBytes <= 0)
                    list.RemoveAt(i);
            }
        }

        private FileKeyState GetOrCreateFileKeyState(ulong fileKey, DateTime utcNow)
        {
            if (!_fileKeys.TryGetValue(fileKey, out var state))
            {
                state = new FileKeyState { LastSeenUtc = utcNow };
                _fileKeys[fileKey] = state;
            }
            else
            {
                state.LastSeenUtc = utcNow;
            }

            return state;
        }

        private PathState GetOrCreatePathState(string normPath, DateTime utcNow)
        {
            if (!_paths.TryGetValue(normPath, out var state))
            {
                state = new PathState { LastSeenUtc = utcNow };
                _paths[normPath] = state;
            }
            else
            {
                state.LastSeenUtc = utcNow;
            }

            return state;
        }

        private void MaybePrune(DateTime utcNow)
        {
            _eventsSincePrune++;
            if (_eventsSincePrune < 4096 && (utcNow - _lastPruneUtc) < PruneInterval)
                return;

            _eventsSincePrune = 0;
            _lastPruneUtc = utcNow;

            var staleFo = _fileObjects
                .Where(kvp =>
                    (kvp.Value.ClosedUtc.HasValue && (utcNow - kvp.Value.ClosedUtc.Value) > FileObjectClosedGrace) ||
                    (utcNow - kvp.Value.LastSeenUtc) > MapOwnerTtl)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var k in staleFo)
                _fileObjects.Remove(k);

            var staleKeys = _fileKeys
                .Where(kvp => (utcNow - kvp.Value.LastSeenUtc) > MapOwnerTtl)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var k in staleKeys)
                _fileKeys.Remove(k);

            var stalePaths = _paths
                .Where(kvp => (utcNow - kvp.Value.LastSeenUtc) > MapOwnerTtl)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var k in stalePaths)
                _paths.Remove(k);

            // Hard cap to prevent unbounded memory growth under extreme workloads
            TrimIfOversized(_fileObjects, MaxEntries);
            TrimIfOversized(_fileKeys, MaxEntries);
            TrimIfOversized(_paths, MaxEntries);
        }

        private static void TrimIfOversized<TKey, TValue>(Dictionary<TKey, TValue> dict, int maxSize)
            where TKey : notnull
        {
            if (dict.Count <= maxSize)
                return;

            int removeCount = dict.Count - (maxSize * 3 / 4);
            var keysToRemove = dict.Keys.Take(removeCount).ToList();
            foreach (var key in keysToRemove)
                dict.Remove(key);
        }

        private static string? NormalizePath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return null;

            return rawPath.Trim();
        }

        public static bool IsKernelOwnedPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string fileName = Path.GetFileName(path);
            if (fileName.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$Mft", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$MftMirr", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$LogFile", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$Bitmap", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$Secure", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$UsnJrnl", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$Volume", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$AttrDef", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$UpCase", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$Boot", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("$BadClus", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (path.Contains(@"\$Extend\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }
    }
}
