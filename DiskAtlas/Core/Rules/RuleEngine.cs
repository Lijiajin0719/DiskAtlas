using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiskAtlas.Core.Rules;

public enum RiskLevel
{
    Safe,
    Low,
    Medium,
    High,
    Forbidden,
}

internal static class RuleLabels
{
    internal static string Display(string value) => !L10n.IsEnglish ? value : value switch
    {
        "代码依赖目录" => "Project dependencies",
        "可由包管理器/构建工具重新生成的目录，删除后需要重新 install / build" => "Reinstall dependencies or rebuild the project after removing these files.",
        "node_modules、target、obj、bin、dist、build、.git 等构建与依赖产物" => "Build and project folders such as node_modules, target, obj, bin, dist, build and .git",
        "npm / pip / NuGet 缓存" => "npm / pip / NuGet cache",
        "包管理器缓存" => "Package cache",
        "本地包缓存，删除后下次安装会重新下载" => "The package manager will download these files again on the next install.",
        "浏览器缓存" => "Browser cache",
        "程序缓存" => "App cache",
        "浏览器缓存文件，删除后浏览器会自动重建" => "The browser recreates these files as needed.",
        "Windows 更新下载缓存" => "Windows Update downloads",
        "系统更新缓存" => "Update cache",
        "已下载的更新安装包，删除后不影响已安装更新" => "These downloads are separate from installed updates.",
        "缩略图缓存" => "Thumbnail cache",
        "资源管理器缩略图缓存，可安全删除" => "File Explorer can regenerate these thumbnails.",
        "临时文件" => "Temporary files",
        "临时文件，删除风险低" => "These temporary files are usually safe to remove.",
        "Office 临时文档" => "Office temporary files",
        "Office 打开文档时产生的临时副本，关闭文档后即可删除" => "Close the Office document before removing its temporary copy.",
        "崩溃转储" => "Crash dumps",
        "崩溃日志" => "Crash reports",
        "程序崩溃时生成的内存转储，通常较大且无保留价值" => "Keep these memory dumps if you still need to troubleshoot a crash.",
        "日志文件" => "Log files",
        "日志" => "Logs",
        "日志文件，删除后可能影响问题排查" => "Removing these logs may make troubleshooting harder.",
        "回收站内容" => "Recycle Bin contents",
        "回收站" => "Recycle Bin",
        "已在回收站中的文件，清空回收站可彻底释放空间" => "These files are already in the Recycle Bin. Emptying it frees disk space.",
        "下载目录中的旧安装包" => "Old installers in Downloads",
        "安装包" => "Installers",
        "下载目录中放置较久的安装程序/镜像，通常安装完成后即可删除" => "Old installers and disk images in Downloads. Check that installation is complete.",
        "安装包与安装缓存" => "Installers and setup caches",
        "安装程序或安装残留文件" => "Setup files or leftovers from an installation.",
        "旧备份文件" => "Old backups",
        "备份" => "Backups",
        "备份/旧版本文件，确认无需回滚后可删除" => "Keep the backup if you still need to roll back.",
        "旧压缩归档" => "Old archives",
        "归档" => "Archives",
        "长时间未使用的压缩包，确认内容已解压后可删除" => "Confirm that you extracted and kept the contents before removing the archive.",
        "体积较大的历史媒体" => "Older large media files",
        "媒体" => "Media",
        "超过一年未修改的大文件，可考虑迁移到外部存储" => "Not modified in over a year. Consider moving to external storage.",
        "大体积可清理文档" => "Older large documents",
        "文档" => "Documents",
        "超过两年未修改且体积较大的文件，建议归档" => "Not modified in over two years. Consider archiving.",
        "临时文件，可安全删除" => "Temporary files are normally safe to remove.",
        _ => value
    };
}

public static class RiskLevels
{
    public static string Label(RiskLevel level) => level switch
    {
        RiskLevel.Safe => L10n.T("安全", "Safe"),
        RiskLevel.Low => L10n.T("低风险", "Low"),
        RiskLevel.Medium => L10n.T("中风险", "Medium"),
        RiskLevel.High => L10n.T("高风险", "High"),
        RiskLevel.Forbidden => L10n.T("禁止删除", "Protected"),
        _ => L10n.T("未知", "Unknown"),
    };

    public static int Weight(RiskLevel level) => level switch
    {
        RiskLevel.Forbidden => 0,
        RiskLevel.High => 1,
        RiskLevel.Medium => 2,
        RiskLevel.Low => 3,
        RiskLevel.Safe => 4,
        _ => 5,
    };
}

/// <summary>PE metadata (FileVersionInfo + Authenticode); null means "condition not met", never guessed.</summary>
public readonly struct PeMetadata
{
    public readonly string Company;
    public readonly string Product;
    public readonly Version? FileVersion;

    /// <summary>null when signing cannot be verified; a declared Signed condition then fails.</summary>
    public readonly bool? Signed;

    public PeMetadata(string company, string product, Version? fileVersion, bool? signed)
    {
        Company = company;
        Product = product;
        FileVersion = fileVersion;
        Signed = signed;
    }
}

public sealed class CleanupRule
{
    public string Name { get; set; } = string.Empty;

    public bool? Enabled { get; set; }

    public string Category { get; set; } = string.Empty;

    public RiskLevel Risk { get; set; } = RiskLevel.Low;

    public string Advice { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string[] Extensions { get; set; } = Array.Empty<string>();

    public string[] NamePatterns { get; set; } = Array.Empty<string>();

    public string[] PathContains { get; set; } = Array.Empty<string>();

    public string[] PathNotContains { get; set; } = Array.Empty<string>();

    public long? MinSize { get; set; }

    public long? MaxSize { get; set; }

    public int? OlderThanDays { get; set; }

    public int? NewerThanDays { get; set; }

    public bool? IsDirectory { get; set; }

    // Optional PE metadata conditions, files only; each scan reads at most MaxMetadataReadsPerScan files.

    /// <summary>Case-insensitive substring match on company.</summary>
    public string[] CompanyContains { get; set; } = Array.Empty<string>();

    /// <summary>Case-insensitive exact company match.</summary>
    public string[] CompanyEquals { get; set; } = Array.Empty<string>();

    /// <summary>Case-insensitive substring match on product.</summary>
    public string[] ProductContains { get; set; } = Array.Empty<string>();

    /// <summary>Inclusive version floor; an unparseable version fails the condition.</summary>
    public string? FileVersionMin { get; set; }

    public string? FileVersionMax { get; set; }

    /// <summary>true = must be signed, false = must be unsigned, null = unrestricted.</summary>
    public bool? Signed { get; set; }

    public bool HasMetadataConditions =>
        CompanyContains.Length > 0 ||
        CompanyEquals.Length > 0 ||
        ProductContains.Length > 0 ||
        FileVersionMin is not null ||
        FileVersionMax is not null ||
        Signed.HasValue;

    public bool MatchesMetadata(in PeMetadata metadata)
    {
        if (CompanyContains.Length > 0)
        {
            bool any = false;
            foreach (string fragment in CompanyContains)
            {
                if (fragment.Length > 0 &&
                    metadata.Company.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return false;
            }
        }

        if (CompanyEquals.Length > 0)
        {
            bool any = false;
            foreach (string expected in CompanyEquals)
            {
                if (string.Equals(metadata.Company.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return false;
            }
        }

        if (ProductContains.Length > 0)
        {
            bool any = false;
            foreach (string fragment in ProductContains)
            {
                if (fragment.Length > 0 &&
                    metadata.Product.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return false;
            }
        }

        if (FileVersionMin is not null)
        {
            if (!Version.TryParse(FileVersionMin, out var minimum) ||
                metadata.FileVersion is null ||
                metadata.FileVersion < minimum)
            {
                return false;
            }
        }

        if (FileVersionMax is not null)
        {
            if (!Version.TryParse(FileVersionMax, out var maximum) ||
                metadata.FileVersion is null ||
                metadata.FileVersion > maximum)
            {
                return false;
            }
        }

        if (Signed.HasValue)
        {
            if (metadata.Signed is null || metadata.Signed.Value != Signed.Value)
            {
                return false;
            }
        }

        return true;
    }

    public bool Matches(FileNode node, string path, DateTime nowUtc)
    {
        if (Enabled.HasValue && !Enabled.Value)
        {
            return false;
        }

        if (IsDirectory.HasValue && IsDirectory.Value != node.IsDirectory)
        {
            return false;
        }

        if (Extensions.Length > 0 && !HasAnyExtension(path, Extensions))
        {
            return false;
        }

        if (NamePatterns.Length > 0 && !HasAnyNamePattern(path, NamePatterns))
        {
            return false;
        }

        if (PathNotContains.Length > 0)
        {
            foreach (var fragment in PathNotContains)
            {
                if (path.AsSpan().Contains(fragment.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (PathContains.Length > 0)
        {
            bool any = false;
            foreach (var fragment in PathContains)
            {
                if (path.AsSpan().Contains(fragment.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    any = true;
                    break;
                }
            }
            if (!any)
            {
                return false;
            }
        }

        if (MinSize.HasValue && node.Size < MinSize.Value)
        {
            return false;
        }

        if (MaxSize.HasValue && node.Size >= 0 && node.Size > MaxSize.Value)
        {
            return false;
        }

        DateTime modified = node.ModifiedUtc;
        if (OlderThanDays.HasValue)
        {
            if (modified == DateTime.MinValue || modified > nowUtc.AddDays(-OlderThanDays.Value))
            {
                return false;
            }
        }

        if (NewerThanDays.HasValue)
        {
            if (modified == DateTime.MinValue || modified < nowUtc.AddDays(-NewerThanDays.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasAnyExtension(string path, string[] extensions)
    {
        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        if (dot < 0 || dot <= slash)
        {
            return false;
        }

        ReadOnlySpan<char> extension = path.AsSpan(dot + 1);
        foreach (var candidate in extensions)
        {
            string value = candidate.TrimStart('.', '*');
            if (value.Length == 0)
            {
                continue;
            }
            if (extension.Equals(value.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAnyNamePattern(string path, string[] patterns)
    {
        int slash = path.LastIndexOf('\\');
        ReadOnlySpan<char> name = path.AsSpan(slash + 1);
        foreach (var pattern in patterns)
        {
            if (DiskAtlas.Core.Search.Wildcard.IsMatch(name, pattern.AsSpan(), ignoreCase: true))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed class RuleSet
{
    public int Version { get; set; } = 1;

    public List<string> ProtectedPaths { get; set; } = new();

    public List<CleanupRule> Rules { get; set; } = new();

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static RuleSet FromJson(string json)
    {
        var set = JsonSerializer.Deserialize<RuleSet>(json, Options) ?? new RuleSet();
        set.Version = set.Version <= 0 ? 1 : set.Version;
        return set;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static RuleSet FromFile(string path)
    {
        return FromJson(File.ReadAllText(path));
    }
}

public sealed class CleanupSuggestion
{
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public long Size { get; set; }

    public long Modified { get; set; }

    public bool IsDirectory { get; set; }

    public string Category { get; set; } = string.Empty;

    public RiskLevel Risk { get; set; }

    public string Rule { get; set; } = string.Empty;

    public string Advice { get; set; } = string.Empty;

    public bool Protected { get; set; }

    public string ProtectionReason { get; set; } = string.Empty;

    public char Letter { get; set; } = '~';

    public int NodeIndex { get; set; } = -1;

    public string RiskLabel => RiskLevels.Label(Risk);
}

/// <summary>Per-rule hit statistics for one scan.</summary>
public sealed class RuleHitStat
{
    public string RuleName = string.Empty;

    /// <summary>Times this rule was tried; rules after a hit are not evaluated.</summary>
    public int Evaluated;

    public int Hits;

    /// <summary>Total size of hits; unknown sizes count as 0.</summary>
    public long Bytes;

    /// <summary>PE reads spent evaluating this rule.</summary>
    public int MetadataEvaluated;

    /// <summary>True when the metadata budget cut evaluation short; hit rate may be low.</summary>
    public bool MetadataLimitReached;
}

/// <summary>Aggregated rule statistics for one scan.</summary>
public sealed class RuleScanStats
{
    public DateTime ScannedAt = DateTime.Now;

    public List<RuleHitStat> Rules { get; } = new();

    public bool MetadataLimitReached;

    /// <summary>Budget note; empty when the limit was not hit.</summary>
    public string MetadataNote = string.Empty;

    public long EvaluatedTotal;

    public long HitsTotal;
}

/// <summary>Scan suggestions plus statistics.</summary>
public sealed class RuleScanResult
{
    public List<CleanupSuggestion> Suggestions { get; } = new();

    public RuleScanStats Stats { get; set; } = new();
}

/// <summary>Classifies files by rule and assigns risk levels.</summary>
public sealed class RuleEngine
{
    private readonly List<string> _protectedRoots = new();

    private readonly Dictionary<string, RiskLevel> _riskOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _overrideGate = new();

    /// <summary>Per-session risk override; affects display only and is lost on restart.</summary>
    public void SetRiskOverride(string path, RiskLevel level)
    {
        lock (_overrideGate)
        {
            _riskOverrides[PathUtil.Normalize(path)] = level;
        }
    }

    public bool TryGetRiskOverride(string path, out RiskLevel level)
    {
        lock (_overrideGate)
        {
            return _riskOverrides.TryGetValue(PathUtil.Normalize(path), out level);
        }
    }

    public void ClearRiskOverrides()
    {
        lock (_overrideGate)
        {
            _riskOverrides.Clear();
        }
    }

    public RuleEngine(RuleSet rules)
    {
        Rules = rules ?? new RuleSet();
        Reload();
    }

    public RuleSet Rules { get; private set; }

    public IReadOnlyList<string> ProtectedRoots => _protectedRoots;

    public void Reload()
    {
        _protectedRoots.Clear();
        foreach (var raw in Rules.ProtectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string expanded = Environment.ExpandEnvironmentVariables(raw.Trim()).Replace('/', '\\');
            if (!expanded.EndsWith("\\", StringComparison.Ordinal))
            {
                expanded += "\\";
            }
            _protectedRoots.Add(expanded.ToLowerInvariant());
        }

        if (!_protectedRoots.Any(p => p.StartsWith("c:\\windows\\", StringComparison.Ordinal)))
        {
            string windows = Environment.SystemDirectory;
            if (!string.IsNullOrEmpty(windows))
            {
                _protectedRoots.Add(windows.ToLowerInvariant().TrimEnd('\\') + "\\");
            }
        }
    }

    public bool IsProtected(string path)
    {
        string normalized = path.Replace('/', '\\');
        foreach (var root in _protectedRoots)
        {
            if (normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public string ProtectionReason(string path)
    {
        string normalized = path.Replace('/', '\\');
        foreach (var root in _protectedRoots)
        {
            if (normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                if (root.Contains("windows") && !root.Contains("winsxs"))
                {
                    return L10n.T("系统目录（Windows）", "Windows folder");
                }
                if (root.Contains("program files"))
                {
                    return L10n.T("程序目录", "Program folder");
                }
                if (root.Contains("programdata"))
                {
                    return L10n.T("程序数据目录", "Program data folder");
                }
                if (root.Contains("recycle"))
                {
                    return L10n.T("回收站元数据目录", "Recycle Bin metadata");
                }
                return L10n.T("受保护目录：", "Protected location: ") + root.TrimEnd('\\');
            }
        }

        return string.Empty;
    }

    private static readonly object ProcessLock = new();
    private static HashSet<string>? _runningProcesses;
    private static DateTime _runningProcessesStamp = DateTime.MinValue;

    private static void RefreshRunningProcesses()
    {
        if (_runningProcesses is not null && (DateTime.UtcNow - _runningProcessesStamp).TotalSeconds < 10)
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    names.Add(process.ProcessName + ".exe");
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
        }

        lock (ProcessLock)
        {
            _runningProcesses = names;
            _runningProcessesStamp = DateTime.UtcNow;
        }
    }

    private static bool IsRunningExecutable(string path)
    {
        RefreshRunningProcesses();
        lock (ProcessLock)
        {
            if (_runningProcesses is null)
            {
                return false;
            }
            string name = System.IO.Path.GetFileName(path);
            return name.Length > 0 && _runningProcesses.Contains(name);
        }
    }

    /// <summary>Evaluates one file; null means no rule matched.</summary>
    public CleanupSuggestion? Evaluate(FileNode node, string path, DateTime nowUtc)
        => Evaluate(node, path, nowUtc, context: null);

    /// <summary>Evaluation with scan context for statistics and the metadata budget.</summary>
    private CleanupSuggestion? Evaluate(FileNode node, string path, DateTime nowUtc, RuleScanContext? context)
    {
        string name = node.IsDirectory ? System.IO.Path.GetFileName(path) : string.Empty;
        string category = string.Empty;
        var risk = RiskLevel.Low;
        string rule = "类型识别";
        string advice = L10n.T("普通文件", "Regular file");

        int ruleIndex = 0;
        foreach (var candidate in Rules.Rules)
        {
            if (context is not null)
            {
                context.Stats[ruleIndex].Evaluated++;
            }

            bool matched = candidate.Matches(node, path, nowUtc);
            if (matched && candidate.HasMetadataConditions)
            {
                matched = EvaluateMetadata(candidate, node, path, context, ruleIndex);
            }

            if (matched)
            {
                if (context is not null)
                {
                    context.Stats[ruleIndex].Hits++;
                    context.Stats[ruleIndex].Bytes += Math.Max(0, node.Size);
                }

                rule = candidate.Name;
                category = string.IsNullOrEmpty(candidate.Category) ? category : candidate.Category;
                risk = candidate.Risk;
                advice = string.IsNullOrEmpty(candidate.Advice) ? candidate.Description : candidate.Advice;
                break;
            }

            ruleIndex++;
        }

        string protection = ProtectionReason(path);
        if (protection.Length > 0)
        {
            risk = RiskLevel.Forbidden;
            rule = L10n.T("系统保护规则", "System protection");
            category = L10n.T("系统保护", "Protected system files");
            advice = L10n.T("位于 ", "Located in ") + protection + L10n.T("，禁止删除", ". Removal is blocked.");
        }
        else if (node.IsDirectory && (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("target", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("dist", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("build", StringComparison.OrdinalIgnoreCase)))
        {
            risk = RiskLevel.Medium;
            category = L10n.T("构建/依赖产物", "Build artifacts");
            advice = L10n.T("可由包管理器重新生成的目录，删除后需重新安装依赖或重新构建", "Removing this folder requires reinstalling dependencies or rebuilding the project.");
            rule = L10n.T("依赖目录识别", "Dependency folder");
        }

        if (risk == RiskLevel.Low && rule == "类型识别")
        {
            return null;
        }

        if (!node.IsDirectory) name=System.IO.Path.GetFileName(path);
        if (category.Length==0) category=DiskAtlas.Core.Stats.FileClassifier.DisplayLabel(DiskAtlas.Core.Stats.FileClassifier.Classify(path,node.IsDirectory));
        if (!node.IsDirectory && risk is RiskLevel.Low or RiskLevel.Medium && IsRunningExecutable(path))
        {
            risk = RiskLevel.High;
            advice = RuleLabels.Display(advice) + L10n.T("（该程序可能正在运行，删除前请先关闭）", " This app may be running. Close it before removal.");
        }

        // Protected paths cannot be downgraded by an override.
        if (TryGetRiskOverride(path, out var manual) && !(protection.Length > 0 && manual != RiskLevel.Forbidden))
        {
            risk = manual;
            rule = L10n.T("手动改判", "Manual override");
        }

        return new CleanupSuggestion
        {
            Path = path,
            Name = name,
            Size = node.Size,
            Modified = node.Modified,
            IsDirectory = node.IsDirectory,
            Category = category,
            Risk = risk,
            Rule = rule,
            Advice = advice,
            Protected = protection.Length > 0,
            ProtectionReason = protection,
        };
    }

    /// <summary>Max files whose PE metadata (version/signature) is read per scan.</summary>
    public const int MaxMetadataReadsPerScan = 2000;

    /// <summary>Stats of the last scan; null before the first one.</summary>
    public RuleScanStats? LastScanStats { get; private set; }

    /// <summary>Max suggestions collected per volume, independent of the display limit.</summary>
    public const int MaxScanRowsPerVolume = 300_000;

    /// <summary>Scans all volumes; a non-zero minModifiedFileTime keeps only newer items.</summary>
    public List<CleanupSuggestion> Scan(
        IndexEngine index,
        int maxResults,
        IProgress<double>? progress,
        CancellationToken ct,
        long minModifiedFileTime = 0)
        => ScanWithStats(index, maxResults, progress, ct, minModifiedFileTime).Suggestions;

    /// <summary>Like <see cref="Scan"/>, plus per-rule statistics and the metadata budget note.</summary>
    public RuleScanResult ScanWithStats(
        IndexEngine index,
        int maxResults,
        IProgress<double>? progress,
        CancellationToken ct,
        long minModifiedFileTime = 0)
    {
        var results = new List<CleanupSuggestion>(4096);
        var now = DateTime.UtcNow;
        var letters = index.Letters;
        var lockObject = new object();
        int processed = 0;
        int totalVolumes = letters.Count;

        int ruleCount = Rules.Rules.Count;
        var aggregate = new RuleHitStat[ruleCount];
        for (int r = 0; r < ruleCount; r++)
        {
            aggregate[r] = new RuleHitStat { RuleName = RuleLabels.Display(Rules.Rules[r].Name) };
        }

        var budget = new MetadataBudget();
        bool metadataLimitReached = false;
        bool needSigned = Rules.Rules.Any(rule => rule.Signed.HasValue);

        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) };

        try
        {
            Parallel.For(0, letters.Count, options, ordinal =>
            {
                char letter = letters[ordinal];
                var volume = index.GetVolume(letter);
                if (volume is null)
                {
                    return;
                }

                var local = new List<CleanupSuggestion>(256);
                var localStats = new RuleHitStat[ruleCount];
                for (int r = 0; r < ruleCount; r++)
                {
                    localStats[r] = new RuleHitStat { RuleName = RuleLabels.Display(Rules.Rules[r].Name) };
                }

                var context = new RuleScanContext(localStats, budget, needSigned);
                // Scan cap is independent of the display cap, or "all files" would stop at the display limit.
                int scanCapPerVolume = Math.Max(maxResults, MaxScanRowsPerVolume);
                var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
                var paths = volume.Paths;
                if (paths.Count != nodes.Length)
                {
                    return;
                }

                for (int i = 0; i < nodes.Length; i++)
                {
                    if ((i & 2047) == 0 && ct.IsCancellationRequested) break;

                    ref var node = ref nodes[i];
                    if (node.Frn == 0)
                    {
                        continue;
                    }
                    // Size -1 (unset by MFT/USN enumeration) is evaluated normally; size rules just never match it.

                    if (minModifiedFileTime > 0 && node.Modified < minModifiedFileTime)
                    {
                        continue;
                    }

                    string path = paths[i];
                    if (path.Length < 4)
                    {
                        continue;
                    }

                    var suggestion = Evaluate(node, path, now, context);
                    if (suggestion is not null)
                    {
                        suggestion.Letter = letter;
                        suggestion.NodeIndex = i;
                        local.Add(suggestion);
                    }

                    if (local.Count > scanCapPerVolume)
                    {
                        break;
                    }
                }

                lock (lockObject)
                {
                    results.AddRange(local);
                    for (int r = 0; r < ruleCount; r++)
                    {
                        aggregate[r].Evaluated += localStats[r].Evaluated;
                        aggregate[r].Hits += localStats[r].Hits;
                        aggregate[r].Bytes += localStats[r].Bytes;
                        aggregate[r].MetadataEvaluated += localStats[r].MetadataEvaluated;
                        aggregate[r].MetadataLimitReached |= localStats[r].MetadataLimitReached;
                    }

                    metadataLimitReached |= context.MetadataLimitReached;
                    processed++;
                    progress?.Report((double)processed / Math.Max(1, totalVolumes) * 100);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }

        var stats = new RuleScanStats
        {
            ScannedAt = DateTime.Now,
            MetadataLimitReached = metadataLimitReached,
            MetadataNote = metadataLimitReached
                ? (L10n.IsEnglish ? $"Only the first {MaxMetadataReadsPerScan:N0} files were checked for version and signature details. " : $"元数据条件仅评估前 {MaxMetadataReadsPerScan:N0} 个文件：其余文件未读取版本/签名信息，") +
                  L10n.T("声明了元数据条件的规则命中可能偏低。", "Rules that use metadata may miss matches.")
                : string.Empty,
        };
        stats.Rules.AddRange(aggregate);
        stats.EvaluatedTotal = aggregate.Sum(stat => (long)stat.Evaluated);
        stats.HitsTotal = aggregate.Sum(stat => (long)stat.Hits);
        LastScanStats = stats;

        if (!ct.IsCancellationRequested)
            results.Sort((a, b) => RiskLevels.Weight(a.Risk).CompareTo(RiskLevels.Weight(b.Risk)));
        var outcome = new RuleScanResult { Stats = stats };
        outcome.Suggestions.AddRange(results);
        return outcome;
    }

    /// <summary>Budget shared across threads; caps PE reads per scan.</summary>
    private sealed class MetadataBudget
    {
        public int Reads;
    }

    private sealed class RuleScanContext
    {
        public readonly RuleHitStat[] Stats;
        public bool MetadataLimitReached;

        private readonly MetadataBudget _budget;
        private readonly bool _needSigned;
        private readonly Dictionary<string, PeMetadata?> _cache = new(StringComparer.OrdinalIgnoreCase);

        public RuleScanContext(RuleHitStat[] stats, MetadataBudget budget, bool needSigned)
        {
            Stats = stats;
            _budget = budget;
            _needSigned = needSigned;
        }

        public PeMetadata? GetMetadata(string path)
        {
            if (_cache.TryGetValue(path, out var cached))
            {
                return cached;
            }

            int used = Interlocked.Increment(ref _budget.Reads);
            if (used > MaxMetadataReadsPerScan)
            {
                MetadataLimitReached = true;
                return null;
            }

            var metadata = ReadPeMetadata(path, _needSigned);
            _cache[path] = metadata;
            return metadata;
        }
    }

    private static bool EvaluateMetadata(
        CleanupRule rule, in FileNode node, string path, RuleScanContext? context, int ruleIndex)
    {
        if (node.IsDirectory)
        {
            return false;   // Metadata conditions apply to files only; directory paths are never read
        }

        if (context is null)
        {
            // Single Evaluate calls are not budgeted; one read suffices.
            var single = ReadPeMetadata(path, rule.Signed.HasValue);
            return single is not null && rule.MatchesMetadata(single.Value);
        }

        context.Stats[ruleIndex].MetadataEvaluated++;
        var metadata = context.GetMetadata(path);
        if (metadata is null)
        {
            if (context.MetadataLimitReached)
            {
                context.Stats[ruleIndex].MetadataLimitReached = true;
            }

            return false;
        }

        return rule.MatchesMetadata(metadata.Value);
    }

    private static PeMetadata? ReadPeMetadata(string path, bool needSigned)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var info = FileVersionInfo.GetVersionInfo(path);
            string? rawVersion = !string.IsNullOrWhiteSpace(info.FileVersion)
                ? info.FileVersion
                : info.ProductVersion;
            Version? version = null;
            if (!string.IsNullOrWhiteSpace(rawVersion) &&
                Version.TryParse(rawVersion.Trim(), out var parsed))
            {
                version = parsed;
            }

            bool? signed = null;
            if (needSigned &&
                Native.Win32.TryVerifySigned(path, out bool signedValue))
            {
                signed = signedValue;
            }

            return new PeMetadata(
                info.CompanyName ?? string.Empty,
                info.ProductName ?? string.Empty,
                version,
                signed);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Loads the default rule set from the embedded JSON resource.</summary>
    public static RuleSet Default()
    {
        var assembly = typeof(RuleEngine).Assembly;
        const string resourceName = "DiskAtlas.Resources.rules.default.json";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return Fallback();
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        string json = reader.ReadToEnd();
        return RuleSet.FromJson(json);
    }

    private static RuleSet Fallback() => new()
    {
        Version = 1,
        ProtectedPaths = new List<string>
        {
            "%WINDIR%\\", "%PROGRAMFILES%\\", "%PROGRAMFILES(X86)%\\", "%PROGRAMDATA%\\",
            "%SYSTEMDRIVE%\\$Recycle.Bin\\", "%SYSTEMDRIVE%\\System Volume Information\\",
        },
        Rules = new List<CleanupRule>
        {
            new() { Name = "临时文件", Category = "临时文件", Risk = RiskLevel.Low, Extensions = new[] { "tmp", "temp" }, OlderThanDays = 1, Advice = "临时文件，可安全删除" },
            new() { Name = "日志文件", Category = "日志", Risk = RiskLevel.Low, Extensions = new[] { "log" }, OlderThanDays = 30, Advice = "日志文件，删除后可能影响问题排查" },
        },
    };
}

public sealed class DuplicateGroup
{
    public long Size { get; set; }

    public string Hash { get; set; } = string.Empty;

    public List<CleanupSuggestion> Files { get; } = new();

    public CleanupSuggestion? Keep { get; set; }

    public long Savings { get; set; }

    public string DisplaySize => FormatSize(Size);

    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }
        if (bytes < 1024)
        {
            return bytes + " B";
        }
        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024.0).ToString("0.0") + " KB";
        }
        if (bytes < 1024L * 1024 * 1024)
        {
            return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        }
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }
}

/// <summary>Only equal-size files are opened. Samples reject candidates, never confirm them.</summary>
public sealed class DuplicateFinder
{
    private readonly IndexEngine _index;
    private const int Block = 64 * 1024;
    private const int SampleBytes = 3 * 4096;
    private static int ReadBlock(long size) => size >= 1024 * 1024 ? 4 * Block : Block;

    internal sealed class ScanProgress(IProgress<double>? sink = null) : IProgress<double>
    {
        private readonly object _gate = new();
        private double _budget, _covered, _percent;
        private int _completed, _total;
        private long _read, _last;

        public (double Percent, int Completed, int Total, long BytesRead) Snapshot()
        {
            lock (_gate) return (_percent, _completed, _total, _read);
        }

        public void Report(double percent)
        {
            lock (_gate)
            {
                _percent = percent;
                sink?.Report(percent);
            }
        }

        internal void Begin(int total, double budget)
        {
            lock (_gate)
            {
                _budget = budget;
                _total = total;
                _last = Environment.TickCount64;
            }
            Report(5);
        }

        // Eliminated candidates retire their remaining work, not fictitious disk reads.
        internal void Advance(double covered, int read, int completed)
        {
            lock (_gate)
            {
                _covered += covered;
                _read += read;
                _completed += completed;
                _percent = 5 + 94 * Math.Min(1, _covered / _budget);
                if (sink == null || Environment.TickCount64 - _last < 125) return;
                _last = Environment.TickCount64;
                sink.Report(_percent);
            }
        }
    }
    private readonly record struct Candidate(long Size, int Volume, int Index) : IComparable<Candidate>
    {
        public int CompareTo(Candidate other) => Size.CompareTo(other.Size);
    }

    // Zero is a failed read. A collision of two 64-bit sample keys only causes
    // additional full reads; it can never create a match.
    private readonly record struct Sample(ulong Key, int Index) : IComparable<Sample>
    {
        public int CompareTo(Sample other) => Key.CompareTo(other.Key);
    }

    private readonly record struct Digest256(ulong A, ulong B, ulong C, ulong D)
    {
        public static Digest256 Read(ReadOnlySpan<byte> bytes) =>
            System.Runtime.InteropServices.MemoryMarshal.Read<Digest256>(bytes);

        public string Hex()
        {
            Span<byte> bytes = stackalloc byte[32];
            System.Runtime.InteropServices.MemoryMarshal.Write(bytes, in this);
            return Convert.ToHexString(bytes);
        }
    }

    // Saving a volume can hold its gate for seconds. Stop must not wait for disk writes.
    private readonly ref struct VolumeRead
    {
        private readonly object _gate;

        public VolumeRead(VolumeIndex volume, CancellationToken ct)
        {
            _gate = volume.MutationGate;
            while (!Monitor.TryEnter(_gate, 40)) ct.ThrowIfCancellationRequested();
        }

        public void Dispose() => Monitor.Exit(_gate);
    }

    private readonly record struct Match(int Index, string Path, long Modified);
    private struct ExactBucket
    {
        public Match First;
        public DuplicateGroup? Group;
    }

    public DuplicateFinder(IndexEngine index) => _index = index;

    public Task<List<DuplicateGroup>> FindAsync(long minSize, IProgress<double>? progress, CancellationToken ct)
        => Task.Run(() => Find(minSize, progress, ct), ct);

    public List<DuplicateGroup> Find(long minSize, IProgress<double>? progress, CancellationToken ct)
        => Find(minSize, progress, ct, null);

    internal List<DuplicateGroup> Find(long minSize, IProgress<double>? progress, CancellationToken ct,
        Action<DuplicateGroup>? onVerified)
    {
        ct.ThrowIfCancellationRequested();
        var volumes = _index.Letters.Select(_index.GetVolume).OfType<VolumeIndex>().ToArray();
        // Count first to allocate exactly 16 bytes per selected node, including unique sizes.
        int Collect(Candidate[]? dest)
        {
            int count = 0;
            for (int v = 0; v < volumes.Length; v++)
            {
                var volume = volumes[v];
                using (new VolumeRead(volume, ct))
                {
                    var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                        ref readonly var n = ref nodes[i];
                        if (n.Frn == 0 || n.IsDirectory || n.Size <= 0 || n.Size < minSize) continue;
                        if (dest != null && count < dest.Length) dest[count] = new(n.Size, v, i);
                        count++;
                    }
                }
            }
            return count;
        }

        var items = new Candidate[Collect(null)];
        int length = Collect(items);
        while (length > items.Length)
        {
            items = new Candidate[length + 1024];
            length = Collect(items);
        }
        var meter = progress == null ? null : progress as ScanProgress ?? new ScanProgress(progress);
        meter?.Report(2);
        ct.ThrowIfCancellationRequested();
        Array.Sort(items, 0, length);
        ct.ThrowIfCancellationRequested();
        IEnumerable<(int Start, int End)> Runs()
        {
            for (int i = 0, j; i < length; i = j)
            {
                j = i + 1;
                while (j < length && items[j].Size == items[i].Size) j++;
                if (j > i + 1) yield return (i,j);
            }
        }

        int total = 0;
        double budget = 0;
        (int Start, int End) first = default;
        foreach (var run in Runs())
        {
            if (total == 0) first = run;
            total += run.End - run.Start;
            long size = items[run.Start].Size;
            budget += (run.End - run.Start) * ((double)size + (size > Block ? SampleBytes : 0));
        }
        meter?.Begin(total, budget);
        var groups = new List<DuplicateGroup>();

        // Split across sizes normally, but don't let a single, very large
        // same-size run force every read through one thread. No nested fan-out.
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 };
        void Process((int Start, int End) run)
        {
            long size = items[run.Start].Size;
            int count = run.End - run.Start;
            bool split = count == total && count >= 16;
            void Each(int start, int end, Action<int> action)
            {
                if (split && end - start >= 8) Parallel.For(start, end, options, action);
                else for (int i = start; i < end; i++) action(i);
            }

            bool Resolve(int i, out Match file)
            {
                ct.ThrowIfCancellationRequested();
                file = default;
                var c = items[i];
                var volume = volumes[c.Volume];
                using (new VolumeRead(volume, ct))
                {
                    if ((uint)c.Index >= (uint)volume.Count) return false;
                    var node = volume.Nodes[c.Index];
                    if (node.Frn == 0 || node.IsDirectory || node.Size != size) return false;
                    file = new(i, volume.Paths[c.Index], node.Modified);
                }
                return true;
            }

            CleanupSuggestion Describe(Match file)
            {
                var c = items[file.Index];
                return new CleanupSuggestion
                {
                    Path = file.Path, Name = Path.GetFileName(file.Path), Size = size,
                    Modified = file.Modified, Letter = volumes[c.Volume].Letter,
                    NodeIndex = c.Index, Category = L10n.T("重复文件", "Duplicates"), Risk = RiskLevel.Medium,
                    Rule = L10n.T("重复文件识别", "Duplicate detection")
                };
            }

            void Emit(DuplicateGroup group)
            {
                var files = group.Files;
                group.Keep = files[0];
                string advice = L10n.IsEnglish ? "Identical to " + group.Keep.Path : "与 " + group.Keep.Path + " 内容完全一致";
                foreach (var file in files) file.Advice = advice;
                group.Savings = size * (files.Count - 1);
                lock (groups) groups.Add(group);
                onVerified?.Invoke(group);
            }

            void Pair(int left, int right, bool sampled)
            {
                if (!Resolve(left, out var a) || !Resolve(right, out var b) ||
                    string.Equals(a.Path, b.Path, StringComparison.Ordinal))
                {
                    meter?.Advance(2d * size + (sampled ? 0 : 2 * SampleBytes), 0, 2);
                    return;
                }
                if (!TryMatchPair(a.Path, b.Path, size, sampled, ct, meter, out var digest)) return;
                ct.ThrowIfCancellationRequested();
                var group = new DuplicateGroup { Size = size, Hash = digest.Hex() };
                int order = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                if (order > 0 || (order == 0 && string.CompareOrdinal(a.Path, b.Path) > 0)) (a, b) = (b, a);
                group.Files.Add(Describe(a));
                group.Files.Add(Describe(b));
                Emit(group);
            }

            if (count == 2 && size > Block)
            {
                Pair(run.Start, run.Start + 1, false);
                return;
            }

            // Only retain paths for the current sample run. Do not allocate
            // lists, hex strings or suggestions for unconfirmed singletons.
            var exact = new Dictionary<Digest256, ExactBucket>();
            void Verify(int index)
            {
                if (!Resolve(index, out var file))
                {
                    meter?.Advance(size, 0, 1);
                    return;
                }
                if (TryDigest(file.Path, size, false, ct, out var hash, meter))
                {
                    lock (exact)
                    {
                        ref var bucket = ref System.Runtime.InteropServices.CollectionsMarshal
                            .GetValueRefOrAddDefault(exact, hash, out bool found);
                        if (!found) bucket.First = file;
                        else
                        {
                            if (bucket.Group == null)
                            {
                                bucket.Group = new DuplicateGroup { Size = size, Hash = hash.Hex() };
                                bucket.Group.Files.Add(Describe(bucket.First));
                            }
                            bucket.Group.Files.Add(Describe(file));
                        }
                    }
                }
            }

            void Publish()
            {
                foreach (var bucket in exact.Values)
                {
                    if (bucket.Group is not { } group) continue;
                    ct.ThrowIfCancellationRequested();
                    var files = group.Files;
                    files.Sort((a, b) =>
                    {
                        int order = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                        return order != 0 ? order : StringComparer.Ordinal.Compare(a.Path, b.Path);
                    });
                    // Overlapping index entries must never inflate reclaimable
                    // space or present one file as its own duplicate.
                    int keep = 1;
                    for (int i = 1; i < files.Count; i++)
                        if (!string.Equals(files[keep - 1].Path, files[i].Path, StringComparison.Ordinal))
                            files[keep++] = files[i];
                    if (keep < files.Count) files.RemoveRange(keep, files.Count - keep);
                    if (keep < 2) continue;
                    Emit(group);
                }
                // A huge, atypical bucket should not force subsequent pairs
                // to clear its entire hash table or keep that storage alive.
                if (exact.Count > 4096) exact = new();
                else exact.Clear();
            }

            if (size <= Block)
            {
                Each(run.Start, run.End, Verify);
                Publish();
                return;
            }

            var samples = new Sample[count];
            Each(0, count, j =>
            {
                int i = run.Start + j;
                if (!Resolve(i, out var file)) meter?.Advance(SampleBytes, 0, 0);
                else if (TryDigest(file.Path, size, true, ct, out var hash, meter))
                    samples[j] = new(hash.A == 0 ? 1UL : hash.A, i);
            });
            ct.ThrowIfCancellationRequested();
            Array.Sort(samples);
            for (int i = 0, end; i < count; i = end)
            {
                ct.ThrowIfCancellationRequested();
                end = i + 1;
                while (end < count && samples[end].Key == samples[i].Key) end++;
                if (samples[i].Key == 0 || end == i + 1)
                {
                    meter?.Advance((double)size * (end - i), 0, end - i);
                    continue;
                }
                if (end == i + 2)
                {
                    Pair(samples[i].Index, samples[i + 1].Index, true);
                    continue;
                }
                if (split && end - i >= 8)
                    Parallel.For(i, end, options, j => Verify(samples[j].Index));
                else
                    for (int j = i; j < end; j++) Verify(samples[j].Index);
                Publish();
            }
        }

        if (total > 0)
        {
            if (first.End - first.Start == total) Process(first);
            else Parallel.ForEach(Runs(), options, Process);
        }
        ct.ThrowIfCancellationRequested();
        groups.Sort((a,b) =>
        {
            int savings = b.Savings.CompareTo(a.Savings);
            return savings != 0 ? savings : StringComparer.OrdinalIgnoreCase.Compare(a.Files[0].Path, b.Files[0].Path);
        });
        ct.ThrowIfCancellationRequested();
        meter?.Report(100);
        return groups;
    }

    internal static bool StillMatches(string path,long size,string hash) =>
        TryDigest(path, size, false, CancellationToken.None, out var digest) &&
        string.Equals(digest.Hex(), hash, StringComparison.Ordinal);

    private static bool TryMatchPair(string a, string b, long size, bool sampled, CancellationToken ct,
        ScanProgress? meter, out Digest256 digest)
    {
        digest = default;
        int block = ReadBlock(size);
        double remaining = 2d * size + (sampled ? 0 : 2 * SampleBytes);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(2 * block);
        try
        {
            using var left = File.OpenHandle(LongPaths.Normalize(a), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var right = File.OpenHandle(LongPaths.Normalize(b), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (RandomAccess.GetLength(left) != size || RandomAccess.GetLength(right) != size) return false;

            bool EqualAt(long position, int count)
            {
                ReadAt(left, buffer.AsSpan(0, count), position, ct);
                ReadAt(right, buffer.AsSpan(block, count), position, ct);
                remaining -= 2 * count;
                meter?.Advance(2 * count, 2 * count, 0);
                return buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(block, count));
            }

            const int piece = 4096;
            if (!sampled && (!EqualAt(0, piece) || !EqualAt((size - piece) / 2, piece) || !EqualAt(size - piece, piece)))
                return false;

            // Each byte must match on both open handles before it enters the shared digest.
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long pos = 0; pos < size;)
            {
                int n = (int)Math.Min(size - pos, block);
                if (!EqualAt(pos, n)) return false;
                sha.AppendData(buffer, 0, n);
                pos += n;
            }
            Span<byte> hash = stackalloc byte[32];
            sha.GetHashAndReset(hash);
            digest = Digest256.Read(hash);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            if (!ct.IsCancellationRequested) meter?.Advance(remaining, 0, 2);
        }
    }

    private static void ReadAt(Microsoft.Win32.SafeHandles.SafeFileHandle file, Span<byte> target, long position,
        CancellationToken ct)
    {
        while (!target.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int n = RandomAccess.Read(file, target, position);
            if (n == 0) throw new EndOfStreamException();
            position += n;
            target = target[n..];
        }
    }

    private static bool TryDigest(string path, long size, bool sample, CancellationToken ct, out Digest256 digest,
        ScanProgress? meter = null)
    {
        digest = default;
        int block = sample ? Block : ReadBlock(size);
        long remaining = sample ? SampleBytes : size;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(block);
        try
        {
            using var file = File.OpenHandle(LongPaths.Normalize(path), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, sample ? FileOptions.RandomAccess : FileOptions.SequentialScan);
            if (size <= 0 || RandomAccess.GetLength(file) != size) return false;
            Span<byte> hash = stackalloc byte[32];
            if (sample)
            {
                const int piece = 4096;
                ReadAt(file, buffer.AsSpan(0, piece), 0, ct);
                ReadAt(file, buffer.AsSpan(piece, piece), (size - piece) / 2, ct);
                ReadAt(file, buffer.AsSpan(2 * piece, piece), size - piece, ct);
                SHA256.HashData(buffer.AsSpan(0, SampleBytes), hash);
                remaining = 0;
                meter?.Advance(SampleBytes, SampleBytes, 0);
            }
            else if (size <= Block)
            {
                ReadAt(file, buffer.AsSpan(0, (int)size), 0, ct);
                SHA256.HashData(buffer.AsSpan(0, (int)size), hash);
                remaining = 0;
                meter?.Advance(size, (int)size, 0);
            }
            else
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long pos = 0; pos < size;)
                {
                    int n = (int)Math.Min(size - pos, block);
                    ReadAt(file, buffer.AsSpan(0, n), pos, ct);
                    sha.AppendData(buffer, 0, n);
                    remaining -= n;
                    meter?.Advance(n, n, 0);
                    pos += n;
                }
                sha.GetHashAndReset(hash);
            }
            digest = Digest256.Read(hash);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            if (!ct.IsCancellationRequested) meter?.Advance(remaining, 0, sample ? 0 : 1);
        }
    }
}
