using System.Text;
using System.Text.Json;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

public sealed class QueryHistoryItem
{
    public string Query { get; set; } = string.Empty;

    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

    public int Count { get; set; } = 1;
}

/// <summary>LRU list of recent queries persisted to data/query-history.json; only query strings are stored.</summary>
public static class QueryHistoryStore
{
    public const int MaxEntries = 50;

    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "query-history.json");

    private static List<QueryHistoryItem>? _cache;

    public static List<QueryHistoryItem> List()
    {
        lock (Gate)
        {
            return Data.Select(item => new QueryHistoryItem
            {
                Query = item.Query,
                LastUsedUtc = item.LastUsedUtc,
                Count = item.Count,
            }).ToList();
        }
    }

    public static void Record(string? query)
    {
        string text = Normalize(query);
        if (text.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            var data = Data;
            int index = data.FindIndex(item => string.Equals(item.Query, text, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                var existing = data[index];
                data.RemoveAt(index);
                existing.Count = Math.Min(existing.Count + 1, int.MaxValue);
                existing.LastUsedUtc = DateTime.UtcNow;
                existing.Query = text;
                data.Insert(0, existing);
            }
            else
            {
                data.Insert(0, new QueryHistoryItem { Query = text, LastUsedUtc = DateTime.UtcNow, Count = 1 });
                while (data.Count > MaxEntries)
                {
                    data.RemoveAt(data.Count - 1);
                }
            }

            PersistLocked(data);
        }
    }

    public static bool Remove(string? query)
    {
        string text = Normalize(query);
        if (text.Length == 0)
        {
            return false;
        }

        lock (Gate)
        {
            var data = Data;
            int removed = data.RemoveAll(item =>
                string.Equals(item.Query, text, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            PersistLocked(data);
            return true;
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            var data = Data;
            data.Clear();
            PersistLocked(data);
        }
    }

    internal static void ResetForTest()
    {
        lock (Gate)
        {
            _cache = null;
        }
    }

    private static List<QueryHistoryItem> Data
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
                    var loaded = JsonSerializer.Deserialize<List<QueryHistoryItem>>(
                        File.ReadAllText(FilePath, Encoding.UTF8));
                    if (loaded is not null)
                    {
                        var cleaned = new List<QueryHistoryItem>(Math.Min(loaded.Count, MaxEntries));
                        foreach (var item in loaded)
                        {
                            string text = Normalize(item.Query);
                            if (text.Length == 0)
                            {
                                continue;
                            }

                            if (cleaned.Any(existing =>
                                    string.Equals(existing.Query, text, StringComparison.OrdinalIgnoreCase)))
                            {
                                continue;
                            }

                            item.Query = text;
                            item.Count = Math.Max(1, item.Count);
                            if (item.LastUsedUtc == default)
                            {
                                item.LastUsedUtc = DateTime.UtcNow;
                            }

                            cleaned.Add(item);
                            if (cleaned.Count >= MaxEntries)
                            {
                                break;
                            }
                        }

                        _cache = cleaned;
                        return _cache;
                    }
                }
            }
            catch
            {
                // Corrupt or unreadable file is treated as empty history.
            }

            return _cache ??= new List<QueryHistoryItem>();
        }
    }

    private static string Normalize(string? query)
    {
        string text = (query ?? string.Empty).Trim();
        if (text.Length > 500)
        {
            text = text[..500];
        }

        return text;
    }

    private static void PersistLocked(List<QueryHistoryItem> data)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(
                FilePath,
                JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存查询历史失败：", "Could not save search history: ") + ex.Message);
        }
    }
}
