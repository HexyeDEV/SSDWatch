namespace SSDWatch.Models
{
    public sealed record ProcessStartInfoEvent(
        int ProcessId,
        string ProcessName,
        DateTime StartTimeUtc,
        string? ImagePath
    );
}
