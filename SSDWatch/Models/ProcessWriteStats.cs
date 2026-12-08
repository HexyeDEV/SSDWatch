namespace SSDWatch.Models
{
    public sealed record ProcessWriteStats(
        int ProcessId,
        string ProcessName,
        DateTime? ProcessStartTimeUtc,
        string? ExecutablePath,

        ulong TotalBytesWritten,
        ulong TotalWriteOperations,

        ulong WindowBytesWritten,
        ulong WindowWriteOperations,
        double WindowBytesPerSecond,

        ulong Recent10sBytesWritten,
        ulong Recent10sOperations,
        double Recent10sBytesPerSecond,

        ulong TotalAttributedFromSystemBytes,
        ulong WindowAttributedFromSystemBytes,
        int ActiveFileCount,
        DateTime LastWriteUtc
    );
}
