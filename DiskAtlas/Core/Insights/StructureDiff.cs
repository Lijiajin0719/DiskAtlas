using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

public enum DiffKind
{
    OnlyA = 0,

    OnlyB = 1,

    /// <summary>Present on both sides but differs in size, mtime or type.</summary>
    Differ = 2,
}

/// <summary>Null Size/Mod means the entry is absent on that side.</summary>
public sealed class DiffRow
{
    public string RelativePath = string.Empty;

    public long? SizeA;

    public long? SizeB;

    public DateTime? ModA;

    public DateTime? ModB;

    public DiffKind Kind;

    public bool IsDirectory;

    /// <summary>Present but size unknown (USN-only scan index has no sizes).</summary>
    public bool SizeUnknownA;

    public bool SizeUnknownB;
}

public sealed class DiffReport
{
    public List<DiffRow> Rows { get; } = new();

    /// <summary>Hit the 50k row cap per side; results are incomplete.</summary>
    public bool Truncated;

    public int OnlyA;
    public int OnlyB;
    public int Differ;

    public long BytesOnlyA;

    public long BytesOnlyB;

    public string Error = string.Empty;

    public long ScannedA;

    public long ScannedB;
}

/// <summary>
/// Compares two folders, or a folder against a past instant via TimeMachine. Only differing entries
/// are returned; identical files are omitted, and directories on both sides never count as a row.
/// </summary>
public static class StructureDiff
{
    public const int MaxRowsPerSide = 50_000;

    public static DiffReport DiffFolders(
        IndexEngine engine, string folderA, string folderB, CancellationToken ct = default)
    {
        var report = new DiffReport();

        var sideA = CollectSide(engine, folderA, ct, report, out bool truncatedA, out long scannedA);
        if (sideA is null)
        {
            return report;
        }

        var sideB = CollectSide(engine, folderB, ct, report, out bool truncatedB, out long scannedB);
        if (sideB is null)
        {
            return report;
        }

        report.Truncated = truncatedA || truncatedB;
        report.ScannedA = scannedA;
        report.ScannedB = scannedB;
        Join(report, sideA, sideB);
        return report;
    }

    /// <summary>Compares the folder with its state at asOf; out of range sets Error instead of throwing.</summary>
    public static DiffReport DiffAgainstTime(
        IndexEngine engine, string folder, DateTime asOf, CancellationToken ct = default)
    {
        var report = new DiffReport();

        var current = CollectSide(engine, folder, ct, report, out bool truncatedCurrent, out long scannedCurrent);
        if (current is null)
        {
            return report;
        }

        report.ScannedA = scannedCurrent;
        report.Truncated = truncatedCurrent;

        string normalized = PathUtil.Normalize(folder);
        char letter = char.ToUpperInvariant(normalized[0]);

        List<TimeMachine.HistoryEntry> history;
        try
        {
            history = TimeMachine.Reconstruct(
                engine, letter, asOf, scopePrefix: normalized, progress: null, ct, out bool truncatedHistory);
            report.Truncated |= truncatedHistory;
        }
        catch (TimeRangeException ex)
        {
            report.Error = ex.Message;
            return report;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report.Error = (L10n.IsEnglish ? $"Could not reconstruct snapshot: {ex.Message}" : $"历史快照重建失败：{ex.Message}");
            return report;
        }

        report.ScannedB = history.Count;
        var sideHistory = ToHistorySide(history, normalized, ct, report);
        if (sideHistory is null)
        {
            report.Error = string.IsNullOrEmpty(report.Error)
                ? L10n.T("历史快照无法映射到该目录（快照中的目录归属不可知）", "The folder cannot be resolved in this snapshot.")
                : report.Error;
            return report;
        }

        Join(report, current, sideHistory);
        return report;
    }


    private sealed class SideEntry
    {
        public long Size = -1;
        public DateTime? Modified;
        public bool IsDirectory;
    }

    /// <summary>Collects entries below the folder; null means unusable (Error already set).</summary>
    private static Dictionary<string, SideEntry>? CollectSide(
        IndexEngine engine, string folder, CancellationToken ct, DiffReport report,
        out bool truncated, out long scanned)
    {
        truncated = false;
        scanned = 0;

        string normalized = PathUtil.Normalize(folder);
        if (normalized.Length < 3 || normalized[1] != ':' || !char.IsLetter(normalized[0]))
        {
            report.Error = (L10n.IsEnglish ? $"Invalid folder: {folder}. Enter an absolute path such as D:\\Projects." : $"目录路径无效：{folder}（需要形如 D:\\目录 的绝对路径）");
            return null;
        }

        char letter = char.ToUpperInvariant(normalized[0]);
        var volume = engine.GetVolume(letter);
        if (volume is null)
        {
            report.Error = (L10n.IsEnglish ? $"Drive {letter}: is not indexed. This folder cannot be compared." : $"卷 {letter}: 不在索引中，无法对比该目录");
            return null;
        }

        string rootPrefix = normalized.EndsWith('\\') ? normalized : normalized + "\\";
        var result = new Dictionary<string, SideEntry>(StringComparer.OrdinalIgnoreCase);
        var nodes = volume.Nodes;
        int count = nodes.Count;

        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var node = nodes[i];
            if (node.Frn == 0)
            {
                continue;
            }

            string? relativePath;
            SideEntry entry;

            if (node.IsDirectory)
            {
                // For directory nodes GetPath returns their own full path.
                string ownPath = volume.GetPath(i);
                if (!SearchEngine.IsInsideFolder(ownPath, normalized) || ownPath.Length <= rootPrefix.Length)
                {
                    continue;   // Out of scope or the root itself
                }

                relativePath = ownPath.Substring(rootPrefix.Length);
                entry = new SideEntry
                {
                    IsDirectory = true,
                    Size = -1,
                    Modified = ToLocalTime(node.Modified),
                };
            }
            else
            {
                string directory = volume.GetDirectory(i);
                if (!SearchEngine.IsInsideFolder(directory, normalized))
                {
                    continue;
                }

                string name = volume.GetName(i);
                if (name.Length == 0)
                {
                    continue;
                }

                string fullPath = directory.EndsWith('\\') ? directory + name : directory + "\\" + name;
                if (fullPath.Length <= rootPrefix.Length)
                {
                    continue;
                }

                relativePath = fullPath.Substring(rootPrefix.Length);
                entry = new SideEntry
                {
                    IsDirectory = false,
                    Size = node.Size,
                    Modified = ToLocalTime(node.Modified),
                };
            }

            scanned++;
            if (result.Count >= MaxRowsPerSide)
            {
                truncated = true;
                break;
            }

            result[relativePath] = entry;
        }

        return result;
    }

    /// <summary>Maps history entries by relative path; unknown directories are skipped.</summary>
    private static Dictionary<string, SideEntry>? ToHistorySide(
        List<TimeMachine.HistoryEntry> history, string normalizedFolder,
        CancellationToken ct, DiffReport report)
    {
        string rootPrefix = normalizedFolder.EndsWith('\\') ? normalizedFolder : normalizedFolder + "\\";
        var result = new Dictionary<string, SideEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in history)
        {
            ct.ThrowIfCancellationRequested();

            if (entry.Directory is null || entry.Name.Length == 0)
            {
                continue;
            }

            if (!SearchEngine.IsInsideFolder(entry.Directory, normalizedFolder))
            {
                continue;
            }

            string fullPath = entry.Directory.EndsWith('\\')
                ? entry.Directory + entry.Name
                : entry.Directory + "\\" + entry.Name;

            if (fullPath.Length <= rootPrefix.Length)
            {
                continue;
            }

            string relativePath = fullPath.Substring(rootPrefix.Length);
            if (result.Count >= MaxRowsPerSide)
            {
                report.Truncated = true;
                break;
            }

            result[relativePath] = new SideEntry
            {
                Size = entry.Size,
                // Restored items have no mtime; live items use the current mtime as an approximation.
                Modified = entry.Modified > 0 ? ToLocalTime(entry.Modified) : null,
                IsDirectory = entry.IsDirectory == true,
            };
        }

        return result;
    }

    private static DateTime? ToLocalTime(long fileTime)
    {
        if (fileTime <= 0)
        {
            return null;
        }

        try
        {
            return DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Joins both sides by relative path; size compares only when known on both sides.</summary>
    private static void Join(
        DiffReport report,
        Dictionary<string, SideEntry> sideA,
        Dictionary<string, SideEntry> sideB)
    {
        var keys = new List<string>(sideA.Count + sideB.Count);
        foreach (string key in sideA.Keys)
        {
            keys.Add(key);
        }

        foreach (string key in sideB.Keys)
        {
            if (!sideA.ContainsKey(key))
            {
                keys.Add(key);
            }
        }

        keys.Sort(StringComparer.OrdinalIgnoreCase);

        foreach (string relativePath in keys)
        {
            sideA.TryGetValue(relativePath, out var entryA);
            sideB.TryGetValue(relativePath, out var entryB);

            DiffRow row;

            if (entryA is not null && entryB is null)
            {
                row = new DiffRow
                {
                    RelativePath = relativePath,
                    Kind = DiffKind.OnlyA,
                    IsDirectory = entryA.IsDirectory,
                    SizeA = entryA.IsDirectory ? null : (entryA.Size >= 0 ? entryA.Size : null),
                    SizeUnknownA = !entryA.IsDirectory && entryA.Size < 0,
                    ModA = entryA.Modified,
                };
                report.OnlyA++;
                if (!entryA.IsDirectory && entryA.Size > 0)
                {
                    report.BytesOnlyA += entryA.Size;
                }
            }
            else if (entryA is null && entryB is not null)
            {
                row = new DiffRow
                {
                    RelativePath = relativePath,
                    Kind = DiffKind.OnlyB,
                    IsDirectory = entryB.IsDirectory,
                    SizeB = entryB.IsDirectory ? null : (entryB.Size >= 0 ? entryB.Size : null),
                    SizeUnknownB = !entryB.IsDirectory && entryB.Size < 0,
                    ModB = entryB.Modified,
                };
                report.OnlyB++;
                if (!entryB.IsDirectory && entryB.Size > 0)
                {
                    report.BytesOnlyB += entryB.Size;
                }
            }
            else
            {
                var bothA = entryA!;
                var bothB = entryB!;
                if (bothA.IsDirectory && bothB.IsDirectory)
                {
                    continue;   // Same directory on both sides
                }

                bool structureChanged = bothA.IsDirectory != bothB.IsDirectory;
                bool differs;
                if (structureChanged)
                {
                    differs = true;
                }
                else if (bothA.Size >= 0 && bothB.Size >= 0)
                {
                    differs = bothA.Size != bothB.Size ||
                              (bothA.Modified.HasValue && bothB.Modified.HasValue &&
                               bothA.Modified.Value != bothB.Modified.Value);
                }
                else
                {
                    // Sizes unknown: rely on mtime; unknown both ways counts as equal.
                    differs = bothA.Modified.HasValue && bothB.Modified.HasValue &&
                              bothA.Modified.Value != bothB.Modified.Value;
                }

                if (!differs)
                {
                    continue;
                }

                row = new DiffRow
                {
                    RelativePath = relativePath,
                    Kind = DiffKind.Differ,
                    IsDirectory = bothA.IsDirectory || bothB.IsDirectory,
                    SizeA = bothA.Size >= 0 ? bothA.Size : null,
                    SizeB = bothB.Size >= 0 ? bothB.Size : null,
                    SizeUnknownA = bothA.Size < 0,
                    SizeUnknownB = bothB.Size < 0,
                    ModA = bothA.Modified,
                    ModB = bothB.Modified,
                };
                report.Differ++;
            }

            report.Rows.Add(row);
        }
    }
}
