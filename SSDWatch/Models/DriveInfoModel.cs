namespace SSDWatch.Models
{
    public enum DriveMediaKind
    {
        Unknown = 0,
        NvmeSsd = 1,
        SataSsd = 2,
        Ssd = 3,
        Hdd = 4,
        Removable = 5
    }

    public sealed record PhysicalDriveInfo(
        int DiskNumber,
        string Model,
        DriveMediaKind MediaKind,
        bool IsSsd,
        IReadOnlyList<string> DriveLetters
    )
    {
        public string MediaLabel => MediaKind switch
        {
            DriveMediaKind.NvmeSsd => "NVMe SSD",
            DriveMediaKind.SataSsd => "SATA SSD",
            DriveMediaKind.Ssd => "SSD",
            DriveMediaKind.Hdd => "HDD",
            DriveMediaKind.Removable => "USB / Removable",
            _ => "Disk"
        };

        public string DisplayName
        {
            get
            {
                string letters = DriveLetters.Count > 0
                    ? string.Join(", ", DriveLetters)
                    : $"Disk {DiskNumber}";
                string modelPart = string.IsNullOrWhiteSpace(Model)
                    ? string.Empty
                    : $" - {Model}";
                return $"{letters} ({MediaLabel}){modelPart}";
            }
        }
    }

    public sealed record RateSamplePoint(
        long EpochSecond,
        ulong BytesWritten,
        ulong Operations,
        ulong AttributedFromSystemBytes
    );
}
