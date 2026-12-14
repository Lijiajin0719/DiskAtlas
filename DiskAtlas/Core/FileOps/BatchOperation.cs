using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Rules;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core;

/// <summary>Immutable operation intent derived from a query's del:/move: clause.</summary>
public sealed class QueryOperation
{
    public QueryOperationKind Kind { get; init; }

    public string? TargetDirectory { get; init; }

    public static QueryOperation? FromQuery(Query? query)
    {
        if (query is null || !query.HasOperation)
        {
            return null;
        }

        return new QueryOperation
        {
            Kind = query.OperationKind,
            TargetDirectory = query.OperationTarget,
        };
    }

    public string Describe() => Kind switch
    {
        QueryOperationKind.Delete => L10n.T("删除（移入回收站，可还原）", "Delete (move to the Recycle Bin for recovery)"),
        QueryOperationKind.Move => L10n.T("移动到 ", "Move to ") + (TargetDirectory ?? L10n.T("(未指定)", "(not specified)")),
        _ => L10n.T("无操作", "No action"),
    };
}

/// <summary>Outcome of a batch operation.</summary>
public sealed class BatchResult
{
    public int Executed;

    public List<(string Path, string Reason)> Failed { get; } = new();

    /// <summary>Undo transaction id; null when nothing executed.</summary>
    public string? TransactionId;

    /// <summary>Delete manifest path for restore; null for moves or nothing executed.</summary>
    public string? ManifestPath;

    /// <summary>True when safety checks rejected the whole batch before touching disk.</summary>
    public bool Rejected;

    public string RejectReason = string.Empty;

    /// <summary>True when cancelled; the executed part is still recorded and undoable.</summary>
    public bool Cancelled;

    public int FailedCount => Failed.Count;
}

/// <summary>
/// Executes delete/move in batch: deletes go to the Recycle Bin only, and protected paths plus their ancestors are refused.
/// All checks run before any disk change; a batch over <see cref="MaxBatchItems"/> is rejected whole.
/// </summary>
public static class BatchOperation
{
    /// <summary>Batch cap; larger batches are rejected, never silently truncated.</summary>
    public const int MaxBatchItems = 5000;

    /// <summary>Reason line written into delete manifests; same format as manual deletes.</summary>
    public const string DeleteManifestReason = "操作台批量删除";

    public const string TransactionKindDelete = "delete";
    public const string TransactionKindMove = "move";

    /// <summary>Runs the batch; per-item failures do not stop it and partial execution stays undoable.</summary>
    public static BatchResult Execute(
        IndexEngine engine,
        AppConfig config,
        IReadOnlyList<SearchHit> hits,
        QueryOperation operation,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default,
        RuleEngine? rules = null)
    {
        var result = new BatchResult();

        if (operation is null || operation.Kind == QueryOperationKind.None)
        {
            return Reject(result, L10n.T("没有操作意图：这是一次普通检索，不会执行任何文件操作", "This is a regular search. No file actions will run."));
        }

        if (hits is null || hits.Count == 0)
        {
            return Reject(result, L10n.T("查询没有命中任何对象，未执行", "The query matched no items. No action was taken."));
        }

        if (hits.Count > MaxBatchItems)
        {
            return Reject(result, L10n.IsEnglish
                ? $"Batch limit: {MaxBatchItems:N0} items. This query matched {hits.Count:N0}. Nothing changed. Narrow the search with path:, ext:, or kind: and try smaller batches."
                : $"单批最多 {MaxBatchItems:N0} 项，本次命中 {hits.Count:N0} 项（未执行任何操作）；" +
                "请用更精确的查询（path:/ext:/kind:）缩小范围后分批执行。");
        }

        if (operation.Kind == QueryOperationKind.Move &&
            string.IsNullOrWhiteSpace(operation.TargetDirectory))
        {
            return Reject(result, L10n.T("move: 缺少目标目录，未执行", "move: enter a destination folder. No files were moved."));
        }

        rules ??= new RuleEngine(RuleEngine.Default());

        // Gate 1: per-item filtering (stale entries, volume roots, protected paths).
        var candidates = new List<Candidate>(hits.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in hits)
        {
            string path = FileOps.ToShellPath(hit.Path);
            if (path.Length == 0)
            {
                result.Failed.Add((string.Empty, L10n.T("空路径，已跳过", "Skipped an empty path.")));
                continue;
            }

            if (!seenPaths.Add(path))
            {
                continue;   // Duplicate path in one batch: process once
            }

            if (hit.NodeIndex < 0)
            {
                result.Failed.Add((path, L10n.T("历史快照中的项（当前磁盘上已不存在），不能执行操作", "This snapshot item no longer exists on disk.")));
                continue;
            }

            if (path.Length <= 3)
            {
                result.Failed.Add((path, L10n.T("卷根目录不可操作，已跳过", "Skipped the root of a volume.")));
                continue;
            }

            if (rules.IsProtected(path))
            {
                string reason = rules.ProtectionReason(path);
                result.Failed.Add((path,
                    L10n.IsEnglish ? (reason.Length > 0 ? $"Skipped protected path ({reason})." : "Skipped protected path.") :
                    "受保护路径" + (reason.Length > 0 ? $"（{reason}）" : string.Empty) + "，已跳过"));
                continue;
            }

            if (ContainsProtectedDescendant(rules, path))
            {
                result.Failed.Add((path, L10n.T("该目录包含受保护的系统目录，拒绝整体操作，已跳过",
                    "Skipped this folder because it contains a protected system folder.")));
                continue;
            }

            bool isDirectory = hit.Node.IsDirectory;
            candidates.Add(new Candidate(path, isDirectory, Math.Max(0, hit.Node.Size)));
        }

        // Gate 2: drop children covered by an ancestor in the same batch.
        candidates = RemoveDescendants(candidates);
        if (candidates.Count == 0)
        {
            if (result.Failed.Count == 0)
            {
                return Reject(result, L10n.T("没有可执行的对象，未执行", "No eligible items. No action was taken."));
            }

            result.RejectReason = L10n.T("没有可执行的对象（全部被安全闸跳过），未执行", "Safety checks excluded every item. No action was taken.");
            result.Rejected = true;
            return result;
        }

        int total = candidates.Count;
        progress?.Report((0, total));

        return operation.Kind == QueryOperationKind.Delete
            ? ExecuteDelete(result, candidates, total, progress, ct)
            : ExecuteMove(result, operation.TargetDirectory!, candidates, total, progress, ct);
    }

    private static BatchResult ExecuteDelete(
        BatchResult result, List<Candidate> candidates, int total,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            result.Cancelled = true;
            return result;
        }

        var executed = new List<OperationItem>(candidates.Count);
        var paths = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            paths.Add(candidate.Path);
        }

        // FOF_ALLOWUNDO semantics: the Recycle Bin only, never a permanent delete.
        var opResult = FileOps.RecycleToBin(paths);

        if (opResult.Success)
        {
            foreach (var candidate in candidates)
            {
                executed.Add(new OperationItem { From = candidate.Path, To = null, Size = candidate.Size });
            }
        }
        else
        {
            foreach (var candidate in candidates)
            {
                string? reason = MatchFailureReason(candidate.Path, opResult.Failed);
                if (reason is null)
                {
                    executed.Add(new OperationItem { From = candidate.Path, To = null, Size = candidate.Size });
                }
                else
                {
                    result.Failed.Add((candidate.Path, reason));
                }
            }
        }

        if (ct.IsCancellationRequested)
        {
            result.Cancelled = true;
        }

        progress?.Report((executed.Count + result.Failed.Count, total));

        // Only executed items go into the transaction and manifest.
        if (executed.Count > 0)
        {
            result.ManifestPath = WriteDeleteManifest(executed.Select(item => item.From));
            var transaction = OperationTransactionStore.Begin(
                TransactionKindDelete, executed, manifestPath: result.ManifestPath);
            OperationTransactionStore.Complete(
                transaction.Id, result.Cancelled ? "cancelled" : "completed", result.ManifestPath);
            result.TransactionId = transaction.Id;
        }

        result.Executed = executed.Count;
        return result;
    }

    /// <summary>Extracts the reason from a "path — reason" failure line.</summary>
    private static string? MatchFailureReason(string path, List<string> failures)
    {
        foreach (string failure in failures)
        {
            if (failure.StartsWith(path + " — ", StringComparison.OrdinalIgnoreCase))
            {
                return failure[(path.Length + 3)..];
            }
        }

        return null;
    }

    /// <summary>Writes the delete manifest in the same format as manual deletes, so restore need not tell sources apart.</summary>
    private static string WriteDeleteManifest(IEnumerable<string> paths)
    {
        string directory = Path.Combine(Paths.DataDir, "delete-manifests");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, $"delete-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var lines = new List<string>
        {
            "DiskAtlas 删除清单（所有项目均进入 Windows 回收站）",
            "时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            "原因：" + DeleteManifestReason,
            string.Empty,
            "恢复指引：",
            "1. 打开桌面“回收站”。",
            "2. 按“原位置”或“删除日期”排序，找到本清单中的项目。",
            "3. 右键 → 还原；也可一次选中多项后批量还原。",
            "4. 若回收站中已被再次清空，则无法通过 DiskAtlas 恢复，请使用专业数据恢复工具。",
            string.Empty,
            "操作日志：" + Paths.OperationLogFile,
            string.Empty,
            "已删除项目：",
        };
        lines.AddRange(paths);

        try
        {
            File.WriteAllLines(file, lines);
        }
        catch (Exception ex)
        {
            Log.Current.Warn("写删除清单失败：" + ex.Message);
        }

        return file;
    }

    private static BatchResult ExecuteMove(
        BatchResult result, string targetDirectory,
        List<Candidate> candidates, int total,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        string target = PathUtil.Normalize(targetDirectory);
        if (target.Length < 3 || target[1] != ':' || !char.IsLetter(target[0]))
        {
            return Reject(result, L10n.IsEnglish
                ? $"move: use an absolute destination path instead of “{targetDirectory}”."
                : $"move: 目标必须是绝对目录路径（收到 “{targetDirectory}”）");
        }

        if (!Directory.Exists(target))
        {
            return Reject(result, L10n.IsEnglish
                ? $"Create the destination folder first: {target}"
                : $"目标目录不存在：{target}（请先创建目标目录再执行）");
        }

        string targetRoot = Path.GetPathRoot(target) ?? string.Empty;
        if (targetRoot.Length == 0)
        {
            return Reject(result, L10n.T("无法识别目标目录所在分区：", "Could not identify the destination volume: ") + target);
        }

        var executed = new List<OperationItem>(candidates.Count);
        int done = 0;

        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested)
            {
                result.Cancelled = true;
                break;
            }

            done++;
            string source = candidate.Path;

            string? sourceRoot = Path.GetPathRoot(source);
            if (!string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            {
                result.Failed.Add((source, L10n.T("跨卷移动不执行（源与目标不在同一分区；请改用复制+删除）",
                    "Cannot move across volumes. Copy the item and verify the copy before deleting the original.")));
                progress?.Report((done, total));
                continue;
            }

            string name = Path.GetFileName(source);
            if (name.Length == 0)
            {
                result.Failed.Add((source, L10n.T("无法识别文件名", "Could not determine the file name.")));
                progress?.Report((done, total));
                continue;
            }

            string destination = Path.Combine(target, name);
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                result.Failed.Add((source, L10n.T("目标位置已存在同名项：", "The destination already exists: ") + destination));
                progress?.Report((done, total));
                continue;
            }

            if (candidate.IsDirectory && IsUnder(destination, source))
            {
                result.Failed.Add((source, L10n.T("不能把目录移动到它自己或它的子目录里（会形成循环）",
                    "A folder cannot be moved into itself or one of its subfolders.")));
                progress?.Report((done, total));
                continue;
            }

            try
            {
                if (candidate.IsDirectory)
                {
                    Directory.Move(LongPaths.Normalize(source), LongPaths.Normalize(destination));
                }
                else
                {
                    File.Move(LongPaths.Normalize(source), LongPaths.Normalize(destination));
                }

                executed.Add(new OperationItem
                {
                    From = source,
                    To = destination,
                    Size = candidate.Size,
                });
            }
            catch (Exception ex)
            {
                result.Failed.Add((source, DescribeMoveError(ex)));
            }

            progress?.Report((done, total));
        }

        if (executed.Count > 0)
        {
            var transaction = OperationTransactionStore.Begin(
                TransactionKindMove, executed, targetDirectory: target);
            OperationTransactionStore.Complete(
                transaction.Id, result.Cancelled ? "cancelled" : "completed");
            result.TransactionId = transaction.Id;
        }

        result.Executed = executed.Count;
        return result;
    }

    private static string DescribeMoveError(Exception ex)
    {
        if (ex is IOException io && (io.HResult & 0xFFFF) == 32)
        {
            return L10n.T("文件被占用（可能有程序正在使用）", "The file is in use by another app.");
        }

        if (ex is UnauthorizedAccessException)
        {
            return L10n.T("权限不足", "Access denied.");
        }

        return L10n.T("移动失败：", "Move failed: ") + ex.Message;
    }

    private readonly struct Candidate
    {
        public readonly string Path;
        public readonly bool IsDirectory;
        public readonly long Size;

        public Candidate(string path, bool isDirectory, long size)
        {
            Path = path;
            IsDirectory = isDirectory;
            Size = size;
        }
    }

    /// <summary>A path that is an ancestor of a protected root (e.g. C:\ for C:\Windows) is refused whole.</summary>
    private static bool ContainsProtectedDescendant(RuleEngine rules, string path)
    {
        string prefix = path.TrimEnd('\\') + "\\";
        foreach (string root in rules.ProtectedRoots)
        {
            if (root.Length > prefix.Length &&
                root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Drops children whose ancestor is also in the batch.</summary>
    private static List<Candidate> RemoveDescendants(List<Candidate> candidates)
    {
        if (candidates.Count <= 1)
        {
            return candidates;
        }

        var pathSet = new HashSet<string>(candidates.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            string? parent = System.IO.Path.GetDirectoryName(candidate.Path);
            while (!string.IsNullOrEmpty(parent) && parent.Length > 2)
            {
                if (pathSet.Contains(parent))
                {
                    dropped.Add(candidate.Path);
                    break;
                }

                parent = System.IO.Path.GetDirectoryName(parent);
            }
        }

        return dropped.Count == 0
            ? candidates
            : candidates.Where(c => !dropped.Contains(c.Path)).ToList();
    }

    /// <summary>True when child is inside parent, compared on separator boundaries.</summary>
    private static bool IsUnder(string child, string parent)
    {
        string root = parent.TrimEnd('\\') + "\\";
        return child.Length > root.Length &&
               child.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static BatchResult Reject(BatchResult result, string reason)
    {
        result.Rejected = true;
        result.RejectReason = reason;
        return result;
    }
}
