namespace SSDWatch.Detection
{
    public sealed class AlertSettings
    {
        public bool AlertsEnabled { get; set; } = true;
        public bool ShowTrayNotifications { get; set; } = true;
        public int CooldownSeconds { get; set; } = 180;
        public int SustainedSecondsRequired { get; set; } = 15;
        public bool SuppressInstallerBurstWarnings { get; set; } = true;

        public bool EnableSustainedRateRule { get; set; } = true;
        public double SustainedRateWarningMBps { get; set; } = 75.0;
        public double SustainedRateCriticalMBps { get; set; } = 200.0;

        public bool EnableBurst1MinRule { get; set; } = true;
        public double Burst1MinWarningMB { get; set; } = 2048.0;
        public double Burst1MinCriticalMB { get; set; } = 5120.0;

        public bool EnableBurst1HourRule { get; set; } = true;
        public double Burst1HourWarningGB { get; set; } = 15.0;
        public double Burst1HourCriticalGB { get; set; } = 40.0;

        public bool EnableBurst5HoursRule { get; set; } = true;
        public double Burst5HoursWarningGB { get; set; } = 40.0;
        public double Burst5HoursCriticalGB { get; set; } = 100.0;

        public bool EnableHighIopsRule { get; set; } = true;
        public double HighIopsWarningPerSec { get; set; } = 800.0;

        public bool EnableSingleFileHammerRule { get; set; } = true;
        public double SingleFile1MinWarningMB { get; set; } = 1536.0;

        public bool EnableSpikeDetectionRule { get; set; } = true;
        public double SpikeMultiplier { get; set; } = 8.0;
        public double SpikeMinimumMBps { get; set; } = 35.0;

        public bool EnableTotalSsdRateRule { get; set; } = true;
        public double TotalSsdRateWarningMBps { get; set; } = 250.0;

        public List<string> MutedProcesses { get; set; } = new();
    }
}
