namespace SSDWatch.Models
{
    public enum WriteTrackingMode
    {
        PhysicalDiskWrites = 0,
        FileApiWrites = 1
    }

    public enum TimeframeOption
    {
        Seconds10 = 10,
        Minute1 = 60,
        Minutes5 = 300,
        Minutes15 = 900,
        Hour1 = 3600,
        Hours5 = 18000,
        Session = 0
    }

    public static class TimeframeOptionExtensions
    {
        public static string ToDisplayName(this TimeframeOption option) => option switch
        {
            TimeframeOption.Seconds10 => "10 sec",
            TimeframeOption.Minute1 => "1 min",
            TimeframeOption.Minutes5 => "5 min",
            TimeframeOption.Minutes15 => "15 min",
            TimeframeOption.Hour1 => "1 hour",
            TimeframeOption.Hours5 => "5 hours",
            TimeframeOption.Session => "Session",
            _ => "10 sec"
        };

        public static string ToShortColumnSuffix(this TimeframeOption option) => option switch
        {
            TimeframeOption.Seconds10 => "10s",
            TimeframeOption.Minute1 => "1m",
            TimeframeOption.Minutes5 => "5m",
            TimeframeOption.Minutes15 => "15m",
            TimeframeOption.Hour1 => "1h",
            TimeframeOption.Hours5 => "5h",
            TimeframeOption.Session => "Session",
            _ => "10s"
        };
    }
}
