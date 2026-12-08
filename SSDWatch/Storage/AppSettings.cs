using SSDWatch.Detection;
using SSDWatch.Models;
using SSDWatch.Monitoring;

namespace SSDWatch.Storage
{
    public sealed class AppSettings
    {
        public int SettingsVersion { get; set; } = 2;

        public bool DarkMode { get; set; } = false;
        public bool MinimizeToTrayOnClose { get; set; } = true;
        public bool StartMinimizedToTray { get; set; } = false;
        public bool ShowBackgroundHintOnMinimize { get; set; } = true;

        public TimeframeOption SelectedTimeframe { get; set; } = TimeframeOption.Minute1;
        public WriteTrackingMode TrackingMode { get; set; } = WriteTrackingMode.PhysicalDiskWrites;
        public DriveFilterMode DriveFilterMode { get; set; } = DriveFilterMode.AllSsds;
        public int SpecificDiskNumber { get; set; } = -1;
        public bool HideIdleProcesses { get; set; } = true;

        public AlertSettings Alerts { get; set; } = new();
    }
}
