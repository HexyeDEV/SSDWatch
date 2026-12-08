using System.Text.Json;

namespace SSDWatch.Storage
{
    public sealed class SettingsStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly string _filePath;

        public SettingsStore(string? customDirectory = null)
        {
            string dir = customDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SSDWatch");

            _filePath = Path.Combine(dir, "settings.json");
        }

        public AppSettings Load()
        {
            try
            {
                if (!File.Exists(_filePath))
                    return new AppSettings();

                string json = File.ReadAllText(_filePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

                // Migrate v1 overly-sensitive alert thresholds to v2 defaults
                if (settings.SettingsVersion < 2)
                {
                    var a = settings.Alerts;
                    if (Math.Abs(a.Burst1MinWarningMB - 500.0) < 0.1)
                        a.Burst1MinWarningMB = 2048.0;
                    if (Math.Abs(a.Burst1MinCriticalMB - 2048.0) < 0.1)
                        a.Burst1MinCriticalMB = 5120.0;
                    if (Math.Abs(a.SingleFile1MinWarningMB - 300.0) < 0.1)
                        a.SingleFile1MinWarningMB = 1536.0;
                    if (Math.Abs(a.SustainedRateWarningMBps - 25.0) < 0.1)
                        a.SustainedRateWarningMBps = 75.0;
                    if (Math.Abs(a.SustainedRateCriticalMBps - 100.0) < 0.1)
                        a.SustainedRateCriticalMBps = 200.0;
                    if (a.SustainedSecondsRequired == 8)
                        a.SustainedSecondsRequired = 15;
                    if (Math.Abs(a.HighIopsWarningPerSec - 400.0) < 0.1)
                        a.HighIopsWarningPerSec = 800.0;
                    if (Math.Abs(a.SpikeMinimumMBps - 10.0) < 0.1)
                        a.SpikeMinimumMBps = 35.0;
                    if (Math.Abs(a.TotalSsdRateWarningMBps - 150.0) < 0.1)
                        a.TotalSsdRateWarningMBps = 250.0;

                    settings.SettingsVersion = 2;
                    Save(settings);
                }

                return settings;
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save(AppSettings settings)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(settings, JsonOptions);
                File.WriteAllText(_filePath, json);
            }
            catch
            {
                // Ignore non-fatal persistence errors
            }
        }
    }
}
