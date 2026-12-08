using SSDWatch.Models;
using System;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SSDWatch.Monitoring
{
    public sealed class ProcessIoMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;

            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
            public long SampleTimestamp;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(
            IntPtr processHandle,
            out IoCounters ioCounters
        );

        private readonly Dictionary<(int Pid, long StartTicks), IoCounters>
            _previousCounters = new();


        public IReadOnlyList<ProcessWriteSample> Collect()
        {
            var samples = new List<ProcessWriteSample>();
            var activeProcesses = new HashSet<(int, long)>();

            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        int pid = process.Id;
                        string name = process.ProcessName;

                        DateTime startTime = process.StartTime;
                        long startTicks = startTime.Ticks;

                        var key = (pid, startTicks);
                        activeProcesses.Add(key);

                        if (!GetProcessIoCounters(
                            process.Handle,
                            out IoCounters current
                        ))
                        {
                            continue;
                        }

                        ulong bytesDelta = 0;
                        ulong operationsDelta = 0;

                        if (_previousCounters.TryGetValue(
                            key, out IoCounters previous
                        ))
                        {
                            if (current.WriteTransferCount >= previous.WriteTransferCount)
                            {
                                bytesDelta = current.WriteTransferCount - previous.WriteTransferCount;
                            }

                            if (current.WriteOperationCount >= previous.WriteOperationCount)
                            {
                                operationsDelta = current.WriteOperationCount - previous.WriteOperationCount;
                            }
                        }

                        long now = Stopwatch.GetTimestamp();
                        double elapsedSeconds = previous.SampleTimestamp == 0
                            ? 1.0
                            : (double)(now - previous.SampleTimestamp) / Stopwatch.Frequency;

                        current.SampleTimestamp = now;

                        _previousCounters[key] = current;


                        samples.Add(new ProcessWriteSample(
                            pid,
                            name,
                            startTime,
                            current.WriteTransferCount,
                            current.WriteOperationCount,
                            bytesDelta,
                            operationsDelta,
                            bytesDelta/elapsedSeconds
                        ));
                    } catch (Exception ex) when (
                        ex is InvalidOperationException ||
                        ex is System.ComponentModel.Win32Exception ||
                        ex is UnauthorizedAccessException
                    )
                    {
                        // Process terminated/access denied
                    }
                }
            }
            var staleKeys = _previousCounters.Keys
                .Where(key => !activeProcesses.Contains(key))
                .ToList();

            
            foreach (var key in staleKeys)
            {
                _previousCounters.Remove(key);
            }

            return samples
                .OrderByDescending(x => x.BytesWrittenSinceLastSample)
                .ToList();
        }
    }
}
