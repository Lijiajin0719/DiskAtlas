using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

public enum SuggestionKind
{
    History = 0,

    Workspace = 1,

    Directory = 2,

    Opened = 3,

    Command = 4,
}

public sealed class Suggestion
{
    public SuggestionKind Kind;

    public string Text = string.Empty;

    public string Detail = string.Empty;

    /// <summary>Higher sorts first; already includes match tier and category weights.</summary>
    public int Score;

    /// <summary>Workspace name, directory path or file path depending on Kind.</summary>
    public string? Target;
}

/// <summary>
/// Merges history, workspaces, directory prefixes, frequently opened files and syntax hints.
/// Directory scanning is capped; call with debounce on a background thread.
/// </summary>
public static class SuggestionEngine
{
    public const int DefaultMax = 12;

    /// <summary>Caps directory scanning per keystroke.</summary>
    public const int MaxDirectoryScans = 1_000_000;

    public const int MaxDirectoryMatches = 60;

    // Match tiers: exact > prefix > contains
    private const int TierExact = 3;
    private const int TierPrefix = 2;
    private const int TierContains = 1;

    private const int PriorityHistory = 50;
    private const int PriorityWorkspace = 48;
    private const int PriorityDirectory = 30;
    private const int PriorityOpened = 20;
    private const int PriorityCommand = 10;

    private static readonly (string Text, string Detail)[] Commands =
    {
        ("kind:图片", L10n.T("语法：按文件类型过滤（图片）", "Filter by file type: images")),
        ("kind:视频", L10n.T("语法：按文件类型过滤（视频）", "Filter by file type: video")),
        ("kind:文档", L10n.T("语法：按文件类型过滤（文档）", "Filter by file type: documents")),
        ("kind:code", L10n.T("语法：按文件类型过滤（代码）", "Filter by file type: code")),
        ("size:>100mb", L10n.T("语法：按大小过滤（大于 100 MB）", "Filter by size: over 100 MB")),
        ("date:today", L10n.T("语法：按修改时间过滤（今天）", "Modified today")),
        ("date:week", L10n.T("语法：本周修改", "Modified this week")),
        ("ext:", L10n.T("语法：按扩展名过滤，例如 ext:pdf", "Filter by extension, e.g. ext:pdf")),
        ("path:", L10n.T("语法：按路径过滤，例如 path:\"D:\\项目\"", "Filter by path, e.g. path:\"D:\\Projects\"")),
        ("asof:-1d", L10n.T("语法：查看 1 天前的历史快照（只读）", "Read-only snapshot from one day ago")),
        ("tag:", L10n.T("语法：按标签过滤，例如 tag:\"重要\"（标签是结果集上的后置过滤）", "Filter results by tag, e.g. tag:\"Important\"")),
        ("content:", L10n.T("语法：按文件内容检索（必须配 path:/ext: 限定范围，只读文本文件）", "Search text files. Specify path: or ext: to limit the scope.")),
        ("attr:cloud", L10n.T("属性：云占位文件（OneDrive「仅联机保留」；需 v5 索引重建后采集）", "Online-only placeholder (requires a rebuilt v5 index)")),
        ("attr:encrypted", L10n.T("属性：NTFS 加密（EFS）；需 v5 索引重建后采集", "NTFS encryption (EFS); requires a rebuilt v5 index")),
        ("attr:sparse", L10n.T("属性：稀疏文件；需 v5 索引重建后采集", "Sparse file; requires a rebuilt v5 index")),
        ("attr:hidden", L10n.T("属性：隐藏文件", "Hidden file")),
        ("attr:compressed", L10n.T("属性：NTFS 压缩文件", "NTFS-compressed file")),
        ("del:", L10n.T("操作：删除当前查询命中项（必须配合 path:/ext:/kind: 限定范围）", "Delete matches. Requires path:, ext: or kind: to limit scope.")),
        ("move:", L10n.T("操作：移动到指定目录（必须配合范围谓词）", "Move matches to a folder. Requires a scope filter.")),
    };

    /// <summary>Returns up to max suggestions, highest score first.</summary>
    public static List<Suggestion> Suggest(IndexEngine? engine, AppConfig? config, string? input, int max = DefaultMax)
    {
        if (max <= 0)
        {
            max = DefaultMax;
        }

        string query = (input ?? string.Empty).Trim();
        var raw = new List<Suggestion>(MaxDirectoryMatches + 32);

        AddHistory(raw, query);
        AddWorkspaces(raw, query);

        if (query.Length > 0)
        {
            if (engine is not null)
            {
                AddDirectories(engine, query, raw);
            }

            AddOpened(raw, config, query);
            AddCommands(raw, query);
        }

        // Deterministic tie-breaks keep the list stable between keystrokes.
        var ordered = raw
            .OrderByDescending(item => item.Score)
            .ThenBy(item => (int)item.Kind)
            .ThenBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<Suggestion>(Math.Min(max, ordered.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ordered)
        {
            if (!seen.Add((int)item.Kind + "|" + item.Text))
            {
                continue;
            }

            result.Add(item);
            if (result.Count >= max)
            {
                break;
            }
        }

        return result;
    }

    private static void AddHistory(List<Suggestion> output, string query)
    {
        int budget = query.Length == 0 ? 30 : int.MaxValue;
        foreach (var item in QueryHistoryStore.List())
        {
            if (budget-- <= 0)
            {
                break;
            }

            int tier = MatchTier(query, item.Query);
            if (tier == 0)
            {
                continue;
            }

            string when = DescribeAge(item.LastUsedUtc);
            output.Add(new Suggestion
            {
                Kind = SuggestionKind.History,
                Text = item.Query,
                Detail = (L10n.IsEnglish ? $"Recent search · {item.Count} uses · {when}" : $"最近查询 · {item.Count} 次 · {when}"),
                Score = ScoreOf(tier, PriorityHistory),
            });
        }
    }

    private static void AddWorkspaces(List<Suggestion> output, string query)
    {
        foreach (var workspace in WorkspaceStore.Load())
        {
            string text = workspace.QueryText.Length > 0 ? workspace.QueryText : workspace.Name;
            int tier = Math.Max(
                MatchTier(query, workspace.Name),
                MatchTier(query, text));
            if (tier == 0)
            {
                continue;
            }

            output.Add(new Suggestion
            {
                Kind = SuggestionKind.Workspace,
                Text = text,
                Detail = (L10n.IsEnglish ? $"Saved search: {workspace.Name} · Saved {workspace.SavedAt:MM-dd HH:mm}" : $"已存查找：{workspace.Name} · 保存于 {workspace.SavedAt:MM-dd HH:mm}"),
                Score = ScoreOf(tier, PriorityWorkspace),
                Target = workspace.Name,
            });
        }
    }

    private static void AddDirectories(IndexEngine engine, string query, List<Suggestion> output)
    {
        bool pathLike = query.IndexOfAny(new[] { '\\', '/' }) >= 0 ||
                        (query.Length >= 2 && query[1] == ':');
        ReadOnlySpan<char> needle = query.AsSpan();
        int scanned = 0;
        int matches = 0;

        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var directories = volume.Directories;
            for (int i = 0; i < directories.Count; i++)
            {
                if ((scanned++ & 0x3FFF) == 0 && scanned >= MaxDirectoryScans)
                {
                    return;
                }

                string directory = directories[i];
                if (directory.Length == 0)
                {
                    continue;
                }

                ReadOnlySpan<char> directorySpan = directory.AsSpan();
                int tier;

                if (pathLike)
                {
                    if (directorySpan.Equals(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        tier = TierExact;
                    }
                    else if (directorySpan.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        tier = TierPrefix;
                    }
                    else
                    {
                        continue;
                    }
                }
                else
                {
                    int slash = directory.LastIndexOf('\\');
                    ReadOnlySpan<char> lastSegment = slash >= 0 ? directorySpan[(slash + 1)..] : directorySpan;
                    if (lastSegment.Equals(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        tier = TierExact;
                    }
                    else if (lastSegment.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        tier = TierPrefix;
                    }
                    else
                    {
                        continue;
                    }
                }

                output.Add(new Suggestion
                {
                    Kind = SuggestionKind.Directory,
                    Text = directory,
                    Detail = L10n.T("目录 · 选中后按路径过滤", "Folder · Select to filter by path"),
                    Score = ScoreOf(tier, PriorityDirectory),
                    Target = directory,
                });

                if (++matches >= MaxDirectoryMatches)
                {
                    return;
                }
            }
        }
    }

    private static void AddOpened(List<Suggestion> output, AppConfig? config, string query)
    {
        var paths = new List<string>(16);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in QueryMemory.RecallByPrefix(query, 8))
        {
            if (seen.Add(path))
            {
                paths.Add(path);
            }
        }

        foreach (var (path, _) in AccessTracker.TopOpened(40))
        {
            if (paths.Count >= 16)
            {
                break;
            }

            string name = System.IO.Path.GetFileName(path);
            if (name.Length == 0)
            {
                continue;
            }

            if (MatchTier(query, name) == 0 && MatchTier(query, path) == 0)
            {
                continue;
            }

            if (seen.Add(path))
            {
                paths.Add(path);
            }
        }

        foreach (string path in paths)
        {
            if (config is not null && IsInIgnoreList(config, path))
            {
                continue;
            }

            string name = System.IO.Path.GetFileName(path);
            if (name.Length == 0)
            {
                continue;
            }

            int tier = Math.Max(MatchTier(query, name), MatchTier(query, path));
            if (tier == 0)
            {
                continue;
            }

            output.Add(new Suggestion
            {
                Kind = SuggestionKind.Opened,
                Text = name,
                Detail = L10n.T("常打开 · ", "Frequently opened · ") + path,
                Score = ScoreOf(tier, PriorityOpened),
                Target = path,
            });
        }
    }

    private static void AddCommands(List<Suggestion> output, string query)
    {
        foreach (var (text, detail) in Commands)
        {
            int tier = MatchTier(query, text);
            if (tier == 0)
            {
                continue;
            }

            output.Add(new Suggestion
            {
                Kind = SuggestionKind.Command,
                Text = text,
                Detail = detail,
                Score = ScoreOf(tier, PriorityCommand),
            });
        }
    }

    /// <summary>3 = exact, 2 = prefix, 1 = contains, 0 = none; an empty query counts as prefix.</summary>
    private static int MatchTier(string query, string candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return 0;
        }

        if (query.Length == 0)
        {
            return TierPrefix;
        }

        if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return TierExact;
        }

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return TierPrefix;
        }

        if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return TierContains;
        }

        return 0;
    }

    private static int ScoreOf(int tier, int priority) => tier * 1000 + priority;

    private static bool IsInIgnoreList(AppConfig config, string path)
    {
        foreach (string prefix in config.IgnorePaths)
        {
            if (prefix.Length > 0 &&
                path.AsSpan().StartsWith(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string DescribeAge(DateTime utc)
    {
        TimeSpan age = DateTime.UtcNow - utc;
        if (age < TimeSpan.Zero)
        {
            return L10n.T("刚刚", "Just now");
        }

        if (age.TotalMinutes < 1)
        {
            return L10n.T("刚刚", "Just now");
        }

        if (age.TotalHours < 1)
        {
            return (L10n.IsEnglish ? $"{(int)age.TotalMinutes} min ago" : $"{(int)age.TotalMinutes} 分钟前");
        }

        if (age.TotalDays < 1)
        {
            return (L10n.IsEnglish ? $"{(int)age.TotalHours} h ago" : $"{(int)age.TotalHours} 小时前");
        }

        return (L10n.IsEnglish ? $"{(int)age.TotalDays} days ago" : $"{(int)age.TotalDays} 天前");
    }
}
