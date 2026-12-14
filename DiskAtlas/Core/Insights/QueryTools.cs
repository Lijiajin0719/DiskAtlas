using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Dry-run summary of what a batch operation would touch.</summary>
public sealed class DryRunPlan
{
    public int Count;
    public long TotalBytes;
    public int IrreversibleCount;
    public int DirectoryCount;
    public string Summary = string.Empty;
    public List<DryRunFolder> TopFolders { get; } = new();
}

public sealed class DryRunFolder
{
    public string Directory = string.Empty;
    public int Count;
    public long Bytes;
}

/// <summary>Turns query results into an impact preview; never deletes or moves anything.</summary>
public static class QueryAction
{
    /// <summary>UNC and network paths cannot be recycled.</summary>
    public static bool IsIrreversible(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return true;
            }

            string root = Path.GetPathRoot(path) ?? string.Empty;
            if (root.Length < 2)
            {
                return false;
            }

            var drive = new DriveInfo(root);
            return drive.DriveType is DriveType.Network;
        }
        catch
        {
            return false;
        }
    }

    public static DryRunPlan Preview(IReadOnlyList<(string Path, long Size)> hits, string action)
    {
        var plan = new DryRunPlan();
        var folders = new Dictionary<string, DryRunFolder>(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in hits)
        {
            plan.Count++;
            long size = Math.Max(0, hit.Size);
            plan.TotalBytes += size;

            if (action == "del" && IsIrreversible(hit.Path))
            {
                plan.IrreversibleCount++;
            }

            string directory;
            try
            {
                directory = Path.GetDirectoryName(hit.Path) ?? hit.Path;
            }
            catch
            {
                directory = hit.Path;
            }

            if (!folders.TryGetValue(directory, out var folder))
            {
                folder = new DryRunFolder { Directory = directory };
                folders[directory] = folder;
            }

            folder.Count++;
            folder.Bytes += size;
        }

        plan.DirectoryCount = folders.Count;
        foreach (var folder in folders.Values.OrderByDescending(f => f.Bytes).Take(5))
        {
            plan.TopFolders.Add(folder);
        }

        plan.Summary = BuildSummary(plan, action);
        return plan;
    }

    private static string BuildSummary(DryRunPlan plan, string action)
    {
        if (plan.Count == 0)
        {
            return "没有命中任何文件，操作不会执行";
        }

        string verb = action switch
        {
            "del" => "删除到回收站",
            "move" => "移动",
            "tag" => "标记",
            _ => "处理",
        };

        var parts = new List<string>
        {
            $"将对 {plan.Count:N0} 项执行「{verb}」，合计 {InsightFormat.Bytes(plan.TotalBytes)}，分布在 {plan.DirectoryCount:N0} 个目录",
        };

        if (plan.IrreversibleCount > 0)
        {
            parts.Add($"其中 {plan.IrreversibleCount} 项位于网络路径，删除后无法从回收站恢复");
        }

        return string.Join("；", parts);
    }
}

/// <summary>Rule-based query compiler; unrecognized input is left unchanged.</summary>
public static class NlQuery
{
    private sealed record Rule(Regex Pattern, Func<Match, string> Compile, string Label);

    private static readonly Rule[] Rules =
    {
        new(new Regex(@"今天|今日", RegexOptions.Compiled), _ => "date:today", "今天"),
        new(new Regex(@"昨天|昨日", RegexOptions.Compiled), _ => "date:yesterday", "昨天"),
        new(new Regex(@"前天", RegexOptions.Compiled), _ => "date:>2d", "前天以来"),
        new(new Regex(@"本周|这周|这一周", RegexOptions.Compiled), _ => "date:week", "本周"),
        new(new Regex(@"上周|上一周", RegexOptions.Compiled), _ => "date:>14d", "近两周"),
        new(new Regex(@"本月|这个月", RegexOptions.Compiled), _ => "date:month", "本月"),
        new(new Regex(@"今年", RegexOptions.Compiled), _ => "date:year", "今年"),
        new(new Regex(@"最近\s*(\d+)\s*天", RegexOptions.Compiled), m => $"date:>{m.Groups[1].Value}d", "最近 N 天"),
        new(new Regex(@"最近\s*(\d+)\s*(个)?(小时|钟头)", RegexOptions.Compiled), m => "date:today", "最近几小时"),

        new(new Regex(@"图片|照片|图像|截图", RegexOptions.Compiled), _ => "kind:image", "图片"),
        new(new Regex(@"视频|影片|录像|录屏", RegexOptions.Compiled), _ => "kind:video", "视频"),
        new(new Regex(@"音频|音乐|录音|歌曲", RegexOptions.Compiled), _ => "kind:audio", "音频"),
        new(new Regex(@"文档|word|pdf", RegexOptions.Compiled | RegexOptions.IgnoreCase), _ => "kind:doc", "文档"),
        new(new Regex(@"代码|源码|脚本", RegexOptions.Compiled), _ => "kind:code", "代码"),
        new(new Regex(@"压缩包|压缩文件|zip|rar", RegexOptions.Compiled | RegexOptions.IgnoreCase), _ => "kind:archive", "压缩包"),

        new(new Regex(@"(大于|超过|不小于|至少)\s*(\d+(?:\.\d+)?)\s*(kb|mb|gb|tb)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            m => $"size:>{m.Groups[2].Value}{m.Groups[3].Value}", "大于"),
        new(new Regex(@"(小于|不到|不超过|最多)\s*(\d+(?:\.\d+)?)\s*(kb|mb|gb|tb)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            m => $"size:<{m.Groups[2].Value}{m.Groups[3].Value}", "小于"),

        new(new Regex(@"文件夹|目录", RegexOptions.Compiled), _ => "type:dir", "只看文件夹"),
        new(new Regex(@"只找文件|仅文件", RegexOptions.Compiled), _ => "type:file", "只看文件"),
    };

    /// <summary>Chinese function words that mark natural-language input.</summary>
    private static readonly Regex NaturalHint = new(
        @"的|了|找|搜|帮我|所有|那些|这些|里面|当中|以及|还有|给我",
        RegexOptions.Compiled);

    public sealed class Compilation
    {
        public bool Applied;
        public string Original = string.Empty;
        public string Compiled = string.Empty;
        public List<string> Labels { get; } = new();

        public string Explanation => Labels.Count == 0
            ? string.Empty
            : "理解为：" + string.Join(" + ", Labels);
    }

    /// <summary>Applies rules only when the input looks natural and at least one rule hits.</summary>
    public static Compilation Compile(string input)
    {
        var result = new Compilation { Original = input, Compiled = input };

        if (string.IsNullOrWhiteSpace(input))
        {
            return result;
        }

        // Structured syntax is never reinterpreted.
        if (ContainsStructuredSyntax(input))
        {
            return result;
        }

        // A single rule hit may just be a search keyword, so do not rewrite.
        var hits = new List<(Rule Rule, Match Match)>();
        foreach (var rule in Rules)
        {
            var match = rule.Pattern.Match(input);
            if (match.Success)
            {
                hits.Add((rule, match));
            }
        }

        bool natural = NaturalHint.IsMatch(input) || hits.Count >= 2;
        if (!natural || hits.Count == 0)
        {
            return result;
        }

        var filters = new List<string>();
        var working = new System.Text.StringBuilder(input);

        // Remove from the end so earlier indexes stay valid.
        foreach (var (rule, match) in hits.OrderByDescending(h => h.Match.Index))
        {
            string filter = rule.Compile(match);
            if (filters.Contains(filter))
            {
                continue;
            }

            filters.Add(filter);
            result.Labels.Add(rule.Label);
            working.Remove(match.Index, match.Length);
        }

        string keyword = Regex.Replace(working.ToString(), @"[，。、,\.!?；;：:]+", " ").Trim();
        keyword = Regex.Replace(keyword, @"\s{2,}", " ");

        result.Compiled = (keyword + " " + string.Join(" ", filters)).Trim();
        result.Applied = keyword.Length > 0 || filters.Count > 0;
        return result;
    }

    private static bool ContainsStructuredSyntax(string input) =>
        input.Contains(':') || input.Contains('*') || input.Contains('?') || input.Contains('|');
}

/// <summary>Workspace snapshots in data/workspaces.json; paths and query strings only.</summary>
public static class WorkspaceStore
{
    private const int MaxSnapshots = 30;
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "workspaces.json");

    /// <summary>IncludeFields is required: WorkspaceSnapshot members are public fields.</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        IncludeFields = true,
    };

    public static List<WorkspaceSnapshot> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new List<WorkspaceSnapshot>();
                }

                string json = File.ReadAllText(FilePath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<WorkspaceSnapshot>>(json, Options);
                if (list is null)
                {
                    return new List<WorkspaceSnapshot>();
                }

                // Drop empty snapshots written by older versions.
                list.RemoveAll(s =>
                    string.IsNullOrWhiteSpace(s.Name) && string.IsNullOrWhiteSpace(s.QueryText));
                return list;
            }
            catch
            {
                return new List<WorkspaceSnapshot>();
            }
        }
    }

    public static void Save(string name, string queryText, string sortKey, bool descending,
        IEnumerable<string> selectedPaths)
    {
        lock (Gate)
        {
            var list = Load();
            list.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

            var snapshot = new WorkspaceSnapshot
            {
                Name = name,
                QueryText = queryText,
                SortKey = sortKey,
                SortDescending = descending,
            };

            snapshot.SelectedPaths.AddRange(selectedPaths.Take(500));
            list.Insert(0, snapshot);

            while (list.Count > MaxSnapshots)
            {
                list.RemoveAt(list.Count - 1);
            }

            Persist(list);
        }
    }

    public static void Delete(string name)
    {
        lock (Gate)
        {
            var list = Load();
            list.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            Persist(list);
        }
    }

    private static void Persist(List<WorkspaceSnapshot> list)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(list, Options),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn("保存工作现场失败：" + ex.Message);
        }
    }
}

/// <summary>Remembers which files were opened for a query; capped at 5000 entries.</summary>
public static class QueryMemory
{
    private const int MaxEntries = 5000;
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "query-memory.json");

    private static Dictionary<string, Dictionary<string, int>>? _cache;

    private static Dictionary<string, Dictionary<string, int>> Data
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
                    string json = File.ReadAllText(FilePath, Encoding.UTF8);
                    _cache = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(json);
                }
            }
            catch
            {
                _cache = null;
            }

            return _cache ??= new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string KeyOf(string queryText) => queryText.Trim().ToLowerInvariant();

    public static void Remember(string queryText, string path)
    {
        if (string.IsNullOrWhiteSpace(queryText) || path.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            var data = Data;
            string key = KeyOf(queryText);

            if (!data.TryGetValue(key, out var paths))
            {
                paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                data[key] = paths;
            }

            paths[path] = paths.TryGetValue(path, out int count) ? count + 1 : 1;

            if (data.Count > MaxEntries)
            {
                // Drop the oldest fifth.
                foreach (string stale in data.Keys.Take(data.Count / 5).ToList())
                {
                    data.Remove(stale);
                }
            }
        }

        PersistSoon();
    }

    public static List<string> Recall(string queryText, int limit = 20)
    {
        lock (Gate)
        {
            if (!Data.TryGetValue(KeyOf(queryText), out var paths))
            {
                return new List<string>();
            }

            return paths
                .OrderByDescending(p => p.Value)
                .Take(limit)
                .Select(p => p.Key)
                .ToList();
        }
    }

    /// <summary>Sort weight for previously opened paths; never changes the hit set.</summary>
    public static int BoostOf(string queryText, string path)
    {
        lock (Gate)
        {
            return Data.TryGetValue(KeyOf(queryText), out var paths) &&
                   paths.TryGetValue(path, out int count)
                ? Math.Min(50, count * 10)
                : 0;
        }
    }

    /// <summary>Paths opened under queries starting with the prefix, merged by count.</summary>
    public static List<string> RecallByPrefix(string prefix, int limit = 20)
    {
        string key = (prefix ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0)
        {
            return new List<string>();
        }

        lock (Gate)
        {
            var summary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (queryText, paths) in Data)
            {
                if (!queryText.StartsWith(key, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var (path, count) in paths)
                {
                    summary[path] = (summary.TryGetValue(path, out int existing) ? existing : 0) + count;
                }
            }

            return summary
                .OrderByDescending(kv => kv.Value)
                .Take(limit)
                .Select(kv => kv.Key)
                .ToList();
        }
    }

    private static DateTime _lastPersist = DateTime.MinValue;
    private static readonly object PersistGate = new();

    private static void PersistSoon()
    {
        lock (PersistGate)
        {
            if ((DateTime.UtcNow - _lastPersist).TotalSeconds < 20)
            {
                return;
            }

            _lastPersist = DateTime.UtcNow;
        }

        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            string json = JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = false });
            File.WriteAllText(FilePath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn("保存查询记忆失败：" + ex.Message);
        }
    }
}
