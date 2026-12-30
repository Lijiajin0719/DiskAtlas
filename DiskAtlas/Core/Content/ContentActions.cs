using System.Reflection;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    private int _manualRequest;
    private int _stopping;
    private CancellationTokenSource? _automaticCancellation;
    private CancellationTokenSource? _manualCancellation;
    private CancellationTokenSource? _activeWorkCts;
    private CancellationTokenSource? _ocrCts;

    internal bool IsStopping => Volatile.Read(ref _stopping) != 0;

    internal bool IsAutomaticSyncRunning
    {
        get
        {
            lock (_syncAdmission) return _automaticCancellation != null;
        }
    }

    internal bool IsIndexingActive(IndexService service) =>
        IsBusy || OcrBusy || Volatile.Read(ref _manualRequest) != 0 ||
        service.ActiveRebuild is { Kind: RebuildKind.Text };

    internal bool IsStoppable(IndexService service) =>
        IsIndexingActive(service) ||
        (service.IsBusy && service.Phase is IndexPhase.Building or IndexPhase.DegradedScanning or IndexPhase.Rebuilding);

    private void ClearStoppingIfIdle(IndexService? service = null)
    {
        if (!IsBusy && !OcrBusy && Volatile.Read(ref _manualRequest) == 0 &&
            (service == null || (service.ActiveRebuild == null && !service.IsBusy)))
            Volatile.Write(ref _stopping, 0);
    }

    internal void RequestStop(IndexService service)
    {
        Interlocked.Exchange(ref _stopping, 1);
        Interlocked.Exchange(ref _autoClaimed, 1);
        CancellationTokenSource? syncCts, autoCts, manualCts, ocrCts;
        lock (_syncAdmission)
        {
            syncCts = _activeWorkCts;
            autoCts = _automaticCancellation;
            manualCts = _manualCancellation;
        }
        lock (_ocrAdmission) ocrCts = _ocrCts;
        try { manualCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { syncCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { autoCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { ocrCts?.Cancel(); } catch (ObjectDisposedException) { }
        if (service.ActiveRebuild is { } rebuild) rebuild.Cancel();
        if (service.IsBusy && service.Phase is IndexPhase.Building or IndexPhase.DegradedScanning or IndexPhase.Rebuilding)
            service.CancelPending();
        SetStatus(L10n.T("正在停止索引，已保存的进度将保留…", "Stopping indexing; saved progress will be kept…"));
        ClearStoppingIfIdle(service);
        NotifyChanged();
    }

    private async Task YieldAutomaticUpdateAsync()
    {
        Task<ContentSyncReport>? automatic;
        Task callbacks;
        lock (_syncAdmission)
        {
            if (_automaticCancellation == null) return;
            callbacks = _automaticCancellation.CancelAsync();
            automatic = _currentSync;
        }
        await callbacks.ConfigureAwait(false);
        if (automatic != null)
        {
            try { await automatic.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    public static async Task RunPageSyncAsync(IndexService service, Control owner, Control indexStatus,
        Control updateButton, Control rebuildButton, bool enabled, bool rebuild)
    {
        var content = service.Content;
        if (!enabled)
        {
            indexStatus.Text = L10n.T("文字索引已在设置中停用", "Content index is disabled in Settings");
            return;
        }
        if (service.ExitDrain) return;

        // While indexing is active, clicking the update button acts as "Stop indexing".
        if (!rebuild && content.IsStoppable(service))
        {
            content.RequestStop(service);
            RefreshPageActions(service, indexStatus, updateButton, rebuildButton, null, enabled);
            return;
        }

        if (service.ActiveRebuild != null ||
            (rebuild && content.IsIndexingActive(service) && !content.IsAutomaticSyncRunning) ||
            Interlocked.CompareExchange(ref content._manualRequest, 1, 0) != 0) return;

        int thread = Environment.CurrentManagedThreadId;
        Task OnUi(Action action) => UI.Ui.OnOwnerThreadAsync(owner, thread, action);
        CancellationTokenSource? manualCts = null;
        try
        {
            Volatile.Write(ref content._stopping, 0);
            using var request = service.ExitWork.TryStart(WorkKind.TextIndex, content._lifetime.Token);
            if (request == null) return;
            manualCts = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            lock (content._syncAdmission) content._manualCancellation = manualCts;
            var token = manualCts.Token;
            RefreshPageActions(service, indexStatus, updateButton, rebuildButton, null, enabled);
            if (FileIndexUnavailable(service))
            {
                indexStatus.Text = L10n.T("已接收请求，正在等待文件索引就绪…", "Request queued; waiting for the file index…");
                while (FileIndexUnavailable(service)) await Task.Delay(50, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (service.Engine.TotalNodes == 0)
                throw new InvalidOperationException(L10n.T("文件索引为空，请先建立文件索引。", "The file index is empty; build the file index first."));
            if (content.IsAutomaticSyncRunning)
            {
                await OnUi(() => indexStatus.Text = L10n.T("正在切换到手动任务，已保存的批次将保留…", "Switching to the requested task; saved batches are retained…"));
                await content.YieldAutomaticUpdateAsync().ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            string? result = null;
            if (rebuild)
            {
                var operation = service.BeginRebuild(RebuildKind.Text, token, request);
                if (operation == null) throw new InvalidOperationException(L10n.T("已有重建任务正在运行。", "Another rebuild is already running."));
                var outcome = await operation.Completion.ConfigureAwait(false);
                result = outcome.Detail;
            }
            else
            {
                var report = await content.Schedule(service.Engine, service.Search, false, false, null, token,
                    parent: request, retryPendingOcr: true).ConfigureAwait(false);
                if (!content.OcrBusy)
                {
                    long pending = content.PendingTotal;
                    result = report.Skipped
                        ? L10n.T("已有文字索引任务正在运行。", "Another text indexing task is running.")
                        : pending > 0
                            ? L10n.T($"已索引 {content.IndexedDocs:N0} · 待识别 {pending:N0}",
                                $"{content.IndexedDocs:N0} indexed · {pending:N0} pending")
                            : L10n.T($"文字索引：{content.IndexedDocs:N0} 个文档 · {UI.Ui.FormatSize(content.IndexedBytes)}",
                                $"Text index: {content.IndexedDocs:N0} docs · {UI.Ui.FormatSize(content.IndexedBytes)}");
                }
            }
            if (result != null) await OnUi(() => indexStatus.Text = result);
        }
        catch (OperationCanceledException)
        {
            await OnUi(() => indexStatus.Text = L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained."));
        }
        catch (Exception error)
        {
            Log.Current.Warn("Manual text index request: " + error);
            await OnUi(() => indexStatus.Text = L10n.T("文字索引更新失败：", "Text index update failed: ") + error.Message);
        }
        finally
        {
            lock (content._syncAdmission)
            {
                if (ReferenceEquals(content._manualCancellation, manualCts)) content._manualCancellation = null;
            }
            manualCts?.Dispose();
            Volatile.Write(ref content._manualRequest, 0);
            content.ClearStoppingIfIdle(service);
            await OnUi(() => RefreshPageActions(service, indexStatus, updateButton, rebuildButton, null, enabled));
        }
    }

    private static FieldInfo? _commandActiveField;
    private static FieldInfo? _surfaceDotField;

    private static void SetCommandActive(Control button, bool active)
    {
        var field = _commandActiveField ??= button.GetType().GetField("Active", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field == null || field.FieldType != typeof(bool)) return;
        if ((bool)field.GetValue(button)! == active) return;
        field.SetValue(button, active);
        button.Invalidate();
    }

    private static void SetChipDot(Control indexStatus, Color dot)
    {
        if (indexStatus.Parent is not { } chip) return;
        var field = _surfaceDotField ??= chip.GetType().GetField("Dot", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field == null || field.FieldType != typeof(Color)) return;
        if ((Color)field.GetValue(chip)! == dot) return;
        field.SetValue(chip, dot);
        chip.Invalidate();
    }

    public static void RefreshPageActions(IndexService service, Control indexStatus, Control updateButton,
        Control rebuildButton, Control? progressLine, bool enabled)
    {
        if (indexStatus.IsDisposed || indexStatus.Disposing) return;
        var content = service.Content;
        bool manual = Volatile.Read(ref content._manualRequest) != 0;
        bool active = content.IsStoppable(service);
        if (!active && content.IsStopping) content.ClearStoppingIfIdle(service);
        bool stopping = content.IsStopping && active;
        bool fileUnavailable = FileIndexUnavailable(service);
        bool waitingForFileLoad = manual && fileUnavailable && service.Phase == IndexPhase.Loading;

        string desiredText = stopping
            ? L10n.T("正在停止…", "Stopping…")
            : active
                ? L10n.T("停止索引", "Stop indexing")
                : L10n.T("更新文字索引", "Update text index");
        if (updateButton.Text != desiredText)
        {
            updateButton.Text = desiredText;
            updateButton.Parent?.PerformLayout();
        }
        SetCommandActive(updateButton, active);

        updateButton.Enabled = enabled && !service.ExitDrain && !content.OpeningSavedIndex &&
            (active ? !stopping : service.ActiveRebuild == null);
        bool canRebuild = enabled && !service.ExitDrain && service.ActiveRebuild == null &&
            !content.OpeningSavedIndex && !stopping &&
            (!active || (content.IsAutomaticSyncRunning && !manual && !fileUnavailable));
        rebuildButton.Enabled = canRebuild;
        if (!enabled) return;

        if (waitingForFileLoad)
        {
            indexStatus.Text = L10n.T("已接收请求，文件索引就绪后自动执行…", "Request queued; it will run when the file index is ready…");
            return;
        }
        if (fileUnavailable)
        {
            indexStatus.Text = service.Phase is IndexPhase.Building or IndexPhase.DegradedScanning or IndexPhase.Rebuilding
                ? L10n.T("正在建立文件索引…", "Building file index…")
                : L10n.T("正在加载本地文件索引…", "Loading local file index…");
            return;
        }
        if (content.ProgressEstimate is { } progress && (content.IsBusy || content.OcrBusy))
        {
            var count = content.IndexedDocs;
            string label = L10n.T($"已索引 {count:N0}", $"{count:N0} indexed");
            indexStatus.Text = progress.Paused ? content.Status : label + " · " + progress.Stage;
            if (progressLine != null && !progress.Paused)
            {
                bool journal = progress.Stage.Contains("盘变更") || progress.Stage.Contains("盘删除记录") ||
                    progress.Stage.StartsWith("Syncing ", StringComparison.Ordinal) || progress.Stage.EndsWith(" deletions", StringComparison.Ordinal);
                if (journal)
                {
                    double mb = progress.Done / 1048576d, all = progress.Total / 1048576d;
                    string rate = progress.ItemsPerSecond > 0 ? $" · {progress.ItemsPerSecond / 1048576d:N1} MB/s" : "";
                    progressLine.Text = $"{mb:N1} / {all:N1} MB{rate}";
                }
                else if (progress.Total == 0 && progress.Stage is var name && (name == PreparingStage || name == CheckingPaths))
                    progressLine.Text = content.Status;
            }
            if (progress.Stage == CleanupStage && progressLine != null && !progress.Paused)
            {
                string current = progressLine.Text;
                if (current.StartsWith("已处理 ", StringComparison.Ordinal)) progressLine.Text = "已清理 " + current[4..];
                else if (current.StartsWith("Processed ", StringComparison.Ordinal)) progressLine.Text = "Removed " + current[10..];
            }
            if (progress.Paused && progressLine != null) progressLine.Text = progress.Stage + " · " + content.Status;
            return;
        }
        if (!active && !content.OpeningSavedIndex && content.StorageNotice == null)
        {
            long pendingTotal = content.PendingTotal;
            long invalidOcr = content.InvalidOcr;
            if (pendingTotal > 0)
            {
                indexStatus.Text = invalidOcr > 0
                    ? L10n.T($"已索引 {content.IndexedDocs:N0} · 待识别 {pendingTotal:N0} · {invalidOcr:N0} 项异常",
                        $"{content.IndexedDocs:N0} indexed · {pendingTotal:N0} pending · {invalidOcr:N0} unreadable")
                    : L10n.T($"已索引 {content.IndexedDocs:N0} · 待识别 {pendingTotal:N0}",
                        $"{content.IndexedDocs:N0} indexed · {pendingTotal:N0} pending");
                SetChipDot(indexStatus, UI.Theme.Current.Warning);
            }
        }
    }
}
