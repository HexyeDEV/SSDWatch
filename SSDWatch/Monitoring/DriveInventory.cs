using Microsoft.Win32.SafeHandles;
using SSDWatch.Models;
using System.Runtime.InteropServices;
using System.Text;

namespace SSDWatch.Monitoring
{
    public sealed class DriveInventory
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

        private const int StorageDeviceProperty = 0;
        private const int StorageDeviceSeekPenaltyProperty = 7;
        private const int PropertyStandardQuery = 0;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            int nInBufferSize,
            IntPtr lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            IntPtr lpOverlapped);

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_PROPERTY_QUERY
        {
            public int PropertyId;
            public int QueryType;
            public byte AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
        {
            public uint Version;
            public uint Size;
            [MarshalAs(UnmanagedType.U1)]
            public bool IncursSeekPenalty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_DESCRIPTOR
        {
            public uint Version;
            public uint Size;
            public byte DeviceType;
            public byte DeviceTypeModifier;
            [MarshalAs(UnmanagedType.U1)]
            public bool RemovableMedia;
            [MarshalAs(UnmanagedType.U1)]
            public bool CommandQueueing;
            public uint VendorIdOffset;
            public uint ProductIdOffset;
            public uint ProductRevisionOffset;
            public uint SerialNumberOffset;
            public int BusType;
            public uint RawPropertiesLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISK_EXTENT
        {
            public int DiskNumber;
            public long StartingOffset;
            public long ExtentLength;
        }

        private readonly object _lock = new();
        private List<PhysicalDriveInfo> _drives = new();
        private Dictionary<string, int> _letterToDisk = new(StringComparer.OrdinalIgnoreCase);

        public DriveInventory()
        {
            Refresh();
        }

        public IReadOnlyList<PhysicalDriveInfo> GetDrives()
        {
            lock (_lock)
            {
                return _drives.ToList();
            }
        }

        public int? GetDiskNumberForDriveLetter(string? driveLetter)
        {
            if (string.IsNullOrWhiteSpace(driveLetter))
                return null;

            lock (_lock)
            {
                return _letterToDisk.TryGetValue(driveLetter, out int disk)
                    ? disk
                    : null;
            }
        }

        public PhysicalDriveInfo? GetDrive(int diskNumber)
        {
            lock (_lock)
            {
                return _drives.FirstOrDefault(d => d.DiskNumber == diskNumber);
            }
        }

        public void Refresh()
        {
            var diskLetters = new Dictionary<int, List<string>>();
            var letterToDisk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;

                string letter = drive.Name.TrimEnd('\\');
                if (letter.Length != 2 || letter[1] != ':')
                    continue;

                foreach (int diskNum in GetDiskNumbersForVolume(letter))
                {
                    if (!diskLetters.TryGetValue(diskNum, out var list))
                    {
                        list = new List<string>();
                        diskLetters[diskNum] = list;
                    }

                    if (!list.Contains(letter, StringComparer.OrdinalIgnoreCase))
                        list.Add(letter);

                    letterToDisk.TryAdd(letter, diskNum);
                }
            }

            var drives = new List<PhysicalDriveInfo>();

            foreach (var kvp in diskLetters.OrderBy(k => k.Key))
            {
                kvp.Value.Sort(StringComparer.OrdinalIgnoreCase);
                var info = QueryPhysicalDrive(kvp.Key, kvp.Value);
                drives.Add(info);
            }

            lock (_lock)
            {
                _drives = drives;
                _letterToDisk = letterToDisk;
            }
        }

        private static IReadOnlyList<int> GetDiskNumbersForVolume(string driveLetter)
        {
            var result = new List<int>();
            using var handle = CreateFileW(
                $@"\\.\{driveLetter}",
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return result;

            const int bufferSize = 1024;
            IntPtr outBuf = Marshal.AllocHGlobal(bufferSize);
            try
            {
                if (DeviceIoControl(
                    handle,
                    IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                    IntPtr.Zero,
                    0,
                    outBuf,
                    bufferSize,
                    out int bytesReturned,
                    IntPtr.Zero) && bytesReturned >= sizeof(int))
                {
                    int numberOfDiskExtents = Marshal.ReadInt32(outBuf);
                    int extentSize = Marshal.SizeOf<DISK_EXTENT>();
                    // VOLUME_DISK_EXTENTS has 4-byte count + 4-byte padding on 64-bit / alignment 8 before DISK_EXTENT (starts at offset 8).
                    int offset = 8;

                    for (int i = 0; i < numberOfDiskExtents && offset + extentSize <= bytesReturned; i++)
                    {
                        var extent = Marshal.PtrToStructure<DISK_EXTENT>(outBuf + offset);
                        if (!result.Contains(extent.DiskNumber))
                            result.Add(extent.DiskNumber);
                        offset += extentSize;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(outBuf);
            }

            return result;
        }

        private static PhysicalDriveInfo QueryPhysicalDrive(int diskNumber, List<string> letters)
        {
            string model = $"PhysicalDrive{diskNumber}";
            DriveMediaKind kind = DriveMediaKind.Unknown;
            bool isSsd = false;

            using var handle = CreateFileW(
                $@"\\.\PhysicalDrive{diskNumber}",
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                var (queriedModel, busType, removable) = QueryStorageDescriptor(handle);
                if (!string.IsNullOrWhiteSpace(queriedModel))
                    model = queriedModel;

                bool? incursSeekPenalty = QuerySeekPenalty(handle);

                // STORAGE_BUS_TYPE: 7 = Usb, 11 = Sata, 17 = Nvme, 14 = Virtual, 15 = FileBackedVirtual
                if (busType == 17) // NVMe
                {
                    kind = DriveMediaKind.NvmeSsd;
                    isSsd = true;
                }
                else if (removable || busType == 7)
                {
                    kind = DriveMediaKind.Removable;
                    isSsd = incursSeekPenalty == false;
                }
                else if (incursSeekPenalty == false)
                {
                    kind = busType == 11 ? DriveMediaKind.SataSsd : DriveMediaKind.Ssd;
                    isSsd = true;
                }
                else if (incursSeekPenalty == true)
                {
                    kind = DriveMediaKind.Hdd;
                    isSsd = false;
                }
            }

            // Fallback: if we couldn't determine seek penalty (e.g., virtual/RAID), treat non-removable fixed disks as unknown/included.
            if (kind == DriveMediaKind.Unknown && letters.Count > 0)
            {
                isSsd = true;
            }

            return new PhysicalDriveInfo(diskNumber, model, kind, isSsd, letters);
        }

        private static (string? Model, int BusType, bool Removable) QueryStorageDescriptor(SafeFileHandle handle)
        {
            var query = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceProperty,
                QueryType = PropertyStandardQuery
            };

            int inSize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
            const int outSize = 1024;
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);

            try
            {
                Marshal.StructureToPtr(query, inBuf, false);

                if (!DeviceIoControl(
                    handle,
                    IOCTL_STORAGE_QUERY_PROPERTY,
                    inBuf,
                    inSize,
                    outBuf,
                    outSize,
                    out int bytesReturned,
                    IntPtr.Zero))
                {
                    return (null, 0, false);
                }

                if (bytesReturned < Marshal.SizeOf<STORAGE_DEVICE_DESCRIPTOR>())
                    return (null, 0, false);

                var desc = Marshal.PtrToStructure<STORAGE_DEVICE_DESCRIPTOR>(outBuf);
                string vendor = ReadAsciiZ(outBuf, desc.VendorIdOffset, bytesReturned);
                string product = ReadAsciiZ(outBuf, desc.ProductIdOffset, bytesReturned);

                string fullName = string.Join(" ",
                    new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();

                return (string.IsNullOrWhiteSpace(fullName) ? null : fullName, desc.BusType, desc.RemovableMedia);
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
                Marshal.FreeHGlobal(outBuf);
            }
        }

        private static bool? QuerySeekPenalty(SafeFileHandle handle)
        {
            var query = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery
            };

            int inSize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY>();
            int outSize = Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>();
            IntPtr inBuf = Marshal.AllocHGlobal(inSize);
            IntPtr outBuf = Marshal.AllocHGlobal(outSize);

            try
            {
                Marshal.StructureToPtr(query, inBuf, false);

                if (!DeviceIoControl(
                    handle,
                    IOCTL_STORAGE_QUERY_PROPERTY,
                    inBuf,
                    inSize,
                    outBuf,
                    outSize,
                    out int bytesReturned,
                    IntPtr.Zero))
                {
                    return null;
                }

                if (bytesReturned < outSize)
                    return null;

                var desc = Marshal.PtrToStructure<DEVICE_SEEK_PENALTY_DESCRIPTOR>(outBuf);
                return desc.IncursSeekPenalty;
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
                Marshal.FreeHGlobal(outBuf);
            }
        }

        private static string ReadAsciiZ(IntPtr basePtr, uint offset, int maxLen)
        {
            if (offset == 0 || offset >= maxLen)
                return string.Empty;

            var bytes = new List<byte>();
            for (int i = (int)offset; i < maxLen; i++)
            {
                byte b = Marshal.ReadByte(basePtr, i);
                if (b == 0)
                    break;
                bytes.Add(b);
            }

            return Encoding.ASCII.GetString(bytes.ToArray()).Trim();
        }
    }
}
