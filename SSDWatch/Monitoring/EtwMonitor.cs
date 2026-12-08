using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using SSDWatch.Models;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SSDWatch.Monitoring
{
    public sealed class EtwMonitor : IDisposable
    {
        private readonly Channel<FileWriteEvent> _events =
            Channel.CreateBounded<FileWriteEvent>(
                new BoundedChannelOptions(65536)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = true
                });

        private readonly DevicePathMapper _pathMapper;
        private readonly DriveInventory _driveInventory;
        private readonly ConcurrentDictionary<int, ProcessStartInfoEvent> _knownProcesses = new();

        private TraceEventSession? _session;
        private Task? _processingTask;
        private CancellationTokenSource? _cts;

        private int _isRunning;
        private long _lostEvents;
        private int _trackingMode = (int)WriteTrackingMode.PhysicalDiskWrites;
        private volatile bool _isPaused;

        public event Action<ProcessStartInfoEvent>? ProcessObserved;

        public EtwMonitor(DevicePathMapper pathMapper, DriveInventory driveInventory)
        {
            _pathMapper = pathMapper;
            _driveInventory = driveInventory;
        }

        public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
        public long LostEvents => Interlocked.Read(ref _lostEvents);

        public WriteTrackingMode TrackingMode
        {
            get => (WriteTrackingMode)Volatile.Read(ref _trackingMode);
            set => Volatile.Write(ref _trackingMode, (int)value);
        }

        public bool IsPaused
        {
            get => _isPaused;
            set => _isPaused = value;
        }

        public ProcessStartInfoEvent? TryGetKnownProcess(int pid)
        {
            return _knownProcesses.TryGetValue(pid, out var info) ? info : null;
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                throw new InvalidOperationException("ETW monitor is already running.");

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            _processingTask = Task.Run(
                () => ProcessEvents(_cts.Token, readyTcs),
                CancellationToken.None);

            return readyTcs.Task;
        }

        private void ProcessEvents(CancellationToken cancellationToken, TaskCompletionSource readyTcs)
        {
            var attributor = new CacheWriteAttributor();

            try
            {
                using var session = new TraceEventSession(KernelTraceEventParser.KernelSessionName);
                _session = session;

                session.BufferSizeMB = 64;

                session.EnableKernelProvider(
                    KernelTraceEventParser.Keywords.Process |
                    KernelTraceEventParser.Keywords.Thread |
                    KernelTraceEventParser.Keywords.FileIO |
                    KernelTraceEventParser.Keywords.FileIOInit |
                    KernelTraceEventParser.Keywords.DiskIO |
                    KernelTraceEventParser.Keywords.DiskFileIO |
                    KernelTraceEventParser.Keywords.VAMap
                );

                var parser = session.Source.Kernel;

                parser.ProcessDCStart += data => RecordProcessInfo(data);
                parser.ProcessStart += data => RecordProcessInfo(data);

                parser.FileIOName += data =>
                {
                    if (data.FileKey != 0 && !string.IsNullOrWhiteSpace(data.FileName))
                    {
                        attributor.RecordFileName(
                            data.FileKey,
                            _pathMapper.NormalizeToWin32Path(data.FileName),
                            data.TimeStamp.ToUniversalTime());
                    }
                };

                parser.FileIOFileCreate += data =>
                {
                    if (data.FileKey != 0 && !string.IsNullOrWhiteSpace(data.FileName))
                    {
                        attributor.RecordFileName(
                            data.FileKey,
                            _pathMapper.NormalizeToWin32Path(data.FileName),
                            data.TimeStamp.ToUniversalTime());
                    }
                };

                parser.FileIOFileRundown += data =>
                {
                    if (data.FileKey != 0 && !string.IsNullOrWhiteSpace(data.FileName))
                    {
                        attributor.RecordFileName(
                            data.FileKey,
                            _pathMapper.NormalizeToWin32Path(data.FileName),
                            data.TimeStamp.ToUniversalTime());
                    }
                };

                parser.FileIOCreate += data =>
                {
                    bool writeIntent = data.CreateDisposition != CreateDisposition.OPEN_EXISTING;
                    attributor.RecordFileCreate(
                        data.ProcessID,
                        data.FileObject,
                        _pathMapper.NormalizeToWin32Path(data.FileName),
                        writeIntent,
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOMapFile += data =>
                {
                    attributor.RecordFileMap(
                        data.ProcessID,
                        data.FileKey,
                        _pathMapper.NormalizeToWin32Path(data.FileName),
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOMapFileDCStart += data =>
                {
                    attributor.RecordFileMap(
                        data.ProcessID,
                        data.FileKey,
                        _pathMapper.NormalizeToWin32Path(data.FileName),
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOFlush += data =>
                {
                    attributor.RecordFileFlush(
                        data.ProcessID,
                        data.FileObject,
                        data.FileKey,
                        _pathMapper.NormalizeToWin32Path(data.FileName),
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIORename += data =>
                {
                    attributor.RecordFileRename(
                        data.ProcessID,
                        data.FileObject,
                        data.FileKey,
                        _pathMapper.NormalizeToWin32Path(data.FileName),
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOCleanup += data =>
                {
                    attributor.RecordFileClose(
                        data.FileObject,
                        data.FileKey,
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOClose += data =>
                {
                    attributor.RecordFileClose(
                        data.FileObject,
                        data.FileKey,
                        data.TimeStamp.ToUniversalTime());
                };

                parser.FileIOWrite += data =>
                {
                    if (data.IoSize <= 0)
                        return;

                    DateTime utc = data.TimeStamp.ToUniversalTime();
                    string? path = _pathMapper.NormalizeToWin32Path(data.FileName);

                    var (attributedPid, attributedFromSystem, resolvedPath, shouldEmit) =
                        attributor.ProcessFileIoWrite(
                            data.ProcessID,
                            data.FileObject,
                            data.FileKey,
                            path,
                            data.IoSize,
                            data.IoFlags,
                            utc);

                    if (_isPaused || TrackingMode != WriteTrackingMode.FileApiWrites || !shouldEmit)
                        return;

                    string? driveLetter = DevicePathMapper.ExtractDriveLetter(resolvedPath);
                    int diskNumber = _driveInventory.GetDiskNumberForDriveLetter(driveLetter) ?? -1;

                    EnqueueWriteEvent(new FileWriteEvent(
                        utc,
                        attributedPid,
                        resolvedPath,
                        data.IoSize,
                        diskNumber,
                        attributedFromSystem,
                        GetHintName(attributedPid)));
                };

                parser.DiskIOWrite += data =>
                {
                    if (data.TransferSize <= 0)
                        return;

                    DateTime utc = data.TimeStamp.ToUniversalTime();
                    string? path = _pathMapper.NormalizeToWin32Path(data.FileName);

                    var (attributedPid, attributedFromSystem, resolvedPath) =
                        attributor.ResolvePhysicalDiskWrite(
                            data.ProcessID,
                            data.FileKey,
                            path,
                            data.TransferSize,
                            utc);

                    if (_isPaused || TrackingMode != WriteTrackingMode.PhysicalDiskWrites)
                        return;

                    string? finalPath = string.IsNullOrWhiteSpace(resolvedPath)
                        ? $"[Disk {data.DiskNumber}] <Filesystem / Raw Metadata>"
                        : resolvedPath;

                    EnqueueWriteEvent(new FileWriteEvent(
                        utc,
                        attributedPid,
                        finalPath,
                        data.TransferSize,
                        data.DiskNumber,
                        attributedFromSystem,
                        GetHintName(attributedPid)));
                };

                readyTcs.TrySetResult();

                using var registration = cancellationToken.Register(() =>
                {
                    try { session.Stop(); } catch { }
                });

                session.Source.Process();
            }
            catch (Exception ex)
            {
                readyTcs.TrySetException(ex);
            }
            finally
            {
                _session = null;
                Interlocked.Exchange(ref _isRunning, 0);
                _events.Writer.TryComplete();
            }
        }

        private void RecordProcessInfo(ProcessTraceData data)
        {
            if (data.ProcessID <= 0)
                return;

            string rawName = !string.IsNullOrWhiteSpace(data.ImageFileName)
                ? Path.GetFileNameWithoutExtension(data.ImageFileName)
                : data.ProcessName;

            if (string.IsNullOrWhiteSpace(rawName))
                return;

            string? imagePath = _pathMapper.NormalizeToWin32Path(data.ImageFileName);
            if (string.IsNullOrWhiteSpace(imagePath) && !string.IsNullOrWhiteSpace(data.KernelImageFileName))
                imagePath = _pathMapper.NormalizeToWin32Path(data.KernelImageFileName);

            var info = new ProcessStartInfoEvent(
                data.ProcessID,
                rawName,
                data.TimeStamp.ToUniversalTime(),
                imagePath);

            _knownProcesses[data.ProcessID] = info;
            ProcessObserved?.Invoke(info);
        }

        private string? GetHintName(int pid)
        {
            if (pid == 4)
                return "System";
            if (pid == 0)
                return "Idle";

            return _knownProcesses.TryGetValue(pid, out var info)
                ? info.ProcessName
                : null;
        }

        private void EnqueueWriteEvent(FileWriteEvent writeEvent)
        {
            if (!_events.Writer.TryWrite(writeEvent))
            {
                Interlocked.Increment(ref _lostEvents);
            }
        }

        public IAsyncEnumerable<FileWriteEvent> ReadEventsAsync(CancellationToken cancellationToken = default)
        {
            return _events.Reader.ReadAllAsync(cancellationToken);
        }

        public async Task StopAsync()
        {
            _cts?.Cancel();

            if (_processingTask != null)
            {
                try
                {
                    await _processingTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }
                catch
                {
                    // Already surfaced via StartAsync readyTcs if startup failed.
                }
            }

            _cts?.Dispose();
            _cts = null;
        }

        public void Dispose()
        {
            StopAsync().GetAwaiter().GetResult();
        }
    }
}
