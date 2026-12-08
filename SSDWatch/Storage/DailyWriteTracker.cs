using System.Text.Json;

namespace SSDWatch.Storage
{
    public sealed class DailyWriteTracker
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private sealed class DailyHistoryFile
        {
            public Dictionary<string, ulong> BytesByDate { get; set; } = new();
        }

        private readonly object _lock = new();
        private readonly string _filePath;
        private DailyHistoryFile _history = new();
        private ulong _lastObservedSessionTotal;
        private DateTime _lastSavedUtc = DateTime.UtcNow;

        public DailyWriteTracker(string? customDirectory = null)
        {
            string dir = customDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SSDWatch");

            _filePath = Path.Combine(dir, "daily_stats.json");
            Load();
        }

        public void RecordSessionTotal(ulong currentSessionTotalBytes, bool forceSave = false)
        {
            lock (_lock)
            {
                if (currentSessionTotalBytes < _lastObservedSessionTotal)
                {
                    // Session was reset
                    _lastObservedSessionTotal = currentSessionTotalBytes;
                }
                else
                {
                    ulong delta = currentSessionTotalBytes - _lastObservedSessionTotal;
                    _lastObservedSessionTotal = currentSessionTotalBytes;

                    if (delta > 0)
                    {
                        string todayKey = DateTime.Now.ToString("yyyy-MM-dd");
                        _history.BytesByDate.TryGetValue(todayKey, out ulong existing);
                        _history.BytesByDate[todayKey] = ulong.MaxValue - existing < delta
                            ? ulong.MaxValue
                            : existing + delta;
                    }
                }

                if (forceSave || (DateTime.UtcNow - _lastSavedUtc).TotalSeconds >= 30)
                {
                    SaveInternal();
                }
            }
        }

        public void NotifyReset()
        {
            lock (_lock)
            {
                _lastObservedSessionTotal = 0;
                SaveInternal();
            }
        }

        public ulong GetTodayBytes()
        {
            lock (_lock)
            {
                string todayKey = DateTime.Now.ToString("yyyy-MM-dd");
                return _history.BytesByDate.TryGetValue(todayKey, out ulong bytes) ? bytes : 0;
            }
        }

        public ulong GetLastNDaysBytes(int days)
        {
            lock (_lock)
            {
                DateTime cutoff = DateTime.Now.Date.AddDays(-(days - 1));
                ulong sum = 0;
                foreach (var kvp in _history.BytesByDate)
                {
                    if (DateTime.TryParse(kvp.Key, out var dt) && dt.Date >= cutoff)
                    {
                        sum = ulong.MaxValue - sum < kvp.Value ? ulong.MaxValue : sum + kvp.Value;
                    }
                }
                return sum;
            }
        }

        public IReadOnlyList<(string Date, ulong Bytes)> GetRecentDays(int maxDays = 30)
        {
            lock (_lock)
            {
                return _history.BytesByDate
                    .OrderByDescending(k => k.Key)
                    .Take(maxDays)
                    .Select(k => (k.Key, k.Value))
                    .ToList();
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_filePath))
                    return;

                string json = File.ReadAllText(_filePath);
                _history = JsonSerializer.Deserialize<DailyHistoryFile>(json, JsonOptions) ?? new DailyHistoryFile();
            }
            catch
            {
                _history = new DailyHistoryFile();
            }
        }

        private void SaveInternal()
        {
            try
            {
                // Prune entries older than 90 days
                string minDate = DateTime.Now.Date.AddDays(-90).ToString("yyyy-MM-dd");
                var oldKeys = _history.BytesByDate.Keys
                    .Where(k => string.CompareOrdinal(k, minDate) < 0)
                    .ToList();
                foreach (var k in oldKeys)
                    _history.BytesByDate.Remove(k);

                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(_history, JsonOptions);
                File.WriteAllText(_filePath, json);
                _lastSavedUtc = DateTime.UtcNow;
            }
            catch
            {
                // Non-fatal
            }
        }
    }
}
