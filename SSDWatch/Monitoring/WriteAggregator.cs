using SSDWatch.Models;
using System.Diagnostics;

namespace SSDWatch.Monitoring
{
    public enum DriveFilterMode
    {
        AllSsds = 0,
        AllDrives = 1,
        SpecificDisk = 2
    }

    public readonly record struct DriveFilter(
        DriveFilterMode Mode,
        int DiskNumber = -1
    )
    {
        public static readonly DriveFilter SsdsOnly = new(DriveFilterMode.AllSsds);
        public static readonly DriveFilter All = new(DriveFilterMode.AllDrives);
        public static DriveFilter ForDisk(int diskNumber) => new(DriveFilterMode.SpecificDisk, diskNumber);
    }

    public sealed record DriveWriteStats(
        int DiskNumber,
        ulong TotalBytesWritten,
        ulong TotalWriteOperations,
        ulong WindowBytesWritten,
        double WindowBytesPerSecond
    );

    public sealed class WriteAggregator
    {
        private const int MaxBucketRetentionSeconds = 18000; // 5 hours

        private readonly object _lock = new();
        private readonly DriveInventory? _driveInventory;

        private DateTime _monitorStartUtc = DateTime.UtcNow;

        private readonly Dictionary<AggregateKey, FileEntry> _entries = new();
        private readonly Dictionary<int, ProcessIdentity> _processCache = new();
        private readonly Dictionary<int, TimelineSeries> _diskTimelines = new();
        private readonly Dictionary<int, (ulong Bytes, ulong Ops)> _diskTotals = new();

        private readonly record struct AggregateKey(
            int ProcessId,
            long ProcessStartTicks,
            string NormalizedPath,
            int DiskNumber
        );

        private sealed class ProcessIdentity
        {
            public string Name { get; set; } = "Unknown";
            public DateTime? StartTimeUtc { get; set; }
            public string? ExecutablePath { get; set; }
            public long LastCheckedTimestamp { get; set; }
        }

        private sealed class SecondBucket
        {
            public long EpochSecond;
            public ulong Bytes;
            public ulong Operations;
            public ulong AttributedFromSystemBytes;
        }

        private sealed class TimelineSeries
        {
            public Queue<SecondBucket> Buckets { get; } = new();
            public SecondBucket? Tail;

            public void Add(long epochSecond, ulong bytes, ulong ops, ulong attributedFromSystemBytes)
            {
                if (Tail != null && epochSecond < Tail.EpochSecond)
                    epochSecond = Tail.EpochSecond;

                if (Tail != null && Tail.EpochSecond == epochSecond)
                {
                    Tail.Bytes = SaturatingAdd(Tail.Bytes, bytes);
                    Tail.Operations = SaturatingAdd(Tail.Operations, ops);
                    Tail.AttributedFromSystemBytes = SaturatingAdd(Tail.AttributedFromSystemBytes, attributedFromSystemBytes);
                }
                else
                {
                    var bucket = new SecondBucket
                    {
                        EpochSecond = epochSecond,
                        Bytes = bytes,
                        Operations = ops,
                        AttributedFromSystemBytes = attributedFromSystemBytes
                    };
                    Buckets.Enqueue(bucket);
                    Tail = bucket;
                }

                Prune(epochSecond - MaxBucketRetentionSeconds);
            }

            public void Prune(long minEpochSecond)
            {
                while (Buckets.Count > 0 && Buckets.Peek().EpochSecond < minEpochSecond)
                {
                    var removed = Buckets.Dequeue();
                    if (ReferenceEquals(removed, Tail))
                        Tail = null;
                }
            }
        }

        private sealed class FileEntry
        {
            public int ProcessId { get; init; }
            public string ProcessName { get; set; } = "Unknown";
            public DateTime? ProcessStartTimeUtc { get; init; }
            public string? ExecutablePath { get; set; }
            public string? FilePath { get; init; }
            public string? DriveLetter { get; init; }
            public int DiskNumber { get; init; }

            public ulong TotalBytes;
            public ulong TotalOperations;
            public ulong TotalAttributedFromSystemBytes;
            public DateTime LastWriteUtc;

            public TimelineSeries Timeline { get; } = new();
        }

        public WriteAggregator(DriveInventory? driveInventory = null)
        {
            _driveInventory = driveInventory;
        }

        public DateTime MonitorStartUtc
        {
            get { lock (_lock) return _monitorStartUtc; }
        }

        public void RecordObservedProcess(ProcessStartInfoEvent info)
        {
            if (info.ProcessId <= 0)
                return;

            lock (_lock)
            {
                _processCache[info.ProcessId] = new ProcessIdentity
                {
                    Name = info.ProcessName,
                    StartTimeUtc = info.StartTimeUtc,
                    ExecutablePath = info.ImagePath,
                    LastCheckedTimestamp = Stopwatch.GetTimestamp()
                };
            }
        }

        public void Add(FileWriteEvent writeEvent)
        {
            if (writeEvent.BytesWritten <= 0)
                return;

            lock (_lock)
            {
                var identity = GetProcessIdentity(writeEvent.ProcessId, writeEvent.ProcessHintName);

                string? cleanPath = string.IsNullOrWhiteSpace(writeEvent.FilePath)
                    ? null
                    : writeEvent.FilePath;

                string normalizedPath = cleanPath == null
                    ? "<UNKNOWN>"
                    : cleanPath.ToUpperInvariant();

                string? driveLetter = DevicePathMapper.ExtractDriveLetter(cleanPath);
                int diskNumber = writeEvent.DiskNumber;
                if (diskNumber < 0 && driveLetter != null && _driveInventory != null)
                {
                    diskNumber = _driveInventory.GetDiskNumberForDriveLetter(driveLetter) ?? -1;
                }

                long startTicks = identity.StartTimeUtc?.Ticks ?? 0;

                var key = new AggregateKey(
                    writeEvent.ProcessId,
                    startTicks,
                    normalizedPath,
                    diskNumber);

                if (!_entries.TryGetValue(key, out var entry))
                {
                    entry = new FileEntry
                    {
                        ProcessId = writeEvent.ProcessId,
                        ProcessName = identity.Name,
                        ProcessStartTimeUtc = identity.StartTimeUtc,
                        ExecutablePath = identity.ExecutablePath,
                        FilePath = cleanPath,
                        DriveLetter = driveLetter,
                        DiskNumber = diskNumber
                    };
                    _entries.Add(key, entry);
                }
                else
                {
                    if (entry.ProcessName.StartsWith("PID ", StringComparison.Ordinal) &&
                        !identity.Name.StartsWith("PID ", StringComparison.Ordinal))
                    {
                        entry.ProcessName = identity.Name;
                    }

                    if (entry.ExecutablePath == null && identity.ExecutablePath != null)
                        entry.ExecutablePath = identity.ExecutablePath;
                }

                ulong bytes = (ulong)writeEvent.BytesWritten;
                ulong sysAttrBytes = writeEvent.AttributedFromSystem ? bytes : 0;

                entry.TotalBytes = SaturatingAdd(entry.TotalBytes, bytes);
                entry.TotalOperations = SaturatingAdd(entry.TotalOperations, 1);
                entry.TotalAttributedFromSystemBytes = SaturatingAdd(entry.TotalAttributedFromSystemBytes, sysAttrBytes);
                if (writeEvent.TimeStampUtc > entry.LastWriteUtc)
                    entry.LastWriteUtc = writeEvent.TimeStampUtc;

                long epochSec = new DateTimeOffset(writeEvent.TimeStampUtc).ToUnixTimeSeconds();
                entry.Timeline.Add(epochSec, bytes, 1, sysAttrBytes);

                if (!_diskTimelines.TryGetValue(diskNumber, out var diskSeries))
                {
                    diskSeries = new TimelineSeries();
                    _diskTimelines[diskNumber] = diskSeries;
                }
                diskSeries.Add(epochSec, bytes, 1, sysAttrBytes);

                if (_diskTotals.TryGetValue(diskNumber, out var dt))
                {
                    _diskTotals[diskNumber] = (SaturatingAdd(dt.Bytes, bytes), SaturatingAdd(dt.Ops, 1));
                }
                else
                {
                    _diskTotals[diskNumber] = (bytes, 1);
                }
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _entries.Clear();
                _diskTimelines.Clear();
                _diskTotals.Clear();
                _monitorStartUtc = DateTime.UtcNow;
            }
        }

        public IReadOnlyList<FileWriteStats> GetSnapshot(
            TimeframeOption timeframe = TimeframeOption.Seconds10,
            DriveFilter? driveFilter = null,
            (int ProcessId, long StartTicks)? processFilter = null,
            DateTime? utcNowOverride = null)
        {
            lock (_lock)
            {
                DateTime now = utcNowOverride ?? DateTime.UtcNow;
                long nowEpoch = new DateTimeOffset(now).ToUnixTimeSeconds();
                long pruneEpoch = nowEpoch - MaxBucketRetentionSeconds;

                bool isSession = timeframe == TimeframeOption.Session;
                long windowMinEpoch = isSession ? long.MinValue : nowEpoch - (long)timeframe + 1;
                double windowDuration = GetWindowDuration(now, timeframe);

                var results = new List<FileWriteStats>();

                foreach (var entry in _entries.Values)
                {
                    if (!MatchesDriveFilter(entry.DiskNumber, driveFilter))
                        continue;

                    if (processFilter.HasValue)
                    {
                        long st = entry.ProcessStartTimeUtc?.Ticks ?? 0;
                        if (entry.ProcessId != processFilter.Value.ProcessId || st != processFilter.Value.StartTicks)
                            continue;
                    }

                    entry.Timeline.Prune(pruneEpoch);

                    ulong winBytes = 0;
                    ulong winOps = 0;
                    ulong winAttrBytes = 0;

                    if (isSession)
                    {
                        winBytes = entry.TotalBytes;
                        winOps = entry.TotalOperations;
                        winAttrBytes = entry.TotalAttributedFromSystemBytes;
                    }
                    else
                    {
                        foreach (var bucket in entry.Timeline.Buckets)
                        {
                            if (bucket.EpochSecond >= windowMinEpoch)
                            {
                                winBytes = SaturatingAdd(winBytes, bucket.Bytes);
                                winOps = SaturatingAdd(winOps, bucket.Operations);
                                winAttrBytes = SaturatingAdd(winAttrBytes, bucket.AttributedFromSystemBytes);
                            }
                        }
                    }

                    results.Add(new FileWriteStats(
                        entry.ProcessId,
                        entry.ProcessName,
                        entry.ProcessStartTimeUtc,
                        entry.FilePath,
                        entry.DriveLetter,
                        entry.TotalBytes,
                        entry.TotalOperations,
                        winBytes,
                        winOps,
                        winBytes / windowDuration,
                        entry.TotalAttributedFromSystemBytes,
                        winAttrBytes,
                        entry.LastWriteUtc
                    ));
                }

                return results
                    .OrderByDescending(x => x.WindowBytesWritten)
                    .ThenByDescending(x => x.TotalBytesWritten)
                    .ToList();
            }
        }

        public IReadOnlyList<ProcessWriteStats> GetProcessSnapshot(
            TimeframeOption timeframe = TimeframeOption.Seconds10,
            DriveFilter? driveFilter = null,
            DateTime? utcNowOverride = null)
        {
            lock (_lock)
            {
                DateTime now = utcNowOverride ?? DateTime.UtcNow;
                long nowEpoch = new DateTimeOffset(now).ToUnixTimeSeconds();
                long pruneEpoch = nowEpoch - MaxBucketRetentionSeconds;

                bool isSession = timeframe == TimeframeOption.Session;
                long windowMinEpoch = isSession ? long.MinValue : nowEpoch - (long)timeframe + 1;
                long recent10sMinEpoch = nowEpoch - 9;

                double windowDuration = GetWindowDuration(now, timeframe);
                double recent10sDuration = GetWindowDuration(now, TimeframeOption.Seconds10);

                var groups = new Dictionary<(int ProcessId, long StartTicks), ProcessAccumulator>();

                foreach (var entry in _entries.Values)
                {
                    if (!MatchesDriveFilter(entry.DiskNumber, driveFilter))
                        continue;

                    entry.Timeline.Prune(pruneEpoch);

                    long startTicks = entry.ProcessStartTimeUtc?.Ticks ?? 0;
                    var key = (entry.ProcessId, startTicks);

                    if (!groups.TryGetValue(key, out var group))
                    {
                        group = new ProcessAccumulator
                        {
                            ProcessId = entry.ProcessId,
                            ProcessName = entry.ProcessName,
                            ProcessStartTimeUtc = entry.ProcessStartTimeUtc,
                            ExecutablePath = entry.ExecutablePath
                        };
                        groups.Add(key, group);
                    }

                    group.TotalBytes = SaturatingAdd(group.TotalBytes, entry.TotalBytes);
                    group.TotalOperations = SaturatingAdd(group.TotalOperations, entry.TotalOperations);
                    group.TotalAttributedFromSystemBytes = SaturatingAdd(
                        group.TotalAttributedFromSystemBytes,
                        entry.TotalAttributedFromSystemBytes);
                    group.ActiveFileCount++;

                    if (entry.LastWriteUtc > group.LastWriteUtc)
                        group.LastWriteUtc = entry.LastWriteUtc;

                    ulong entryRecent10sBytes = 0;
                    ulong entryRecent10sOps = 0;
                    ulong entryWinBytes = 0;
                    ulong entryWinOps = 0;
                    ulong entryWinAttrBytes = 0;

                    foreach (var bucket in entry.Timeline.Buckets)
                    {
                        if (bucket.EpochSecond >= recent10sMinEpoch)
                        {
                            entryRecent10sBytes = SaturatingAdd(entryRecent10sBytes, bucket.Bytes);
                            entryRecent10sOps = SaturatingAdd(entryRecent10sOps, bucket.Operations);
                        }

                        if (!isSession && bucket.EpochSecond >= windowMinEpoch)
                        {
                            entryWinBytes = SaturatingAdd(entryWinBytes, bucket.Bytes);
                            entryWinOps = SaturatingAdd(entryWinOps, bucket.Operations);
                            entryWinAttrBytes = SaturatingAdd(entryWinAttrBytes, bucket.AttributedFromSystemBytes);
                        }
                    }

                    if (isSession)
                    {
                        entryWinBytes = entry.TotalBytes;
                        entryWinOps = entry.TotalOperations;
                        entryWinAttrBytes = entry.TotalAttributedFromSystemBytes;
                    }

                    group.WindowBytes = SaturatingAdd(group.WindowBytes, entryWinBytes);
                    group.WindowOperations = SaturatingAdd(group.WindowOperations, entryWinOps);
                    group.WindowAttributedFromSystemBytes = SaturatingAdd(
                        group.WindowAttributedFromSystemBytes,
                        entryWinAttrBytes);
                    group.Recent10sBytes = SaturatingAdd(group.Recent10sBytes, entryRecent10sBytes);
                    group.Recent10sOps = SaturatingAdd(group.Recent10sOps, entryRecent10sOps);
                }

                return groups.Values
                    .Select(g => new ProcessWriteStats(
                        g.ProcessId,
                        g.ProcessName,
                        g.ProcessStartTimeUtc,
                        g.ExecutablePath,
                        g.TotalBytes,
                        g.TotalOperations,
                        g.WindowBytes,
                        g.WindowOperations,
                        g.WindowBytes / windowDuration,
                        g.Recent10sBytes,
                        g.Recent10sOps,
                        g.Recent10sBytes / recent10sDuration,
                        g.TotalAttributedFromSystemBytes,
                        g.WindowAttributedFromSystemBytes,
                        g.ActiveFileCount,
                        g.LastWriteUtc
                    ))
                    .OrderByDescending(x => x.WindowBytesWritten)
                    .ThenByDescending(x => x.TotalBytesWritten)
                    .ToList();
            }
        }

        public IReadOnlyList<RateSamplePoint> GetRateTimeline(
            TimeframeOption timeframe,
            DriveFilter? driveFilter = null,
            DateTime? utcNowOverride = null)
        {
            lock (_lock)
            {
                DateTime now = utcNowOverride ?? DateTime.UtcNow;
                long nowEpoch = new DateTimeOffset(now).ToUnixTimeSeconds();
                long pruneEpoch = nowEpoch - MaxBucketRetentionSeconds;

                int seconds = timeframe == TimeframeOption.Session
                    ? (int)Math.Clamp((now - _monitorStartUtc).TotalSeconds, 10, MaxBucketRetentionSeconds)
                    : (int)timeframe;

                long startEpoch = nowEpoch - seconds + 1;
                var map = new Dictionary<long, (ulong Bytes, ulong Ops, ulong Attr)>();

                foreach (var kvp in _diskTimelines)
                {
                    if (!MatchesDriveFilter(kvp.Key, driveFilter))
                        continue;

                    kvp.Value.Prune(pruneEpoch);
                    foreach (var bucket in kvp.Value.Buckets)
                    {
                        if (bucket.EpochSecond < startEpoch || bucket.EpochSecond > nowEpoch)
                            continue;

                        if (map.TryGetValue(bucket.EpochSecond, out var cur))
                        {
                            map[bucket.EpochSecond] = (
                                SaturatingAdd(cur.Bytes, bucket.Bytes),
                                SaturatingAdd(cur.Ops, bucket.Operations),
                                SaturatingAdd(cur.Attr, bucket.AttributedFromSystemBytes));
                        }
                        else
                        {
                            map[bucket.EpochSecond] = (bucket.Bytes, bucket.Operations, bucket.AttributedFromSystemBytes);
                        }
                    }
                }

                var points = new List<RateSamplePoint>(seconds);
                for (long s = startEpoch; s <= nowEpoch; s++)
                {
                    if (map.TryGetValue(s, out var v))
                        points.Add(new RateSamplePoint(s, v.Bytes, v.Ops, v.Attr));
                    else
                        points.Add(new RateSamplePoint(s, 0, 0, 0));
                }

                return points;
            }
        }

        public IReadOnlyList<DriveWriteStats> GetDriveStatsSnapshot(
            TimeframeOption timeframe = TimeframeOption.Seconds10,
            DateTime? utcNowOverride = null)
        {
            lock (_lock)
            {
                DateTime now = utcNowOverride ?? DateTime.UtcNow;
                long nowEpoch = new DateTimeOffset(now).ToUnixTimeSeconds();
                long pruneEpoch = nowEpoch - MaxBucketRetentionSeconds;

                bool isSession = timeframe == TimeframeOption.Session;
                long windowMinEpoch = isSession ? long.MinValue : nowEpoch - (long)timeframe + 1;
                double windowDuration = GetWindowDuration(now, timeframe);

                var results = new List<DriveWriteStats>();

                foreach (var kvp in _diskTotals)
                {
                    int disk = kvp.Key;
                    var (totalBytes, totalOps) = kvp.Value;
                    ulong winBytes = 0;

                    if (isSession)
                    {
                        winBytes = totalBytes;
                    }
                    else if (_diskTimelines.TryGetValue(disk, out var series))
                    {
                        series.Prune(pruneEpoch);
                        foreach (var bucket in series.Buckets)
                        {
                            if (bucket.EpochSecond >= windowMinEpoch)
                                winBytes = SaturatingAdd(winBytes, bucket.Bytes);
                        }
                    }

                    results.Add(new DriveWriteStats(
                        disk,
                        totalBytes,
                        totalOps,
                        winBytes,
                        winBytes / windowDuration));
                }

                return results.OrderBy(d => d.DiskNumber).ToList();
            }
        }

        private bool MatchesDriveFilter(int diskNumber, DriveFilter? filter)
        {
            if (!filter.HasValue || filter.Value.Mode == DriveFilterMode.AllDrives)
                return true;

            if (filter.Value.Mode == DriveFilterMode.SpecificDisk)
                return diskNumber == filter.Value.DiskNumber;

            // DriveFilterMode.AllSsds
            if (diskNumber < 0 || _driveInventory == null)
                return true;

            var drive = _driveInventory.GetDrive(diskNumber);
            return drive == null || drive.IsSsd;
        }

        private double GetWindowDuration(DateTime now, TimeframeOption timeframe)
        {
            double elapsed = Math.Max(0.1, (now - _monitorStartUtc).TotalSeconds);
            if (timeframe == TimeframeOption.Session)
                return elapsed;

            return Math.Clamp(elapsed, 0.1, (double)timeframe);
        }

        private ProcessIdentity GetProcessIdentity(int pid, string? hintName)
        {
            if (pid == 4)
            {
                return new ProcessIdentity
                {
                    Name = "System",
                    StartTimeUtc = null
                };
            }

            if (pid == 0)
            {
                return new ProcessIdentity
                {
                    Name = "Idle",
                    StartTimeUtc = null
                };
            }

            long now = Stopwatch.GetTimestamp();

            if (_processCache.TryGetValue(pid, out var cached))
            {
                double elapsed = (double)(now - cached.LastCheckedTimestamp) / Stopwatch.Frequency;
                if (elapsed < 5.0 || cached.StartTimeUtc.HasValue)
                    return cached;
            }

            var identity = new ProcessIdentity
            {
                Name = !string.IsNullOrWhiteSpace(hintName) ? hintName : $"PID {pid}",
                LastCheckedTimestamp = now
            };

            try
            {
                using var process = Process.GetProcessById(pid);
                string? exePath = null;
                try { exePath = process.MainModule?.FileName; } catch { }

                identity = new ProcessIdentity
                {
                    Name = process.ProcessName,
                    StartTimeUtc = process.StartTime.ToUniversalTime(),
                    ExecutablePath = exePath,
                    LastCheckedTimestamp = now
                };
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is InvalidOperationException ||
                ex is System.ComponentModel.Win32Exception ||
                ex is UnauthorizedAccessException)
            {
                // Process already exited or access restricted; preserve hintName if available.
            }

            _processCache[pid] = identity;
            return identity;
        }

        private sealed class ProcessAccumulator
        {
            public int ProcessId;
            public string ProcessName = "Unknown";
            public DateTime? ProcessStartTimeUtc;
            public string? ExecutablePath;

            public ulong TotalBytes;
            public ulong TotalOperations;
            public ulong WindowBytes;
            public ulong WindowOperations;
            public ulong Recent10sBytes;
            public ulong Recent10sOps;
            public ulong TotalAttributedFromSystemBytes;
            public ulong WindowAttributedFromSystemBytes;
            public int ActiveFileCount;
            public DateTime LastWriteUtc;
        }

        private static ulong SaturatingAdd(ulong a, ulong b)
        {
            return ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
        }
    }
}
