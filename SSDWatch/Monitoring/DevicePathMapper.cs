using System.Runtime.InteropServices;

namespace SSDWatch.Monitoring
{
    public sealed class DevicePathMapper
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint QueryDosDeviceW(
            string lpDeviceName,
            char[] lpTargetPath,
            int ucchMax);

        private readonly object _lock = new();
        private Dictionary<string, string> _deviceToDrive = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastRefreshUtc = DateTime.MinValue;

        public DevicePathMapper()
        {
            Refresh();
        }

        public void Refresh()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new char[1024];

            foreach (var drive in DriveInfo.GetDrives())
            {
                string letter = drive.Name.TrimEnd('\\'); // e.g. "C:"
                if (letter.Length != 2 || letter[1] != ':')
                    continue;

                uint len = QueryDosDeviceW(letter, buffer, buffer.Length);
                if (len > 0)
                {
                    // QueryDosDevice returns null-terminated strings; first is the primary device path.
                    int nullIdx = Array.IndexOf(buffer, '\0');
                    string target = nullIdx >= 0
                        ? new string(buffer, 0, nullIdx)
                        : new string(buffer, 0, (int)len);

                    if (!string.IsNullOrWhiteSpace(target))
                    {
                        map[target.TrimEnd('\\')] = letter;
                    }
                }
            }

            lock (_lock)
            {
                _deviceToDrive = map;
                _lastRefreshUtc = DateTime.UtcNow;
            }
        }

        public string? NormalizeToWin32Path(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return null;

            string path = rawPath.Trim();

            if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                path = path[4..];
            }

            if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                return Path.Combine(winDir, path[@"\SystemRoot\".Length..]);
            }

            if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                return path;

            string? resolved = TryMapDevicePath(path);
            if (resolved != null)
                return resolved;

            // Refresh occasionally if a newly mounted volume wasn't mapped yet.
            bool shouldRefresh;
            lock (_lock)
            {
                shouldRefresh = (DateTime.UtcNow - _lastRefreshUtc).TotalSeconds >= 15;
            }

            if (shouldRefresh)
            {
                Refresh();
                resolved = TryMapDevicePath(path);
                if (resolved != null)
                    return resolved;
            }

            return path;
        }

        private string? TryMapDevicePath(string devicePath)
        {
            Dictionary<string, string> snapshot;
            lock (_lock)
            {
                snapshot = _deviceToDrive;
            }

            foreach (var kvp in snapshot)
            {
                if (devicePath.StartsWith(kvp.Key, StringComparison.OrdinalIgnoreCase))
                {
                    if (devicePath.Length == kvp.Key.Length)
                        return kvp.Value + "\\";

                    if (devicePath[kvp.Key.Length] == '\\')
                        return kvp.Value + devicePath[kvp.Key.Length..];
                }
            }

            return null;
        }

        public static string? ExtractDriveLetter(string? win32Path)
        {
            if (string.IsNullOrWhiteSpace(win32Path))
                return null;

            if (win32Path.Length >= 2 &&
                char.IsLetter(win32Path[0]) &&
                win32Path[1] == ':')
            {
                return char.ToUpperInvariant(win32Path[0]) + ":";
            }

            return null;
        }
    }
}
