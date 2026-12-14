using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

public sealed class EmptyFolder
{
    public string Path = string.Empty;

    /// <summary>Always null; kept for uniform UI binding.</summary>
    public long? Size;
}

public sealed class EmptyFolderScanOptions
{
    public int MaxFolders = EmptyFolderPruner.MaxFolders;

    public int ExcludeRecentDays;

    public RuleEngine? Rules;
}

public sealed class EmptyFolderScanResult
{
    public List<EmptyFolder> Folders { get; } = new();

    public bool Truncated;
}

public sealed class EmptyFolderDeleteResult
{
    public int Deleted;

    public List<(string Path, string Reason)> Skipped { get; } = new();

    public List<(string Path, string Reason)> Failed { get; } = new();
}

/// <summary>
/// Finds childless directories through index parent links; deletes go to the recycle bin.
/// </summary>
public static class EmptyFolderPruner
{
    public const int MaxFolders = 20_000;

    public static List<EmptyFolder> Scan(
        IndexEngine engine,
        EmptyFolderScanOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
        => ScanDetailed(engine, options, progress, ct).Folders;

    public static EmptyFolderScanResult ScanDetailed(
        IndexEngine engine,
        EmptyFolderScanOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var result = new EmptyFolderScanResult();
        options ??= new EmptyFolderScanOptions();
        var rules = options.Rules ?? new RuleEngine(RuleEngine.Default());
        DateTime? recentCutoff = options.ExcludeRecentDays > 0
            ? DateTime.UtcNow.AddDays(-options.ExcludeRecentDays)
            : null;
        int max = options.MaxFolders > 0 ? options.MaxFolders : MaxFolders;

        int totalVolumes = Math.Max(1, engine.Letters.Count);
        int processed = 0;
        foreach (char letter in engine.Letters)
        {
            ct.ThrowIfCancellationRequested();
            var volume = engine.GetVolume(letter);
            if (volume is not null)
            {
                var hasChild = new bool[volume.Nodes.Count];
                var nodes = volume.Nodes;
                for (int i = 0; i < nodes.Count; i++)
                {
                    if ((i & 0xFFFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var node = nodes[i];
                    if (node.Frn == 0 || IndexEngine.IsRootFrn(node.ParentFrn))
                    {
                        continue;
                    }

                    int parentIndex = volume.IndexOfFrn(node.ParentFrn);
                    if (parentIndex >= 0 && parentIndex < hasChild.Length)
                    {
                        hasChild[parentIndex] = true;
                    }
                }

                for (int i = 0; i < nodes.Count; i++)
                {
                    if ((i & 0xFFFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var node = nodes[i];
                    if (node.Frn == 0 || !node.IsDirectory || hasChild[i])
                    {
                        continue;
                    }

                    if ((node.Flags & NodeFlags.IsVolumeRoot) != 0)
                    {
                        continue;
                    }

                    if (recentCutoff.HasValue && node.Modified != 0 && node.ModifiedUtc > recentCutoff.Value)
                    {
                        continue;
                    }

                    string path = volume.GetPath(i);
                    if (path.Length <= 3 || rules.IsProtected(path))
                    {
                        continue;
                    }

                    result.Folders.Add(new EmptyFolder { Path = path });
                    if (result.Folders.Count >= max)
                    {
                        result.Truncated = true;
                        break;
                    }
                }
            }

            processed++;
            progress?.Report((double)processed / totalVolumes);
            if (result.Truncated)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>Yields results incrementally; scanning itself is one pass.</summary>
    public static IEnumerable<EmptyFolder> Enumerate(
        IndexEngine engine,
        EmptyFolderScanOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        foreach (var folder in Scan(engine, options, progress, ct))
        {
            ct.ThrowIfCancellationRequested();
            yield return folder;
        }
    }

    /// <summary>Rechecks each folder is still empty before recycling it.</summary>
    public static EmptyFolderDeleteResult Delete(
        IReadOnlyList<EmptyFolder> folders,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var result = new EmptyFolderDeleteResult();
        int total = folders?.Count ?? 0;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            string path = folders![i].Path;
            progress?.Report((i + 1, total));

            try
            {
                if (!Directory.Exists(path))
                {
                    result.Failed.Add((path, L10n.T("目录已不存在（索引可能过期）", "Folder no longer exists (index may be stale)")));
                    continue;
                }

                // A process may have written into it since the scan.
                if (Directory.EnumerateFileSystemEntries(path).Any())
                {
                    result.Skipped.Add((path, L10n.T("删除前复查发现目录已非空，已跳过", "Skipped: folder no longer empty")));
                    continue;
                }

                var op = FileOps.RecycleToBin(new[] { path });
                if (op.Success)
                {
                    result.Deleted++;
                }
                else
                {
                    result.Failed.Add((path, op.Failed.Count > 0
                        ? string.Join(L10n.T("；", "; "), op.Failed)
                        : (op.Message.Length > 0 ? op.Message : L10n.T("删除失败", "Deletion failed"))));
                }
            }
            catch (Exception ex)
            {
                result.Failed.Add((path, L10n.T("删除失败：", "Deletion failed: ") + ex.Message));
            }
        }

        return result;
    }
}
