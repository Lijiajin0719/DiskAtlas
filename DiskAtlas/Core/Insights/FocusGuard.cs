using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Detects fullscreen, presentation or busy states so background indexing can pause.</summary>
public static class FocusGuard
{
    private enum UserNotificationState
    {
        NotPresent = 0,
        Busy = 1,
        RunningD3DFullScreen = 2,
        PresentationMode = 3,
        AcceptsNotifications = 4,
        QuietTime = 5,
        App = 6,
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    /// <summary>True in busy, fullscreen or presentation states.</summary>
    public static bool IsQuiet
    {
        get
        {
            try
            {
                if (SHQueryUserNotificationState(out int state) != 0)
                {
                    return false;
                }

                return state is (int)UserNotificationState.Busy
                    or (int)UserNotificationState.RunningD3DFullScreen
                    or (int)UserNotificationState.PresentationMode;
            }
            catch
            {
                // Older systems lack this export.
                return false;
            }
        }
    }

    public static string Describe()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) != 0)
            {
                return L10n.T("未知", "Unknown");
            }

            return (UserNotificationState)state switch
            {
                UserNotificationState.Busy => L10n.T("系统忙（有全屏程序）", "Busy (full-screen app)"),
                UserNotificationState.RunningD3DFullScreen => L10n.T("全屏应用运行中", "Full-screen app running"),
                UserNotificationState.PresentationMode => L10n.T("演示模式", "Presentation mode"),
                UserNotificationState.QuietTime => L10n.T("免打扰时段", "Quiet hours"),
                UserNotificationState.NotPresent => L10n.T("用户不在", "Away"),
                _ => L10n.T("正常", "Normal"),
            };
        }
        catch
        {
            return L10n.T("不支持", "Unsupported");
        }
    }
}

/// <summary>Open-count heat signal for insight sorting only; never used on the search hot path.</summary>
public static class AccessTracker
{
    private const int MaxEntries = 20_000;
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "access.json");

    private static Dictionary<string, (int Count, DateTime Last)>? _cache;

    private static Dictionary<string, (int Count, DateTime Last)> Data
    {
        get
        {
            if (_cache is not null)
            {
                return _cache;
            }

            try
            {
                if (File.Exists(FilePath))
                {
                    var raw = JsonSerializer.Deserialize<Dictionary<string, long[]>>(
                        File.ReadAllText(FilePath, Encoding.UTF8));

                    if (raw is not null)
                    {
                        // Timestamps are full ToBinary() longs; corrupt legacy values are dropped per entry.
                        var loaded = new Dictionary<string, (int Count, DateTime Last)>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in raw)
                        {
                            if (kv.Value is null || kv.Value.Length < 2)
                            {
                                continue;
                            }

                            DateTime last;
                            try
                            {
                                last = DateTime.FromBinary(kv.Value[1]);
                            }
                            catch (ArgumentException)
                            {
                                continue;
                            }

                            if (last > DateTime.Now.AddDays(1))
                            {
                                continue;
                            }

                            loaded[kv.Key] = ((int)Math.Clamp(kv.Value[0], 0, int.MaxValue), last);
                        }

                        _cache = loaded;
                        return _cache;
                    }
                }
            }
            catch
            {
                _cache = null;
            }

            return _cache ??= new Dictionary<string, (int, DateTime)>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void NoteOpen(string path)
    {
        if (path.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            var data = Data;
            var current = data.TryGetValue(path, out var value) ? value : (Count: 0, Last: DateTime.MinValue);
            data[path] = (current.Count + 1, DateTime.Now);

            if (data.Count > MaxEntries)
            {
                foreach (string stale in data
                             .OrderBy(kv => kv.Value.Last)
                             .Take(data.Count / 5)
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    data.Remove(stale);
                }
            }
        }
    }

    public static int Heat(string path)
    {
        lock (Gate)
        {
            if (!Data.TryGetValue(path, out var value))
            {
                return 0;
            }

            double recency = Math.Max(0, 1 - (DateTime.Now - value.Last).TotalDays / 30.0);
            return (int)Math.Clamp(value.Count * 8 * recency, 0, 100);
        }
    }

    /// <summary>Most opened files, highest heat first.</summary>
    public static List<(string Path, int Heat)> TopOpened(int limit = 20)
    {
        lock (Gate)
        {
            var data = Data;
            if (data.Count == 0)
            {
                return new List<(string, int)>();
            }

            DateTime now = DateTime.Now;
            var scored = new List<(string Path, int Score)>(Math.Min(data.Count, Math.Max(limit * 4, 64)));
            foreach (var (path, value) in data)
            {
                double recency = Math.Max(0, 1 - (now - value.Last).TotalDays / 30.0);
                int score = (int)Math.Clamp(value.Count * 8 * recency, 0, 100);
                if (score <= 0)
                {
                    continue;
                }

                scored.Add((path, score));
            }

            scored.Sort((a, b) => b.Score.CompareTo(a.Score));
            return scored.Take(limit).ToList();
        }
    }

    public static void Persist()
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            var data = Data;

            // JSON numbers are widthless, so legacy int values still deserialize as long[].
            var serializable = data.ToDictionary(
                kv => kv.Key,
                kv => new long[] { kv.Value.Count, kv.Value.Last.ToBinary() },
                StringComparer.OrdinalIgnoreCase);

            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(serializable, new JsonSerializerOptions { WriteIndented = false }),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存访问热度失败：", "Could not save usage data: ") + ex.Message);
        }
    }
}
