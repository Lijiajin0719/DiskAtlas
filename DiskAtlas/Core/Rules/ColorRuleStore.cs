using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Rules;

/// <summary>Maps a query condition to a row color.</summary>
public sealed class ColorRule
{
    /// <summary>Shown in the status line and hover text.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Condition as a normal query string, with the same predicates as search.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Tone index into <see cref="RowTone"/>; the UI maps it to theme tokens.</summary>
    public int Tone { get; set; } = (int)RowTone.Warning;

    public bool Enabled { get; set; } = true;

    /// <summary>Optional hover note.</summary>
    public string Note { get; set; } = string.Empty;
}

/// <summary>Six row tones mirroring the tag palette; the index is the JSON "tone" field.</summary>
public enum RowTone
{
    Primary = 0,
    Success = 1,
    Warning = 2,
    Danger = 3,
    Purple = 4,
    Cyan = 5,
    DefCount = 6,
}

/// <summary>
/// Row coloring rule store (color-rules.json in the data directory). Conditions reuse query syntax and are
/// evaluated per rendered row against a 4000-path cache, never in the scan path.
/// </summary>
public static class ColorRuleStore
{
    public const int MaxRules = 32;
    private const int CacheLimit = 4000;

    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "color-rules.json");

    private static List<ColorRule>? _rules;
    private static List<CompiledRule>? _compiled;

    /// <summary>Row cache keyed with the tag revision, so a tag: rule re-decides as soon as a tag is added.</summary>
    private static readonly Dictionary<(string Path, long TagRevision), int?> Cache = new();
    private static long _revision;

    private sealed class CompiledRule
    {
        public ColorRule Source = new();
        public Query Parsed = new();
        public bool Valid;
        public string Error = string.Empty;
    }

    /// <summary>Rule revision; the UI uses it to invalidate its own caches.</summary>
    public static long Revision => Interlocked.Read(ref _revision);

    public static List<ColorRule> Load()
    {
        lock (Gate)
        {
            _rules ??= ReadFromDisk();
            return _rules.Select(rule => Clone(rule)).ToList();
        }
    }

    public static bool Save(IReadOnlyList<ColorRule>? rules, out string error)
    {
        error = string.Empty;
        List<ColorRule> cleaned = new();
        if (rules is not null)
        {
            foreach (var rule in rules)
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.Query))
                {
                    continue;
                }

                if (cleaned.Count >= MaxRules)
                {
                    error = (L10n.IsEnglish ? $"Only the first {MaxRules} color rules were kept" : $"着色规则最多 {MaxRules} 条，后面的已忽略");
                    break;
                }

                cleaned.Add(new ColorRule
                {
                    Name = (rule.Name ?? string.Empty).Trim(),
                    Query = rule.Query.Trim(),
                    Tone = Math.Clamp(rule.Tone, 0, (int)RowTone.DefCount - 1),
                    Enabled = rule.Enabled,
                    Note = (rule.Note ?? string.Empty).Trim(),
                });
            }
        }

        if (cleaned.Count == 0)
        {
            error = L10n.T("没有有效规则：每条规则都需要一个查询条件（例如 size:>1GB）", "No valid rules. Each rule needs a query such as size:>1GB.");
        }

        lock (Gate)
        {
            _rules = cleaned;
            _compiled = null;
            Cache.Clear();
            Interlocked.Increment(ref _revision);
            TryPersist(cleaned);
        }

        return error.Length == 0;
    }

    /// <summary>Parses each condition without saving; used before the UI commits.</summary>
    public static List<string> Validate(IReadOnlyList<ColorRule> rules)
    {
        var problems = new List<string>();
        foreach (var rule in rules)
        {
            if (rule is null)
            {
                continue;
            }

            string name = string.IsNullOrWhiteSpace(rule.Name) ? rule.Query : rule.Name;
            if (string.IsNullOrWhiteSpace(rule.Query))
            {
                problems.Add((L10n.IsEnglish ? $"“{name}” has no query" : $"「{name}」缺少条件"));
                continue;
            }

            var parsed = QueryParser.Parse(rule.Query);
            if (parsed.Errors.Count > 0)
            {
                problems.Add(L10n.IsEnglish ? $"Could not parse “{name}”: {string.Join("; ", parsed.Errors)}" : $"「{name}」条件无法解析：{string.Join("；", parsed.Errors)}");
                continue;
            }

            if (!IsUsableCondition(parsed))
            {
                problems.Add((L10n.IsEnglish ? $"“{name}” needs at least one filter. " : $"「{name}」的条件不能用于着色：需要至少一个筛选条件，")
                    + L10n.T("且不能使用 asof:（历史时点）或文件操作指令", "Snapshots and file operations are not valid color rules."));
            }
        }

        return problems;
    }

    /// <summary>Rejects empty conditions, operations and asof: queries.</summary>
    private static bool IsUsableCondition(Query query) =>
        query.Errors.Count == 0 &&
        !query.HasOperation &&
        !query.AsOf.HasValue &&
        !query.IsEmpty;

    /// <summary>Tone of the first matching rule, or null; no IO beyond tag lookups.</summary>
    public static int? ToneFor(SearchHit hit)
    {
        if (hit is null)
        {
            return null;
        }

        List<CompiledRule>? active;
        long tagRevision = TagStore.Revision;
        var key = (hit.Path, tagRevision);
        lock (Gate)
        {
            active = EnsureCompiled();
            if (active is null || active.Count == 0)
            {
                return null;
            }

            if (Cache.TryGetValue(key, out int? cached))
            {
                return cached;
            }
        }

        // Evaluate outside the gate: it takes TagStore's lock, and the two locks must never nest.
        int? tone = Evaluate(active, hit);
        lock (Gate)
        {
            if (Cache.Count >= CacheLimit)
            {
                Cache.Clear();
            }

            Cache[key] = tone;
        }

        return tone;
    }

    private static int? Evaluate(List<CompiledRule> active, SearchHit hit)
    {
        foreach (var rule in active)
        {
            if (!rule.Valid)
            {
                continue;
            }

            if (rule.Parsed.Tags.Count > 0 &&
                !TagStore.IsTagged(hit.Path, rule.Parsed.Tags))
            {
                continue;
            }

            // Matches ignores tag: (tags filter the result set), so tags are checked above and the rest here.
            if (SearchEngine.Matches(rule.Parsed, hit.Node, hit.Path))
            {
                return rule.Source.Tone;
            }
        }

        return null;
    }

    private static List<CompiledRule>? EnsureCompiled()
    {
        if (_compiled is not null)
        {
            return _compiled;
        }

        var source = _rules ??= ReadFromDisk();
        var list = new List<CompiledRule>(source.Count);
        foreach (var rule in source)
        {
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.Query))
            {
                continue;
            }

            var parsed = QueryParser.Parse(rule.Query);
            bool usable = parsed.Errors.Count == 0 && IsUsableCondition(parsed);
            list.Add(new CompiledRule
            {
                Source = rule,
                Parsed = parsed,
                Valid = usable,
                Error = usable ? string.Empty : L10n.T("条件为空或使用了不适用指令（asof:/del:/move:）", "The rule is empty or uses an unsupported command (asof:, del: or move:)"),
            });
        }

        _compiled = list;
        return list;
    }

    private static List<ColorRule> ReadFromDisk()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<ColorRuleFile>(
                    File.ReadAllText(FilePath, Encoding.UTF8), JsonOptions);
                if (loaded?.Rules is { Count: > 0 })
                {
                    var result = new List<ColorRule>(Math.Min(loaded.Rules.Count, MaxRules));
                    foreach (var rule in loaded.Rules)
                    {
                        if (rule is null || string.IsNullOrWhiteSpace(rule.Query))
                        {
                            continue;
                        }

                        result.Add(new ColorRule
                        {
                            Name = (rule.Name ?? string.Empty).Trim(),
                            Query = rule.Query.Trim(),
                            Tone = Math.Clamp(rule.Tone, 0, (int)RowTone.DefCount - 1),
                            Enabled = rule.Enabled,
                            Note = (rule.Note ?? string.Empty).Trim(),
                        });
                        if (result.Count >= MaxRules)
                        {
                            break;
                        }
                    }

                    if (result.Count > 0)
                    {
                        return result;
                    }
                }
            }
        }
        catch
        {
            // Corrupt file: fall back to defaults; coloring must never break the results page.
        }

        return Default();
    }

    private static void TryPersist(List<ColorRule> rules)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(new ColorRuleFile { Rules = rules }, JsonOptions), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存着色规则失败：", "Could not save color rules: ") + ex.Message);
        }
    }

    /// <summary>Built-in defaults; row coloring itself stays off in AppConfig until enabled.</summary>
    public static List<ColorRule> Default() => new()
    {
        new ColorRule
        {
            Name = L10n.T("超大文件", "Large files"),
            Query = "type:file size:>1GB",
            Tone = (int)RowTone.Warning,
            Enabled = true,
            Note = L10n.T("1 GB 以上的单个文件：先看是不是缓存/镜像/日志归档", "Files over 1 GB. Check for caches, disk images or archived logs."),
        },
        new ColorRule
        {
            Name = L10n.T("下载目录", "Downloads"),
            Query = "type:file path:C:\\Users",
            Tone = (int)RowTone.Primary,
            Enabled = false,
            Note = L10n.T("示例：用户目录下的文件（默认停用，改成自己的目录再用）", "Example for user folders. Set your own path before enabling it."),
        },
        new ColorRule
        {
            Name = L10n.T("临时与日志", "Temporary files and logs"),
            Query = "ext:tmp,log,bak",
            Tone = (int)RowTone.Danger,
            Enabled = true,
            Note = L10n.T("临时文件/日志/备份：多为可清理对象", "Review temp files, logs and backups for cleanup."),
        },
    };

    private static ColorRule Clone(ColorRule rule) => new()
    {
        Name = rule.Name,
        Query = rule.Query,
        Tone = rule.Tone,
        Enabled = rule.Enabled,
        Note = rule.Note,
    };

    private sealed class ColorRuleFile
    {
        public List<ColorRule> Rules { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Rule file location, shown in settings and reports.</summary>
    public static string Path_ => FilePath;

    /// <summary>Drops compiled rules and the row cache so rendering picks up changes.</summary>
    public static void InvalidateCache()
    {
        lock (Gate)
        {
            _compiled = null;
            Cache.Clear();
            Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>Tests only: drops memory caches so the next read comes from the data directory.</summary>
    internal static void ResetForTest()
    {
        lock (Gate)
        {
            _rules = null;
            InvalidateCache();
        }
    }
}
