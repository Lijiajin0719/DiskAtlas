using System.Text;
using DiskAtlas.Infra;

namespace DiskAtlas.Core;

/// <summary>Result of one purge; deletion is permanent, so failures and skips are reported per item.</summary>
public sealed class RecyclePurgeResult
{
    /// <summary>Items permanently deleted ($R and $I both removed).</summary>
    public int Purged;

    /// <summary>Bytes freed, summed from $I sizes, not re-measured.</summary>
    public long FreedBytes;

    public List<(string Path, string Reason)> Failed { get; } = new();

    /// <summary>Items left alone (e.g. both $I and $R already gone).</summary>
    public List<(string Path, string Reason)> Skipped { get; } = new();

    /// <summary>Plain-text audit manifest in the data directory.</summary>
    public string ManifestPath = string.Empty;

    public bool Cancelled;
}

/// <summary>
/// Permanently deletes Recycle Bin entries older than N days: $R content first, then $I metadata.
/// Callers gate it (confirmation + config); entries of unknown age are never touched.
/// </summary>
public static class RecyclePurger
{
    public static RecyclePurgeResult Purge(
        IReadOnlyList<RecycleEntryInfo> entries,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var result = new RecyclePurgeResult();
        if (entries is null || entries.Count == 0)
        {
            return result;
        }

        var log = new StringBuilder();
        log.AppendLine("DiskAtlas 回收站清理留痕（永久删除，不可撤销）");
        log.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.AppendLine($"条目数：{entries.Count}");
        log.AppendLine("原始路径 | 删除时间 | 大小");
        log.AppendLine("已删除项目：");

        int done = 0;
        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
            {
                result.Cancelled = true;
                break;
            }

            done++;
            string body = $"{entry.OriginalPath} | {entry.DeletedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} | {entry.Size}";

            bool dataMissing = !File.Exists(entry.RFilePath) && !Directory.Exists(entry.RFilePath);
            bool metaMissing = !File.Exists(entry.IFilePath);
            if (dataMissing && metaMissing)
            {
                // The record is already gone from disk; skip silently.
                result.Skipped.Add((entry.OriginalPath.Length > 0 ? entry.OriginalPath : entry.RFilePath,
                    L10n.T("回收站记录已不存在", "This Recycle Bin entry no longer exists.")));
                progress?.Report((done, entries.Count));
                continue;
            }

            try
            {
                if (Directory.Exists(entry.RFilePath))
                {
                    ClearLockAttributes(entry.RFilePath);
                    Directory.Delete(entry.RFilePath, recursive: true);
                }
                else if (File.Exists(entry.RFilePath))
                {
                    ClearLockAttributes(entry.RFilePath);
                    File.Delete(entry.RFilePath);
                }
                else if (!dataMissing)
                {
                    // Neither file nor directory (e.g. reparse leftovers): do not guess, skip.
                    result.Skipped.Add((entry.RFilePath, L10n.T("无法判定类型，未删除",
                        "Could not determine the item type. Nothing was deleted.")));
                    progress?.Report((done, entries.Count));
                    continue;
                }

                if (File.Exists(entry.IFilePath))
                {
                    ClearLockAttributes(entry.IFilePath);
                    File.Delete(entry.IFilePath);
                }

                result.Purged++;
                result.FreedBytes += Math.Max(0, entry.Size);
                log.AppendLine(body);
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                break;
            }
            catch (UnauthorizedAccessException)
            {
                result.Failed.Add((entry.RFilePath, L10n.T("权限不足（可能属于其它用户的回收站）",
                    "Access denied. This may be another user’s Recycle Bin.")));
            }
            catch (IOException ex)
            {
                result.Failed.Add((entry.RFilePath, L10n.T("仍被占用或路径异常：", "The item is in use or its path is invalid: ") + ex.Message));
            }
            catch (Exception ex)
            {
                result.Failed.Add((entry.RFilePath, ex.Message));
            }

            progress?.Report((done, entries.Count));
        }

        result.ManifestPath = WriteManifest(log.ToString());
        return result;
    }

    /// <summary>Clears readonly/hidden/system; Recycle Bin items are hidden+system and fail to delete otherwise.</summary>
    private static void ClearLockAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                File.SetAttributes(path, attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
            }
        }
        catch
        {
            // If attributes cannot change, the real delete call reports the exact error.
        }
    }

    private static string WriteManifest(string content)
    {
        try
        {
            string dir = Path.Combine(Paths.DataDir, "purge-manifests");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"recycle-purge-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, content, Encoding.UTF8);
            return path;
        }
        catch (Exception ex)
        {
            Log.Current.Warn("写回收站清理留痕失败：" + ex.Message);
            return string.Empty;
        }
    }
}
