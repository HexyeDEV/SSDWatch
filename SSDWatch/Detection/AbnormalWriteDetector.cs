using SSDWatch.Models;

namespace SSDWatch.Detection
{
    public sealed class AbnormalWriteDetector
    {
        private const double BytesPerMB = 1024.0 * 1024.0;
        private const int MaxAlertHistory = 500;

        private sealed class ProcessBaselineState
        {
            public double EwmaBytesPerSec;
            public int SampleCount;
            public DateTime? SustainedHighRateStartUtc;
            public DateTime? SustainedHighIopsStartUtc;
        }

        private readonly object _lock = new();
        private readonly Dictionary<(int Pid, long StartTicks), ProcessBaselineState> _baselines = new();
        private readonly Dictionary<(string ProcessKey, AlertRuleKind Rule), DateTime> _cooldowns = new();
        private readonly List<WriteAlert> _alerts = new();

        private DateTime? _totalSsdHighRateStartUtc;
        private AlertSettings _settings;

        public AbnormalWriteDetector(AlertSettings? settings = null)
        {
            _settings = settings ?? new AlertSettings();
        }

        public void UpdateSettings(AlertSettings settings)
        {
            lock (_lock)
            {
                _settings = settings;
            }
        }

        public IReadOnlyList<WriteAlert> GetAlerts()
        {
            lock (_lock)
            {
                return _alerts.OrderByDescending(a => a.TimestampUtc).ToList();
            }
        }

        public void ClearAlerts()
        {
            lock (_lock)
            {
                _alerts.Clear();
            }
        }

        public void ResetState()
        {
            lock (_lock)
            {
                _baselines.Clear();
                _cooldowns.Clear();
                _totalSsdHighRateStartUtc = null;
            }
        }

        /// <summary>
        /// Evaluates 1-minute and 10-second process/file snapshots and returns any newly triggered alerts.
        /// </summary>
        public IReadOnlyList<WriteAlert> Evaluate(
            IReadOnlyList<ProcessWriteStats> minuteProcesses,
            IReadOnlyList<FileWriteStats> minuteFiles,
            DateTime? utcNowOverride = null)
        {
            var newAlerts = new List<WriteAlert>();
            DateTime now = utcNowOverride ?? DateTime.UtcNow;

            lock (_lock)
            {
                if (!_settings.AlertsEnabled)
                    return newAlerts;

                var muted = new HashSet<string>(_settings.MutedProcesses, StringComparer.OrdinalIgnoreCase);

                // Group top file per process for rich alert context
                var topFileByProcess = minuteFiles
                    .GroupBy(f => (f.ProcessId, f.ProcessStartTimeUtc?.Ticks ?? 0))
                    .ToDictionary(
                        g => g.Key,
                        g => g.OrderByDescending(f => f.WindowBytesWritten).FirstOrDefault());

                double totalRecent10sRate = 0;

                foreach (var proc in minuteProcesses)
                {
                    totalRecent10sRate += proc.Recent10sBytesPerSecond;

                    if (muted.Contains(proc.ProcessName))
                        continue;

                    var procKey = (proc.ProcessId, proc.ProcessStartTimeUtc?.Ticks ?? 0);
                    if (!_baselines.TryGetValue(procKey, out var state))
                    {
                        state = new ProcessBaselineState();
                        _baselines[procKey] = state;
                    }

                    topFileByProcess.TryGetValue(procKey, out var topFile);
                    string? topFilePath = topFile?.FilePath;

                    double rate10s = proc.Recent10sBytesPerSecond;
                    double rate10sMBps = rate10s / BytesPerMB;
                    double iops10s = proc.Recent10sOperations / 10.0;
                    bool isInstaller = _settings.SuppressInstallerBurstWarnings && IsLikelyInstallerOrUpdater(proc.ProcessName);

                    // 1. Sustained High Write Rate
                    if (_settings.EnableSustainedRateRule && rate10sMBps >= _settings.SustainedRateWarningMBps)
                    {
                        state.SustainedHighRateStartUtc ??= now;
                        if ((now - state.SustainedHighRateStartUtc.Value).TotalSeconds >= _settings.SustainedSecondsRequired)
                        {
                            var severity = rate10sMBps >= _settings.SustainedRateCriticalMBps
                                ? AlertSeverity.Critical
                                : AlertSeverity.Warning;

                            if (!isInstaller || severity == AlertSeverity.Critical)
                            {
                                TryEmitAlert(
                                    newAlerts,
                                    now,
                                    severity,
                                    AlertRuleKind.SustainedHighRate,
                                    proc.ProcessId,
                                    proc.ProcessName,
                                    proc.ProcessStartTimeUtc,
                                    topFilePath,
                                    $"Sustained high SSD write rate: {proc.ProcessName}",
                                    $"{proc.ProcessName} (PID {proc.ProcessId}) is sustaining {rate10sMBps:F1} MB/s writes.",
                                    rate10s,
                                    proc.WindowBytesWritten,
                                    proc.Recent10sOperations);
                            }
                        }
                    }
                    else
                    {
                        state.SustainedHighRateStartUtc = null;
                    }

                    // 2. 1-Minute Volume Burst
                    double burstMB = proc.WindowBytesWritten / BytesPerMB;
                    if (_settings.EnableBurst1MinRule && burstMB >= _settings.Burst1MinWarningMB)
                    {
                        var severity = burstMB >= _settings.Burst1MinCriticalMB
                            ? AlertSeverity.Critical
                            : AlertSeverity.Warning;

                        if (!isInstaller || severity == AlertSeverity.Critical)
                        {
                            TryEmitAlert(
                                newAlerts,
                                now,
                                severity,
                                AlertRuleKind.WindowVolumeBurst,
                                proc.ProcessId,
                                proc.ProcessName,
                                proc.ProcessStartTimeUtc,
                                topFilePath,
                                $"Heavy write volume in 1 min: {proc.ProcessName}",
                                $"{proc.ProcessName} (PID {proc.ProcessId}) wrote {burstMB:F0} MB in the last minute.",
                                rate10s,
                                proc.WindowBytesWritten,
                                proc.WindowWriteOperations);
                        }
                    }

                    // 3. Excessive Small-Write IOPS (Write Amplification risk)
                    if (_settings.EnableHighIopsRule && iops10s >= _settings.HighIopsWarningPerSec)
                    {
                        state.SustainedHighIopsStartUtc ??= now;
                        if ((now - state.SustainedHighIopsStartUtc.Value).TotalSeconds >= _settings.SustainedSecondsRequired)
                        {
                            TryEmitAlert(
                                newAlerts,
                                now,
                                AlertSeverity.Warning,
                                AlertRuleKind.ExcessiveIops,
                                proc.ProcessId,
                                proc.ProcessName,
                                proc.ProcessStartTimeUtc,
                                topFilePath,
                                $"Excessive write IOPS: {proc.ProcessName}",
                                $"{proc.ProcessName} (PID {proc.ProcessId}) is averaging {iops10s:F0} write ops/s ({rate10sMBps:F1} MB/s).",
                                rate10s,
                                proc.WindowBytesWritten,
                                proc.Recent10sOperations);
                        }
                    }
                    else
                    {
                        state.SustainedHighIopsStartUtc = null;
                    }

                    // 4. Statistical Baseline Spike
                    if (_settings.EnableSpikeDetectionRule &&
                        state.SampleCount >= 15 &&
                        rate10sMBps >= _settings.SpikeMinimumMBps &&
                        state.EwmaBytesPerSec > 0 &&
                        rate10s >= state.EwmaBytesPerSec * _settings.SpikeMultiplier)
                    {
                        double baselineMBps = state.EwmaBytesPerSec / BytesPerMB;
                        TryEmitAlert(
                            newAlerts,
                            now,
                            AlertSeverity.Warning,
                            AlertRuleKind.AbnormalSpike,
                            proc.ProcessId,
                            proc.ProcessName,
                            proc.ProcessStartTimeUtc,
                            topFilePath,
                            $"Abnormal write spike: {proc.ProcessName}",
                            $"{proc.ProcessName} spiked to {rate10sMBps:F1} MB/s (baseline {baselineMBps:F2} MB/s).",
                            rate10s,
                            proc.WindowBytesWritten,
                            proc.Recent10sOperations);
                    }

                    // Update EWMA baseline (alpha = 0.08 so spikes don't instantly erase baseline)
                    const double alpha = 0.08;
                    if (state.SampleCount == 0)
                        state.EwmaBytesPerSec = rate10s;
                    else
                        state.EwmaBytesPerSec = (alpha * rate10s) + ((1.0 - alpha) * state.EwmaBytesPerSec);

                    state.SampleCount++;
                }

                // 5. Single-File Hammering
                if (_settings.EnableSingleFileHammerRule)
                {
                    foreach (var file in minuteFiles)
                    {
                        if (muted.Contains(file.ProcessName))
                            continue;

                        if (_settings.SuppressInstallerBurstWarnings && IsLikelyInstallerOrUpdater(file.ProcessName))
                            continue;

                        double fileMB = file.WindowBytesWritten / BytesPerMB;
                        if (fileMB >= _settings.SingleFile1MinWarningMB)
                        {
                            string fileName = string.IsNullOrWhiteSpace(file.FilePath)
                                ? "<Unknown>"
                                : Path.GetFileName(file.FilePath);

                            TryEmitAlert(
                                newAlerts,
                                now,
                                AlertSeverity.Warning,
                                AlertRuleKind.SingleFileHammering,
                                file.ProcessId,
                                file.ProcessName,
                                file.ProcessStartTimeUtc,
                                file.FilePath,
                                $"Heavy single-file writes: {fileName}",
                                $"{file.ProcessName} wrote {fileMB:F0} MB in 1 min to \"{file.FilePath ?? fileName}\".",
                                file.WindowBytesPerSecond,
                                file.WindowBytesWritten,
                                file.WindowWriteOperations);
                        }
                    }
                }

                // 6. Total SSD Write Rate Threshold
                double totalMBps = totalRecent10sRate / BytesPerMB;
                if (_settings.EnableTotalSsdRateRule && totalMBps >= _settings.TotalSsdRateWarningMBps)
                {
                    _totalSsdHighRateStartUtc ??= now;
                    if ((now - _totalSsdHighRateStartUtc.Value).TotalSeconds >= _settings.SustainedSecondsRequired)
                    {
                        var topProc = minuteProcesses
                            .OrderByDescending(p => p.Recent10sBytesPerSecond)
                            .FirstOrDefault();

                        TryEmitAlert(
                            newAlerts,
                            now,
                            AlertSeverity.Warning,
                            AlertRuleKind.TotalSsdHighRate,
                            topProc?.ProcessId ?? 0,
                            topProc?.ProcessName ?? "Multiple",
                            topProc?.ProcessStartTimeUtc,
                            null,
                            "High total SSD write load",
                            $"Total SSD write rate is {totalMBps:F1} MB/s (top writer: {topProc?.ProcessName ?? "N/A"}).",
                            totalRecent10sRate,
                            (ulong)minuteProcesses.Sum(p => (long)p.WindowBytesWritten),
                            (ulong)minuteProcesses.Sum(p => (long)p.WindowWriteOperations));
                    }
                }
                else
                {
                    _totalSsdHighRateStartUtc = null;
                }
            }

            return newAlerts;
        }

        private void TryEmitAlert(
            List<WriteAlert> batch,
            DateTime now,
            AlertSeverity severity,
            AlertRuleKind rule,
            int pid,
            string processName,
            DateTime? startTimeUtc,
            string? filePath,
            string title,
            string message,
            double rateBps,
            ulong windowBytes,
            ulong windowOps)
        {
            string cooldownIdentity = rule == AlertRuleKind.TotalSsdHighRate
                ? "__TOTAL_SSD__"
                : $"{processName.ToUpperInvariant()}:{pid}";

            var key = (cooldownIdentity, rule);
            if (_cooldowns.TryGetValue(key, out var lastFired) &&
                (now - lastFired).TotalSeconds < _settings.CooldownSeconds)
            {
                return;
            }

            _cooldowns[key] = now;

            var alert = new WriteAlert(
                Guid.NewGuid(),
                now,
                severity,
                rule,
                pid,
                processName,
                startTimeUtc,
                filePath,
                title,
                message,
                rateBps,
                windowBytes,
                windowOps);

            _alerts.Add(alert);
            if (_alerts.Count > MaxAlertHistory)
            {
                _alerts.RemoveRange(0, _alerts.Count - MaxAlertHistory);
            }

            batch.Add(alert);
        }

        public static bool IsLikelyInstallerOrUpdater(string? processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return false;

            return processName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                   processName.Contains("install", StringComparison.OrdinalIgnoreCase) ||
                   processName.Contains("updater", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("winget", StringComparison.OrdinalIgnoreCase);
        }
    }
}
