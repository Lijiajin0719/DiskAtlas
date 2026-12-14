using System.Text;
using System.Text.Json;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>One executed item; deletes have To=null.</summary>
public sealed class OperationItem
{
    public string From { get; set; } = string.Empty;

    public string? To { get; set; }

    public long Size { get; set; }
}

/// <summary>One undoable batch, persisted to data/transactions/&lt;id&gt;.json.</summary>
public sealed class OperationTransaction
{
    public string Id { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public DateTime TimeUtc { get; set; }

    public List<OperationItem> Items { get; set; } = new();

    public string State { get; set; } = "pending";

    public string? ManifestPath { get; set; }

    public string? TargetDirectory { get; set; }

    public DateTime LocalTime => TimeUtc.ToLocalTime();

    public string KindLabel => Kind switch
    {
        "move" => L10n.T("移动", "Move"),
        BatchRenamer.TransactionKindRename => L10n.T("批量重命名", "Batch rename"),
        _ => L10n.T("删除", "Delete"),
    };

    public string StateLabel => State switch
    {
        "completed" => L10n.T("已完成", "Completed"),
        "cancelled" => L10n.T("已取消（部分执行）", "Canceled (partial)"),
        "undone" => L10n.T("已撤销", "Undone"),
        "undo-partial" => L10n.T("部分撤销", "Partially undone"),
        _ => L10n.T("进行中", "In progress"),
    };
}

public sealed class UndoResult
{
    public int Restored;

    public List<(string Path, string Reason)> Failed { get; } = new();

    public int Skipped;

    public string Message = string.Empty;

    public string? ManifestPath;
}

/// <summary>Records batch operations to support undo; write failures only log, since the operation already happened.</summary>
public static class OperationTransactionStore
{
    /// <summary>Aliases of BatchOperation constants, kept in sync by value.</summary>
    public const string TransactionKindDelete = DiskAtlas.Core.BatchOperation.TransactionKindDelete;

    public const string TransactionKindMove = DiskAtlas.Core.BatchOperation.TransactionKindMove;

    public static string DirectoryPath => Path.Combine(Paths.DataDir, "transactions");

    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static OperationTransaction Begin(
        string kind,
        IReadOnlyList<OperationItem> items,
        string? targetDirectory = null,
        string? manifestPath = null)
    {
        var transaction = new OperationTransaction
        {
            Id = NewId(),
            Kind = kind,
            TimeUtc = DateTime.UtcNow,
            State = "pending",
            TargetDirectory = targetDirectory,
            ManifestPath = manifestPath,
        };

        if (items is not null)
        {
            transaction.Items.AddRange(items);
        }

        Persist(transaction);
        return transaction;
    }

    public static void Complete(string id, string state = "completed", string? manifestPath = null)
    {
        var transaction = Load(id);
        if (transaction is null)
        {
            return;
        }

        transaction.State = state;
        if (!string.IsNullOrEmpty(manifestPath))
        {
            transaction.ManifestPath = manifestPath;
        }

        Persist(transaction);
    }

    public static OperationTransaction? Load(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !IsSafeId(id))
        {
            return null;
        }

        lock (Gate)
        {
            string file = Path.Combine(DirectoryPath, id + ".json");
            try
            {
                if (!File.Exists(file))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<OperationTransaction>(
                    File.ReadAllText(file, Encoding.UTF8), JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public static List<OperationTransaction> ListRecent(TimeSpan? maxAge = null)
    {
        TimeSpan age = maxAge ?? TimeSpan.FromHours(24);
        DateTime cutoff = DateTime.UtcNow - age;
        var result = new List<OperationTransaction>();

        lock (Gate)
        {
            try
            {
                if (!Directory.Exists(DirectoryPath))
                {
                    return result;
                }

                foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*.json"))
                {
                    try
                    {
                        var transaction = JsonSerializer.Deserialize<OperationTransaction>(
                            File.ReadAllText(file, Encoding.UTF8), JsonOptions);
                        if (transaction is null || transaction.TimeUtc < cutoff)
                        {
                            continue;
                        }

                        result.Add(transaction);
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Current.Warn(L10n.T("读取操作事务失败：", "Could not read transaction: ") + ex.Message);
            }
        }

        return result
            .OrderByDescending(item => item.TimeUtc)
            .Take(200)
            .ToList();
    }

    /// <summary>Moves items back, or restores deletes from the recycle bin via their manifest.</summary>
    public static UndoResult Undo(
        string id,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var undo = new UndoResult();
        var transaction = Load(id);
        if (transaction is null)
        {
            undo.Message = L10n.T("找不到这次操作的记录（事务文件可能已被清理）", "Transaction unavailable. Its record may have expired.");
            return undo;
        }

        if (transaction.State is "undone" or "undo-partial")
        {
            undo.Message = L10n.T("这次操作已经撤销过了，没有可重复撤销的内容", "This transaction was already undone.");
            undo.ManifestPath = transaction.ManifestPath;
            return undo;
        }

        if (transaction.Items.Count == 0)
        {
            undo.Message = L10n.T("这次操作没有记录到可撤销的项", "No reversible items were recorded.");
            undo.ManifestPath = transaction.ManifestPath;
            return undo;
        }

        if (transaction.Kind == "delete")
        {
            if (string.IsNullOrEmpty(transaction.ManifestPath) || !File.Exists(transaction.ManifestPath))
            {
                undo.Skipped = transaction.Items.Count;
                undo.ManifestPath = transaction.ManifestPath;
                undo.Message = L10n.T("这次删除没有可用的清单文件，无法自动还原。", "No deletion list is available for automatic restoration. ") +
                               L10n.T("请打开桌面「回收站」，按「原位置」或「删除日期」找到文件后手动还原。", "Open the Recycle Bin and restore the files manually by original location or deletion date.");
                return undo;
            }

            try
            {
                var restore = RecycleRestorer.Restore(transaction.ManifestPath, progress, ct);
                undo.Restored = restore.Restored.Count;
                undo.Failed.AddRange(restore.Failed);
                undo.Skipped = restore.Skipped.Count;
                undo.ManifestPath = transaction.ManifestPath;
                undo.Message = restore.Failed.Count == 0
                    ? (L10n.IsEnglish ? $"Restored {restore.Restored.Count:N0} items from the Recycle Bin" : $"已从回收站还原 {restore.Restored.Count:N0} 项")
                    : (L10n.IsEnglish ? $"{restore.Restored.Count:N0} restored, {restore.Failed.Count:N0} failed (see list), " : $"已还原 {restore.Restored.Count:N0} 项，{restore.Failed.Count:N0} 项失败（详见列表），") +
                      (L10n.IsEnglish ? $"{restore.Skipped.Count:N0} skipped" : $"{restore.Skipped.Count:N0} 项跳过");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                undo.Message = L10n.T("撤销删除失败：", "Could not undo deletion: ") + ex.Message;
                return undo;
            }
        }
        else if (transaction.Kind is "move" or BatchRenamer.TransactionKindRename)
        {
            // Rename is a same-directory move, so both undo the same way.
            int total = transaction.Items.Count;
            int done = 0;
            // Reverse order so nested structures restore correctly.
            for (int i = transaction.Items.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                var item = transaction.Items[i];
                if (string.IsNullOrEmpty(item.To) || string.IsNullOrEmpty(item.From))
                {
                    undo.Skipped++;
                    progress?.Report((done, total));
                    continue;
                }

                try
                {
                    if (!File.Exists(item.To) && !Directory.Exists(item.To))
                    {
                        undo.Failed.Add((item.From, L10n.T("移动后的文件已不存在，无法移回原位置", "Moved file no longer exists")));
                        progress?.Report((done, total));
                        continue;
                    }

                    if (File.Exists(item.From) || Directory.Exists(item.From))
                    {
                        undo.Failed.Add((item.From, L10n.T("原位置已被占用（有同名文件），未覆盖", "Original path is occupied. Nothing was overwritten.")));
                        progress?.Report((done, total));
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(item.From);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    if (Directory.Exists(item.To))
                    {
                        Directory.Move(LongPaths.Normalize(item.To), LongPaths.Normalize(item.From));
                    }
                    else
                    {
                        File.Move(LongPaths.Normalize(item.To), LongPaths.Normalize(item.From));
                    }

                    undo.Restored++;
                }
                catch (Exception ex)
                {
                    undo.Failed.Add((item.From, L10n.T("移回失败：", "Could not move back: ") + ex.Message));
                }

                progress?.Report((done, total));
            }

            undo.Message = undo.Failed.Count == 0
                ? (L10n.IsEnglish ? $"Restored {undo.Restored:N0} items to their original locations" : $"已把 {undo.Restored:N0} 项移回原位置")
                : (L10n.IsEnglish ? $"{undo.Restored:N0} moved back, {undo.Failed.Count:N0} failed (see list)" : $"已移回 {undo.Restored:N0} 项，{undo.Failed.Count:N0} 项失败（详见列表）");
        }
        else
        {
            undo.Message = (L10n.IsEnglish ? $"Unknown transaction type: {transaction.Kind}" : $"未知的事务类型：{transaction.Kind}");
            return undo;
        }

        transaction.State = undo.Failed.Count == 0 ? "undone" : "undo-partial";
        Persist(transaction);
        return undo;
    }

    private static string NewId() =>
        DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];

    private static bool IsSafeId(string id) =>
        id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    private static void Persist(OperationTransaction transaction)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                string file = Path.Combine(DirectoryPath, transaction.Id + ".json");
                File.WriteAllText(
                    file,
                    JsonSerializer.Serialize(transaction, JsonOptions),
                    Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log.Current.Warn(L10n.T("保存操作事务失败：", "Could not save transaction: ") + ex.Message);
            }
        }
    }
}
