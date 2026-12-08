namespace SSDWatch.Models
{
    public enum AlertSeverity
    {
        Info = 0,
        Warning = 1,
        Critical = 2
    }

    public enum AlertRuleKind
    {
        SustainedHighRate = 0,
        WindowVolumeBurst = 1,
        ExcessiveIops = 2,
        SingleFileHammering = 3,
        AbnormalSpike = 4,
        TotalSsdHighRate = 5,
        Window1HourVolume = 6,
        Window5HoursVolume = 7
    }

    public sealed record WriteAlert(
        Guid Id,
        DateTime TimestampUtc,
        AlertSeverity Severity,
        AlertRuleKind Rule,
        int ProcessId,
        string ProcessName,
        DateTime? ProcessStartTimeUtc,
        string? FilePath,
        string Title,
        string Message,
        double CurrentBytesPerSecond,
        ulong WindowBytesWritten,
        ulong WindowOperations
    );
}
