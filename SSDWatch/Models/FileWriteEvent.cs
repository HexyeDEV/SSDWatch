namespace SSDWatch.Models
{
    public sealed record FileWriteEvent(
        DateTime TimeStampUtc,
        int ProcessId,
        string? FilePath,
        long BytesWritten,
        int DiskNumber = -1,
        bool AttributedFromSystem = false,
        string? ProcessHintName = null
    );
}
