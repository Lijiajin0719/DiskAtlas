using Infra = DiskAtlas.Infra;
using DiskAtlas.Infra;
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
public sealed class IndexService : IDisposable
{
    private readonly AppConfig _config;
    private readonly Log _log;
    private System.Threading.Timer? _syncTimer;
    private CancellationTokenSource? _buildCts;
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private bool _disposed;

    public IndexService(AppConfig config, Log log)
    {
        _config = config;
        _log = log;
        var probe = new WinFileProbe();
        Engine = new IndexEngine { Probe = probe };
        Volumes = new VolumeManager(Engine, probe, Math.Max(10_000, config.MaxMftRecords));
        Search = new SearchEngine(Engine) { ChineseAssistEnabled = config.ChineseSearchAssist };
        Stats = new StatsEngine(Engine);
        Operations = new OperationLog();
        Rules = new RuleEngine(RuleEngine.Default());
        Duplicates = new DuplicateFinder(Engine);
        IsAdministrator = Infra.CrashHandler.IsAdministrator();
    }

    public IndexEngine Engine { get; }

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
        PhaseChanged?.Invoke(phase, status);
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
    public async Task InitializeAsync(IProgress<double>? progress, CancellationToken external)
    {
        await _buildLock.WaitAsync(external).ConfigureAwait(false);
        _buildCts = CancellationTokenSource.CreateLinkedTokenSource(external);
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
                    await BuildRestrictedAsync(progress, ct).ConfigureAwait(false);
                    indexChanged = true;
                }
            }
            else
            {
                if (needsBuild.Count > 0)
                {
                    await BuildAsync(needsBuild, progress, ct).ConfigureAwait(false);
                    indexChanged = true;
                }

                if (_config.IncludeDirectories.Count > 0)
                {
                    await BuildRestrictedAsync(progress, ct).ConfigureAwait(false);
                    indexChanged = true;
                }
            }

            PublishInitialIndexReady();
            // Save only when the index changed or the stored file was missing, corrupt or obsolete.
            if (indexChanged || loaded.Corrupted || loaded.Obsolete || loaded.Missing || loaded.NeedsUpgrade || loaded.NeedsCheckpoint)
            {
                SaveIndex();
            }

            // Keep hot index pages resident. Let the runtime reclaim query garbage
            // without forcing a compacting collection or paging out the UI.
            TrimMemory();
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
            SetPhase(IndexPhase.Idle, L10n.T("索引构建已取消", "Index build cancelled"));
        }
        catch (Exception ex)
        {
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

    internal void PublishInitialIndexReady()
    {
        IndexLoaded = true;
        SetPhase(IndexPhase.Idle, ReadyStatus());
        PublishProgress(100);
        Changed?.Invoke();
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

    private async Task BuildAsync(List<VolumeInfo> volumes, IProgress<double>? progress, CancellationToken ct)
    {
        SetPhase(IndexPhase.Building, (L10n.IsEnglish ? $"Indexing {volumes.Count} volumes from USN/MFT…" : $"正在从 USN/MFT 构建 {volumes.Count} 个卷的索引…"));
        PublishProgress(0);
        double baseProgress = 15;
        double slice = 75.0 / volumes.Count;

        for (int i = 0; i < volumes.Count; i++)
        {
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
                    var built = Volumes.BuildScan(volume.Letter, volume.Root, new[] { volume.Root }, ExcludedSet(), progressAdapter, ct);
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
                // Full MFT enumeration is CPU/IO heavy; keep it off the UI thread.
                var built = await Task.Run(
                    () => Volumes.BuildFull(target, localProgress, ct, excluded),
                    ct).ConfigureAwait(false);
                if (built is null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    Problem?.Invoke((L10n.IsEnglish ? $"{volume.Root}: indexing failed" : $"{volume.Root} 索引失败"), L10n.T("已跳过该卷，可在托盘菜单重建索引后重试。", "This volume was skipped. Rebuild the index from the tray menu to try again."));
                    _log.Error((L10n.IsEnglish ? $"{volume.Root}: full indexing failed" : $"{volume.Root} 全量索引失败"));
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

    private async Task BuildRestrictedAsync(IProgress<double>? progress, CancellationToken ct)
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
        }

        if (roots.Count == 0)
        {
            return;
        }

        var adapter = new Progress<double>(p => PublishProgress(p));
        // No up-front total exists; report indeterminate rather than 0% for minutes.
        PublishIndeterminate();
        var built = await Task.Run(() => Volumes.BuildScan('~', "用户目录", roots, ExcludedSet(), adapter, ct), ct).ConfigureAwait(false);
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
        if (IsPaused || _buildLock.CurrentCount==0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0)
        {
            // Previous sync still running: drop instead of queueing up.
            return;
        }

        try
        {
            SyncOnceCore();
        }
        finally
        {
            Interlocked.Exchange(ref _syncRunning, 0);
        }
    }

    private void SyncOnceCore()
    {
        // A no-op poll every two seconds must not reset the user inactivity clock.
        if (RestrictedMode)
        {
            RescanDegraded();
            return;
        }

        try
        {
            SetPhase(IndexPhase.Syncing, L10n.T("正在同步 USN Journal 增量…", "Syncing changes from the USN Journal…"));
            bool changed = false;
            bool needsRebuild = false;
            string rebuildReason = string.Empty;

            foreach (var volume in Volumes.Volumes)
            {
                if (!volume.Indexed || volume.Access is not (VolumeAccess.Full or VolumeAccess.Limited) || volume.Mode is not (IndexMode.Mft or IndexMode.UsnEnum))
                {
                    continue;
                }

                var result = Volumes.Sync(volume);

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
                else if (!result.UpToDate && result.Error.Length > 0)
                {
                    // Never swallow these errors: silent failures hide a sync that made no progress.
                    _log.Warn((L10n.IsEnglish ? $"{volume.Root}: incremental sync incomplete: {result.Error}" : $"{volume.Root} 增量同步未完成：{result.Error}"));
                }
            }

            if (needsRebuild)
            {
                // Cooldown for auto-rebuild, or a broken journal loops rebuild to sync forever.
                if (DateTime.UtcNow - _lastAutoRebuildUtc < TimeSpan.FromMinutes(5))
                {
                    _log.Warn((L10n.IsEnglish ? $"The index needs a rebuild. Deferred to avoid repeat rebuilds: {rebuildReason}" : $"索引需要重建但处于冷却期，已跳过：{rebuildReason}"));
                    SetPhase(IndexPhase.Idle, ReadyStatus() + L10n.T("（待重建）", " (rebuild pending)"));
                    return;
                }

                _lastAutoRebuildUtc = DateTime.UtcNow;
                SetPhase(IndexPhase.Rebuilding, (L10n.IsEnglish ? $"The index needs a rebuild: {rebuildReason}" : $"索引需要重建：{rebuildReason}"));
                _ = RebuildAsync(CancellationToken.None);
                return;
            }

            SetPhase(IndexPhase.Idle, ReadyStatus());
            if (changed)
            {
                Touch();
                // No TrimMemory here: a blocking full GC plus working-set trim every 2 s freezes the window.
                SaveIndexDebounced();
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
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
        !IsBusy && !Search.IsRunning && Volatile.Read(ref _syncRunning) == 0 &&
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

        try
        {
            _rescanRunning = true;
            Touch();
            SetPhase(IndexPhase.DegradedScanning, L10n.T("正在重扫降级索引…", "Rescanning folders…"));
            PublishIndeterminate();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var rescanned = Volumes.BuildScan(degraded.Letter, degraded.Root, ScanRoots(), ExcludedSet(), null, CancellationToken.None);
            timer.Stop();
            _lastRescanDuration = timer.Elapsed;
            _lastRescanStop = DateTime.UtcNow;

            if (rescanned is not null)
            {
                degraded.LastFullBuildUtc = timerToStart(timer);
                degraded.LastSyncUtc = DateTime.UtcNow;
                Engine.ReplaceVolume(degraded.Letter, rescanned);
                degraded.NodeCount = rescanned.Count;
                _log.Info((L10n.IsEnglish ? $"Directory rescan complete: {rescanned.Count:N0} entries ({timer.ElapsedMilliseconds} ms); working set {Environment.WorkingSet / 1024 / 1024} MB" : $"降级索引重扫完成：{rescanned.Count:N0} 项（{timer.ElapsedMilliseconds} ms），工作集 {Environment.WorkingSet / 1024 / 1024} MB"));
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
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

    private void SaveIndexDebounced()
    {
        if (!Volumes.NeedsCheckpoint && DateTime.UtcNow - _lastSave < TimeSpan.FromMinutes(15))
        {
            return;
        }

        _lastSave = DateTime.UtcNow;
        _ = Task.Run(SaveIndex);
    }

    public void SaveIndex()
    {
        // One save at a time; requests during a save coalesce into one follow-up run,
        // so the final state is always written without queueing N saves of a 6M-node index.
        while (true)
        {
            lock (_saveGate)
            {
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
            long nodes = Engine.TotalNodes;
            if (nodes == 0 && _hadContentOnce)
            {
                _log.Warn(L10n.T("索引为空，已跳过保存（避免覆盖已有索引文件）", "Did not save an empty index over the existing index file."));
                return;
            }
            if (nodes > 0)
            {
                _hadContentOnce = true;
            }

            Touch();
            SetPhase(IndexPhase.Saving, L10n.T("正在保存索引…", "Saving the index…"));
            Infra.Paths.EnsureDirectories();
            Volumes.NeedsCheckpoint=false;
            IndexStore.Save(Engine, Infra.Paths.IndexFile, CancellationToken.None);
            _lastSave=DateTime.UtcNow;
            _log.Info((L10n.IsEnglish ? $"Saved index: {nodes:N0} entries; working set {Environment.WorkingSet / 1024 / 1024} MB" : $"索引已保存：{nodes:N0} 项，工作集 {Environment.WorkingSet / 1024 / 1024} MB"));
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

    public async Task RebuildAsync(CancellationToken external)
    {
        await _buildLock.WaitAsync(external).ConfigureAwait(false);
        _buildCts = CancellationTokenSource.CreateLinkedTokenSource(external);
        var ct = _buildCts.Token;

        try
        {
            // Keep the previous volume searchable until its replacement is complete.
            SetPhase(IndexPhase.Rebuilding, L10n.T("正在重建索引…", "Rebuilding the index…"));
            Volumes.Discover(_config.Volumes.Count > 0 ? _config.Volumes.Select(v => v[0]) : null);
            var usable = Volumes.Volumes.Where(IsIndexable).ToList();

            if (RestrictedMode)
            {
                await BuildRestrictedAsync(null, ct).ConfigureAwait(false);
            }
            else
            {
                await BuildAsync(usable, null, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            SetPhase(IndexPhase.Saving, L10n.T("正在保存索引…", "Saving the index…"));
            SaveIndex();
            SetPhase(IndexPhase.Idle, ReadyStatus());
            Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
            SetPhase(IndexPhase.Idle, L10n.T("重建已取消", "Rebuild cancelled"));
        }
        catch (Exception ex)
        {
            _log.Error((L10n.IsEnglish ? $"Index rebuild failed: {ex.Message}" : $"重建索引失败：{ex.Message}"));
            SetPhase(IndexPhase.Idle, L10n.T("重建失败：", "Rebuild failed:") + ex.Message);
        }
        finally
        {
            _buildCts?.Dispose();
            _buildCts = null;
            _buildLock.Release();
        }
    }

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
        if (!_config.EnableUsnSync)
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
        _buildLock.Dispose();
    }
}
