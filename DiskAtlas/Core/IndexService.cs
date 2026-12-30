using System.Diagnostics;
using System.Runtime;
using Infra = DiskAtlas.Infra;
using DiskAtlas.Infra;
using DiskAtlas.Core.Content;
using DiskAtlas.Core.Search;
using DiskAtlas.Core.Stats;
using DiskAtlas.Core.Rules;
using DiskAtlas.Core.Volume;

namespace DiskAtlas.Core;

public enum IndexPhase
{
    Idle,
    Discovering,
    Loading,
    Building,
    DegradedScanning,
    Syncing,
    Saving,
    Rebuilding,
}

/// <summary>Volume discovery, full/incremental builds, degraded scan mode, persistence and scheduled USN sync.</summary>
public sealed partial class IndexService : IDisposable
{
    private readonly AppConfig _config;
    private readonly Log _log;
    private System.Threading.Timer? _syncTimer;
    private CancellationTokenSource? _buildCts;
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private bool _disposed;

    public IndexService(AppConfig config, Log log) : this(config, log, false) { }

    internal IndexService(AppConfig config, Log log, bool deferContentOpening)
    {
        _config = config;
        _log = log;
        var probe = new WinFileProbe();
        Engine = new IndexEngine { Probe = probe };
        Volumes = new VolumeManager(Engine, probe, Math.Max(10_000, config.MaxMftRecords));
        Search = new SearchEngine(Engine) { ChineseAssistEnabled = config.ChineseSearchAssist, ExitWork = ExitWork };
        Stats = new StatsEngine(Engine);
        Operations = new OperationLog();
        Rules = new RuleEngine(RuleEngine.Default());
        Duplicates = new DuplicateFinder(Engine);
        Content = new ContentIndexService(null, deferContentOpening)
        {
            OcrEnabled = config.ContentOcrEnabled,
            ExitWork = ExitWork,
            YieldToFileIndex = () => IsBusy || Phase is IndexPhase.Building or IndexPhase.Rebuilding or IndexPhase.DegradedScanning
        };
        Content.ApplyTypeScope(config.ContentIndexTypeMode, config.ContentIndexCustomExtensions, config.ContentIndexScopePending);
        Content.TypeScopeCommitted += () =>
        {
            if (!Content.TypeScopePending && _config.ContentIndexScopePending)
            {
                _config.ContentIndexScopePending = false;
                if (!string.IsNullOrEmpty(Paths.DataDir))
                    _config.Save(Paths.ConfigFile);
            }
        };
        IsAdministrator = Infra.CrashHandler.IsAdministrator();
    }

    public bool ApplyContentTypeScope(ContentIndexTypeMode mode, IEnumerable<string>? extensions)
    {
        if (!Enum.IsDefined(mode)) mode = ContentIndexTypeMode.Default;
        string[] normalized = ContentIndexService.NormalizeExtensions(extensions);
        return Content.ApplyTypeScope(mode, normalized, pending: true, saveChoice: () =>
        {
            _config.ContentIndexTypeMode = mode;
            _config.ContentIndexCustomExtensions = normalized;
            _config.ContentIndexScopePending = true;
        });
    }

    public IndexEngine Engine { get; }

    public DiskAtlas.Core.Content.ContentIndexService Content { get; }

    public VolumeManager Volumes { get; }

    public SearchEngine Search { get; }

    public StatsEngine Stats { get; }

    public OperationLog Operations { get; }

    public RuleEngine Rules { get; set; }

    public DuplicateFinder Duplicates { get; }

    public bool IsAdministrator { get; }

    public bool RestrictedMode => !IsAdministrator;

    /// <summary>Manual pause from tray or settings.</summary>
    public bool Paused { get; set; }

    /// <summary>Temporary pause from quiet mode; kept separate so it never overwrites the manual flag.</summary>
    public bool QuietPaused { get; private set; }

    /// <summary>Background loops must check this, not <see cref="Paused"/> alone.</summary>
    public bool IsPaused => Paused || QuietPaused;

    public void SetQuietPause(bool quiet)
    {
        if (QuietPaused == quiet)
        {
            return;
        }

        QuietPaused = quiet;
        Changed?.Invoke();
    }

    public bool IsBusy => _buildCts is not null;

    public IndexPhase Phase { get; private set; } = IndexPhase.Idle;

    public double Progress { get; private set; }

    /// <summary>True when the phase has no known total (directory scans); the UI shows an indeterminate state.</summary>
    public bool ProgressIndeterminate { get; private set; }

    public string Status { get; private set; } = string.Empty;

    /// <summary>Live numbers (items, rate, time left) for the running build, scan or sync.</summary>
    public IndexActivity Activity { get; private set; } = IndexActivity.None;

    public bool IndexLoaded { get; private set; }

    public event Action? Changed;

    public event Action<IndexPhase, string>? PhaseChanged;

    public event Action<string, string>? Problem; // title, detail

    private void SetPhase(IndexPhase phase, string status)
    {
        Phase = phase;
        Status = status;
        // A new build starts from 0%, not the previous phase's 100%.
        if (phase is IndexPhase.Building or IndexPhase.Rebuilding or IndexPhase.DegradedScanning)
        {
            Progress = 0;
        }
        // Every phase change clears the indeterminate state; otherwise cancel or failure leaves the UI "scanning".
        ProgressIndeterminate = false;
        ResetActivity(active: phase is IndexPhase.Building or IndexPhase.Rebuilding or
            IndexPhase.DegradedScanning or IndexPhase.Syncing);
        PhaseChanged?.Invoke(phase, status);
    }

    private readonly object _activityGate = new();
    private readonly System.Diagnostics.Stopwatch _activityWatch = new();
    private long _activityDone, _activityTotal, _activityBytesDone, _activityBytesTotal;
    private long _activityNotifyTicks = long.MinValue;
    private bool _activityActive;

    private void ResetActivity(bool active)
    {
        lock (_activityGate)
        {
            _activityDone = _activityTotal = _activityBytesDone = _activityBytesTotal = 0;
            Activity = IndexActivity.None;
            _activityActive = active;
            _activityWatch.Restart();
            _activityNotifyTicks = long.MinValue;
        }
    }

    /// <summary>Records bulk progress from worker threads and notifies the UI at most ~5 times/s.</summary>
    internal void ReportActivity(ScanWork work)
    {
        long now = Environment.TickCount64;
        lock (_activityGate)
        {
            if (!_activityActive)
            {
                return;
            }

            _activityDone = work.Done;
            _activityTotal = work.Total;
            if (work.BytesTotal > 0)
            {
                _activityBytesDone = work.BytesDone;
                _activityBytesTotal = work.BytesTotal;
            }

            double seconds = _activityWatch.Elapsed.TotalSeconds;
            double rate = seconds > 0.05 ? _activityDone / seconds : 0;
            TimeSpan? remaining = null;
            if (_activityTotal > 0 && rate > 0 && _activityDone < _activityTotal)
            {
                remaining = TimeSpan.FromSeconds((_activityTotal - _activityDone) / rate);
            }
            else if (_activityBytesTotal > 0 && _activityBytesDone < _activityBytesTotal)
            {
                double byteRate = _activityBytesDone / Math.Max(0.05, seconds);
                if (byteRate > 0)
                {
                    remaining = TimeSpan.FromSeconds((_activityBytesTotal - _activityBytesDone) / byteRate);
                }
            }

            Activity = new IndexActivity(_activityDone, _activityTotal, rate, remaining, _activityBytesDone, _activityBytesTotal);
        }

        if (now - Interlocked.Read(ref _activityNotifyTicks) < 200)
        {
            return;
        }

        Interlocked.Exchange(ref _activityNotifyTicks, now);
        PhaseChanged?.Invoke(Phase, Status);
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>
    /// Sole conversion point: internal reporting uses 0-100, while <see cref="Progress"/> is 0-1 for all consumers.
    /// </summary>
    internal static double ToProgressFraction(double percent) =>
        Math.Clamp(percent / 100.0, 0d, 1d);

    private void PublishProgress(double percent)
    {
        Progress = ToProgressFraction(percent);
        ProgressIndeterminate = false;
        PhaseChanged?.Invoke(Phase, Status);
    }

    private void PublishIndeterminate()
    {
        ProgressIndeterminate = true;
        PhaseChanged?.Invoke(Phase, Status);
    }

    /// <summary>Loads the index from disk, otherwise builds it.</summary>
    public Task InitializeAsync(IProgress<double>? progress, CancellationToken external)
    {
        var work = ExitWork.TryStart(WorkKind.FileIndex, external);
        return work == null ? Task.CompletedTask : Task.Run(() => InitializeCoreAsync(progress, work));
    }

    private async Task InitializeCoreAsync(IProgress<double>? progress, ExitWorkRegistry.WorkLease work)
    {
        using var admitted = work;
        await _buildLock.WaitAsync(work.Token).ConfigureAwait(false);
        _buildCts = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        var ct = _buildCts.Token;

        try
        {
            SetPhase(IndexPhase.Discovering, L10n.T("正在发现磁盘卷…", "Finding volumes…"));
            Volumes.Discover(string.IsNullOrWhiteSpace(_config.Volumes.FirstOrDefault()) ? null : _config.Volumes.Select(v => v[0]));
            var usable = Volumes.Volumes.Where(v => IsIndexable(v)).ToList();
            progress?.Report(5);

            SetPhase(IndexPhase.Loading, L10n.T("正在读取本地索引…", "Loading the local index…"));
            Volumes.SnapshotPath = Infra.Paths.IndexFile;
            var loaded = IndexStore.Load(Engine, Infra.Paths.IndexFile);
            if (loaded.Success && loaded.NodeCount > 0)
            {
                _log.Info((L10n.IsEnglish ? $"Loaded {loaded.NodeCount} index entries; volumes: {string.Join(", ", loaded.Volumes)}" : $"已从磁盘加载索引：{loaded.NodeCount} 个节点，卷 {string.Join(", ", loaded.Volumes)}"));
            }
            else
            {
                if (loaded.Corrupted || loaded.Obsolete)
                {
                    _log.Warn((L10n.IsEnglish ? $"Index unavailable; rebuilding: {loaded.Error}" : $"索引不可用：{loaded.Error}，将重建"));
                    TryBackupIndex();
                }
            }

            if (loaded.BadVolumes.Count > 0)
            {
                // Volumes that failed validation were not registered; needsBuild rebuilds them below.
                _log.Warn((L10n.IsEnglish ? $"Index validation failed; rebuilding {string.Join(", ", loaded.BadVolumes)} ({loaded.Error})" : $"索引自检未通过，本次将重建：{string.Join("、", loaded.BadVolumes)}（{loaded.Error}）"));
            }

            if (loaded.DuplicatesDropped > 0)
            {
                _log.Info((L10n.IsEnglish ? $"Removed {loaded.DuplicatesDropped:N0} duplicate DOS name entries (about {loaded.DuplicatesDropped * 56 / 1024 / 1024:N0} MB)" : $"已清理同一文件的 DOS 短名重复记录：{loaded.DuplicatesDropped:N0} 条（省下约 {loaded.DuplicatesDropped * 56 / 1024 / 1024:N0} MB）"));
            }

            if (loaded.Repaired.Count > 0)
            {
                // Rebuilt directory tables must be written back (indexChanged is set below).
                _log.Warn((L10n.IsEnglish ? $"Repaired index folder table: {string.Join(", ", loaded.Repaired)} ({loaded.Error})" : $"索引目录表已自愈：{string.Join("、", loaded.Repaired)}（{loaded.Error}）"));
            }

            progress?.Report(15);

            var needsBuild = new List<VolumeInfo>();
            bool indexChanged = loaded.Repaired.Count > 0;
            foreach (var volume in usable)
            {
                // Open read-only to read the current JournalId, which decides whether the stored index is valid.
                if (volume.IsNtfs && volume.JournalId == 0)
                {
                    Volumes.TryOpenVolume(volume, createJournalIfMissing: false);
                }

                var existing = Engine.GetVolume(volume.Letter);
                bool matches = existing is not null &&
                               existing.Count > 0;
                if (matches && volume.IsNtfs)
                {
                    // A JournalId match (or both journals absent) means the stored index is still valid.
                    matches = volume.JournalId == 0
                        ? existing!.JournalId == 0
                        : existing!.JournalId == volume.JournalId;
                }

                if (matches)
                {
                    volume.Indexed = true;
                    volume.NodeCount = existing!.Count;
                    volume.Access = volume.IsNtfs ? VolumeAccess.Full : VolumeAccess.Degraded;
                    volume.AccessReason = L10n.T("已从本地索引加载", "Loaded from local index");
                    volume.NextUsn = existing.NextUsn;
                    volume.JournalId = existing.JournalId;
                    volume.Mode = existing.FileSystem == "SCAN" ? IndexMode.DirectoryScan : IndexMode.Mft;
                    continue;
                }

                needsBuild.Add(volume);
            }

            // MFT covers whole volumes in admin mode, so drop the stale '~' scan pseudo-volume.
            if (!RestrictedMode)
            {
                var staleScan = Engine.GetVolume('~');
                if (staleScan is not null && staleScan.Count > 0)
                {
                    Engine.RemoveVolume('~');
                    // Mark the index changed, or the removal stays in memory and stale entries reload every start.
                    indexChanged = true;
                    _log.Info((L10n.IsEnglish ? $"Removed the restricted-mode virtual volume ({staleScan.Count:N0} entries) and saved the index" : $"已丢弃受限时期的目录扫描虚拟卷（{staleScan.Count:N0} 项），并回写索引"));
                }
            }

            if (RestrictedMode)
            {
                VolumeIndex? existingScan = Engine.GetVolume('~');
                bool hasScanIndex = existingScan is not null && existingScan.Count > 0;
                foreach (var volume in usable)
                {
                    volume.Access = VolumeAccess.NoPermission;
                    volume.AccessReason = L10n.T("需要管理员权限才能读取 USN Journal/MFT（当前为受限模式）", "Reading the USN Journal and MFT requires administrator access.");
                }

                if (hasScanIndex)
                {
                    var pseudoExisting = Volumes.Volumes.FirstOrDefault(v => v.Letter == '~');
                    if (pseudoExisting is not null)
                    {
                        pseudoExisting.Indexed = true;
                        pseudoExisting.NodeCount = existingScan!.Count;
                        pseudoExisting.Access = VolumeAccess.Degraded;
                        pseudoExisting.Mode = IndexMode.DirectoryScan;
                        pseudoExisting.LastFullBuildUtc = existingScan.LastFullBuildUtc;
                        pseudoExisting.LastSyncUtc = existingScan.LastSyncUtc;
                    }
                    _log.Info(L10n.T("受限模式：已从本地索引加载目录扫描结果", "Restricted mode: directory scan results loaded from the local index"));
                }
                else
                {
                    Problem?.Invoke(L10n.T("当前为受限模式", "Restricted mode"),
                        L10n.T("目前只能索引用户目录和手动添加的目录，全盘文件暂时搜不到。\n", "Only user folders and manually added folders are indexed in this mode.\n") +
                        L10n.T("以管理员身份重新运行，即可启用全盘 MFT/USN 索引。", "Restart as administrator to enable full-drive MFT/USN indexing."));
                    _log.Warn(L10n.T("受限模式：只扫描用户目录", "Restricted mode: scanning user folders only"));
                    await BuildRestrictedAsync(progress, ct, observed: work).ConfigureAwait(false);
                    indexChanged = true;
                }
            }
            else
            {
                if (needsBuild.Count > 0)
                {
                    await BuildAsync(needsBuild, progress, ct, observed: work).ConfigureAwait(false);
                    indexChanged = true;
                }

                if (_config.IncludeDirectories.Count > 0)
                {
                    await BuildRestrictedAsync(progress, ct, observed: work).ConfigureAwait(false);
                    indexChanged = true;
                }
            }

            ct.ThrowIfCancellationRequested();
            if (indexChanged || loaded.Corrupted || loaded.Obsolete || loaded.Missing || loaded.NeedsUpgrade || loaded.NeedsCheckpoint)
            {
                SaveSnapshot(ct);
                if (Engine.TotalNodes >= 1_000_000)
                    ReclaimScanScratch("filename snapshot", _log, compact: true);
            }
            StartupMemory("filename ready", _log);
            PublishInitialIndexReady(work);
            StartIdleTrimmer();

            // Insight hooks never block startup: WatchService binds the index for event path resolution;
            // WeeklyDigest generates once per week, fire-and-forget.
            try
            {
                Insights.WatchService.Current.Attach(Engine);
                Insights.WeeklyDigest.AutoGenerate(Engine, _config, _log);
            }
            catch (Exception ex)
            {
                _log.Warn(L10n.T("洞察后台任务启动失败：", "Could not start the background insights task: ") + ex.Message);
            }
        }
        catch (OperationCanceledException)
        {
            work.Fail(L10n.T("文件索引已取消。", "The file index was canceled."));
            SetPhase(IndexPhase.Idle, L10n.T("索引构建已取消", "Index build cancelled"));
        }
        catch (Exception ex)
        {
            work.Fail(ex.Message);
            Volumes.NeedsCheckpoint = true;
            _log.Error((L10n.IsEnglish ? $"Index initialization failed: {ex}" : $"初始化索引失败：{ex}"));
            SetPhase(IndexPhase.Idle, L10n.T("索引初始化失败：", "Index initialization failed: ") + ex.Message);
            Problem?.Invoke(L10n.T("索引初始化失败", "Index initialization failed"), ex.Message);
        }
        finally
        {
            _buildCts?.Dispose();
            _buildCts = null;
            _buildLock.Release();
            if (!IndexLoaded) Changed?.Invoke();
        }

        StartSyncTimer();
    }

    internal void PublishInitialIndexReady(ExitWorkRegistry.WorkLease? parent = null)
    {
        ContentIndexService.BindFileIndex(this, _config, _buildLock);
        IndexLoaded = true;
        SetPhase(IndexPhase.Idle, ReadyStatus());
        PublishProgress(100);
        Changed?.Invoke();
        TriggerContentAutoSync(parent);
    }

    internal static void StartupMemory(string phase, Log log)
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        log.Info($"Memory phase={phase}; workset={process.WorkingSet64}; private={process.PrivateMemorySize64}; gcUsed={GC.GetTotalMemory(false)}; gcCommitted={gc.TotalCommittedBytes}; gcFragmented={gc.FragmentedBytes}.");
    }

    private static void ReclaimScanScratch(string phase, Log log, bool compact = false)
    {
        if (IndexMemoryPressure.Read().Free >= 3L * 1024 * 1024 * 1024)
        {
            StartupMemory(phase, log);
            return;
        }
        StartupMemory(phase + " before reclaim", log);
        if (compact) GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compact);
        StartupMemory(phase + " after reclaim", log);
    }

    internal void TriggerContentAutoSync(ExitWorkRegistry.WorkLease? parent = null)
    {
        if (_disposed || (ExitDrain && parent == null) || ActiveRebuild != null || !_config.ContentIndexEnabled || !_config.ContentIndexAutoSync) return;
        bool headless = Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1";
        if (headless && Environment.GetEnvironmentVariable("QUICKFIND_CONTENT_TEST_AUTOSYNC") != "1") return;
        if ((!headless && !IndexLoaded) || Phase != IndexPhase.Idle || Engine.TotalNodes == 0) return;
        _ = Content.AutoSyncAsync(Engine, Search, parent)
            .ContinueWith(t => _log.Warn(t.Exception!.GetBaseException().Message),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Status text only; counts, volumes and mode are displayed on the right side.</summary>
    private string ReadyStatus() => RestrictedMode ? L10n.T("索引就绪（受限模式）", "Index ready (restricted mode)") : L10n.T("索引就绪", "Index ready");

    private bool IsIndexable(VolumeInfo volume)
    {
        if (volume.Access == VolumeAccess.Unsupported || volume.IsNetwork)
        {
            return false;
        }

        if (!volume.IsFixed && !_config.Volumes.Contains(volume.Root, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private async Task BuildAsync(List<VolumeInfo> volumes, IProgress<double>? progress, CancellationToken ct,
        bool requireComplete = false, ExitWorkRegistry.WorkLease? observed = null)
    {
        SetPhase(IndexPhase.Building, (L10n.IsEnglish ? $"Indexing {volumes.Count} volumes from USN/MFT…" : $"正在从 USN/MFT 构建 {volumes.Count} 个卷的索引…"));
        PublishProgress(0);
        double baseProgress = 15;
        double slice = 75.0 / volumes.Count;
        long previousDone = 0;
        long previousTotal = 0;
        long volumeDone = 0;
        long volumeTotal = 0;

        // Cumulative numbers across volumes: finished volumes plus the one being read.
        void ReportWork(ScanWork work)
        {
            volumeDone = work.Done;
            volumeTotal = work.Total;
            ReportActivity(new ScanWork(previousDone + work.Done, work.Total > 0 ? previousTotal + work.Total : 0));
        }

        for (int i = 0; i < volumes.Count; i++)
        {
            previousDone += volumeDone;
            previousTotal += volumeTotal;
            volumeDone = 0;
            volumeTotal = 0;
            var volume = volumes[i];
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (!volume.IsNtfs)
            {
                if (_config.Volumes.Contains(volume.Root, StringComparer.OrdinalIgnoreCase))
                {
                    double scanProgress = baseProgress;
                    var progressAdapter = new Progress<double>(p =>
                    {
                        PublishProgress(scanProgress + p / 100.0 * slice);
                    });
                    // Directory scan totals are unknown up front; report indeterminate instead of a frozen 0%.
                    PublishIndeterminate();
                    var built = Volumes.BuildScan(volume.Letter, volume.Root, new[] { volume.Root }, ExcludedSet(), progressAdapter, ct,
                        new DirectProgress<ScanWork>(ReportWork));
                    if (built is not null)
                    {
                        Engine.ReplaceVolume(volume.Letter, built);
                        volume.Indexed = true;
                        volume.NodeCount = built.Count;
                        volume.Access = VolumeAccess.Degraded;
                        volume.AccessReason = L10n.T("非 NTFS 卷，已降级为目录扫描", "Non-NTFS volume: using a directory scan");
                        volume.Mode = IndexMode.DirectoryScan;
                        _log.Warn((L10n.IsEnglish ? $"{volume.Root}: using a directory scan on this non-NTFS volume ({built.Count} entries)" : $"{volume.Root} 非 NTFS，已降级为目录扫描（{built.Count} 项）"));
                        Changed?.Invoke();
                    }
                    else
                    {
                        ct.ThrowIfCancellationRequested();
                        string detail = $"{volume.Root}: " + L10n.T("未能完成目录扫描", "Folder scan could not complete");
                        observed?.Fail(detail);
                        if (requireComplete) throw new IOException(detail);
                    }
                }
                else
                {
                    volume.Access = VolumeAccess.Unsupported;
                    volume.AccessReason = (L10n.IsEnglish ? $"The {volume.FileSystem} file system does not support MFT/USN. To index this volume, add it manually in Settings." : $"文件系统 {volume.FileSystem} 不支持 MFT/USN；如需索引请在设置中手动添加该卷");
                }
            }
            else
            {
                if (!Volumes.TryOpenVolume(volume, createJournalIfMissing: true))
                {
                    Problem?.Invoke(
                        (L10n.IsEnglish ? $"{volume.Root}: could not open the USN Journal" : $"{volume.Root} 无法打开 USN Journal"),
                        volume.AccessReason + Environment.NewLine + L10n.T("请尝试以管理员身份运行 DiskAtlas。", "Try running DiskAtlas as administrator."));
                    _log.Warn((L10n.IsEnglish ? $"{volume.Root}: could not open volume: {volume.AccessReason}" : $"{volume.Root} 无法打开：{volume.AccessReason}"));
                    observed?.Fail($"{volume.Root}: {volume.AccessReason}");
                    if (requireComplete) throw new IOException($"{volume.Root}: {volume.AccessReason}");
                    if (volume.IsFixed)
                    {
                        volume.Indexed = Engine.GetVolume(volume.Letter) != null;
                    }
                    continue;
                }

                PublishProgress(baseProgress + i * slice);
                var localProgress = new Progress<double>(p => PublishProgress(baseProgress + i * slice + p / 100.0 * slice));
                var excluded = ExcludedSet();
                var target = volume;
                var workAdapter = new DirectProgress<ScanWork>(ReportWork);
                // Full MFT enumeration is CPU/IO heavy; keep it off the UI thread.
                var built = await Task.Run(
                    () => Volumes.BuildFull(target, localProgress, ct, excluded, workAdapter),
                    ct).ConfigureAwait(false);
                if (built is null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    Problem?.Invoke((L10n.IsEnglish ? $"{volume.Root}: indexing failed" : $"{volume.Root} 索引失败"), L10n.T("已跳过该卷，可在托盘菜单重建索引后重试。", "This volume was skipped. Rebuild the index from the tray menu to try again."));
                    _log.Error((L10n.IsEnglish ? $"{volume.Root}: full indexing failed" : $"{volume.Root} 全量索引失败"));
                    string detail = $"{volume.Root}: " + L10n.T("该卷未能建立索引", "Volume indexing did not complete");
                    observed?.Fail(detail);
                    if (requireComplete) throw new IOException(detail);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                built.Letter = volume.Letter;
                Engine.ReplaceVolume(volume.Letter, built);
                volume.Indexed = true;
                volume.NodeCount = built.Count;
                volume.Mode = IndexMode.Mft;
                volume.Access = VolumeAccess.Full;
                volume.NextUsn = built.NextUsn;
                volume.JournalId = built.JournalId;
                volume.LastFullBuildUtc = DateTime.UtcNow;
                _log.Info((L10n.IsEnglish ? $"{volume.Root}: indexed {built.Count:N0} entries" : $"{volume.Root} 完成索引：{built.Count:N0} 项"));
                Changed?.Invoke();
                await Task.Yield();
            }

            baseProgress += slice;
        }

        progress?.Report(90);
        // Saving is the caller's job (InitializeAsync / RebuildAsync); avoids double writes per build.
        Changed?.Invoke();
    }

    private async Task BuildRestrictedAsync(IProgress<double>? progress, CancellationToken ct,
        bool requireComplete = false, ExitWorkRegistry.WorkLease? observed = null)
    {
        SetPhase(IndexPhase.DegradedScanning, RestrictedMode ? L10n.T("受限模式：正在扫描用户目录…", "Restricted mode: scanning user folders…") : L10n.T("正在扫描手动添加的目录…", "Scanning manually added folders…"));
        var roots = new List<string>();

        // In admin mode MFT covers whole volumes; scan only manually added directories here.
        if (RestrictedMode && _config.IndexUserProfile)
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                roots.Add(profile);
            }
        }

        foreach (var extra in _config.IncludeDirectories)
        {
            if (Directory.Exists(extra))
            {
                roots.Add(extra);
            }
            else
            {
                string detail = L10n.T($"无法访问手动添加的目录：{extra}", $"Cannot access the manually added folder: {extra}");
                observed?.Fail(detail);
                if (requireComplete) throw new IOException(detail);
            }
        }

        if (roots.Count == 0)
        {
            if (requireComplete) throw new IOException(L10n.T("没有可扫描的目录。", "There are no accessible folders to scan."));
            return;
        }

        var adapter = new Progress<double>(p => PublishProgress(p));
        // No up-front total exists; report indeterminate rather than 0% for minutes.
        PublishIndeterminate();
        var built = await Task.Run(() => Volumes.BuildScan('~', "用户目录", roots, ExcludedSet(), adapter, ct,
            new DirectProgress<ScanWork>(ReportActivity)), ct).ConfigureAwait(false);
        if (built is not null)
        {
            Engine.ReplaceVolume('~', built);
            var pseudo = Volumes.Volumes.FirstOrDefault(v => v.Letter == '~');
            if (pseudo is null)
            {
                pseudo = new VolumeInfo
                {
                    Letter = '~',
                    Root = string.Join("; ", roots.Take(3)),
                    FileSystem = "SCAN",
                    IsFixed = true,
                    Access = VolumeAccess.Degraded,
                    AccessReason = L10n.T("受限模式：仅扫描用户目录与手动添加目录", "Restricted mode: scans user folders and manually added folders only"),
                    Mode = IndexMode.DirectoryScan,
                };
                Volumes.Volumes.Add(pseudo);
            }
            pseudo.Indexed = true;
            pseudo.NodeCount = built.Count;
            _log.Info((L10n.IsEnglish ? $"Restricted-mode scan complete: {built.Count:N0} entries" : $"受限模式扫描完成：{built.Count:N0} 项"));
        }

        else
        {
            ct.ThrowIfCancellationRequested();
            string detail = L10n.T("未能完成目录扫描。", "The folder scan did not complete.");
            observed?.Fail(detail);
            if (requireComplete) throw new IOException(detail);
        }

        progress?.Report(100);
        Changed?.Invoke();
    }

    private HashSet<string> ExcludedSet()
    {
        var excluded = new HashSet<string>(_config.ExcludedDirectories
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(PathUtil.Normalize), StringComparer.OrdinalIgnoreCase);
        return excluded;
    }

    private int _syncRunning;

    /// <summary>Starts an incremental sync on a background thread; a request while one runs is dropped.</summary>
    public void RequestSync(Action? onCompleted = null)
    {
        if (IsPaused || _disposed)
        {
            return;
        }

        if (Volatile.Read(ref _syncRunning) == 1)
        {
            onCompleted?.Invoke();
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                SyncOnce();
            }
            catch (Exception ex)
            {
                _log.Warn(L10n.T("后台同步失败：", "Background sync failed: ") + ex.Message);
            }
            finally
            {
                onCompleted?.Invoke();
            }
        });
    }

    /// <summary>Synchronous incremental sync; re-entrant calls return immediately.</summary>
    public void SyncOnce()
    {
        if (IsPaused || ExitDrain || _disposed || !_buildLock.Wait(0)) return;
        try
        {
            if (ExitDrain || ActiveRebuild != null ||
                Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0) return;
            try
            {
                if (RestrictedMode)
                {
                    RescanDegraded();
                    return;
                }
                if (!Volumes.Volumes.Any(v => v.Indexed && v.Access is (VolumeAccess.Full or VolumeAccess.Limited) &&
                        v.Mode is (IndexMode.Mft or IndexMode.UsnEnum))) return;
                using var work = ExitWork.TryStart(WorkKind.FileIndex);
                if (work != null) SyncOnceCore(work);
            }
            finally { Interlocked.Exchange(ref _syncRunning, 0); }
        }
        finally { _buildLock.Release(); }
    }

    private void SyncOnceCore(ExitWorkRegistry.WorkLease work)
    {
        // A no-op poll every two seconds must not reset the user inactivity clock.
        try
        {
            SetPhase(IndexPhase.Syncing, L10n.T("正在同步 USN Journal 增量…", "Syncing changes from the USN Journal…"));
            bool changed = false;
            bool needsRebuild = false;
            string rebuildReason = string.Empty;

            foreach (var volume in Volumes.Volumes)
            {
                work.Token.ThrowIfCancellationRequested();
                if (!volume.Indexed || volume.Access is not (VolumeAccess.Full or VolumeAccess.Limited) || volume.Mode is not (IndexMode.Mft or IndexMode.UsnEnum))
                {
                    continue;
                }

                var result = Volumes.Sync(volume, new DirectProgress<ScanWork>(ReportActivity));

                // Order matters: one batch can both apply changes and report a lost range; NeedsRebuild must win.
                if (result.NeedsRebuild)
                {
                    needsRebuild = true;
                    rebuildReason = result.Error;
                    _log.Warn($"{volume.Root} {result.Error}");
                }

                if (result.Changed)
                {
                    changed = true;
                    volume.LastSyncUtc = DateTime.UtcNow;
                }
                if (!result.NeedsRebuild && !result.UpToDate && result.Error.Length > 0)
                {
                    work.Fail(result.Error);
                    // Never swallow these errors: silent failures hide a sync that made no progress.
                    _log.Warn((L10n.IsEnglish ? $"{volume.Root}: incremental sync incomplete: {result.Error}" : $"{volume.Root} 增量同步未完成：{result.Error}"));
                }
            }

            if (needsRebuild)
            {
                // Cooldown for auto-rebuild, or a broken journal loops rebuild to sync forever.
                if (DateTime.UtcNow - _lastAutoRebuildUtc < TimeSpan.FromMinutes(5))
                {
                    work.Fail(L10n.T("增量索引未完成，仍需重建。", "Incremental indexing could not finish; a rebuild is pending."));
                    _log.Warn((L10n.IsEnglish ? $"The index needs a rebuild. Deferred to avoid repeat rebuilds: {rebuildReason}" : $"索引需要重建但处于冷却期，已跳过：{rebuildReason}"));
                    SetPhase(IndexPhase.Idle, ReadyStatus() + L10n.T("（待重建）", " (rebuild pending)"));
                    return;
                }

                if (BeginRebuild(RebuildKind.Files, work.Token, work) is not null)
                    _lastAutoRebuildUtc = DateTime.UtcNow;
                else
                {
                    work.Fail(L10n.T("增量索引未完成，仍需重建。", "Incremental indexing could not finish; a rebuild is pending."));
                    SetPhase(IndexPhase.Idle, ReadyStatus());
                }
                return;
            }

            SetPhase(IndexPhase.Idle, ReadyStatus());
            if (changed)
            {
                Touch();
                // No TrimMemory here: a blocking full GC plus working-set trim every 2 s freezes the window.
                SaveIndexDebounced(work);
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            SetPhase(IndexPhase.Idle, ReadyStatus());
        }
        catch (Exception ex)
        {
            work.Fail(ex.Message);
            _log.Error((L10n.IsEnglish ? $"Incremental sync failed: {ex.Message}" : $"增量同步失败：{ex.Message}"));
            SetPhase(IndexPhase.Idle, L10n.T("同步失败：", "Sync failed: ") + ex.Message);
        }
    }

    private DateTime _lastAutoRebuildUtc = DateTime.MinValue;

    /// <summary>
    /// Request background reclamation. Working-set eviction is reserved for explicit diagnostics.
    /// </summary>
    public static void TrimMemory(bool trimWorkingSet = false)
    {
        try
        {
            // Non-blocking collect; compaction is left to the next natural GC.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);

            if (trimWorkingSet)
            {
                Native.Win32.EmptyWorkingSet(Native.Win32.GetCurrentProcess());
            }
        }
        catch
        {
            // Memory reclaim failure does not affect functionality
        }
    }

    // The index itself is live data and stays resident; only short-lived query garbage
    // and reclaimable working-set pages are returned, and only while idle.
    private long _lastActivityTicks = Environment.TickCount64;
    private System.Threading.Timer? _idleTrimTimer;
    private int _trimming;
    private long _lastReclaimedActivity = long.MinValue;
    private WeakReference? _retiredLargeResult;

    internal void NoteRetiredResults(List<SearchHit> rows)
    {
        if (rows.Count >= 20_000)
            Volatile.Write(ref _retiredLargeResult, new WeakReference(rows));
    }

    /// <summary>Activity heartbeat that postpones idle trimming.</summary>
    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);

    /// <summary>Queries and real index work defer idle maintenance.</summary>
    public bool IsIdleFor(TimeSpan span) =>
        !IsBusy && !Content.IsBusy && !Content.OcrBusy && !Search.IsRunning && Volatile.Read(ref _syncRunning) == 0 &&
        Phase == IndexPhase.Idle &&
        Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks) >= (long)span.TotalMilliseconds;

    /// <summary>Checks every 30 s and trims after 20 s of idleness.</summary>
    public void StartIdleTrimmer()
    {
        StopIdleTrimmer();
        _idleTrimTimer = new System.Threading.Timer(_ => TrimWhenIdle(), null, 30_000, 30_000);
    }

    public void StopIdleTrimmer()
    {
        _idleTrimTimer?.Dispose();
        _idleTrimTimer = null;
    }

    private void TrimWhenIdle()
    {
        if (_disposed || Volatile.Read(ref _trimming) == 1)
        {
            return;
        }

        if (!IsIdleFor(TimeSpan.FromSeconds(20)))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0)
        {
            return;
        }

        try
        {
            long activity = Interlocked.Read(ref _lastActivityTicks);
            if (activity == _lastReclaimedActivity || !IsIdleFor(TimeSpan.FromSeconds(20))) return;
            Search.ReleaseStaleAssistEntries();
            var retired = Volatile.Read(ref _retiredLargeResult);
            if (!IsIdleFor(TimeSpan.FromSeconds(20)) ||
                System.Runtime.GCSettings.LatencyMode != System.Runtime.GCLatencyMode.Interactive) return;
            // Optimized GC can skip the entire idle period. Request one background pass
            // only if a retired, large result has not already been collected.
            if (retired?.IsAlive == true)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
            else
                TrimMemory();
            Interlocked.CompareExchange(ref _retiredLargeResult, null, retired);
            _lastReclaimedActivity = activity;
        }
        catch
        {
            // Reclaim failure does not affect functionality
        }
        finally
        {
            Interlocked.Exchange(ref _trimming, 0);
        }
    }

    /// <summary>Collects and returns working-set pages; call only when idle, since it blocks for tens of ms.</summary>
    public void CollectAndTrim()
    {
        // Compact including the LOH, then release the working set; hot pages stay resident.
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        }
        catch
        {
            // If the runtime refuses, fall back to a plain collect
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        Native.Win32.EmptyWorkingSet(Native.Win32.GetCurrentProcess());

        // Refresh the status bar's memory figure immediately.
        Touch();
        PhaseChanged?.Invoke(Phase, Status);
    }

    /// <summary>Rescans degraded volumes, but only when the previous scan was fast enough.</summary>
    private void RescanDegraded()
    {
        if (_rescanRunning || IsPaused || !RestrictedMode)
        {
            return;
        }

        var degraded = Volumes.Volumes.FirstOrDefault(v => v.Mode == IndexMode.DirectoryScan && v.Indexed);
        if (degraded is null)
        {
            return;
        }

        if (DateTime.UtcNow - _lastRescanStop < TimeSpan.FromSeconds(60) ||
            _lastRescanDuration > TimeSpan.FromSeconds(30))
        {
            // Too slow or too soon: refresh only on an explicit rebuild.
            return;
        }

        using var work = ExitWork.TryStart(WorkKind.FileIndex);
        if (work == null) return;
        try
        {
            _rescanRunning = true;
            Touch();
            SetPhase(IndexPhase.DegradedScanning, L10n.T("正在重扫降级索引…", "Rescanning folders…"));
            PublishIndeterminate();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var rescanned = Volumes.BuildScan(degraded.Letter, degraded.Root, ScanRoots(), ExcludedSet(), null, work.Token,
                new DirectProgress<ScanWork>(ReportActivity));
            timer.Stop();
            _lastRescanDuration = timer.Elapsed;
            _lastRescanStop = DateTime.UtcNow;

            if (rescanned is not null)
            {
                degraded.LastFullBuildUtc = timerToStart(timer);
                degraded.LastSyncUtc = DateTime.UtcNow;
                Engine.ReplaceVolume(degraded.Letter, rescanned);
                degraded.NodeCount = rescanned.Count;
                Volumes.NeedsCheckpoint = true;
                _log.Info((L10n.IsEnglish ? $"Directory rescan complete: {rescanned.Count:N0} entries ({timer.ElapsedMilliseconds} ms); working set {Environment.WorkingSet / 1024 / 1024} MB" : $"降级索引重扫完成：{rescanned.Count:N0} 项（{timer.ElapsedMilliseconds} ms），工作集 {Environment.WorkingSet / 1024 / 1024} MB"));
                Changed?.Invoke();
            }
            else if (!work.Token.IsCancellationRequested)
                work.Fail(L10n.T("目录扫描未能完成。", "The folder scan did not finish."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            work.Fail(ex.Message);
            _log.Warn(L10n.T("降级索引重扫失败：", "Directory rescan failed: ") + ex.Message);
        }
        finally
        {
            _rescanRunning = false;
            // Restore the phase only if it is still ours, so a manual rebuild is not overwritten.
            if (Phase == IndexPhase.DegradedScanning)
            {
                SetPhase(IndexPhase.Idle, ReadyStatus());
            }
        }

        static DateTime timerToStart(System.Diagnostics.Stopwatch timer) =>
            DateTime.UtcNow - timer.Elapsed;
    }

    private bool _rescanRunning;
    private TimeSpan _lastRescanDuration;
    private DateTime _lastRescanStop = DateTime.MinValue;
    private bool _hadContentOnce;

    private List<string> ScanRoots()
        {
            var roots = new List<string>();
            if (_config.IndexUserProfile)
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(profile))
                {
                    roots.Add(profile);
                }
            }

            foreach (var extra in _config.IncludeDirectories)
            {
                if (Directory.Exists(extra))
                {
                    roots.Add(extra);
                }
            }

            return roots;
        }

    private DateTime _lastSave = DateTime.UtcNow;

    private void SaveIndexDebounced(ExitWorkRegistry.WorkLease parent)
    {
        if (!Volumes.NeedsCheckpoint && DateTime.UtcNow - _lastSave < TimeSpan.FromMinutes(15))
        {
            return;
        }

        var work = ExitWork.TryStart(WorkKind.FileIndex, parent.Token, parent);
        if (work == null) return;
        _lastSave = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            using (work)
            {
                bool locked = false;
                try
                {
                    await _buildLock.WaitAsync(work.Token).ConfigureAwait(false);
                    locked = true;
                    SaveSnapshot(work.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Volumes.NeedsCheckpoint = true;
                    work.Fail(ex.Message);
                    _log.Warn(ex.Message);
                }
                finally
                {
                    try { if (locked && Phase == IndexPhase.Saving) SetPhase(IndexPhase.Idle, ReadyStatus()); }
                    finally { if (locked) _buildLock.Release(); }
                }
            }
        });
    }

    internal Task<bool> SaveIndexFromUiAsync()
    {
        var work = ExitWork.TryStart(WorkKind.FileIndex);
        if (work == null) return Task.FromResult(false);
        return Task.Run(async () =>
        {
            using (work)
            {
                bool locked = false;
                try
                {
                    await _buildLock.WaitAsync(work.Token).ConfigureAwait(false);
                    locked = true;
                    SaveSnapshot(work.Token);
                    return true;
                }
                catch (OperationCanceledException) { return false; }
                catch (Exception ex)
                {
                    Volumes.NeedsCheckpoint = true;
                    work.Fail(ex.Message);
                    _log.Warn(ex.Message);
                    if (!ExitDrain) Problem?.Invoke(L10n.T("无法保存索引", "Could not save the index"), ex.Message);
                    return false;
                }
                finally
                {
                    try { if (locked && Phase == IndexPhase.Saving) SetPhase(IndexPhase.Idle, ReadyStatus()); }
                    finally { if (locked) _buildLock.Release(); }
                }
            }
        });
    }

    public void SaveIndex()
    {
        // One save at a time; requests during a save coalesce into one follow-up run,
        // so the final state is always written without queueing N saves of a 6M-node index.
        while (true)
        {
            lock (_saveGate)
            {
                if (_protectRebuildSnapshot || ExitDrain) return;
                if (_saveRunning)
                {
                    _savePending = true;
                    return;
                }

                _saveRunning = true;
                _savePending = false;
            }

            try
            {
                SaveIndexOnce();
            }
            finally
            {
                lock (_saveGate)
                {
                    _saveRunning = false;
                    Monitor.PulseAll(_saveGate);
                }
            }

            lock (_saveGate)
            {
                if (!_savePending)
                {
                    return;
                }
            }
        }
    }

    private readonly object _saveGate = new();
    private bool _saveRunning;
    private bool _savePending;

    private void SaveIndexOnce()
    {
        try
        {
            SaveSnapshot(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Volumes.NeedsCheckpoint=true;
            _log.Error((L10n.IsEnglish ? $"Could not save the index: {ex.Message}" : $"保存索引失败：{ex.Message}"));
            if (ex is IOException || ex is UnauthorizedAccessException)
            {
                Problem?.Invoke(L10n.T("无法写入索引", "Could not write the index"), ex.Message + Environment.NewLine + (L10n.IsEnglish ? $"Disk space may be low. Free some space at {Infra.Paths.DataDir} or change the data folder." : $"磁盘空间可能不足，请清理 {Infra.Paths.DataDir} 或更换数据目录。"));
            }
        }
        finally
        {
            if (Phase == IndexPhase.Saving)
            {
                SetPhase(IndexPhase.Idle, ReadyStatus());
            }
        }
    }

    private void TryBackupIndex()
    {
        try
        {
            string source = Infra.Paths.IndexFile;
            if (File.Exists(source))
            {
                string backup = source + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                File.Move(source, backup, overwrite: true);
                _log.Warn((L10n.IsEnglish ? $"Old index saved as {backup}" : $"旧索引已备份为 {backup}"));
            }
        }
        catch
        {
        }
    }

    public Task RebuildAsync(CancellationToken external) =>
        BeginRebuild(RebuildKind.Files, external) is { } job ? job.Completion : Task.CompletedTask;

    public void CancelPending()
    {
        try
        {
            _buildCts?.Cancel();
        }
        catch
        {
        }
    }

    public void StartSyncTimer()
    {
        StopSyncTimer();
        if (!_config.EnableUsnSync || ExitDrain)
        {
            return;
        }

        int interval = Math.Max(500, _config.SyncIntervalMs);
        _syncTimer = new System.Threading.Timer(_ => SyncOnce(), null, interval, interval);
    }

    public void StopSyncTimer()
    {
        _syncTimer?.Dispose();
        _syncTimer = null;
    }

    public List<VolumeInfo> VolumeStates() => Volumes.Volumes;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopSyncTimer();
        StopIdleTrimmer();
        Content.Dispose();
        _buildLock.Dispose();
    }
}
