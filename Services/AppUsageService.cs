using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TDM.Services
{
    public sealed class AppUsageRecord
    {
        public int LaunchCount { get; set; }
        public int InteractionCount { get; set; }
        public DateTime LastLaunched { get; set; }
        public DateTime LastInteracted { get; set; }
    }

    public static class AppUsageService
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TDM",
            "app_usage.json"
        );

        private static Dictionary<string, AppUsageRecord> _data = new(
            StringComparer.OrdinalIgnoreCase
        );
        private static bool _loaded;
        private static Timer? _saveTimer;
        private static readonly object _lock = new();
        private static readonly AppUsageRecord s_empty = new();

        private static void EnsureLoaded()
        {
            if (_loaded)
                return;
            _loaded = true;
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    _data =
                        JsonSerializer.Deserialize<Dictionary<string, AppUsageRecord>>(json)
                        ?? new(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
        }

        private static void ScheduleSave()
        {
            // Debounce: write to disk 500ms after last change (coalesces rapid updates)
            _saveTimer?.Dispose();
            _saveTimer = new Timer(
                _ =>
                {
                    Dictionary<string, AppUsageRecord> snapshot;
                    lock (_lock)
                        snapshot = new Dictionary<string, AppUsageRecord>(
                            _data,
                            StringComparer.OrdinalIgnoreCase
                        );

                    try
                    {
                        var dir = Path.GetDirectoryName(FilePath)!;
                        if (!Directory.Exists(dir))
                            Directory.CreateDirectory(dir);
                        File.WriteAllText(
                            FilePath,
                            JsonSerializer.Serialize(
                                snapshot,
                                new JsonSerializerOptions { WriteIndented = true }
                            )
                        );
                    }
                    catch { }
                },
                null,
                500,
                Timeout.Infinite
            );
        }

        private static string Key(string name, string launchPath) => $"{name}||{launchPath}";

        public static AppUsageRecord GetRecord(string name, string launchPath)
        {
            EnsureLoaded();
            var k = Key(name, launchPath);
            return _data.TryGetValue(k, out var r) ? r : s_empty;
        }

        public static Dictionary<string, AppUsageRecord> GetSnapshot()
        {
            EnsureLoaded();
            lock (_lock)
            {
                var copy = new Dictionary<string, AppUsageRecord>(
                    _data.Count,
                    StringComparer.OrdinalIgnoreCase
                );
                foreach (var kv in _data)
                {
                    var r = kv.Value;
                    copy[kv.Key] = new AppUsageRecord
                    {
                        LaunchCount = r.LaunchCount,
                        InteractionCount = r.InteractionCount,
                        LastLaunched = r.LastLaunched,
                        LastInteracted = r.LastInteracted,
                    };
                }
                return copy;
            }
        }

        public static void RecordLaunch(string name, string launchPath)
        {
            EnsureLoaded();
            var k = Key(name, launchPath);
            lock (_lock)
            {
                if (!_data.TryGetValue(k, out var r))
                {
                    r = new AppUsageRecord();
                    _data[k] = r;
                }
                r.LaunchCount++;
                r.InteractionCount++;
                r.LastLaunched = DateTime.UtcNow;
                r.LastInteracted = DateTime.UtcNow;
            }
            ScheduleSave();
        }

        public static void RecordInteraction(string name, string launchPath)
        {
            EnsureLoaded();
            var k = Key(name, launchPath);
            lock (_lock)
            {
                if (!_data.TryGetValue(k, out var r))
                {
                    r = new AppUsageRecord();
                    _data[k] = r;
                }
                r.InteractionCount++;
                r.LastInteracted = DateTime.UtcNow;
            }
            ScheduleSave();
        }
    }
}
