using Microsoft.Win32;

namespace DiskAtlas.Core.Insights;

/// <summary>One installed-program record from the registry.</summary>
public sealed class InstalledAppInfo
{
    public string DisplayName = string.Empty;

    public string InstallLocation = string.Empty;

    public string Publisher = string.Empty;

    public string DisplayIcon = string.Empty;

    public string RegistryPath = string.Empty;
}

/// <summary>A directory suspected to be an uninstall leftover.</summary>
public sealed class OrphanCandidate
{
    public string Path = string.Empty;

    /// <summary>High / medium / low; rules live in OrphanDetector.</summary>
    public string Confidence = "低";

    public List<string> Evidence { get; } = new();

    public DateTime LastModified = DateTime.MinValue;

    public string ClosestApp = string.Empty;
}

public sealed class OrphanScanResult
{
    public List<OrphanCandidate> Candidates { get; } = new();

    public int InstalledAppsScanned;

    public int CandidateDirectoriesScanned;

    public bool Truncated;

    public string Note = string.Empty;
}

/// <summary>
/// Matches first-level folders under common install roots against registry Uninstall entries and
/// Start Menu shortcuts; old unmatched folders become candidates. Read-only, at most 500 candidates.
/// </summary>
public static class OrphanDetector
{
    public const int MaxCandidates = 500;

    /// <summary>Minimum folder age before it is reported.</summary>
    public const int MinAgeDays = 90;

    private static readonly (RegistryHive Hive, string SubKey)[] UninstallKeys =
    {
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    };

    public static OrphanScanResult Scan(
        IndexEngine engine,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        int maxCandidates = MaxCandidates)
    {
        var result = new OrphanScanResult();
        maxCandidates = maxCandidates <= 0 ? MaxCandidates : maxCandidates;

        var apps = ReadInstalledApps(result);
        result.InstalledAppsScanned = apps.Count;

        var roots = CandidateRoots();
        var candidates = CollectCandidateDirectories(engine, roots, result, ct);
        result.CandidateDirectoriesScanned = candidates.Count;

        if (candidates.Count == 0)
        {
            result.Note = L10n.T("索引里没有找到 Program Files / ProgramData / 用户 AppData 下的一级目录（索引可能未建立或受限模式）", "No top-level folders were found in Program Files, ProgramData or AppData. The index may be missing or restricted.");
            return result;
        }

        var startMenuNames = ReadStartMenuNames(result);

        var appNames = apps
            .Select(app => new NormalizedApp(app, NormalizeName(app.DisplayName), InstallerDirectoryName(app)))
            .ToList();

        var now = DateTime.Now;
        var normalizedRoots = roots.Select(NormalizePath).ToList();

        int processed = 0;
        foreach (var (path, modified) in candidates)
        {
            if (++processed % 32 == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((double)processed / candidates.Count);
            }

            string normalizedPath = NormalizePath(path);
            string directoryName = VolumeIndex.NameOf(path);
            string normalizedName = NormalizeName(directoryName);
            if (normalizedName.Length < 3)
            {
                continue;
            }

            var match = MatchInstalledApp(apps, appNames, normalizedPath, normalizedName);
            if (match is not null)
            {
                continue;   // Installed program's location
            }

            double ageDays = (now - modified).TotalDays;
            if (ageDays < MinAgeDays)
            {
                continue;
            }

            bool hasShortcut = HasRelatedShortcut(startMenuNames, normalizedName);
            var candidate = new OrphanCandidate
            {
                Path = path,
                LastModified = modified,
                ClosestApp = string.Empty,
            };

            candidate.Evidence.Add((L10n.IsEnglish ? $"No matching uninstall entry among {apps.Count} installed apps" : $"未在注册表卸载列表中找到匹配项（已扫描 {apps.Count} 个已安装程序）"));
            if (hasShortcut)
            {
                candidate.Evidence.Add(L10n.T("开始菜单里有名称相近的快捷方式（可能是免安装/绿色软件，也可能是残留）", "Similar Start menu shortcut found. It could belong to a portable app or be a leftover."));
            }
            else
            {
                candidate.Evidence.Add(L10n.T("开始菜单里没有名称相近的快捷方式", "No similar Start menu shortcut"));
            }
            candidate.Evidence.Add((L10n.IsEnglish ? $"Folder last modified {modified:yyyy-MM-dd} ({(int)ageDays} days ago)" : $"目录最后修改于 {modified:yyyy-MM-dd}（{(int)ageDays} 天前）"));
            if (normalizedRoots.Any(root => normalizedPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
            {
                candidate.Evidence.Add(L10n.T("目录位于常见的程序安装根目录下", "Folder is under a common installation directory"));
            }

            if (!hasShortcut && ageDays > 365)
            {
                candidate.Confidence = "高";
            }
            else if (!hasShortcut || ageDays <= 180)
            {
                candidate.Confidence = "中";
            }
            else
            {
                candidate.Confidence = "低";
            }

            result.Candidates.Add(candidate);
            if (result.Candidates.Count >= maxCandidates)
            {
                result.Truncated = true;
                break;
            }
        }

        progress?.Report(1);
        result.Candidates.Sort((a, b) =>
        {
            int byConfidence = ConfidenceRank(b.Confidence).CompareTo(ConfidenceRank(a.Confidence));
            return byConfidence != 0 ? byConfidence : a.LastModified.CompareTo(b.LastModified);
        });

        return result;
    }


    private static List<string> CandidateRoots()
    {
        var roots = new List<string>(5);
        void Add(Environment.SpecialFolder folder)
        {
            try
            {
                string path = Environment.GetFolderPath(folder);
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    roots.Add(NormalizePath(path));
                }
            }
            catch
            {
            }
        }

        Add(Environment.SpecialFolder.ProgramFiles);
        Add(Environment.SpecialFolder.ProgramFilesX86);
        Add(Environment.SpecialFolder.CommonApplicationData);
        Add(Environment.SpecialFolder.LocalApplicationData);
        Add(Environment.SpecialFolder.ApplicationData);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>First-level subdirectories under the candidate roots, with their mtime.</summary>
    private static List<(string Path, DateTime Modified)> CollectCandidateDirectories(
        IndexEngine engine, List<string> roots, OrphanScanResult result, CancellationToken ct)
    {
        var candidates = new List<(string, DateTime)>(512);
        if (roots.Count == 0)
        {
            return candidates;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var nodes = volume.Nodes;
            for (int i = 0; i < nodes.Count; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var node = nodes[i];
                if (node.Frn == 0 || !node.IsDirectory)
                {
                    continue;
                }

                string path = volume.GetPath(i);
                if (path.Length < 4)
                {
                    continue;
                }

                string? root = null;
                foreach (string candidateRoot in roots)
                {
                    if (path.Length > candidateRoot.Length + 1 &&
                        path.StartsWith(candidateRoot, StringComparison.OrdinalIgnoreCase) &&
                        path[candidateRoot.Length] == '\\' &&
                        path.AsSpan(candidateRoot.Length + 1).IndexOf('\\') < 0)
                    {
                        root = candidateRoot;
                        break;
                    }
                }

                if (root is null || !seen.Add(path))
                {
                    continue;
                }

                DateTime modified = node.ModifiedUtc.ToLocalTime();
                candidates.Add((path, modified));
            }
        }

        return candidates;
    }


    private static List<InstalledAppInfo> ReadInstalledApps(OrphanScanResult result)
    {
        var apps = new List<InstalledAppInfo>(512);
        foreach (var (hive, subKey) in UninstallKeys)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = root.OpenSubKey(subKey);
                if (key is null)
                {
                    continue;
                }

                foreach (string name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = key.OpenSubKey(name);
                        if (entry is null)
                        {
                            continue;
                        }

                        string displayName = entry.GetValue("DisplayName") as string ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            continue;   // No display name, not install evidence
                        }

                        apps.Add(new InstalledAppInfo
                        {
                            DisplayName = displayName.Trim(),
                            InstallLocation = (entry.GetValue("InstallLocation") as string ?? string.Empty).Trim(),
                            Publisher = (entry.GetValue("Publisher") as string ?? string.Empty).Trim(),
                            DisplayIcon = (entry.GetValue("DisplayIcon") as string ?? string.Empty).Trim(),
                            RegistryPath = $"{hive}\\{subKey}\\{name}",
                        });
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                result.Note = AppendNote(result.Note, (L10n.IsEnglish ? $"Could not read registry key {hive}\\{subKey}: {ex.Message}" : $"读取注册表 {hive}\\{subKey} 失败：{ex.Message}"));
            }
        }

        return apps;
    }

    private static HashSet<string> ReadStartMenuNames(OrphanScanResult result)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>(2);
        try
        {
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
            if (!string.IsNullOrEmpty(common))
            {
                folders.Add(Path.Combine(common, "Programs"));
            }

            string user = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
            if (!string.IsNullOrEmpty(user))
            {
                folders.Add(Path.Combine(user, "Programs"));
            }
        }
        catch
        {
        }

        foreach (string folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories).Take(20000))
                {
                    names.Add(Path.GetFileNameWithoutExtension(file));
                }
            }
            catch (Exception ex)
            {
                result.Note = AppendNote(result.Note, L10n.T("枚举开始菜单快捷方式失败：", "Could not list Start menu shortcuts: ") + ex.Message);
            }
        }

        return names;
    }


    private readonly struct NormalizedApp
    {
        public readonly InstalledAppInfo App;
        public readonly string DisplayName;
        public readonly string InstallDirectoryName;

        public NormalizedApp(InstalledAppInfo app, string displayName, string installDirectoryName)
        {
            App = app;
            DisplayName = displayName;
            InstallDirectoryName = installDirectoryName;
        }
    }

    private static string InstallerDirectoryName(InstalledAppInfo app)
    {
        if (string.IsNullOrWhiteSpace(app.InstallLocation))
        {
            return string.Empty;
        }

        try
        {
            string trimmed = app.InstallLocation.TrimEnd('\\', '/');
            return NormalizeName(Path.GetFileName(trimmed));
        }
        catch
        {
            return string.Empty;
        }
    }
    private static InstalledAppInfo? MatchInstalledApp(
        List<InstalledAppInfo> apps, List<NormalizedApp> normalized, string normalizedPath, string normalizedName)
    {
        string candidatePath = normalizedPath.TrimEnd('\\');
        for (int i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            if (app.InstallLocation.Length > 0)
            {
                string installPath = NormalizePath(app.InstallLocation).TrimEnd('\\');
                if (installPath.Length > 3 &&
                    (installPath.Equals(candidatePath, StringComparison.OrdinalIgnoreCase) ||
                     installPath.StartsWith(candidatePath + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return app;
                }
            }

            if (app.DisplayIcon.Length > 0)
            {
                string iconPath = NormalizePath(app.DisplayIcon);
                if (iconPath.StartsWith(candidatePath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return app;
                }
            }

            var normalizedApp = normalized[i];
            if (NameMatch(normalizedName, normalizedApp.DisplayName) ||
                NameMatch(normalizedName, normalizedApp.InstallDirectoryName))
            {
                return app;
            }
        }

        return null;
    }

    /// <summary>Equal, mutually contained (length 4+), or edit distance 2 or less.</summary>
    private static bool NameMatch(string candidate, string appName)
    {
        if (candidate.Length < 3 || appName.Length < 3)
        {
            return false;
        }

        if (candidate.Equals(appName, StringComparison.Ordinal))
        {
            return true;
        }

        if ((candidate.Length >= 4 && appName.Contains(candidate, StringComparison.Ordinal)) ||
            (appName.Length >= 4 && candidate.Contains(appName, StringComparison.Ordinal)))
        {
            return true;
        }

        return Math.Abs(candidate.Length - appName.Length) <= 2 &&
               candidate.Length >= 4 &&
               candidate[0] == appName[0] &&
               LevenshteinAtMost(candidate, appName, 2);
    }

    private static bool HasRelatedShortcut(HashSet<string> shortcutNames, string normalizedCandidate)
    {
        if (shortcutNames.Count == 0 || normalizedCandidate.Length < 3)
        {
            return false;
        }

        foreach (string shortcut in shortcutNames)
        {
            string normalizedShortcut = NormalizeName(shortcut);
            if (normalizedShortcut.Length < 3)
            {
                continue;
            }

            if (normalizedShortcut.Contains(normalizedCandidate, StringComparison.Ordinal) ||
                normalizedCandidate.Contains(normalizedShortcut, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LevenshteinAtMost(string a, string b, int maxDistance)
    {
        if (Math.Abs(a.Length - b.Length) > maxDistance)
        {
            return false;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            int rowMin = current[0];
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(previous[j] + 1, current[j - 1] + 1),
                    previous[j - 1] + cost);
                rowMin = Math.Min(rowMin, current[j]);
            }

            if (rowMin > maxDistance)
            {
                return false;
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length] <= maxDistance;
    }


    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return PathUtil.Normalize(value);
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        string value = builder.ToString();
        foreach (string suffix in new[] { "incorporated", "corporation", "company", "limited", "software", "inc", "ltd", "llc", "corp", "gmbh", "studio", "technologies" })
        {
            if (value.Length > suffix.Length + 2 && value.EndsWith(suffix, StringComparison.Ordinal))
            {
                value = value[..^suffix.Length];
            }
        }

        return value;
    }

    private static int ConfidenceRank(string confidence) => confidence switch
    {
        "高" => 3,
        "中" => 2,
        _ => 1,
    };

    private static string AppendNote(string note, string line) =>
        note.Length == 0 ? line : note + L10n.T("；", "; ") + line;
}
