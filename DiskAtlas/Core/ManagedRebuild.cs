using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.Core;

internal enum RebuildKind { Files, Text }
internal enum RebuildStatus { Completed, CompletedWithFileErrors, Cancelled, Failed }

internal sealed record RebuildOutcome(
    RebuildStatus Status,
    string Detail,
    bool FileCommitted,
    bool TextCommitted,
    long PendingOcr = 0,
    long InvalidOcr = 0,
    long TextFailed = 0);

internal sealed class RebuildOperation(RebuildKind kind, CancellationToken external)
{
    private readonly CancellationTokenSource _cancel = CancellationTokenSource.CreateLinkedTokenSource(external);
    private readonly TaskCompletionSource<RebuildOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal RebuildKind Kind { get; } = kind;
    internal CancellationToken Token => _cancel.Token;
    internal Task<RebuildOutcome> Completion => _completion.Task;

    internal void Cancel()
    {
        try { _cancel.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void Finish(RebuildOutcome result)
    {
        _completion.TrySetResult(result);
        _cancel.Dispose();
    }
}

public sealed partial class IndexService
{
    internal ExitWorkRegistry ExitWork { get; } = new();
    private readonly object _rebuildGate = new();
    private RebuildOperation? _managedRebuild;
    private volatile bool _exitDrain;
    private bool _protectRebuildSnapshot;

    internal bool ExitDrain => _exitDrain;
    internal event Action? ManagedRebuildChanged;

    internal RebuildOperation? ActiveRebuild
    {
        get
        {
            lock (_rebuildGate)
                return _managedRebuild is { Completion.IsCompleted: false } current ? current : null;
        }
    }

    internal void SetExitDrain(bool value)
    {
        lock (_rebuildGate) _exitDrain = value;
        Content.BlockNewUpdates = value;
        if (value) StopSyncTimer();
        else if (IndexLoaded) StartSyncTimer();
    }

    internal RebuildOperation? BeginRebuild(RebuildKind kind, CancellationToken external = default,
        ExitWorkRegistry.WorkLease? parent = null)
    {
        RebuildOperation job;
        ExitWorkRegistry.WorkLease? tracked;
        lock (_rebuildGate)
        {
            if (_disposed || (_exitDrain && parent == null) || _managedRebuild is { Completion.IsCompleted: false }) return null;
            tracked = ExitWork.TryStart(kind == RebuildKind.Files ? WorkKind.FileIndex : WorkKind.TextIndex, external, parent);
            if (tracked == null) return null;
            job = new RebuildOperation(kind, tracked.Token);
            _managedRebuild = job;
        }
        ReportManagedRebuildChanged();
        _ = Task.Run(async () =>
        {
            using (tracked)
            {
                await RunRebuildAsync(job, tracked).ConfigureAwait(false);
                var result = await job.Completion.ConfigureAwait(false);
                if (result.Status != RebuildStatus.Completed) tracked.Fail(result.Detail);
            }
        });
        return job;
    }

    private void ReportManagedRebuildChanged()
    {
        try { ManagedRebuildChanged?.Invoke(); }
        catch (Exception ex) { _log.Warn(ex.Message); }
    }

    private async Task RunRebuildAsync(RebuildOperation job, ExitWorkRegistry.WorkLease tracked)
    {
        var token = job.Token;
        bool gate = false, protectedSnapshot = false, fileCommitted = false, textCommitted = false;
        Dictionary<char, VolumeIndex>? prior = null;
        VolumeInfo[]? priorVolumes = null;
        ContentSyncReport? textReport = null;
        RebuildOutcome Outcome(RebuildStatus status, string detail) => new(
            status, detail, fileCommitted, textCommitted,
            textReport?.PendingOcr ?? Content.PendingOcr,
            textReport?.InvalidOcr ?? Content.InvalidOcr,
            textReport?.Failed ?? 0);
        RebuildOutcome result = Outcome(RebuildStatus.Failed, "");
        try
        {
            await _buildLock.WaitAsync(token).ConfigureAwait(false);
            gate = true;
            token.ThrowIfCancellationRequested();
            if (job.Kind == RebuildKind.Files)
            {
                // Keep the last on-disk snapshot intact until a complete rebuild can replace it.
                lock (_saveGate)
                {
                    _protectRebuildSnapshot = protectedSnapshot = true;
                    while (_saveRunning)
                    {
                        token.ThrowIfCancellationRequested();
                        Monitor.Wait(_saveGate, 50);
                    }
                    _savePending = false;
                }

                prior = Engine.Letters.Select(l => Engine.GetVolume(l)).OfType<VolumeIndex>().ToDictionary(v => v.Letter);
                priorVolumes = Volumes.Volumes.ToArray();
                SetPhase(IndexPhase.Rebuilding, L10n.T("正在重建文件索引…", "Rebuilding the file index…"));
                Volumes.Discover(_config.Volumes.Count > 0 ? _config.Volumes.Select(v => v[0]) : null);
                if (RestrictedMode)
                    await BuildRestrictedAsync(null, token, requireComplete: true).ConfigureAwait(false);
                else
                {
                    await BuildAsync(Volumes.Volumes.Where(IsIndexable).ToList(), null, token, requireComplete: true)
                        .ConfigureAwait(false);
                    if (_config.IncludeDirectories is { Count: > 0 })
                        await BuildRestrictedAsync(null, token, requireComplete: true).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                SaveSnapshot(token);
                fileCommitted = true;
                prior.Clear();
                if (Engine.TotalNodes >= 1_000_000)
                    ReclaimScanScratch("rebuilt filename snapshot", _log, compact: true);
                SetPhase(IndexPhase.Idle, ReadyStatus());
                Changed?.Invoke();
            }

            bool nativeUi = Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") != "1" ||
                Environment.GetEnvironmentVariable("QUICKFIND_CONTENT_TEST_AUTOSYNC") == "1";
            if (job.Kind == RebuildKind.Text || (nativeUi && _config.ContentIndexEnabled && _config.ContentIndexAutoSync &&
                Engine.TotalNodes != 0))
            {
                token.ThrowIfCancellationRequested();
                if (!_config.ContentIndexEnabled || Engine.TotalNodes == 0)
                    throw new InvalidOperationException(L10n.T("文字索引未启用或文件索引为空。", "The text index is disabled or the file index is empty."));
                textReport = await Content.SyncForRebuildAsync(Engine, Search, job.Kind == RebuildKind.Text, token, tracked)
                    .ConfigureAwait(false);
                textCommitted = !textReport.Skipped && textReport.PendingOcr == 0;
                if (textReport.Skipped)
                    throw new InvalidOperationException(L10n.T("未运行全文索引。", "The full-text index did not run."));
            }

            token.ThrowIfCancellationRequested();
            if (textReport != null && textReport.PendingOcr > 0)
            {
                result = Outcome(RebuildStatus.Failed, L10n.T(
                    $"已保存可用索引；{textReport.PendingOcr:N0} 个文件仍待识别。",
                    $"The usable index was saved; {textReport.PendingOcr:N0} files are still pending OCR."));
                return;
            }
            if (textReport != null && textReport.InvalidOcr + textReport.Failed > 0)
            {
                long count = textReport.InvalidOcr + textReport.Failed;
                result = Outcome(RebuildStatus.CompletedWithFileErrors, L10n.T(
                    $"索引已保存；{count:N0} 个文件未能完整提取文字。",
                    $"The index was saved; text extraction was incomplete for {count:N0} files."));
                return;
            }

            result = Outcome(RebuildStatus.Completed, L10n.T("重建已完成并保存。", "Rebuild completed and saved."));
        }
        catch (OperationCanceledException)
        {
            result = Outcome(RebuildStatus.Cancelled, L10n.T("重建已取消。", "Rebuild canceled."));
        }
        catch (Exception ex)
        {
            if (job.Kind == RebuildKind.Files && !fileCommitted) Volumes.NeedsCheckpoint = true;
            _log.Error(L10n.T("重建失败：", "Rebuild failed: ") + ex.Message);
            result = Outcome(RebuildStatus.Failed, ex.Message);
        }
        finally
        {
            try
            {
                if (prior is not null && !fileCommitted)
                {
                    foreach (char letter in Engine.Letters)
                        if (!prior.ContainsKey(letter)) Engine.RemoveVolume(letter);
                    foreach (var (letter, volume) in prior)
                        if (!ReferenceEquals(Engine.GetVolume(letter), volume)) Engine.ReplaceVolume(letter, volume);
                    if (priorVolumes != null) { Volumes.Volumes.Clear(); Volumes.Volumes.AddRange(priorVolumes); }
                    Changed?.Invoke();
                }
                if (job.Kind == RebuildKind.Files)
                    SetPhase(IndexPhase.Idle, result.Status == RebuildStatus.Completed ? ReadyStatus() : result.Detail);
            }
            catch (Exception ex)
            {
                result = Outcome(RebuildStatus.Failed, ex.Message);
                _log.Error(ex.Message);
            }
            finally
            {
                if (protectedSnapshot)
                    lock (_saveGate) _protectRebuildSnapshot = false;
                if (gate) _buildLock.Release();
                job.Finish(result);
                ReportManagedRebuildChanged();
            }
        }
    }

    private void SaveSnapshot(CancellationToken token)
    {
        long nodes = Engine.TotalNodes;
        if (nodes == 0 && (_hadContentOnce || File.Exists(Paths.IndexFile)))
            throw new IOException(L10n.T("索引为空，未替换现有索引。", "The empty index did not replace the existing index."));
        if (nodes > 0) _hadContentOnce = true;
        Touch();
        SetPhase(IndexPhase.Saving, L10n.T("正在保存索引…", "Saving the index…"));
        Paths.EnsureDirectories();
        IndexStore.Save(Engine, Paths.IndexFile, token);
        Volumes.NeedsCheckpoint = false;
        _lastSave = DateTime.UtcNow;
        _log.Info(L10n.T($"索引已保存：{nodes:N0} 项", $"Saved index: {nodes:N0} entries"));
    }

    internal async Task FinishExitPersistenceAsync(bool saveFileIndex, bool drainContent = false, bool checkpointContent = false)
    {
        await _buildLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (drainContent) await Content.WaitForExitWritersAsync().ConfigureAwait(false);
            if (checkpointContent) await Content.CheckpointBeforeExitAsync().ConfigureAwait(false);
            await Task.Run(() =>
            {
                lock (_saveGate)
                {
                    while (_saveRunning) Monitor.Wait(_saveGate);
                    _savePending = false;
                }
                if (saveFileIndex && Engine.TotalNodes > 0) SaveSnapshot(CancellationToken.None);
            }).ConfigureAwait(false);
        }
        finally
        {
            try { if (Phase == IndexPhase.Saving) SetPhase(IndexPhase.Idle, ReadyStatus()); }
            finally { _buildLock.Release(); }
        }
    }
}
