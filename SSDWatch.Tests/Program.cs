using SSDWatch.Advisories;
using SSDWatch.Detection;
using SSDWatch.Models;
using SSDWatch.Monitoring;
using SSDWatch.Storage;

namespace SSDWatch.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static void Main()
        {
            Run("CacheWriteAttributor: Buffered write + PID 4 DiskIOWrite", TestBufferedWriteAttribution);
            Run("CacheWriteAttributor: FileObject->FileKey bridging on paging write", TestFileObjectBridging);
            Run("CacheWriteAttributor: Memory-mapped file attributed from PID 4", TestMappedFileAttribution);
            Run("CacheWriteAttributor: Delayed Lazy Writer flush after FileClose", TestDelayedFlushAfterClose);
            Run("CacheWriteAttributor: Kernel files stay PID 4 System", TestKernelFilesStaySystem);
            Run("CacheWriteAttributor: FileApi mode avoids double counting", TestFileApiNoDoubleCount);
            Run("WriteAggregator: Multi-timeframe buckets & timeline", TestAggregatorTimeframes);
            Run("WriteAggregator: Observed process names & drive filter", TestAggregatorObservedProcessAndFilter);
            Run("AbnormalWriteDetector: Sustained rate, burst, IOPS, spike, mute & cooldown", TestAbnormalWriteDetector);
            Run("AbnormalWriteDetector: Default thresholds don't false-flag 502MB OverwolfSetup", TestDefaultThresholdsIgnoreNormalSetup);
            Run("Storage: SettingsStore, v1->v2 migration, DarkMode & DailyWriteTracker", TestStoragePersistence);
            Run("Advisories: SoftwareVersion parser & expressions", TestSoftwareVersionExpressions);
            Run("Advisories: Version ranges (wildcards, hyphen, AND/OR, errors)", TestVersionRanges);
            Run("Advisories: NvidiaDriver version format & built-in rules parse", TestVersionFormatsAndBuiltIns);
            Run("Advisories: Check order never changes version/range pairing", TestCheckOrderIndependence);
            Run("Advisories: Statuses & broken rule files are reported", TestStatusesAndLoadErrors);
            Run("Advisories: Modular JSON rule evaluation, custom plugins & fix execution", TestAdvisoryEngineModularity);
            Run("Monitoring: DevicePathMapper & DriveInventory smoke test", TestDeviceAndDriveSmoke);

            Console.WriteLine();
            Console.WriteLine($"Tests completed: {_passed} passed, {_failed} failed.");
            if (_failed > 0)
                Environment.ExitCode = 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new Exception(message);
        }

        private static void TestBufferedWriteAttribution()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string path = @"C:\Users\Test\AppData\cache.dat";

            attr.RecordFileCreate(1234, 0x1000, path, hasWriteIntent: true, t0);
            var fileWrite = attr.ProcessFileIoWrite(1234, 0x1000, 0xABCD, path, 65536, 0, t0.AddMilliseconds(50));
            Assert(fileWrite.AttributedPid == 1234, "Expected buffered write PID 1234");
            Assert(!fileWrite.AttributedFromSystem, "Buffered write should not be marked AttributedFromSystem");

            // Lazy Writer (PID 4) flushes 65536 bytes to DiskIO 3 seconds later
            var diskRes = attr.ResolvePhysicalDiskWrite(4, 0xABCD, null, 65536, t0.AddSeconds(3));
            Assert(diskRes.AttributedPid == 1234, $"Expected PID 1234, got {diskRes.AttributedPid}");
            Assert(diskRes.AttributedFromSystem, "Expected AttributedFromSystem=true");
            Assert(diskRes.ResolvedPath == path, $"Expected path '{path}', got '{diskRes.ResolvedPath}'");
        }

        private static void TestFileObjectBridging()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string path = @"C:\Temp\bridged.bin";

            // FileIOCreate has FileObject only (no FileKey)
            attr.RecordFileCreate(2222, 0x2000, path, hasWriteIntent: true, t0);

            // Paging FileIOWrite under PID 4 bridges FileObject <-> FileKey
            attr.ProcessFileIoWrite(
                4,
                0x2000,
                0xBEEF,
                null,
                4096,
                CacheWriteAttributor.IrpPagingIo | CacheWriteAttributor.IrpNoCache,
                t0.AddSeconds(1));

            // DiskIOWrite only has FileKey + PID 4
            var diskRes = attr.ResolvePhysicalDiskWrite(4, 0xBEEF, null, 4096, t0.AddSeconds(1));
            Assert(diskRes.AttributedPid == 2222, $"Expected PID 2222 via FileObject bridge, got {diskRes.AttributedPid}");
            Assert(diskRes.AttributedFromSystem, "Expected AttributedFromSystem=true");
            Assert(diskRes.ResolvedPath == path, $"Expected resolved path '{path}', got '{diskRes.ResolvedPath}'");
        }

        private static void TestMappedFileAttribution()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string path = @"C:\Users\Test\sqlite.db-wal";

            attr.RecordFileCreate(3333, 0x3000, path, hasWriteIntent: false, t0);
            attr.RecordFileMap(3333, 0xCAFE, path, t0.AddMilliseconds(10));

            // Modified Page Writer flushes dirty mapped pages under PID 4
            var diskRes = attr.ResolvePhysicalDiskWrite(4, 0xCAFE, path, 131072, t0.AddSeconds(10));
            Assert(diskRes.AttributedPid == 3333, $"Expected mapped owner PID 3333, got {diskRes.AttributedPid}");
            Assert(diskRes.AttributedFromSystem, "Expected AttributedFromSystem=true");
        }

        private static void TestDelayedFlushAfterClose()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string path = @"C:\Build\out.obj";

            attr.RecordFileCreate(4444, 0x4000, path, hasWriteIntent: true, t0);
            attr.ProcessFileIoWrite(4444, 0x4000, 0x4444, path, 1024 * 1024, 0, t0.AddMilliseconds(5));
            attr.RecordFileClose(0x4000, 0x4444, t0.AddMilliseconds(10));

            // Lazy Writer flushes 20 seconds after CloseHandle + process exit
            var diskRes = attr.ResolvePhysicalDiskWrite(4, 0x4444, path, 1024 * 1024, t0.AddSeconds(20));
            Assert(diskRes.AttributedPid == 4444, $"Expected PID 4444 after FileClose, got {diskRes.AttributedPid}");
            Assert(diskRes.AttributedFromSystem, "Expected AttributedFromSystem=true");
        }

        private static void TestKernelFilesStaySystem()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

            var r1 = attr.ResolvePhysicalDiskWrite(4, 0x1, @"C:\pagefile.sys", 65536, t0);
            Assert(r1.AttributedPid == 4 && !r1.AttributedFromSystem, "pagefile.sys should remain PID 4");

            var r2 = attr.ResolvePhysicalDiskWrite(4, 0x2, @"C:\$LogFile", 4096, t0);
            Assert(r2.AttributedPid == 4 && !r2.AttributedFromSystem, "$LogFile should remain PID 4");
        }

        private static void TestFileApiNoDoubleCount()
        {
            var attr = new CacheWriteAttributor();
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string path = @"C:\Temp\nodup.dat";

            var w1 = attr.ProcessFileIoWrite(5555, 0x5000, 0x5555, path, 8192, 0, t0);
            Assert(w1.ShouldEmitInFileApiMode && w1.AttributedPid == 5555, "Initial buffered write should emit");

            var w2 = attr.ProcessFileIoWrite(
                4,
                0x5000,
                0x5555,
                path,
                8192,
                CacheWriteAttributor.IrpPagingIo | CacheWriteAttributor.IrpNoCache,
                t0.AddSeconds(2));
            Assert(!w2.ShouldEmitInFileApiMode, "Lazy writer paging flush should NOT double-emit in FileApi mode");
        }

        private static void TestAggregatorTimeframes()
        {
            var agg = new WriteAggregator();
            var now = new DateTime(2026, 12, 8, 12, 30, 0, DateTimeKind.Utc);

            // 100 MB written 10 minutes ago
            agg.Add(new FileWriteEvent(now.AddMinutes(-10), 7001, @"C:\a.bin", 100 * 1024 * 1024, DiskNumber: 0, AttributedFromSystem: true, ProcessHintName: "worker"));
            // 20 MB written 30 seconds ago
            agg.Add(new FileWriteEvent(now.AddSeconds(-30), 7001, @"C:\a.bin", 20 * 1024 * 1024, DiskNumber: 0, AttributedFromSystem: false, ProcessHintName: "worker"));
            // 5 MB written 3 seconds ago
            agg.Add(new FileWriteEvent(now.AddSeconds(-3), 7001, @"C:\a.bin", 5 * 1024 * 1024, DiskNumber: 0, AttributedFromSystem: true, ProcessHintName: "worker"));

            var s10 = agg.GetProcessSnapshot(TimeframeOption.Seconds10, DriveFilter.All, now).Single();
            Assert(s10.WindowBytesWritten == 5UL * 1024 * 1024, $"10s mismatch: {s10.WindowBytesWritten}");
            Assert(s10.TotalBytesWritten == 125UL * 1024 * 1024, $"Total mismatch: {s10.TotalBytesWritten}");
            Assert(s10.TotalAttributedFromSystemBytes == 105UL * 1024 * 1024, "System-attributed total mismatch");

            var s1m = agg.GetProcessSnapshot(TimeframeOption.Minute1, DriveFilter.All, now).Single();
            Assert(s1m.WindowBytesWritten == 25UL * 1024 * 1024, $"1m mismatch: {s1m.WindowBytesWritten}");

            var s15m = agg.GetProcessSnapshot(TimeframeOption.Minutes15, DriveFilter.All, now).Single();
            Assert(s15m.WindowBytesWritten == 125UL * 1024 * 1024, $"15m mismatch: {s15m.WindowBytesWritten}");

            var timeline = agg.GetRateTimeline(TimeframeOption.Minute1, DriveFilter.All, now);
            Assert(timeline.Count == 60, $"Expected 60 timeline points for 1m, got {timeline.Count}");
        }

        private static void TestAggregatorObservedProcessAndFilter()
        {
            var agg = new WriteAggregator();
            var now = new DateTime(2026, 12, 8, 12, 30, 0, DateTimeKind.Utc);
            agg.RecordObservedProcess(new ProcessStartInfoEvent(999999, "shorttool", now.AddSeconds(-5), @"C:\tools\shorttool.exe"));

            agg.Add(new FileWriteEvent(now.AddSeconds(-2), 999999, @"C:\out\a.txt", 4096, DiskNumber: 0));
            agg.Add(new FileWriteEvent(now.AddSeconds(-2), 999999, @"D:\out\b.txt", 8192, DiskNumber: 1));

            var disk0Only = agg.GetProcessSnapshot(TimeframeOption.Minute1, DriveFilter.ForDisk(0), now).Single();
            Assert(disk0Only.ProcessName == "shorttool", $"Expected shorttool, got {disk0Only.ProcessName}");
            Assert(disk0Only.WindowBytesWritten == 4096, "Disk 0 filter mismatch");
        }

        private static void TestAbnormalWriteDetector()
        {
            var settings = new AlertSettings
            {
                SustainedSecondsRequired = 3,
                SustainedRateWarningMBps = 20,
                SustainedRateCriticalMBps = 80,
                Burst1MinWarningMB = 100,
                HighIopsWarningPerSec = 500,
                SingleFile1MinWarningMB = 80,
                CooldownSeconds = 60,
                MutedProcesses = new List<string> { "mutedapp" }
            };

            var detector = new AbnormalWriteDetector(settings);
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

            // Sustained 30 MB/s for 2s -> should not fire sustained rule yet (though burst 1m might if >=100MB; keep burst < 100MB first)
            var procLowBurst = new ProcessWriteStats(
                100, "noisyapp", t0, null,
                50_000_000, 100,
                50_000_000, 100, 50_000_000 / 60.0,
                30UL * 1024 * 1024 * 10, 100, 30.0 * 1024 * 1024,
                0, 0, 1, t0);

            var file = new FileWriteStats(100, "noisyapp", t0, @"C:\log.txt", "C:", 50_000_000, 100, 50_000_000, 100, 1000, 0, 0, t0);

            Assert(detector.Evaluate(new[] { procLowBurst }, new[] { file }, t0).Count == 0, "Should not fire before sustained duration");
            Assert(detector.Evaluate(new[] { procLowBurst }, new[] { file }, t0.AddSeconds(2)).Count == 0, "Should not fire at 2s");

            var alerts = detector.Evaluate(new[] { procLowBurst }, new[] { file }, t0.AddSeconds(3));
            Assert(alerts.Any(a => a.Rule == AlertRuleKind.SustainedHighRate && a.Severity == AlertSeverity.Warning),
                "Expected SustainedHighRate warning at 3s");

            // Cooldown prevents immediate duplicate
            var repeat = detector.Evaluate(new[] { procLowBurst }, new[] { file }, t0.AddSeconds(4));
            Assert(!repeat.Any(a => a.Rule == AlertRuleKind.SustainedHighRate), "Cooldown should suppress repeat alert");

            // Muted process never fires
            var muted = procLowBurst with { ProcessId = 200, ProcessName = "mutedapp", WindowBytesWritten = 2UL * 1024 * 1024 * 1024 };
            var mutedAlerts = detector.Evaluate(new[] { muted }, Array.Empty<FileWriteStats>(), t0.AddSeconds(10));
            Assert(mutedAlerts.Count == 0, "Muted process should never trigger alerts");
        }

        private static void TestStoragePersistence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SSDWatch_Test_" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new SettingsStore(tempDir);
                var settings = new AppSettings
                {
                    DarkMode = true,
                    MinimizeToTrayOnClose = false,
                    SelectedTimeframe = TimeframeOption.Minutes15,
                    Alerts = new AlertSettings { SustainedRateWarningMBps = 95 }
                };
                store.Save(settings);

                var loaded = store.Load();
                Assert(loaded.DarkMode, "DarkMode round-trip failed");
                Assert(!loaded.MinimizeToTrayOnClose, "MinimizeToTrayOnClose round-trip failed");
                Assert(loaded.SelectedTimeframe == TimeframeOption.Minutes15, "Timeframe round-trip failed");
                Assert(Math.Abs(loaded.Alerts.SustainedRateWarningMBps - 95) < 0.01, "Alert setting round-trip failed");

                // Test v1 -> v2 threshold migration
                var oldStoreDir = Path.Combine(tempDir, "v1");
                Directory.CreateDirectory(oldStoreDir);
                File.WriteAllText(Path.Combine(oldStoreDir, "settings.json"), """
                {
                  "SettingsVersion": 1,
                  "Alerts": {
                    "Burst1MinWarningMB": 500.0,
                    "SingleFile1MinWarningMB": 300.0,
                    "SustainedRateWarningMBps": 25.0
                  }
                }
                """);
                var migrated = new SettingsStore(oldStoreDir).Load();
                Assert(migrated.SettingsVersion == 2, "Expected migration to SettingsVersion 2");
                Assert(migrated.Alerts.Burst1MinWarningMB >= 2048.0, "Expected v1 500MB burst to migrate to 2048MB");

                var tracker = new DailyWriteTracker(tempDir);
                tracker.RecordSessionTotal(1024 * 1024, forceSave: true);
                tracker.RecordSessionTotal(3 * 1024 * 1024, forceSave: true);

                var trackerReloaded = new DailyWriteTracker(tempDir);
                Assert(trackerReloaded.GetTodayBytes() == 3 * 1024 * 1024, $"Expected 3MB persisted today, got {trackerReloaded.GetTodayBytes()}");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        private static void TestDeviceAndDriveSmoke()
        {
            var mapper = new DevicePathMapper();
            string? mapped = mapper.NormalizeToWin32Path(@"\SystemRoot\System32\drivers\etc\hosts");
            Assert(mapped != null && mapped.EndsWith(@"Windows\System32\drivers\etc\hosts", StringComparison.OrdinalIgnoreCase),
                $"SystemRoot normalization failed: {mapped}");
            Assert(DevicePathMapper.ExtractDriveLetter(@"C:\foo\bar") == "C:", "Drive letter extraction failed");

            var inv = new DriveInventory();
            var drives = inv.GetDrives();
            Assert(drives != null, "DriveInventory.GetDrives returned null");
        }

        private static void TestDefaultThresholdsIgnoreNormalSetup()
        {
            var detector = new AbnormalWriteDetector(new AlertSettings());
            var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

            // Simulate OverwolfSetup writing 502 MB in 1 minute at 3.4 MB/s
            var setupProc = new ProcessWriteStats(
                8888, "OverwolfSetup", t0, null,
                502UL * 1024 * 1024, 1200,
                502UL * 1024 * 1024, 1200, 502.0 * 1024 * 1024 / 60.0,
                34UL * 1024 * 1024, 80, 3.4 * 1024 * 1024,
                0, 0, 1, t0);
            var setupFile = new FileWriteStats(
                8888, "OverwolfSetup", t0, @"C:\Users\Test\Downloads\OverwolfSetup.exe", "C:",
                502UL * 1024 * 1024, 1200,
                502UL * 1024 * 1024, 1200, 3.4 * 1024 * 1024,
                0, 0, t0);

            for (int sec = 0; sec <= 20; sec++)
            {
                var alerts = detector.Evaluate(new[] { setupProc }, new[] { setupFile }, t0.AddSeconds(sec));
                Assert(alerts.Count == 0, $"OverwolfSetup 502MB @ 3.4MB/s should not trigger alerts (triggered at {sec}s)");
            }
        }

        private static void TestSoftwareVersionExpressions()
        {
            Assert(SoftwareVersion.MatchesExpression("1.2.3", ">= 1.0.0 && < 1.4.2"), "1.2.3 should match range");
            Assert(!SoftwareVersion.MatchesExpression("v1.4.2", ">= 1.0.0 && < 1.4.2"), "v1.4.2 should be outside < 1.4.2");
            Assert(SoftwareVersion.MatchesExpression("2.0.0.1", ">= 2.0 && <= 2.1"), "4-part version should match");
            Assert(SoftwareVersion.MatchesExpression("3.1.0-beta", "== 3.1.0, == 3.2.0"), "Comma OR should match");
        }

        private static void TestVersionRanges()
        {
            Assert(SoftwareVersion.MatchesExpression("26.5.1", "26.*"), "wildcard 26.* should match 26.5.1");
            Assert(!SoftwareVersion.MatchesExpression("27.0", "26.*"), "wildcard 26.* should not match 27.0");
            Assert(SoftwareVersion.MatchesExpression("1.2", "1.0 - 1.4.1"), "hyphen span should include 1.2");
            Assert(SoftwareVersion.MatchesExpression("1.4.1", "1.0 - 1.4.1"), "hyphen span is inclusive");
            Assert(!SoftwareVersion.MatchesExpression("1.4.2", "1.0 - 1.4.1"), "hyphen span excludes 1.4.2");
            Assert(SoftwareVersion.MatchesExpression("1.5", ">=1.0 <2.0"), "whitespace means AND");
            Assert(SoftwareVersion.MatchesExpression("26.19.2", ">=25.1.1 && <=26.10.2 || 26.19.2"), "OR with a bare version (&& binds tighter)");
            Assert(!SoftwareVersion.MatchesExpression("26.15", ">=25.1.1 && <=26.10.2 || 26.19.2"), "gap between the AND range and the bare version");
            Assert(SoftwareVersion.MatchesExpression("1.2", "1.2.0.0"), "missing parts count as zero");
            Assert(SoftwareVersion.MatchesExpression("Version 5.4.3 (build 9)", ">=5.4"), "version embedded in text");
            Assert(SoftwareVersion.MatchesExpression("1.0.0.0.5", ">1.0"), "more than four parts");
            Assert(!VersionRange.TryParse(">=banana", out _, out string err) && err.Length > 0, "garbage must be reported as an error");
            Assert(!SoftwareVersion.MatchesExpression("1.0", ">=banana"), "invalid range never matches");
        }

        private static void TestVersionFormatsAndBuiltIns()
        {
            Assert(VersionFormats.TryGet("NvidiaDriver", out var nv), "NvidiaDriver format registered");
            Assert(nv.TryNormalize("32.0.16.2114", out var v) && v.ToString() == "621.14", $"expected 621.14 got {v}");
            Assert(nv.TryNormalize("32.0.15.6214", out v) && v.ToString() == "562.14", $"expected 562.14 got {v}");
            Assert(nv.TryNormalize("621.35", out v) && v.ToString() == "621.35", "release notation passes through");

            // Both built-in rules must load and every check must be valid.
            var engine = new AdvisoryEngine(Path.Combine(Path.GetTempPath(), "SSDWatch_none_" + Guid.NewGuid().ToString("N")));
            var results = engine.EvaluateAllAsync().GetAwaiter().GetResult();
            Assert(results.Any(r => r.RuleId == "nvidia-nvlog-excessive-ssd-writes"), "nvidia rule loads");
            Assert(results.Any(r => r.RuleId == "amd-eeu-excessive-ssd-writes"), "amd rule loads");
            Assert(results.All(r => r.Status != AdvisoryStatus.Error), "built-in rules must not be in error: " +
                string.Join(" | ", results.Where(r => r.Status == AdvisoryStatus.Error).SelectMany(r => r.CheckDetails)));
        }

        private static AdvisoryEvaluationResult EvalRule(string checksJson, string matchMode = "Any")
        {
            string dir = Path.Combine(Path.GetTempPath(), "SSDWatch_AdvOrder_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "r.json"),
                    "{ \"id\":\"r\", \"name\":\"R\", \"matchMode\":\"" + matchMode + "\", \"checks\":[" + checksJson + "] }");
                var engine = new AdvisoryEngine(dir, Path.Combine(dir, "none"));
                return engine.EvaluateAllAsync().GetAwaiter().GetResult().Single(r => r.RuleId == "r");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void TestCheckOrderIndependence()
        {
            string k32 = (Environment.GetFolderPath(Environment.SpecialFolder.System) + "\\kernel32.dll").Replace("\\", "\\\\");
            string noMatch = "{\"type\":\"FileVersion\",\"target\":\"" + k32 + "\",\"versionRange\":\">=999.0\"}";
            string match = "{\"type\":\"FileVersion\",\"target\":\"" + k32 + "\",\"versionRange\":\">=1.0\"}";
            string missing = "{\"type\":\"FileVersion\",\"target\":\"C:\\\\definitely\\\\not\\\\here.dll\",\"versionRange\":\"<5\"}";

            foreach (string order in new[] { noMatch + "," + match, match + "," + noMatch, missing + "," + noMatch + "," + match })
            {
                var r = EvalRule(order);
                Assert(r.Status == AdvisoryStatus.Affected, $"expected Affected, got {r.Status}");
                Assert(r.AffectedVersionSpec == ">=1.0", $"range must come from the check that matched, got '{r.AffectedVersionSpec}'");
                Assert(r.DetectedVersion != null, "installed version must be reported");
            }
        }

        private static void TestStatusesAndLoadErrors()
        {
            var notInstalled = EvalRule("{\"type\":\"FileVersion\",\"target\":\"C:\\\\definitely\\\\not\\\\here.dll\",\"versionRange\":\"<5\"}");
            Assert(notInstalled.Status == AdvisoryStatus.NotInstalled, $"expected NotInstalled, got {notInstalled.Status}");

            string k32 = (Environment.GetFolderPath(Environment.SpecialFolder.System) + "\\kernel32.dll").Replace("\\", "\\\\");
            var fixedVer = EvalRule("{\"type\":\"FileVersion\",\"target\":\"" + k32 + "\",\"versionRange\":\"<1.0\"}");
            Assert(fixedVer.Status == AdvisoryStatus.NotAffected, $"expected NotAffected, got {fixedVer.Status}");

            var badRange = EvalRule("{\"type\":\"FileVersion\",\"target\":\"" + k32 + "\",\"versionRange\":\">=banana\"}");
            Assert(badRange.Status == AdvisoryStatus.Error, $"bad range must be an Error, got {badRange.Status}");

            var badType = EvalRule("{\"type\":\"NoSuchCheck\",\"target\":\"x\"}");
            Assert(badType.Status == AdvisoryStatus.Error, "unknown check type must be an Error");

            string dir = Path.Combine(Path.GetTempPath(), "SSDWatch_AdvBroken_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "broken.json"), "{ this is not json");
                var engine = new AdvisoryEngine(dir, Path.Combine(dir, "none"));
                var all = engine.EvaluateAllAsync().GetAwaiter().GetResult();
                Assert(all.Any(r => r.Status == AdvisoryStatus.Error && r.Name == "broken.json"), "malformed rule file must be reported, not skipped");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void TestAdvisoryEngineModularity()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SSDWatch_AdvTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                string configPath = Path.Combine(tempDir, "app.config");
                File.WriteAllText(configPath, "debug_logging=true\n");

                string ruleJson = $$"""
                {
                  "id": "test-custom-rule",
                  "name": "Test Buggy App",
                  "vendor": "TestVendor",
                  "severity": "Warning",
                  "enabled": true,
                  "description": "debug_logging=true causes continuous writes.",
                  "matchMode": "All",
                  "checks": [
                    {
                      "type": "FileContains",
                      "target": "{{configPath.Replace("\\", "\\\\")}}",
                      "valueName": "debug_logging=true"
                    }
                  ],
                  "fixes": [
                    {
                      "type": "ReplaceInFile",
                      "title": "Disable debug logging",
                      "filePath": "{{configPath.Replace("\\", "\\\\")}}",
                      "findText": "debug_logging=true",
                      "replaceText": "debug_logging=false"
                    }
                  ]
                }
                """;
                File.WriteAllText(Path.Combine(tempDir, "test-rule.json"), ruleJson);

                var engine = new AdvisoryEngine(tempDir, Path.Combine(tempDir, "builtin_empty"));
                var evalBefore = engine.EvaluateAllAsync().GetAwaiter().GetResult();
                var match = evalBefore.Single(r => r.RuleId == "test-custom-rule");
                Assert(match.IsAffected, "Expected test-custom-rule to be detected as affected");

                var fixRes = engine.ApplyFixAsync("test-custom-rule").GetAwaiter().GetResult();
                Assert(fixRes.Success, $"Expected fix to succeed: {fixRes.Summary}");

                var evalAfter = engine.EvaluateAllAsync().GetAwaiter().GetResult();
                var afterMatch = evalAfter.Single(r => r.RuleId == "test-custom-rule");
                Assert(!afterMatch.IsAffected, "Expected rule to no longer be affected after applying fix");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }
    }
}
