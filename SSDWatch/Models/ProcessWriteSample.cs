using System;
using System.Collections.Generic;
using System.Text;

namespace SSDWatch.Models
{
    public sealed record ProcessWriteSample(
        int ProcessId,
        string ProcessName,
        DateTime StartTimeUTC,
        ulong TotalBytesWritten,
        ulong TotalWriteOperations,
        ulong BytesWrittenSinceLastSample,
        ulong OperationsSinceLastSample,
        double BytesPerSecond
    );
}
