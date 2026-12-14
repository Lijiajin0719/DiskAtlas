using System.Buffers.Binary;
using System.Text;
using DiskAtlas.Infra;

namespace DiskAtlas.Core;

public sealed class RestoreResult
{
    public List<string> Restored { get; } = new();

    public List<(string Path, string Reason)> Failed { get; } = new();

    public List<(string Path, string Reason)> Skipped { get; } = new();
}

/// <summary>Parsed $I metadata for one Recycle Bin entry.</summary>
public sealed class RecycleEntryInfo
{
    public string IFilePath = string.Empty;

    /// <summary>Matching $R payload (the actual content).</summary>
    public string RFilePath = string.Empty;

    public string OriginalPath = string.Empty;

    public long Size;

    public DateTime DeletedAtUtc;

    public string Sid = string.Empty;
}

/// <summary>Restores manifest paths from $Recycle.Bin $I records, rejecting candidates outside the match window.</summary>
public static class RecycleRestorer
{
    /// <summary>Marker line that starts the path list.</summary>
    public const string DeletedSectionMarker = "已删除项目：";

    /// <summary>Max gap between $I delete time and manifest time.</summary>
    public static readonly TimeSpan MatchWindow = TimeSpan.FromHours(24);

    public static List<string> ReadManifestPaths(string manifestPath)
    {
        var paths = new List<string>();
        string[] lines;
        try
        {
            lines = File.ReadAllLines(manifestPath, Encoding.UTF8);
        }
        catch
        {
            return paths;
        }

        int marker = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith(DeletedSectionMarker, StringComparison.Ordinal))
            {
                marker = i;
                break;
            }
        }

        if (marker >= 0)
        {
            for (int i = marker + 1; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith("操作日志：", StringComparison.Ordinal))
                {
                    break;
                }

                paths.Add(line);
            }

            return paths;
        }

        // No marker (hand-written manifest): take every absolute-path line.
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length >= 3 && (line[1] == ':' || line.StartsWith(@"\\", StringComparison.Ordinal)))
            {
                paths.Add(line);
            }
        }

        return paths;
    }

    /// <summary>Reads the manifest's local timestamp header; null when absent.</summary>
    public static DateTime? ReadManifestTime(string manifestPath)
    {
        try
        {
            foreach (string raw in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (!line.StartsWith("时间：", StringComparison.Ordinal))
                {
                    continue;
                }

                string text = line["时间：".Length..].Trim();
                if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeLocal, out var parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Unreadable manifest: no time constraint.
        }

        return null;
    }

    public static RestoreResult Restore(
        string manifestPath,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? recycleRoots = null)
    {
        var result = new RestoreResult();

        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            result.Failed.Add((manifestPath ?? string.Empty, L10n.T("清单文件不存在", "The manifest file is missing.")));
            return result;
        }

        var paths = ReadManifestPaths(manifestPath);
        if (paths.Count == 0)
        {
            result.Failed.Add((manifestPath, L10n.T("清单里没有可还原的项目（可能不是 DiskAtlas 删除清单）",
                "No restorable items found. This may not be a DiskAtlas deletion manifest.")));
            return result;
        }

        DateTime? manifestTime = ReadManifestTime(manifestPath);
        List<RecycleEntryInfo> entries;
        try
        {
            entries = EnumerateEntries(ResolveRecycleRoots(paths, recycleRoots));
        }
        catch (Exception ex)
        {
            result.Failed.Add((manifestPath, L10n.T("枚举回收站失败：", "Could not list Recycle Bin items: ") + ex.Message));
            return result;
        }

        var byPath = new Dictionary<string, List<RecycleEntryInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry.OriginalPath.Length < 3 || entry.OriginalPath[1] != ':')
            {
                continue;   // Network path or odd record: cannot be moved back
            }

            if (!byPath.TryGetValue(entry.OriginalPath, out var list))
            {
                list = new List<RecycleEntryInfo>(1);
                byPath[entry.OriginalPath] = list;
            }

            list.Add(entry);
        }

        int total = paths.Count;
        for (int i = 0; i < paths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string original = PathUtil.Normalize(paths[i].Trim('"', ' '));
            progress?.Report((i + 1, total));

            if (original.Length < 3 || original[1] != ':')
            {
                result.Failed.Add((original, L10n.T("不是本机绝对路径，无法自动还原", "Automatic restore requires an absolute local path.")));
                continue;
            }

            if (File.Exists(original) || Directory.Exists(original))
            {
                result.Skipped.Add((original, L10n.T("目标位置已存在（可能已还原过），未覆盖",
                    "The destination already exists. Nothing was overwritten.")));
                continue;
            }

            if (!byPath.TryGetValue(original, out var candidates) || candidates.Count == 0)
            {
                result.Skipped.Add((original, L10n.T("回收站里找不到该文件的记录（可能已被清空、属于其它用户）",
                    "No matching Recycle Bin entry. The bin may have been emptied or the file may belong to another user.")));
                continue;
            }

            var chosen = ChooseCandidate(candidates, manifestTime);
            if (chosen is null)
            {
                result.Failed.Add((original, L10n.T("回收站记录无法解析", "Could not read the Recycle Bin record.")));
                continue;
            }

            if (manifestTime.HasValue &&
                chosen.DeletedAtUtc != DateTime.MinValue &&
                (chosen.DeletedAtUtc - manifestTime.Value.ToUniversalTime()).Duration() > MatchWindow)
            {
                result.Skipped.Add((original,
                    L10n.IsEnglish
                        ? $"Skipped: the Recycle Bin time ({chosen.DeletedAtUtc.ToLocalTime():MM-dd HH:mm}) differs from the manifest by over {MatchWindow.TotalHours:0} hours. This may be a different file."
                        : $"回收站里同名文件的删除时间（{chosen.DeletedAtUtc.ToLocalTime():MM-dd HH:mm}）" +
                    $"与清单时间相差超过 {MatchWindow.TotalHours:0} 小时，可能不是同一次删除，保守跳过"));
                continue;
            }

            if (!File.Exists(chosen.RFilePath) && !Directory.Exists(chosen.RFilePath))
            {
                result.Failed.Add((original, L10n.T("回收站数据文件（$R）已丢失，无法还原",
                    "The Recycle Bin data file ($R) is missing. Restore is unavailable.")));
                continue;
            }

            try
            {
                string? directory = Path.GetDirectoryName(original);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (Directory.Exists(chosen.RFilePath))
                {
                    Directory.Move(LongPaths.Normalize(chosen.RFilePath), LongPaths.Normalize(original));
                }
                else
                {
                    File.Move(LongPaths.Normalize(chosen.RFilePath), LongPaths.Normalize(original));
                }

                try
                {
                    File.Delete(chosen.IFilePath);
                }
                catch (Exception ex)
                {
                    // Content is back; a leftover $I is only logged.
                    Log.Current.Warn("删除回收站 $I 元数据失败：" + ex.Message);
                }

                result.Restored.Add(original);
            }
            catch (Exception ex)
            {
                result.Failed.Add((original, L10n.T("还原失败：", "Restore failed: ") + ex.Message));
            }
        }

        progress?.Report((total, total));
        return result;
    }

    /// <summary>Enumerates $I records; a root is either a $Recycle.Bin or a single SID directory.</summary>
    public static List<RecycleEntryInfo> EnumerateEntries(IEnumerable<string> recycleRoots)
    {
        var entries = new List<RecycleEntryInfo>();
        foreach (string root in recycleRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            // Root is itself a SID directory (synthetic bin in tests).
            bool direct = false;
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "$I*"))
                {
                    direct = true;
                    var entry = ReadEntry(file, Path.GetFileName(root));
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }
            }
            catch
            {
            }

            if (direct)
            {
                continue;
            }

            // $Recycle.Bin root with one subdirectory per SID.
            try
            {
                foreach (string sidDirectory in Directory.EnumerateDirectories(root))
                {
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(sidDirectory, "$I*"))
                        {
                            var entry = ReadEntry(file, Path.GetFileName(sidDirectory));
                            if (entry is not null)
                            {
                                entries.Add(entry);
                            }
                        }
                    }
                    catch
                    {
                        // Another user's SID directory is unreadable: skip.
                    }
                }
            }
            catch
            {
            }
        }

        return entries;
    }

    private static RecycleEntryInfo? ReadEntry(string iFilePath, string sid)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(iFilePath);
            if (bytes.Length < 28)
            {
                return null;
            }

            var entry = new RecycleEntryInfo
            {
                IFilePath = iFilePath,
                Sid = sid,
                Size = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)),
            };

            long version = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            long deletedFileTime = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16));
            try
            {
                entry.DeletedAtUtc = DateTime.FromFileTimeUtc(deletedFileTime);
            }
            catch
            {
                entry.DeletedAtUtc = DateTime.MinValue;
            }

            string original;
            if (version == 2)
            {
                int nameLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24));
                int maxChars = (bytes.Length - 28) / 2;
                int chars = Math.Clamp(nameLength, 0, Math.Max(0, maxChars));
                original = Encoding.Unicode.GetString(bytes, 28, chars * 2);
            }
            else
            {
                // v1: path at offset 24 as fixed 260 UTF-16 chars, no int32 nameLength; parsing it as v2 drops two characters.
                int maxChars = Math.Min(260, (bytes.Length - 24) / 2);
                original = maxChars <= 0 ? string.Empty : Encoding.Unicode.GetString(bytes, 24, maxChars * 2);
            }

            entry.OriginalPath = PathUtil.Normalize(original.TrimEnd('\0'));
            string name = Path.GetFileName(iFilePath);
            string? directory = Path.GetDirectoryName(iFilePath);
            if (name.Length > 2 && directory is not null)
            {
                entry.RFilePath = Path.Combine(directory, "$R" + name[2..]);
            }

            return entry.OriginalPath.Length == 0 ? null : entry;
        }
        catch
        {
            return null;
        }
    }

    private static RecycleEntryInfo? ChooseCandidate(List<RecycleEntryInfo> candidates, DateTime? manifestTime)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!manifestTime.HasValue)
        {
            return candidates.OrderByDescending(c => c.DeletedAtUtc).First();
        }

        DateTime target = manifestTime.Value.ToUniversalTime();
        return candidates.OrderBy(c => (c.DeletedAtUtc - target).Duration()).First();
    }

    private static IEnumerable<string> ResolveRecycleRoots(
        List<string> manifestPaths, IEnumerable<string>? provided)
    {
        if (provided is not null)
        {
            return provided;
        }

        var letters = new HashSet<char>();
        foreach (string path in manifestPaths)
        {
            string normalized = PathUtil.Normalize(path.Trim('"', ' '));
            if (normalized.Length >= 2 && normalized[1] == ':' && char.IsLetter(normalized[0]))
            {
                letters.Add(char.ToUpperInvariant(normalized[0]));
            }
        }

        if (letters.Count == 0)
        {
            // No drive letters in the manifest: fall back to all fixed drives.
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    {
                        letters.Add(char.ToUpperInvariant(drive.Name[0]));
                    }
                }
                catch
                {
                }
            }
        }

        return letters
            .OrderBy(c => c)
            .Select(letter => $"{letter}:\\$Recycle.Bin")
            .Where(Directory.Exists)
            .ToList();
    }

    /// <summary>Recycle Bin roots (<c>X:\$Recycle.Bin</c>) of all ready fixed drives.</summary>
    public static List<string> DiscoverRecycleRoots()
    {
        var roots = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    {
                        continue;
                    }

                    string root = drive.Name.TrimEnd('\\') + "\\$Recycle.Bin";
                    if (Directory.Exists(root))
                    {
                        roots.Add(root);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return roots;
    }
}
