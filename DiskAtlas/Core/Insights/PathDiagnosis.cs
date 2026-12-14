using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>How a path relates to the index.</summary>
public enum DiagnosisStatus
{
    Indexed = 0,

    Excluded = 1,

    /// <summary>On disk but not in the index.</summary>
    NotScanned = 2,

    PermissionOrError = 3,

    NotExist = 4,
}

public sealed class DiagnosisResult
{
    public string Path = string.Empty;

    public bool ExistsOnDisk;

    public bool InIndex;

    public bool VolumeIndexed;

    public string VolumeMode = string.Empty;

    public string MatchedExclusionRule = string.Empty;

    public bool InIgnoreList;

    public bool InManualDir;

    public DiagnosisStatus Status;

    public string Message = string.Empty;

    public List<string> Suggestions { get; } = new();
}

/// <summary>
/// Explains why a path is not searchable; read-only and never scans the disk.
/// Checks run in order: permission, exclusions, ignore list, then index state.
/// </summary>
public static class PathDiagnosis
{
    public static DiagnosisResult Diagnose(IndexEngine engine, AppConfig config, string path)
    {
        var result = new DiagnosisResult();

        string normalized = NormalizeTarget(path);
        result.Path = normalized;
        if (normalized.Length == 0)
        {
            result.Status = DiagnosisStatus.NotExist;
            result.Message = L10n.T("路径为空", "Path is empty");
            result.Suggestions.Add(L10n.T("输入一个完整的绝对路径，例如 D:\\项目\\文件.txt", "Enter a full path, such as D:\\Projects\\notes.txt"));
            return result;
        }

        if (normalized.Length < 3 || normalized[1] != ':' || !char.IsLetter(normalized[0]))
        {
            result.Status = DiagnosisStatus.NotExist;
            result.VolumeMode = L10n.T("未知（不是本机盘符路径）", "Unknown (not a local drive path)");
            result.Message = (L10n.IsEnglish ? $"Not an absolute local path: {normalized}" : $"不是本机绝对路径：{normalized}");
            result.Suggestions.Add(L10n.T("DiskAtlas 只索引本地固定卷；网络路径/相对路径不在诊断范围内", "Diagnostics cover fixed local drives, not network or relative paths."));
            return result;
        }

        char letter = char.ToUpperInvariant(normalized[0]);
        uint attributes = Native.Win32.GetFileAttributes(LongPaths.Normalize(normalized));
        uint error = attributes == 0xFFFFFFFF ? Native.Win32.LastError : 0;
        bool permissionDenied = error == Native.Win32.ERROR_ACCESS_DENIED;
        result.ExistsOnDisk = attributes != 0xFFFFFFFF;

        // GetFileAttributes can succeed without read access; probe the ACL through CreateFile.
        if (result.ExistsOnDisk &&
            !HasReadAttributesAccess(normalized, (attributes & 0x0010) != 0, out uint probeError))
        {
            permissionDenied = probeError == Native.Win32.ERROR_ACCESS_DENIED;
        }

        var volume = engine.GetVolume(letter);
        result.VolumeIndexed = volume is not null && volume.Count > 0;
        result.VolumeMode = volume is null
            ? (L10n.IsEnglish ? $"Drive {letter}: is not indexed" : $"卷 {letter}: 未建立索引")
            : volume.FileSystem == "SCAN"
                ? L10n.T("目录扫描索引（受限模式）", "Folder scan (restricted mode)")
                : L10n.T("MFT/USN 完整索引", "Full MFT/USN index");

        result.MatchedExclusionRule = FindMatchingEntry(config?.ExcludedDirectories, normalized);
        result.InIgnoreList = FindMatchingEntry(config?.IgnorePaths, normalized).Length > 0;
        result.InManualDir = FindMatchingEntry(config?.IncludeDirectories, normalized).Length > 0;

        bool inIndex = false;
        bool indexedIsDirectory = false;
        if (volume is not null)
        {
            inIndex = TryFindInIndex(volume, normalized, out indexedIsDirectory);
        }
        result.InIndex = inIndex;

        if (permissionDenied)
        {
            result.Status = DiagnosisStatus.PermissionOrError;
            result.Message = (L10n.IsEnglish ? $"Access denied: {normalized}" : $"没有权限访问：{normalized}（系统拒绝读取该路径）");
            result.Suggestions.Add(L10n.T("以管理员身份运行 DiskAtlas 后再诊断/索引", "Run DiskAtlas as administrator and try again."));
            return result;
        }

        if (result.MatchedExclusionRule.Length > 0)
        {
            result.Status = DiagnosisStatus.Excluded;
            result.Message = (L10n.IsEnglish ? $"Exclusion rule matched: {result.MatchedExclusionRule}" : $"该路径命中排除规则：{result.MatchedExclusionRule}");
            if (inIndex)
            {
                result.Message += L10n.T("；索引里仍有旧记录（排除规则重建索引后才完全生效）", ". Old entries remain until the index is rebuilt.");
            }

            result.Suggestions.Add((L10n.IsEnglish ? $"Remove this entry from Settings → Excluded folders: {result.MatchedExclusionRule}" : $"从「索引与设置 → 排除目录」里移除：{result.MatchedExclusionRule}"));
            result.Suggestions.Add(L10n.T("或在「索引与设置」点「重建索引」让排除规则立即生效", "Or rebuild the index in Settings to apply exclusions now."));
            return result;
        }

        if (result.InIgnoreList)
        {
            result.Status = DiagnosisStatus.Excluded;
            result.Message = L10n.T("该路径在全局忽略列表里：检索、清理与洞察都会跳过它", "Ignored globally: search, cleanup and insights skip this path.");
            result.Suggestions.Add(L10n.T("从「索引与设置 → 忽略路径」里移除对应前缀", "Remove the matching prefix in Settings → Ignored paths."));
            return result;
        }

        if (!result.VolumeIndexed)
        {
            if (!result.ExistsOnDisk)
            {
                result.Status = DiagnosisStatus.NotExist;
                result.Message = (L10n.IsEnglish ? $"Path missing and drive {letter}: not indexed: {normalized}" : $"磁盘上不存在该路径，且卷 {letter}: 未建立索引：{normalized}");
                result.Suggestions.Add(L10n.T("检查路径拼写；若卷是移动硬盘/网络盘，请先接入并索引", "Check the spelling and make sure the drive is connected and indexed."));
                return result;
            }

            result.Status = DiagnosisStatus.NotScanned;
            result.Message = (L10n.IsEnglish ? $"Drive {letter}: is not indexed, so search cannot find this path." : $"卷 {letter}: 尚未建立索引，因此这个路径搜不到");
            result.Suggestions.Add(L10n.T("以管理员身份运行 DiskAtlas 以启用 MFT/USN 全盘索引", "Run DiskAtlas as administrator to enable MFT/USN indexing."));
            result.Suggestions.Add(L10n.T("或把所在目录加入「手动索引目录」后重建索引", "Or add the folder to manual indexing and rebuild."));
            return result;
        }

        if (inIndex)
        {
            result.Status = DiagnosisStatus.Indexed;
            result.Message = indexedIsDirectory
                ? (L10n.IsEnglish ? $"Indexed folder: {normalized}" : $"目录已在索引中：{normalized}")
                : (L10n.IsEnglish ? $"Indexed file: {normalized}" : $"文件已在索引中：{normalized}");
            if (!result.ExistsOnDisk)
            {
                result.Message += L10n.T("（但磁盘上已不存在——索引可能过期，等增量同步或重建索引）", " (missing from disk; wait for sync or rebuild the index)");
                result.Suggestions.Add(L10n.T("在「索引与设置」点「重建索引」，或稍等 USN 增量同步", "Rebuild the index in Settings or wait for USN sync."));
            }

            return result;
        }

        if (!result.ExistsOnDisk)
        {
            result.Status = DiagnosisStatus.NotExist;
            result.Message = (L10n.IsEnglish ? $"Path not found on disk: {normalized}" : $"磁盘上不存在该路径：{normalized}");
            result.Suggestions.Add(L10n.T("检查路径拼写（是否已被删除/改名/移动）", "Check the spelling or whether the file was deleted, renamed or moved."));
            result.Suggestions.Add(L10n.T("若文件确实存在，可能在索引建立之后才创建：等 USN 增量同步或重建索引", "For recent files, wait for USN sync or rebuild the index."));
            return result;
        }

        result.Status = DiagnosisStatus.NotScanned;
        result.Message = (L10n.IsEnglish ? $"On disk but not indexed: {normalized}" : $"磁盘上有这个路径，但索引里没有：{normalized}");
        if (result.InManualDir)
        {
            result.Message += L10n.T("（它在手动索引目录里，可能尚未扫描）", " (manual indexing may not have reached this folder yet)");
        }

        result.Suggestions.Add(L10n.T("在「索引与设置」点「重建索引」", "Rebuild the index in Settings."));
        result.Suggestions.Add(L10n.T("或把所在目录加入「手动索引目录」/移除排除规则后重建", "Alternatively, add the folder to manual indexing or remove the exclusion, then rebuild."));
        if (config is not null && !result.InManualDir && config.IncludeDirectories.Count == 0)
        {
            result.Suggestions.Add(L10n.T("若该目录不在系统盘，请在设置里加入「手动索引目录」", "For non-system drives, add the folder to manual indexing in Settings."));
        }

        return result;
    }

    /// <summary>CreateFile(FILE_READ_ATTRIBUTES) applies ACL checks, unlike GetFileAttributes.</summary>
    private static bool HasReadAttributesAccess(string path, bool isDirectory, out uint error)
    {
        error = 0;
        try
        {
            using var handle = Native.Win32.CreateFile(
                LongPaths.Normalize(path),
                Native.Win32.FILE_READ_ATTRIBUTES,
                Native.Win32.FILE_SHARE_READ | Native.Win32.FILE_SHARE_WRITE | Native.Win32.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Native.Win32.OPEN_EXISTING,
                isDirectory ? 0x02000000u : 0u,   // FILE_FLAG_BACKUP_SEMANTICS: required for directories
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                error = Native.Win32.LastError;
                return false;
            }

            return true;
        }
        catch
        {
            return true;   // Probe failure alone is not a permission verdict.
        }
    }
    private static string NormalizeTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return PathUtil.Normalize(value);
    }

    private static string FindMatchingEntry(List<string>? entries, string target)
    {
        if (entries is null)
        {
            return string.Empty;
        }

        foreach (string raw in entries)
        {
            string entry = PathUtil.Normalize(raw);
            if (entry.Length == 0)
            {
                continue;
            }

            if (IsSameOrInside(target, entry))
            {
                return raw;
            }
        }

        return string.Empty;
    }

    /// <summary>Prefix match on separator boundaries; a root like "D:\" matches by prefix.</summary>
    private static bool IsSameOrInside(string path, string root)
    {
        if (root.EndsWith('\\'))
        {
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.Length > root.Length &&
               path[root.Length] == '\\' &&
               path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Directories compare GetPath; files compare directory plus name to avoid path allocation.</summary>
    private static bool TryFindInIndex(VolumeIndex volume, string target, out bool isDirectory)
    {
        isDirectory = false;

        // Volume roots have no node of their own.
        if (target.Length == 3 && target[1] == ':' && volume.Count > 0)
        {
            isDirectory = true;
            return true;
        }

        var nodes = volume.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (!nodes[i].IsDirectory)
            {
                continue;
            }

            if (string.Equals(volume.GetPath(i), target, StringComparison.OrdinalIgnoreCase))
            {
                isDirectory = true;
                return true;
            }
        }

        int slash = target.LastIndexOf('\\');
        if (slash <= 0)
        {
            return false;
        }

        string directory = target[..slash];
        string name = target[(slash + 1)..];
        if (name.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].IsDirectory)
            {
                continue;
            }

            if (string.Equals(volume.GetName(i), name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(volume.GetDirectory(i), directory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
