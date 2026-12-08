namespace SSDWatch.Models
{
    public sealed record FileWriteStats(
        int ProcessId,
        string ProcessName,
        DateTime? ProcessStartTimeUtc,
        string? FilePath,
        string? DriveLetter,

        ulong TotalBytesWritten,
        ulong TotalWriteOperations,

        ulong WindowBytesWritten,
        ulong WindowWriteOperations,
        double WindowBytesPerSecond,

        ulong TotalAttributedFromSystemBytes,
        ulong WindowAttributedFromSystemBytes,
        DateTime LastWriteUtc
    );
}
