using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    internal Task<ContentSyncReport> AutoSyncAsync(IndexEngine index, SearchEngine search,
        ExitWorkRegistry.WorkLease? parent = null) =>
        Schedule(index, search, false, true, null, parent?.Token ?? default, parent: parent);

    public Task<ContentSyncReport> SyncAsync(IndexEngine index, SearchEngine search, bool rebuild = false,
        IProgress<(string Phase, int Done, int Total)>? progress = null, CancellationToken ct = default) =>
        Schedule(index, search, rebuild, false, progress, ct);

    public static bool FileIndexUnavailable(IndexService service) => service.IsBusy ||
        service.Phase is not (IndexPhase.Idle or IndexPhase.Syncing or IndexPhase.Saving);

    private static Task<ContentSyncReport> Skipped() => Task.FromResult(new ContentSyncReport { Skipped = true });
    private readonly object _syncAdmission = new();
    private Task<ContentSyncReport>? _currentSync;
    internal volatile bool BlockNewUpdates;

    internal async Task<ContentSyncReport> SyncForRebuildAsync(IndexEngine index, SearchEngine search,
        bool rebuild, CancellationToken ct, ExitWorkRegistry.WorkLease? parent = null)
    {
        await YieldAutomaticUpdateAsync().ConfigureAwait(false);
        while (true)
        {
            Task<ContentSyncReport> work;
            bool ours;
            lock (_syncAdmission)
            {
                ours = _currentSync is not { IsCompleted: false };
                work = ours ? Schedule(index, search, rebuild, false, null, ct, drainOcr: true, parent: parent) : _currentSync!;
            }
            if (ours) return await work.ConfigureAwait(false);
            try { await work.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* The tracked rebuild will retry against its own snapshot. */ }
            ct.ThrowIfCancellationRequested();
        }
    }

    internal async Task WaitForExitWritersAsync()
    {
        Task<ContentSyncReport>? work;
        lock (_syncAdmission) work = _currentSync;
        if (work is not null)
        {
            try { await work.ConfigureAwait(false); }
            catch (Exception) { }
        }
        await _writeGate.WaitAsync().ConfigureAwait(false);
        _writeGate.Release();
    }

    internal async Task CheckpointBeforeExitAsync()
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!DbExists() || WalLength() == 0) return;
            await Task.Run(() =>
            {
                using var cn = Open();
                IndexDiskSpace.Require(_dbPath, CheckpointGrowth(cn));
                Exec(cn, "PRAGMA synchronous=FULL");
                if (!TryTruncateWal(cn, CancellationToken.None))
                    throw new IOException(L10n.T("文字索引仍被占用，未能完成保存。", "Another reader still holds the text index; it could not finish saving."));
            }).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    internal void AdmitPendingOcrForExit(IndexEngine index)
    {
        if (!IsBusy && !OcrBusy && OcrEnabled && PendingOcr > 0) StartBackgroundOcr(index);
    }

    private Task<ContentSyncReport> Schedule(IndexEngine index, SearchEngine search, bool rebuild, bool auto,
        IProgress<(string, int, int)>? progress, CancellationToken ct, bool drainOcr = false,
        ExitWorkRegistry.WorkLease? parent = null, bool retryPendingOcr = false)
    {
        lock (_syncAdmission)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<ContentSyncReport>(ct);
            if ((auto && (TypeScopePending||Volatile.Read(ref _autoClaimed) != 0||Volatile.Read(ref _manualRequest) != 0)) ||
                (BlockNewUpdates && parent == null && !drainOcr) || _lifetime.IsCancellationRequested ||
                index.TotalNodes == 0 || Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0) return Skipped();
            var tracked = ExitWork?.TryStart(WorkKind.TextIndex, ct, parent);
            if (ExitWork != null && tracked == null)
            {
                Volatile.Write(ref _syncRunning, 0);
                return Skipped();
            }
            Interlocked.Exchange(ref _autoClaimed, 1);
            InvalidateQueries();
            var scope=CurrentTypePolicy;
            bool promisedOcr=drainOcr&&scope.Ocr;
            var handoff=auto ? new CancellationTokenSource() : null;
            var workCts=new CancellationTokenSource();
            _automaticCancellation=handoff;
            _activeWorkCts=workCts;
            return _currentSync = Task.Run(() =>
        {
            using var admitted = tracked;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(tracked?.Token ?? ct, _lifetime.Token, handoff?.Token ?? default, workCts.Token);
            long runStart = Stopwatch.GetTimestamp();
            bool acquired = false, resumeOcr = false;
            try
            {
                var token = linked.Token;
                _writeGate.Wait(token);
                acquired = true;
                BeginContentProgress(PreparingStage,0,0);
                SetStatus(PreparingStage);
                YieldIfBusy(token);
                IndexDiskSpace.Require(_dbPath);
                EnsureSchema();
                using var cn = Open();
                using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(cn.Handle));
                BeforeContentWrite(cn, token);
                if (scope.Ocr)
                {
                    EnsureOcrLedger(cn);
                    RequeueLargeImagesIfUpgraded(cn, index, scope);
                }
                PrepareLivePostings(cn,token);
                _storageNotice = null;
                if (drainOcr) Exec(cn, "PRAGMA synchronous=FULL");
                if (rebuild) ClearConfirmedMissing();
                bool hasExistingIndex = !rebuild && Convert.ToInt64(Scalar(cn, "SELECT EXISTS(SELECT 1 FROM docs)")) != 0;
                bool cleanupOnly = auto && hasExistingIndex;
                if (retryPendingOcr && scope.Ocr)
                {
                    Exec(cn, "UPDATE ocr_pending SET retry_after=0 WHERE retry_after>0");
                }
                long startedAt=DateTime.UtcNow.ToFileTimeUtc();
                var baseline=index.Letters.ToDictionary(x=>x,x=>index.GetVolume(x)?.LastSyncUtc??default);
                var initial=new ContentSyncReport{Rebuilt=rebuild};
                var fresh=!rebuild&&(hasExistingIndex||!auto)?CatchUpNames(index,cn,initial,progress,token,auto):new HashSet<char>();
                string? stamp = Stamp(index, search,scope);
                if (auto && initial.Deleted==0 && index.Letters.All(fresh.Contains) && stamp is not null && Scalar(cn, "SELECT stamp FROM sync_state WHERE id=1") as string == stamp)
                {
                    if (cleanupOnly)
                    {
                        Interlocked.Exchange(ref _pendingExtract, 0);
                        RefreshCounters(cn);
                        resumeOcr = false;
                        return new ContentSyncReport { Skipped = true, Reused = IndexedDocs, PendingOcr = PendingOcr };
                    }
                    resumeOcr = PendingOcr > 0;
                    BeginPositionProgress(cn,resumeOcr&&OcrEnabled?PendingOcr:0);
                    PublishPostingsWhenDirty(cn,index,token,final:!resumeOcr || !OcrEnabled);
                    return new ContentSyncReport { Skipped = true, Reused = IndexedDocs, PendingOcr = PendingOcr };
                }

                if (!cleanupOnly)
                    Exec(cn, "UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; DELETE FROM sync_state WHERE id=1");
                else if (initial.Deleted > 0)
                    Exec(cn, "DELETE FROM sync_state WHERE id=1");
                _deferredPublicationCount = 0;
                var report = SyncCore(cn,index,search,rebuild,scope,progress,token,fresh,baseline,initial,cleanupOnly);
                if (cleanupOnly)
                {
                    if (report.Deleted > 0)
                    {
                        Exec(cn, "DELETE FROM sync_state WHERE id=1");
                        InvalidateQueries();
                    }
                    RefreshCounters(cn);
                    report.PendingOcr = PendingOcr;
                    report.ElapsedMs = Stopwatch.GetElapsedTime(runStart).TotalMilliseconds;
                    Log.Current.Info($"Startup text index cleanup: deleted={report.Deleted}, pendingExtract={PendingExtract}, pendingOCR={report.PendingOcr}, elapsed={report.ElapsedMs:N0} ms.");
                    resumeOcr = false;
                    progress?.Report(("done", 0, 0));
                    return report;
                }
                if (report.PendingOcr>0 && OcrEnabled)
                {
                    BeginPositionProgress(cn,report.PendingOcr);
                    PublishPostingsWhenDirty(cn,index,token,final:false);
                }
                if (promisedOcr && report.PendingOcr > 0)
                {
                    Interlocked.Exchange(ref _pendingOcr, report.PendingOcr);
                    var ocrWatch = Stopwatch.StartNew();
                    ProcessOcrQueue(index,token,scope,required:true);
                    Log.Current.Info($"Managed OCR recognition finished in {ocrWatch.ElapsedMilliseconds:N0} ms.");
                    report.PendingOcr = Convert.ToInt64(Scalar(cn, "SELECT COUNT(*) FROM ocr_pending"));
                    // Failed inputs retain their queue rows. Persist the useful snapshot even if some need a later retry.
                }
                if (report.PendingOcr == 0 || !OcrEnabled || promisedOcr)
                {
                    BeginPositionProgress(cn);
                    PublishPostingsWhenDirty(cn,index,token,final:report.PendingOcr == 0 || !OcrEnabled);
                }
                report.Failed += _deferredPublicationCount;
                ReadOcrCoverage(cn, scope, report);
                Log.Current.Info($"Coverage: visited={report.Visited}, eligible={report.Scanned}, unsupported={report.Unsupported}, submitted={report.Submitted}, extracted={report.Extracted}, failures={report.Failed}, reused={report.Reused}, pendingOCR={report.PendingOcr}, invalidOCR={report.InvalidOcr}, excludedMetadata={report.OcrMetadata}, ineligibleOrExcluded={report.Visited-report.Scanned-report.Unsupported}.");
                Log.Current.Info($"Full-text pipeline: discovery {report.DiscoveryMs:N0} ms, extraction {report.ExtractionMs:N0} ms, SQLite writing {report.WriteMs:N0} ms, commit {report.CommitMs:N0} ms.");
                if (stamp is not null && stamp == Stamp(index,search,scope) && report.Failed == 0 && report.PendingOcr == 0)
                {
                    BeforeContentWrite(cn, token);
                    using var state = cn.CreateCommand();
                    state.CommandText = "INSERT OR REPLACE INTO sync_state(id,stamp) VALUES(1,@s)";
                    state.Parameters.AddWithValue("@s", stamp);
                    state.ExecuteNonQuery();
                }
                if (drainOcr)
                {
                    token.ThrowIfCancellationRequested();
                    double save=CheckpointSeconds();
                    UpdateContentProgress(FinalStage,0,0,save,save,true,0);
                    SetStatus(L10n.T("正在保存全文索引，尚未完成", "Saving the full-text index; not yet complete"));
                    IndexDiskSpace.Require(_dbPath, CheckpointGrowth(cn));
                    if (!TryTruncateWal(cn, token))
                        throw new IOException(L10n.T("文字索引尚未完整写入磁盘。", "The text index could not finish saving to disk."));
                }
                if(!report.Skipped)
                {
                    using var checkpoint=cn.CreateCommand();
                    checkpoint.CommandText="INSERT OR REPLACE INTO sync_state(id,stamp) VALUES(2,@started)";
                    checkpoint.Parameters.AddWithValue("@started",startedAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    checkpoint.ExecuteNonQuery();
                }
                // The scan applied the selection; individual failures stay in their retry ledgers.
                if (!auto && !report.Skipped) NoteTypeScopeCommitted(scope);
                report.ElapsedMs = Stopwatch.GetElapsedTime(runStart).TotalMilliseconds;
                if (drainOcr)
                    Log.Current.Info($"Managed text index persisted in {report.ElapsedMs:N0} ms including discovery, extraction, OCR, position indexing and checkpoint.");
                if (drainOcr) SetStatus(L10n.T(
                    $"本轮全文索引已保存 · 复用 {report.Reused:N0} · 未提取 {report.Failed + report.InvalidOcr:N0} · 待识别 {report.PendingOcr:N0}",
                    $"Full-text index saved · reused {report.Reused:N0} · unreadable {report.Failed + report.InvalidOcr:N0} · pending OCR {report.PendingOcr:N0}"));
                resumeOcr = !drainOcr && report.PendingOcr > 0 && Volatile.Read(ref _stopping) == 0;
                progress?.Report((resumeOcr && OcrEnabled ? "ocr-pending" : "done", (int)report.Submitted, (int)report.Submitted));
                if (report.Failed + report.InvalidOcr + (promisedOcr ? report.PendingOcr : 0) is long outstanding && outstanding > 0)
                    tracked?.Fail(L10n.T($"{outstanding:N0} 个文件尚无完整文字索引。", $"{outstanding:N0} files lack a complete text index."));
                return report;
            }
            catch (Exception) when (handoff?.IsCancellationRequested == true &&
                !ct.IsCancellationRequested && !_lifetime.IsCancellationRequested && tracked?.Token.IsCancellationRequested != true)
            {
                SetStatus(Volatile.Read(ref _stopping) != 0
                    ? L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained.")
                    : L10n.T("后台任务已让位，已保存的索引保留。", "Background work yielded; saved index data is retained."));
                return new ContentSyncReport { Skipped = true };
            }
            catch (OperationCanceledException)
            {
                tracked?.Fail(L10n.T("文字索引已取消。", "The text index was canceled."));
                SetStatus(L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained."));
                throw;
            }
            catch (Exception) when (linked.IsCancellationRequested)
            {
                tracked?.Fail(L10n.T("文字索引已取消。", "The text index was canceled."));
                SetStatus(L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained."));
                linked.Token.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                var cause=ex is AggregateException ag && ag.Flatten().InnerExceptions.OfType<IndexMemoryPressureException>().FirstOrDefault() is {} memory
                    ? memory : ex.GetBaseException();
                _storageNotice = StorageFailure(cause);
                tracked?.Fail(_storageNotice ?? cause.Message);
                SetStatus(_storageNotice ?? L10n.T("文字索引更新失败：", "Text index update failed: ") + ex.Message);
                if (ex is SqliteException { SqliteErrorCode: 13 })
                    throw new IOException(IndexWriteFullNotice, ex);
                throw;
            }
            finally
            {
                bool launchOcr = resumeOcr && !linked.IsCancellationRequested && Volatile.Read(ref _stopping) == 0 &&
                    OcrEnabled && !_lifetime.IsCancellationRequested && (tracked != null || !BlockNewUpdates);
                if (acquired)
                {
                    if (DbExists()) RefreshCounters();
                    EndContentProgress();
                }
                if (!launchOcr)
                {
                    Details.ClearActive();
                    if (PendingTotal == 0) Details.ClearPending();
                    Details.InvalidateFailedCache();
                }
                // Arm background OCR before releasing _syncRunning so UI buttons never flicker back to Idle between phases.
                if (launchOcr) StartBackgroundOcr(index, tracked);
                lock (_syncAdmission)
                {
                    _automaticCancellation = null;
                    if (ReferenceEquals(_activeWorkCts, workCts)) _activeWorkCts = null;
                    handoff?.Dispose();
                    workCts.Dispose();
                    Volatile.Write(ref _syncRunning, 0);
                }
                ClearStoppingIfIdle();
                if (acquired) _writeGate.Release();
                NotifyChanged();
            }
            });
        }
    }

    private string? Stamp(IndexEngine index,SearchEngine search,TypePolicy scope)
    {
        var key = new StringBuilder("5|").Append(scope.Ocr).Append(scope.Mode==ContentIndexTypeMode.All)
            .Append(search.ShowHiddenFiles).Append(search.ShowSystemFiles);
        if(scope.Mode==ContentIndexTypeMode.Custom)key.Append("|custom:").AppendJoin(',',scope.Custom);
        foreach (string path in search.IgnorePaths.ToArray()) key.Append('|').Append(path);
        foreach (char letter in index.Letters.Order())
        {
            var v = index.GetVolume(letter);
            if (v is null || v.Serial == 0 || v.JournalId == 0 || v.NextUsn <= 0) return null;
            lock (v)
            {
                key.Append('|').Append(letter).Append(':').Append(v.Serial).Append(':').Append(v.JournalId)
                    .Append(':').Append(v.NextUsn).Append(':').Append(v.Count).Append(':').Append(v.LastFullBuildUtc.Ticks);
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
    }

    private void NotifyChanged()
    {
        if (!_lifetime.IsCancellationRequested)
            try { Changed?.Invoke(); } catch { }
    }

    private void YieldIfBusy(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (YieldToFileIndex?.Invoke() == true)
        {
            if (ct.WaitHandle.WaitOne(40)) ct.ThrowIfCancellationRequested();
        }
    }

    private static object? Scalar(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long NameKey(string name, uint serial)
    {
        ulong h = 14695981039346656037UL ^ serial;
        foreach (char ch in name) h = unchecked((h ^ ch) * 1099511628211UL);
        return (long)h;
    }

    private sealed class Plan(VolumeIndex volume)
    {
        public readonly List<FileNode> Nodes = volume.Nodes;
        public readonly List<string> Names = volume.Names;
        public readonly VolumeIndex Volume = volume;
        public long PreviousSnapshot;
        public readonly int Count = Math.Min(volume.Nodes.Count, volume.Names.Count);
        public readonly BitArray Work = new(Math.Min(volume.Nodes.Count, volume.Names.Count));
        public int[]? Prior;
        public BitArray? KeepImageBody,Missing,Backlog;
        public bool CheckCandidates;
        public int StoredPaths;
        private CompactFrnIndex? _plannedRows;
        public bool IsStable(IndexEngine index) => ReferenceEquals(Volume, index.GetVolume(Volume.Letter));
        public int IndexOfFrn(long frn)
        {
            if (ReferenceEquals(Nodes, Volume.Nodes)) return Volume.IndexOfFrn(frn);
            // Compaction changes row numbers, not file identities or the retained planning arrays.
            if (_plannedRows == null)
            {
                _plannedRows = new CompactFrnIndex();
                _plannedRows.Build(Nodes);
            }
            return _plannedRows.IndexOf(frn);
        }
    }

    private readonly record struct Candidate(string Volume, long Frn, int Prior, string Ext,
        long Size, long Mtime, string Name, string Path, bool Deferred, uint Serial, int OcrRevision = 0, bool KeepImageBody = false);
    private readonly record struct Payload(byte[]? Data, string? Name, string? Body, bool QueueOcr = false, byte EstimateGroup = 0, long ParseTicks = 0);
    private readonly record struct HeavyCandidate(Plan Plan,int Row,long Frn,long Size,long Mtime,string Name);
    private sealed record Batch(List<Candidate> Items,Payload[] Values,long Bytes);


    internal sealed class PayloadBudget(Func<long>? capacity=null)
    {
        private readonly Func<long> _capacity=capacity??(()=>RebuildFlow.Current.QueueBytes);
        private long _bytes;
        private readonly object _gate=new();
        internal void Reserve(long bytes,CancellationToken token)
        {
            lock(_gate)
            {
                while(_bytes!=0 && _bytes+bytes>_capacity())
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(_gate,150);
                }
                token.ThrowIfCancellationRequested();
                _bytes+=bytes;
            }
        }
        internal IDisposable ReturnAfter(long bytes)=>new Lease(this,bytes);
        internal void Release(long bytes)
        {
            lock(_gate){_bytes-=bytes;Monitor.PulseAll(_gate);}
        }
        private sealed class Lease(PayloadBudget owner,long bytes):IDisposable
        {
            public void Dispose()=>owner.Release(bytes);
        }
    }

    private readonly object _confirmedMissingGate = new();
    private readonly Dictionary<(char Letter, long Generation, long BuildTicks), HashSet<(long Frn, long Mtime, long Size)>> _confirmedMissing = new();

    private void ClearConfirmedMissing()
    {
        lock (_confirmedMissingGate) _confirmedMissing.Clear();
    }

    private HashSet<(long Frn, long Mtime, long Size)> MissingCacheFor(VolumeIndex vol)
    {
        var key = (vol.Letter, vol.Generation, vol.LastFullBuildUtc.Ticks);
        lock (_confirmedMissingGate)
        {
            if (!_confirmedMissing.TryGetValue(key, out var set))
            {
                // Drop stale generations for the same drive letter.
                foreach (var old in _confirmedMissing.Keys.Where(k => k.Letter == vol.Letter).ToArray())
                    _confirmedMissing.Remove(old);
                _confirmedMissing[key] = set = new HashSet<(long, long, long)>();
            }
            return set;
        }
    }

    private readonly record struct ExistingDocRow(int Id, char Vol, long Frn, long Size, long Mtime, long Nkey, string? Ext, int OcrRev);

    private ContentSyncReport SyncCore(SqliteConnection cn, IndexEngine index, SearchEngine search,bool rebuild,TypePolicy scope,
        IProgress<(string,int,int)>? progress,CancellationToken ct,HashSet<char> fresh,Dictionary<char,DateTime> baseline,ContentSyncReport report,bool cleanupOnly=false)
    {
        var sw = Stopwatch.StartNew();

        bool ocr=scope.Ocr;
        var ignores = search.IgnorePaths.ToList();
        if (!string.IsNullOrEmpty(Paths.DataDir))
            ignores.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Paths.DataDir)) + Path.DirectorySeparatorChar);
        var directoryPrefixes=ignores.Where(p=>p.EndsWith(Path.DirectorySeparatorChar))
            .Select(p=>Path.TrimEndingDirectorySeparator(p)).ToArray();
        bool canCache=directoryPrefixes.Length==ignores.Count;
        bool Ignored(Plan plan,int row,int id,byte[] byDir)
        {
            var vol=plan.Volume;
            if(canCache && (uint)id<(uint)byDir.Length)
            {
                if(byDir[id]!=0)return byDir[id]==2;
                string dir=vol.Directories[id];
                bool hit=directoryPrefixes.Any(p=>dir.Equals(p,StringComparison.OrdinalIgnoreCase) ||
                    (p.EndsWith(Path.DirectorySeparatorChar) || dir.Length>p.Length&&dir[p.Length]==Path.DirectorySeparatorChar) &&
                    dir.StartsWith(p,StringComparison.OrdinalIgnoreCase));
                byDir[id]=(byte)(hit?2:1);
                return hit;
            }
            string path=(uint)id<(uint)vol.Directories.Count
                ? vol.Directories.Compose(id,plan.Names[row]) : plan.Names[row];
            return ignores.Any(p=>path.StartsWith(p,StringComparison.OrdinalIgnoreCase));
        }
        NodeFlags blocked = NodeFlags.IsDirectory | NodeFlags.IsSymlink;
        if (!search.ShowHiddenFiles) blocked |= NodeFlags.IsHidden;
        if (!search.ShowSystemFiles) blocked |= NodeFlags.IsSystem;
        var volumes = new Dictionary<char, Plan>();
        foreach (char letter in index.Letters)
        {
            if (index.GetVolume(letter) is not { } vol) continue;
            lock (vol) volumes.Add(letter,new Plan(vol){PreviousSnapshot=baseline.TryGetValue(letter,out var stamp)&&stamp.Year>=1601?stamp.ToFileTimeUtc():0});
        }
        if (volumes.Count == 0) return new ContentSyncReport { Skipped = true };
        SetStatus(L10n.T("正在匹配文件索引…","Matching the file index…"));
        long expected=IndexedDocs;
        long lookupStart=Stopwatch.GetTimestamp(),nextLookup=0;
        void Lookup(long done){
            double seconds=Stopwatch.GetElapsedTime(lookupStart).TotalSeconds;
            double rate=done/Math.Max(.001,seconds);
            double eta=rate>0?Math.Max(0,expected-done)/rate:0;
            UpdateContentProgress(LookupStage,done,Math.Max(expected,done),eta,eta,done==0,PendingOcr,rate);
            SetStatus(L10n.T($"核对旧索引 {done:N0}/{expected:N0}",$"Checking existing entries {done:N0}/{expected:N0}"));
        }
        if(expected>0)Lookup(0);
        var removed = new List<int>();
        long nextId = 1 + Convert.ToInt64(Scalar(cn, "SELECT seq FROM sqlite_sequence WHERE name='docs'"));
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var failed = LoadFailures(cn);
        long existingCount=0;
        var offline=new Dictionary<char,bool>();

        long beforeMatchDeleted=report.Deleted;
        // Load only the rare intersection of live docs still marked in posting_gone,
        // avoiding a 436k-row B-tree LEFT JOIN on every single row of docs.
        HashSet<int>? retiredLiveDocs = null;
        if (Convert.ToInt64(Scalar(cn, "SELECT EXISTS(SELECT 1 FROM posting_gone)")) != 0)
        {
            using var goneCmd = cn.CreateCommand();
            goneCmd.CommandText = "SELECT g.doc FROM posting_gone g INNER JOIN docs d ON d.id=g.doc";
            using var goneRd = goneCmd.ExecuteReader();
            while (goneRd.Read()) (retiredLiveDocs ??= new HashSet<int>()).Add(goneRd.GetInt32(0));
        }

        // Keyset pages close the SQLite cursor before any early commit. Nothing is
        // re-read or skipped if a batch removes rows preceding the next cursor.
        // Keep buffer below LOH threshold for small indexes while batching volume locks on large indexes.
        const int PageLimit = 16384;
        int pageCap = expected <= 0 ? 1024 : (int)Math.Clamp(expected, 64, PageLimit);
        var pageRows = new List<ExistingDocRow>(pageCap);
        using (var old = cn.CreateCommand())
        {
            old.CommandText = $"SELECT id,vol,frn,size,mtime,nkey,ext,ocr_rev FROM docs WHERE id>@last ORDER BY id LIMIT {PageLimit}";
            var cursor=old.Parameters.AddWithValue("@last",0);
            int step=0,lastId=0;
            while(true){
            cursor.Value=lastId;
            pageRows.Clear();
            using (var rd=old.ExecuteReader())
            {
                while (rd.Read())
                {
                    existingCount++;
                    if ((step++ & 2047) == 0){
                        YieldIfBusy(ct);
                        if(step>1&&Environment.TickCount64>=nextLookup){nextLookup=Environment.TickCount64+120;Lookup(existingCount-1);}
                    }
                    int id = lastId = rd.GetInt32(0);
                    var volBytes = SQLitePCL.raw.sqlite3_column_blob(rd.Handle, 1);
                    char storedVolume = volBytes.Length > 0 ? (char)volBytes[0] : '\0';
                    long nkey = rd.GetInt64(5);
                    int ocrRev = rd.GetInt32(7);
                    string? ext = nkey == 0 || (ocr && ocrRev == 0) ? rd.GetString(6) : null;
                    pageRows.Add(new(id, storedVolume, rd.GetInt64(2), rd.GetInt64(3), rd.GetInt64(4), nkey, ext, ocrRev));
                }
            }
            if (pageRows.Count == 0) break;
            for (int start = 0; start < pageRows.Count; )
            {
                YieldIfBusy(ct);
                char volChar = pageRows[start].Vol;
                int end = start + 1;
                int limitEnd = Math.Min(pageRows.Count, start + 2048);
                while (end < limitEnd && pageRows[end].Vol == volChar) end++;
                if (!volumes.TryGetValue(volChar, out var plan))
                {
                    if(!offline.TryGetValue(volChar,out bool unavailable)){
                        unavailable=char.IsAsciiLetter(volChar)&&!Directory.Exists(volChar+@":\");
                        offline.Add(volChar,unavailable);
                    }
                    if(!unavailable)
                        for (int k = start; k < end; k++) removed.Add(pageRows[k].Id);
                    start = end;
                    continue;
                }
                var vol = plan.Volume;
                uint serial = vol.Serial;
                lock (vol)
                {
                    if (!plan.IsStable(index)) throw ChangedVolume();
                    bool sameNodes = ReferenceEquals(plan.Nodes, vol.Nodes);
                    for (int k = start; k < end; k++)
                    {
                        var row = pageRows[k];
                        int i = plan.IndexOfFrn(row.Frn);
                        int current = sameNodes ? i : vol.IndexOfFrn(row.Frn);
                        if ((uint)i >= (uint)plan.Count || (uint)current >= (uint)vol.Count ||
                            plan.Nodes[i].Frn != row.Frn || vol.Nodes[current].Frn != row.Frn)
                        {
                            removed.Add(row.Id);
                            continue;
                        }
                        var node = plan.Nodes[i];
                        string name = plan.Names[i];
                        var extSpan = Path.GetExtension(name.AsSpan()).TrimStart('.');
                        bool same = (retiredLiveDocs == null || !retiredLiveDocs.Contains(row.Id)) &&
                            node.Size == row.Size && node.Modified == row.Mtime &&
                            (row.Nkey != 0 ? row.Nkey == NameKey(name, serial) :
                                extSpan.Equals(row.Ext, StringComparison.OrdinalIgnoreCase));
                        int revision = ExtLookup.Revision(extSpan, ocr);
                        if (same && row.OcrRev != revision)
                        {
                            same = false;
                            if (ocr && (row.Ext != null ? ContentFormats.ImageExts.Contains(row.Ext) : ContentFormats.ImageExts.Contains(extSpan.ToString())))
                            {
                                plan.KeepImageBody ??= new BitArray(plan.Count);
                                plan.KeepImageBody[i] = true;
                            }
                        }
                        plan.Prior ??= new int[plan.Count];
                        if(plan.Prior[i]==0)plan.StoredPaths++;
                        plan.Prior[i] = same ? -row.Id : row.Id;
                    }
                }
                start = end;
            }
            if(removed.Count!=0)FlushMissing();
            if(pageRows.Count<PageLimit)break;
            }
        }

        Interlocked.Exchange(ref _lastIndexedDocs,existingCount-(report.Deleted-beforeMatchDeleted));
        void FlushMissing(){
            if(removed.Count==0)return;
            using var cleanup=new PostingWriter(cn,nextId);
            RetireEntries(cn,cleanup,removed,report,progress,ct);
            removed.Clear();
        }
        // Rows absent from the file table have already been confirmed. Don't hold
        // them behind slow directory checks on an unrelated drive.
        FlushMissing();
        if(existingCount>0){
            var verify=volumes.Values.Where(p=>!fresh.Contains(p.Volume.Letter)).ToArray();
            long checkedPaths=0,pathCount=verify.Sum(p=>(long)p.StoredPaths),started=Stopwatch.GetTimestamp(),nextTick=0;
            void Advance(int amount){
                lock(verify){
                checkedPaths+=amount;
                long now=Environment.TickCount64;
                if(now<nextTick&&checkedPaths!=pathCount)return;
                nextTick=now+250;
                double seconds=Stopwatch.GetElapsedTime(started).TotalSeconds;
                double rate=checkedPaths/Math.Max(.001,seconds);
                double eta=rate>0?(pathCount-checkedPaths)/rate:0;
                UpdateContentProgress(CheckingPaths,checkedPaths,pathCount,eta,eta,checkedPaths==0,PendingOcr,rate);
                SetStatus(L10n.T($"核对索引路径 {checkedPaths:N0}/{pathCount:N0}",$"Checking indexed paths {checkedPaths:N0}/{pathCount:N0}"));
                }
            }
            if(pathCount>0)Advance(0);
            foreach(var plan in verify){
                plan.CheckCandidates=true;
                VerifyNames(plan,index,ct,Advance);
                if(plan.Missing is {} missing){
                    var missingCache = MissingCacheFor(plan.Volume);
                    for(int j=0;j<missing.Length;j++)if(missing[j]){
                        var mn = plan.Nodes[j];
                        lock (_confirmedMissingGate) missingCache.Add((mn.Frn, mn.Modified, mn.Size));
                        if (plan.Prior != null && plan.Prior[j] != 0)
                        {
                            removed.Add(Math.Abs(plan.Prior[j]));
                            plan.Prior[j]=0;
                        }
                    }
                    removed.Sort();
                    FlushMissing();
                }
            }
        }
        long.TryParse(Scalar(cn,"SELECT stamp FROM sync_state WHERE id=2") as string,out long previousStart);
        // Existing profiles predate the text checkpoint. Their filename snapshot is
        // the best available boundary until this first successful update records one.
        long Boundary(Plan p)=>previousStart>0?previousStart:p.PreviousSnapshot;
        int backlog=0;
        long backlogUnits=0;
        int total = 0;
        var forecast = new RebuildWorkEstimate();
        long matchTotal = 0;
        foreach (var plan in volumes.Values) matchTotal += plan.Count;
        long lastMatchReport=-1000,plannedUnits=0;
        var matchingRate=new ObservedStageRate();
        long matchingStart=ActiveContentTicks;
        foreach (var plan in volumes.Values)
        {
            var vol = plan.Volume;
            HashSet<(long Frn, long Mtime, long Size)>? knownMissing = null;
            if (plan.CheckCandidates)
            {
                var cache = MissingCacheFor(vol);
                lock (_confirmedMissingGate)
                    if (cache.Count > 0) knownMissing = new HashSet<(long, long, long)>(cache);
            }
            byte[] ignoredDirs=new byte[canCache?vol.Directories.Count:0];
            for (int start = 0; start < plan.Count; start += 512)
            {
                YieldIfBusy(ct);
                lock (vol)
                {
                    if (!plan.IsStable(index)) throw ChangedVolume();
                    for (int i = start; i < Math.Min(plan.Count, start + 512); i++)
                    {
                        report.Visited++;
                        int prior = plan.Prior?[i] ?? 0;
                        var node = plan.Nodes[i];
                        bool eligible = node.Frn != 0 && (node.Flags & blocked) == 0 && !node.IsEncrypted &&
                            !node.IsOffline && !node.IsCloudPlaceholder;
                        int group = -1;
                        if (eligible)
                        {
                            var extSpan = Path.GetExtension(plan.Names[i].AsSpan()).TrimStart('.');
                            eligible=ExtLookup.Accept(extSpan,scope,out group,out _);
                            if(group<0)report.Unsupported++;
                            if (eligible && ignores.Count != 0)
                            {
                                eligible=!Ignored(plan,i,node.DirId,ignoredDirs);
                            }
                        }
                        if (!eligible || plan.Missing?[i]==true ||
                            (prior == 0 && knownMissing != null && knownMissing.Contains((node.Frn, node.Modified, node.Size))))
                        {
                            if (prior != 0) removed.Add(Math.Abs(prior));
                            continue;
                        }
                        if (prior == 0 && plan.IndexOfFrn(node.Frn) is >= 0 and var canonical && canonical != i) continue;
                        report.Scanned++;
                        if (prior < 0) { report.Reused++; continue; }
                        if (prior == 0 && failed.Count != 0 &&
                            failed.TryGetValue((vol.Letter, node.Frn), out var fail) &&
                            fail.Size == node.Size && fail.Mtime == node.Modified &&
                            nowUnix - fail.Tried < FailedRetrySeconds)
                        {
                            // Same unreadable/unparseable file as last time: do not retry on every sync.
                            report.Failed++;
                            continue;
                        }
                        forecast.Plan(group, node.Size);
                        var units=ExtractionStageRate.EstimateUnits(group,node.Size);
                        plannedUnits+=units;
                        if(prior!=0 || failed.ContainsKey((vol.Letter,node.Frn)) ||
                           (existingCount>0 && node.Created>0 && node.Created<=Boundary(plan))){
                            (plan.Backlog??=new BitArray(plan.Count))[i]=true;
                            backlog++;backlogUnits+=units;
                        }
                        plan.Work[i] = true;
                        total++;
                    }
                }
                if (matchTotal > 0 && sw.ElapsedMilliseconds - lastMatchReport >= 250)
                {
                    lastMatchReport = sw.ElapsedMilliseconds;
                    ReportMatching(matchingRate,matchingStart,report.Visited,matchTotal);
                }
            }
        }
        if(total>0)ReportMatching(matchingRate,matchingStart,report.Visited,matchTotal);
        report.Submitted = total;
        report.DiscoveryMs = sw.Elapsed.TotalMilliseconds;
        if(report.Visited>=1_000_000)IndexService.StartupMemory("text file matching ended",Log.Current);
        if (cleanupOnly)
        {
            if (removed.Count != 0)
            {
                Exec(cn, "PRAGMA cache_size=-32768");
                using var writer = new PostingWriter(cn, nextId);
                RetireEntries(cn, writer, removed, report, progress, ct);
                Exec(cn, "PRAGMA cache_size=-4096; PRAGMA shrink_memory");
            }
            // Verify unindexed candidates on non-fresh volumes grouped by directory (same fast strategy as VerifyNames)
            // so deleted folders take 1 syscall instead of N per-file stats, with live progress reporting.
            int livePending = total;
            if (total > 0)
            {
                int verifyWorkers = Math.Clamp(RebuildFlow.Current.Parsers, 4, 12);
                long checkTotal = 0;
                foreach (var plan in volumes.Values)
                {
                    if (!plan.CheckCandidates || !ReferenceEquals(plan.Nodes, plan.Volume.Nodes)) continue;
                    for (int i = 0; i < plan.Count; i++)
                        if (plan.Work[i] && (plan.Prior?[i] ?? 0) == 0) checkTotal++;
                }
                long checkedCandidates = 0, verifyStarted = Stopwatch.GetTimestamp(), nextVerifyTick = 0;
                object progressGate = new();
                void AdvanceCandidate(int delta)
                {
                    lock (progressGate)
                    {
                        checkedCandidates += delta;
                        long now = Environment.TickCount64;
                        if (now < nextVerifyTick && checkedCandidates < checkTotal) return;
                        nextVerifyTick = now + 200;
                        double secs = Stopwatch.GetElapsedTime(verifyStarted).TotalSeconds;
                        double rate = checkedCandidates / Math.Max(.001, secs);
                        double eta = rate > 0 ? Math.Max(0, checkTotal - checkedCandidates) / rate : 0;
                        UpdateContentProgress(CheckingPaths, checkedCandidates, checkTotal, eta, eta, checkedCandidates == 0, PendingOcr, rate);
                        SetStatus(L10n.T($"核对待识别文件 {checkedCandidates:N0}/{checkTotal:N0}", $"Checking pending files {checkedCandidates:N0}/{checkTotal:N0}"));
                    }
                }
                int missingTotal = 0;
                var enumOptions = new EnumerationOptions
                {
                    AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, BufferSize = 4096
                };
                foreach (var plan in volumes.Values)
                {
                    if (checkTotal == 0 || !plan.CheckCandidates) continue;
                    var vol = plan.Volume;
                    if (!ReferenceEquals(plan.Nodes, vol.Nodes)) continue;
                    var cache = MissingCacheFor(vol);
                    int dirCount;
                    lock (vol)
                    {
                        if (!plan.IsStable(index)) throw ChangedVolume();
                        dirCount = vol.Directories.Count;
                    }
                    int[] heads = new int[dirCount];
                    int[] links = new int[plan.Count];
                    var other = new List<int>();
                    int planCandCount = 0;
                    for (int i = 0; i < plan.Count; i++)
                    {
                        if (!plan.Work[i] || (plan.Prior?[i] ?? 0) != 0) continue;
                        planCandCount++;
                        int d = plan.Nodes[i].DirId;
                        if ((uint)d >= (uint)heads.Length || plan.Names[i].AsSpan().IndexOfAny('\\', '/') >= 0)
                        {
                            other.Add(i);
                            continue;
                        }
                        links[i] = heads[d];
                        heads[d] = i + 1;
                    }
                    if (planCandCount == 0) continue;
                    if (checkedCandidates == 0) AdvanceCandidate(0);

                    void MarkMissing(int idx)
                    {
                        var n = plan.Nodes[idx];
                        lock (_confirmedMissingGate) cache.Add((n.Frn, n.Modified, n.Size));
                        Interlocked.Increment(ref missingTotal);
                    }
                    void CheckSingle(int idx)
                    {
                        string? verifyPath;
                        lock (vol)
                        {
                            if (!plan.IsStable(index)) throw ChangedVolume();
                            verifyPath = ReferenceEquals(plan.Nodes, vol.Nodes) ? vol.GetPath(idx) : null;
                        }
                        if (verifyPath != null && ConfirmMissing(verifyPath)) MarkMissing(idx);
                    }
                    foreach (int idx in other)
                    {
                        ct.ThrowIfCancellationRequested();
                        CheckSingle(idx);
                        AdvanceCandidate(1);
                    }
                    void CheckDir(int d, HashSet<string> names)
                    {
                        int start = heads[d];
                        if (start == 0) return;
                        ct.ThrowIfCancellationRequested();
                        if (links[start - 1] == 0)
                        {
                            CheckSingle(start - 1);
                            AdvanceCandidate(1);
                            return;
                        }
                        int count = 0;
                        for (int n = start; n != 0; n = links[n - 1]) count++;
                        try
                        {
                            string directory;
                            lock (vol)
                            {
                                if (!plan.IsStable(index)) throw ChangedVolume();
                                directory = vol.Directories[d];
                            }
                            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) return;
                            names.Clear();
                            bool dirMissing = false;
                            try
                            {
                                foreach (string name in new System.IO.Enumeration.FileSystemEnumerable<string>(directory,
                                    (ref System.IO.Enumeration.FileSystemEntry file) => file.FileName.ToString(), enumOptions))
                                {
                                    if ((names.Count & 1023) == 0) ct.ThrowIfCancellationRequested();
                                    names.Add(name);
                                }
                            }
                            catch (DirectoryNotFoundException)
                            {
                                dirMissing = Directory.Exists(Path.GetPathRoot(directory));
                                names.Clear();
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                            {
                                return;
                            }
                            if (dirMissing)
                            {
                                lock (_confirmedMissingGate)
                                {
                                    for (int n = start; n != 0; n = links[n - 1])
                                    {
                                        var node = plan.Nodes[n - 1];
                                        cache.Add((node.Frn, node.Modified, node.Size));
                                    }
                                }
                                Interlocked.Add(ref missingTotal, count);
                                return;
                            }
                            for (int n = start; n != 0; n = links[n - 1])
                                if (!names.Contains(plan.Names[n - 1])) CheckSingle(n - 1);
                        }
                        finally { AdvanceCandidate(count); }
                    }
                    if (heads.Length < 1024 || verifyWorkers == 1)
                    {
                        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int d = 0; d < heads.Length; d++) CheckDir(d, names);
                    }
                    else
                    {
                        try
                        {
                            Parallel.For(0, heads.Length, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = verifyWorkers },
                                () => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                                (d, _, names) => { CheckDir(d, names); return names; }, _ => { });
                        }
                        catch (AggregateException ex) { ct.ThrowIfCancellationRequested(); throw ex.Flatten().InnerExceptions[0]; }
                    }
                }
                livePending = Math.Max(0, total - missingTotal);
            }
            Interlocked.Exchange(ref _pendingExtract, Math.Max(0, livePending));
            ct.ThrowIfCancellationRequested();
            BeforeContentWrite(cn, ct);
            ReclaimSpace(cn, report.Deleted != 0, ct);
            FinishOptionalWalMaintenance(cn, ct);
            report.PendingOcr = Convert.ToInt64(Scalar(cn, "SELECT COUNT(*) FROM ocr_pending"));
            PopulatePendingDetails(cn, index, volumes.Values, scope, ocr, includeUnextracted: true);
            long liveDocs = Convert.ToInt64(Scalar(cn, "SELECT COUNT(*) FROM docs"));
            long pendingAll = report.PendingOcr + Math.Max(0, livePending);
            SetStatus(report.Deleted > 0
                ? L10n.T($"已自动清理 {report.Deleted:N0} 个失效索引 · 待识别 {pendingAll:N0}",
                    $"Removed {report.Deleted:N0} deleted entries · {pendingAll:N0} pending")
                : L10n.T($"已索引 {liveDocs:N0} · 待识别 {pendingAll:N0}",
                    $"{liveDocs:N0} indexed · {pendingAll:N0} pending"));
            return report;
        }
        Interlocked.Exchange(ref _pendingExtract, total);
        PopulatePendingDetails(cn, index, volumes.Values, scope, ocr, includeUnextracted: total > 0);
        if (removed.Count != 0 || total != 0)
        {
            Exec(cn, IndexMemoryPressure.Read().Free >= 2L * 1024 * 1024 * 1024 ? "PRAGMA cache_size=-65536" : "PRAGMA cache_size=-32768");
            using var writer = new PostingWriter(cn, nextId);
            RetireEntries(cn,writer,removed,report,progress,ct);
            bool incremental=existingCount!=0||previousStart>0;
            if(backlog>0)RunPass(true,backlog,backlogUnits,CatchUpStage);
            int additions=total-backlog;
            if(additions>0 && incremental){
                long waiting=ocr?Convert.ToInt64(Scalar(cn,"SELECT COUNT(*) FROM ocr_pending WHERE retry_after<=unixepoch()")):0;
                if(backlog>0 || waiting>0){
                    // Publish old text before draining the old OCR queue. No new document
                    // has been queued yet. Retried rows keep their existing cooldown.
                    BeginPositionProgress(cn,waiting);
                    PublishPostingsWhenDirty(cn,index,ct,final:false);
                    if(waiting>0){
                        Interlocked.Exchange(ref _pendingOcr,Convert.ToInt64(Scalar(cn,"SELECT COUNT(*) FROM ocr_pending")));
                        ProcessOcrQueue(index,ct,scope,required:true,catchUp:true);
                        BeginPositionProgress(cn,PendingOcr);
                        PublishPostingsWhenDirty(cn,index,ct,final:false);
                        writer.AdvanceTo(1+Convert.ToInt64(Scalar(cn,"SELECT seq FROM sqlite_sequence WHERE name='docs'")));
                    }
                    NotifyChanged();
                }
            }
            if(additions>0)RunPass(false,additions,plannedUnits-backlogUnits,incremental?NewStage:ExtractStage);

            void RunPass(bool oldFiles,int total,long plannedUnits,string stage)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var queue = new BlockingCollection<Batch>(6);
                var queueBudget=new PayloadBudget();
                var producer = Task.Run(() =>
                {
                    try { Produce(index,volumes.Values,ocr,queue,queueBudget,report,stop.Token,oldFiles); }
                    finally { queue.CompleteAdding(); }
                });
                try
                {
                    int done=0;
                    long newOcr=0,doneUnits=0;
                    double coreSeed=ColdStageSeconds(total,forecast.Numeric().Seconds);
                    UpdateContentProgress(stage,0,total,coreSeed,coreSeed,true,0);
                    SetStatus(stage);
                    long lastProgress=0,extractStart=ActiveContentTicks,firstPublicationTicks=0;
                    var observed=new ExtractionStageRate();
                    foreach (var batch in queue.GetConsumingEnumerable(ct))
                    {
                        using var payloadLease=queueBudget.ReturnAfter(batch.Bytes);
                        YieldIfBusy(ct);
                        BeforeContentWrite(cn, ct);
                        long begin = Stopwatch.GetTimestamp();
                        using var tx = cn.BeginTransaction();
                        int added=0;
                        for (int i = 0; i < batch.Items.Count; i++)
                        {
                            var c = batch.Items[i];
                            var data = batch.Values[i];
                            if (data.Name is null)
                            {
                                report.Failed++;
                                if (c.Frn != 0 && c.Volume is not null) writer.RecordFailure(tx, c);
                                continue;
                            }
                            if (c.KeepImageBody && c.Prior > 0)
                                writer.RequeueImage(tx, c);
                            else
                            {
                                if (c.Prior != 0) writer.Delete(tx, c.Prior);
                                writer.Insert(tx, c, data);
                                if(c.Prior==0)added++;
                            }
                            if (failed.Count != 0 && failed.Remove((c.Volume[0], c.Frn))) writer.ClearFailure(tx, c);
                            if (!c.Deferred) report.Extracted++;
                        }
                        report.WriteMs += Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                        begin = Stopwatch.GetTimestamp();
                        tx.Commit();
                        Interlocked.Add(ref _lastIndexedDocs,added);
                        long remainingPending = Interlocked.Add(ref _pendingExtract, -batch.Items.Count);
                        if (remainingPending < 0) Interlocked.Exchange(ref _pendingExtract, 0);
                        report.CommitMs += Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                        long coldPublicationStart=_lastPublishedId==0?ActiveContentTicks:0;
                        MaybePublishPostings(cn,index,ct);
                        if(coldPublicationStart!=0&&_lastPublishedId>0)
                            firstPublicationTicks+=Math.Max(0,ActiveContentTicks-coldPublicationStart);
                        for(int i=0;i<batch.Items.Count;i++)
                        {
                            var item=batch.Items[i];
                            var data=batch.Values[i];
                            doneUnits+=ExtractionStageRate.EstimateUnits(item.Deferred?0:data.EstimateGroup,item.Size);
                            if(data.Name is not null&&(item.Deferred||data.QueueOcr))newOcr++;
                        }
                        done+=batch.Items.Count;
                        if (lastProgress == 0 || sw.ElapsedMilliseconds - lastProgress >= 100 || done == total)
                        {
                            lastProgress = sw.ElapsedMilliseconds;
                            progress?.Report(("extract",done+(oldFiles?0:backlog),(int)report.Submitted));
                            
                            {
                                string head = L10n.T($"{stage} {done:N0}/{total:N0} · 本轮已排入 OCR {newOcr:N0}",
                                    $"{stage} {done:N0}/{total:N0} · OCR queued this run {newOcr:N0}");
                                // First live-publication initialization is already finished; do not charge it per remaining file.
                                double active=Math.Max(0,ActiveContentTicks-extractStart-firstPublicationTicks)/(double)Stopwatch.Frequency;
                                observed.Observe(done,doneUnits,active);
                                double core=observed.Remaining(done,total,doneUnits,plannedUnits,coreSeed);
                                UpdateContentProgress(stage,done,total,core,core,!observed.HasObservation,newOcr,
                                    observed.ItemsPerSecond);
                                SetStatus(head);
                            }
                        }
                    }
                }
                finally
                {
                    stop.Cancel();
                    try { producer.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) { }
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _pendingExtract, 0);
        PopulatePendingDetails(cn, index, Array.Empty<Plan>(), scope, ocr: scope.Ocr, includeUnextracted: false);
        double maintenanceEstimate=CheckpointSeconds()+.4;
        UpdateContentProgress(FinalStage,0,0,maintenanceEstimate,maintenanceEstimate,true,PendingOcr);
        SetStatus(FinalStage);
        long maintenance = Stopwatch.GetTimestamp();
        long docs = Convert.ToInt64(Scalar(cn, "SELECT COUNT(*) FROM docs"));
        if (removed.Count != 0 || total != 0)
        {
            Exec(cn, "PRAGMA cache_size=-4096; PRAGMA shrink_memory");
        }
        BeforeContentWrite(cn, ct);
        Exec(cn, "DELETE FROM content_failed WHERE tried < " + (nowUnix - 60L * 86400));
        ReclaimSpace(cn, report.Deleted != 0 || total != 0, ct);
        FinishOptionalWalMaintenance(cn, ct);
        report.PendingOcr = Convert.ToInt64(Scalar(cn, "SELECT COUNT(*) FROM ocr_pending"));
        report.MaintenanceMs = Stopwatch.GetElapsedTime(maintenance).TotalMilliseconds;
        
        SetStatus(L10n.T($"文字索引：{docs:N0} 项 · 复用 {report.Reused:N0} · 失败 {report.Failed:N0} · 待识别 {report.PendingOcr:N0}",
            $"Text index: {docs:N0} items · reused {report.Reused:N0} · failed {report.Failed:N0} · pending OCR {report.PendingOcr:N0}"));
        return report;
    }

    private static InvalidOperationException ChangedVolume() => new(L10n.T(
        "文件索引已替换。已保存完成的批次，请更新文字索引。", "File index changed. Completed batches are saved; update the text index."));

    private const long FailedRetrySeconds = 24 * 3600;

    private readonly record struct FailedRow(long Size, long Mtime, long Tried);

    private static Dictionary<(char Vol, long Frn), FailedRow> LoadFailures(SqliteConnection cn)
    {
        var map = new Dictionary<(char, long), FailedRow>();
        try
        {
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT vol,frn,size,mtime,tried FROM content_failed";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                string vol = rd.GetString(0);
                if (vol.Length > 0) map[(vol[0], rd.GetInt64(1))] = new FailedRow(rd.GetInt64(2), rd.GetInt64(3), rd.GetInt64(4));
            }
        }
        catch (SqliteException) { }
        return map;
    }

    /// <summary>
    /// Returns deleted pages to the file system so the index cannot keep growing: new databases use
    /// INCREMENTAL auto-vacuum; legacy ones (auto_vacuum=0) get a one-time VACUUM once the waste is large.
    /// </summary>
    private bool MayCompact(SqliteConnection cn, CancellationToken ct)
    {
        long current = new FileInfo(_dbPath).Length;
        // A full VACUUM/FTS rewrite is a single transaction; large databases use incremental recovery only.
        if (current > WalSoftBytes ||
            !IndexDiskSpace.CanWrite(_dbPath, checked(current * 2))) return false;
        try { BeforeContentWrite(cn, ct); return WalLength() < WalHardBytes; }
        catch (IOException) { return false; }
    }

    private void ReclaimSpace(SqliteConnection cn, bool wrote, CancellationToken ct)
    {
        try
        {
            int mode = Convert.ToInt32(Scalar(cn, "PRAGMA auto_vacuum"));
            if (mode == 0)
            {
                long pages = Convert.ToInt64(Scalar(cn, "PRAGMA page_count"));
                long free = Convert.ToInt64(Scalar(cn, "PRAGMA freelist_count"));
                long pageSize = Convert.ToInt64(Scalar(cn, "PRAGMA page_size"));
                if (free * pageSize >= 256L * 1024 * 1024 && free * 4 >= pages && MayCompact(cn, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    SetStatus(L10n.T("正在压缩文字索引…", "Compacting the text index…"));
                    Exec(cn, "PRAGMA auto_vacuum=INCREMENTAL; VACUUM");
                }
            }
            else if (wrote && mode == 2)
            {
                BeforeContentWrite(cn, ct);
                Exec(cn, "PRAGMA incremental_vacuum(512)");
            }
        }
        catch (SqliteException) { }
    }

    private void ReportMatching(ObservedStageRate observed,long started,long done,long total)
    {
        double seconds=(ActiveContentTicks-started)/(double)Stopwatch.Frequency;
        observed.Observe(done,seconds);
        double eta=observed.Remaining(Math.Max(0,total-done),.25+Math.Max(0,total-done)/310_000d);
        UpdateContentProgress(DiscoverStage,done,total,eta,eta,!observed.HasObservation,0,observed.ItemsPerSecond);
        SetStatus(L10n.T($"匹配文件 {done:N0}/{total:N0}", $"Matching files {done:N0}/{total:N0}"));
    }

    private sealed class ParserTotals : IDisposable
    {
        private static readonly string[] Names=["plain","office","pdf","archive","other"];
        private readonly long[] jobs=new long[5], allocated=new long[5], slowest=new long[5], maxBlob=new long[5];
        private readonly int[] active=new int[5];
        private readonly long[] ws=new long[5], priv=new long[5], committed=new long[5];
        private readonly System.Threading.Timer? timer;
        private int sampling;
        internal ParserTotals(bool sample)
        {
            if(sample)timer=new System.Threading.Timer(_=>Sample(),null,1500,1500);
        }
        internal void Enter(int format)=>Interlocked.Increment(ref active[format]);
        private void Sample()
        {
            if(Interlocked.Exchange(ref sampling,1)!=0)return;
            try
            {
                int mask=0;
                for(int i=0;i<active.Length;i++)if(Volatile.Read(ref active[i])>0)mask|=1<<i;
                if(mask==0)return;
                using var process=Process.GetCurrentProcess();
                long w=process.WorkingSet64,p=process.PrivateMemorySize64,g=GC.GetGCMemoryInfo().TotalCommittedBytes;
                for(int i=0;i<active.Length;i++)if((mask&(1<<i))!=0)
                { Max(ref ws[i],w);Max(ref priv[i],p);Max(ref committed[i],g); }
            }
            catch(System.ComponentModel.Win32Exception){}
            catch(InvalidOperationException){}
            finally{Volatile.Write(ref sampling,0);}
        }

        private long waits,waitTicks;
        internal void Waited(long ticks){Interlocked.Increment(ref waits);Interlocked.Add(ref waitTicks,ticks);}
        internal static int Kind(string ext) => ContentFormats.PlainExts.Contains(ext)?0:ContentFormats.OfficeExts.Contains(ext)?1:
            ext=="pdf"?2:ContentFormats.ArchiveExts.Contains(ext)?3:4;
        internal void Finish(int group,long bytes,long ticks,int blob)
        {
            Interlocked.Decrement(ref active[group]);Interlocked.Increment(ref jobs[group]);
            Max(ref allocated[group],bytes);Max(ref slowest[group],ticks);Max(ref maxBlob[group],blob);
        }
        private static void Max(ref long dest,long value)
        {
            long old=Volatile.Read(ref dest);
            while(old<value){long seen=Interlocked.CompareExchange(ref dest,value,old);if(seen==old)break;old=seen;}
        }
        public void Dispose()
        {
            timer?.Dispose();
            for(int i=0;i<5;i++)if(jobs[i]>0)
                Log.Current.Info($"Parser summary: format={Names[i]} files={jobs[i]} maxThreadAllocated={allocated[i]} maxBlob={maxBlob[i]} sampledProcessWS={ws[i]} sampledProcessPrivate={priv[i]} sampledGCCommit={committed[i]} maxTimeMs={(long)(slowest[i]*1000.0/Stopwatch.Frequency)}");
            Log.Current.Info($"Parser pressure: waits={waits} totalWaitMs={(long)(waitTicks*1000.0/Stopwatch.Frequency)}");
        }
    }

    private void Produce(IndexEngine index,IEnumerable<Plan> plans,bool ocr,BlockingCollection<Batch> queue,
        PayloadBudget queueBudget,ContentSyncReport report,CancellationToken ct,bool oldFiles)
    {
        const long HeavyCost = 2L << 20;
        int changedFiles = 0;
        using var totals = new ParserTotals(report.Visited>=10_000);
        var lane = new FairParserLane<Candidate,HeavyCandidate>(ExtractAndEnqueue, item =>
        {
            string ext=ExtLookup.Find(Path.GetExtension(item.Name.AsSpan()).TrimStart('.'))!;
            return Materialize(item.Plan,item.Row,item.Frn,item.Size,item.Mtime,item.Name,ext,false);
        });
        void ExtractAndEnqueue(List<Candidate> items,bool heavy=false)
        {
            if (items.Count == 0) return;
            YieldIfBusy(ct);
            var payloads = new Payload[items.Count];
            void Extract(int i)
            {
                var c = items[i];
                if (c.Frn == 0) return;
                if (c.Deferred)
                {
                    payloads[i] = new(null, string.Empty, string.Empty);
                    return;
                }
                int group=ParserTotals.Kind(c.Ext);totals.Enter(group);
                long allocated=GC.GetAllocatedBytesForCurrentThread(), began=Stopwatch.GetTimestamp();
                var ocrKind = IndexingDetailTracker.ClassifyOcr(c.Ext, c.Size, ocr);
                Details.BeginItem(c.Path, c.Name, c.Ext, c.Size, ocrKind);
                bool queuedOcr = false, extractedOk = false;
                try {
                string path=c.Path;
                if(c.Size>=BoundedPlain.SwitchBytes && ContentFormats.PlainExts.Contains(c.Ext))
                {
                    var packed=ReadPackedPlain(path,ct);
                    if(packed is not null){payloads[i]=new(packed,string.Empty,string.Empty);extractedOk=true;}
                    return;
                }
                bool queueOcr = false;
                string? text = c.Ext == "pdf"
                    ? ContentFormats.ExtractPdfForIndex(path, ocr, ct, out queueOcr)
                    : ocr && ContentFormats.OcrOfficeContainer(c.Ext)
                        ? ContentFormats.ExtractOfficeForIndex(path, c.Ext, ct, out queueOcr)
                        : ContentFormats.ExtractForIndex(path,c.Ext,ocr,ct,SetStatus);
                queuedOcr = queueOcr;
                if (text is not null)
                {
                    payloads[i] = new(Compress(text), string.Empty, string.Empty, queueOcr);
                    extractedOk = true;
                }
                } finally {
                    long ticks=Stopwatch.GetTimestamp()-began;
                    payloads[i]=payloads[i] with { EstimateGroup=(byte)(group+1), ParseTicks=ticks };
                    totals.Finish(group,GC.GetAllocatedBytesForCurrentThread()-allocated,ticks,payloads[i].Data?.Length??0);
                    if (queuedOcr)
                    {
                        Details.CompleteItem(c.Path, c.Name, c.Ext, c.Size, ocrKind, succeeded: false);
                        Details.AppendPendingItem(c.Path, c.Name, c.Ext, c.Size, ocrKind);
                    }
                    else
                    {
                        Details.CompleteItem(c.Path, c.Name, c.Ext, c.Size, ocrKind, succeeded: extractedOk);
                    }
                }
            }
            long pendingBytes=0;
            int pendingStart=0;
            void Emit(int end)
            {
                int count=end-pendingStart;
                if(count==0)return;
                bool whole=pendingStart==0&&end==items.Count;
                var values=whole?payloads:payloads.AsSpan(pendingStart,count).ToArray();
                var owners=whole?items:items.GetRange(pendingStart,count);
                if(!whole)Array.Clear(payloads,pendingStart,count);
                queueBudget.Reserve(pendingBytes,ct);
                try{queue.Add(new Batch(owners,values,pendingBytes),ct);}
                catch{queueBudget.Release(pendingBytes);throw;}
                pendingStart=end;pendingBytes=0;
            }
            for(int startIndex=0;startIndex<items.Count;)
            {
                var flow=RebuildFlow.Current;
                int workers=heavy?flow.Heavy:flow.Parsers;
                long budget=flow.ParseBytes;
                int end=startIndex;
                long cost=0;
                while(end<items.Count && end-startIndex<Math.Max(8,workers*8))
                {
                    long next=ParserMemory(items[end]);
                    if(end>startIndex && cost+next>budget)break;
                    cost+=next;end++;
                }
                flow.Pace(ct);
                long start=Stopwatch.GetTimestamp();
                if(end-startIndex<2 || workers==1)
                {
                    for(int i=startIndex;i<end;i++){ct.ThrowIfCancellationRequested();Extract(i);}
                }
                else Parallel.For(startIndex,end,new ParallelOptions{MaxDegreeOfParallelism=workers,CancellationToken=ct},Extract);
                report.ExtractionMs+=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                for(int i=startIndex;i<end;i++)pendingBytes+=64L+(payloads[i].Data?.Length??0);
                if(pendingBytes>=RebuildFlow.Current.QueueBytes/2)Emit(end);
                startIndex=end;
            }
            Emit(items.Count);

        }

        static long ParserMemory(in Candidate item)
        {
            const long MiB=1024L*1024;
            if(item.Frn==0||item.Deferred)return 1;
            long size=Math.Clamp(item.Size,0L,ContentExtractor.MaxTextBytes);
            if(ContentFormats.PlainExts.Contains(item.Ext))return 512*1024+size*4;
            return 16*MiB+Math.Min(360*MiB,size*16);
        }

        foreach (var plan in plans)
        {
            var vol = plan.Volume;
            string letter = vol.Letter.ToString();
            for (int i = 0; i < plan.Count; i++)
            {
                if (!plan.Work[i] || (plan.Backlog?[i]??false)!=oldFiles) continue;
                if (lane.LightEmpty && !plan.IsStable(index)) throw ChangedVolume();
                FileNode node;
                string name;
                string? verify=null;
                lock (vol)
                {
                    if (!plan.IsStable(index)) throw ChangedVolume();
                    node = plan.Nodes[i];
                    name = plan.Names[i];
                    if(plan.CheckCandidates && (plan.Prior?[i]??0)==0 && ReferenceEquals(plan.Nodes,vol.Nodes))
                        verify=vol.GetPath(i);
                }
                if(verify!=null&&ConfirmMissing(verify))
                {
                    var cache = MissingCacheFor(vol);
                    lock (_confirmedMissingGate) cache.Add((node.Frn, node.Modified, node.Size));
                    continue;
                }
                string? ext=ExtLookup.Find(Path.GetExtension(name.AsSpan()).TrimStart('.'));
                if (node.Frn == 0 || node.IsDirectory || node.IsEncrypted || node.IsOffline ||
                    node.IsCloudPlaceholder || (node.Flags & NodeFlags.IsSymlink) != 0 || ext is null)
                {
                    lane.Light(default, 0);
                    continue;
                }
                bool deferred = ocr && ContentFormats.ImageExts.Contains(ext);
                long cost = deferred ? 0 : ContentFormats.PlainExts.Contains(ext)
                    ? Math.Clamp(node.Size, 64, ContentExtractor.MaxTextBytes)
                    : Math.Clamp(node.Size * 8L, 128 * 1024, 4L * 1024 * 1024);
                if (!deferred && cost >= HeavyCost)
                {
                    lane.Heavy(new(plan,i,node.Frn,node.Size,node.Modified,name), cost);
                    continue;
                }
                var candidate=Materialize(plan,i,node.Frn,node.Size,node.Modified,name,ext,deferred);
                lane.Light(candidate, cost);
            }
        }
        lane.Finish();
        if (changedFiles > 0) Log.Current.Info(L10n.T(
            $"{changedFiles:N0} 个文件在排队期间发生变化，本轮保留已有正文，下次更新重新匹配。",
            $"{changedFiles:N0} files changed while queued; existing text is preserved for the next update."));

        Candidate Materialize(Plan plan,int row,long frn,long size,long mtime,string name,string ext,bool deferred)
        {
            var vol=plan.Volume;
            lock(vol)
            {
                if(!plan.IsStable(index))throw ChangedVolume();
                int liveRow=ReferenceEquals(plan.Nodes,vol.Nodes)?row:vol.IndexOfFrn(frn);
                var current=(uint)liveRow<(uint)vol.Count?vol.Nodes[liveRow]:default;
                if(current.Frn!=frn||current.Modified!=mtime||current.Size!=size||
                    !vol.GetName(liveRow).Equals(name,StringComparison.Ordinal))
                {
                    changedFiles++;
                    // A stale candidate must neither delete prior text nor enter the parser-failure cooldown.
                    return default;
                }
                return new(vol.Letter.ToString(),frn,plan.Prior?[row]??0,ext,size,mtime,name,vol.GetPath(liveRow),deferred,
                    vol.Serial,ExtLookup.Revision(ext,ocr),plan.KeepImageBody?[row]==true);
            }
        }
    }

    private sealed class PostingWriter : IDisposable
    {
        private readonly SQLitePCL.sqlite3 _db;
        private readonly SQLitePCL.sqlite3_stmt _docStmt;
        private readonly SqliteCommand _delete, _queue, _dequeue, _failSave, _failClear, _revise;
        private readonly SqliteCommand? _text;
        private readonly SharedBody? _shared;
        private long _nextId;

        internal void AdvanceTo(long next)=>_nextId=Math.Max(_nextId,next);
        public PostingWriter(SqliteConnection cn, long nextId)
        {
            _nextId = nextId;
            _db = cn.Handle!;
            bool shared = Scalar(cn,"SELECT type FROM sqlite_master WHERE name='doc_text'") as string == "view";
            int rc = SQLitePCL.raw.sqlite3_prepare_v2(_db, "INSERT INTO docs(id,vol,frn,ext,size,mtime,nkey,ocr_rev) VALUES(?1,?2,?3,?4,?5,?6,?7,?8)", out _docStmt);
            if (rc != SQLitePCL.raw.SQLITE_OK) SqliteException.ThrowExceptionForRC(rc, _db);
            _delete = Prepare("DELETE FROM ocr_pending WHERE (vol,frn)=(SELECT vol,frn FROM docs WHERE id=@a); " +
                (shared ? "DELETE FROM body_ref WHERE id=@a; " : "DELETE FROM doc_text WHERE id=@a; ") +
                "DELETE FROM docs WHERE id=@a", "i");
            if(shared) _shared = new(cn);
            else _text = Prepare("INSERT INTO doc_text(id,zdata) VALUES(@a,@b)", "ib");
            _queue = Prepare("INSERT OR REPLACE INTO ocr_pending(vol,frn,path) VALUES(@a,@b,@c)", "tit");
            _revise = Prepare("UPDATE docs SET ocr_rev=@a WHERE id=@b", "ii");
            _dequeue = Prepare("DELETE FROM ocr_pending WHERE vol=@a AND frn=@b", "ti");
            _failSave = Prepare("INSERT OR REPLACE INTO content_failed(vol,frn,size,mtime,tried) VALUES(@a,@b,@c,@d,@e)", "tiiii");
            _failClear = Prepare("DELETE FROM content_failed WHERE vol=@a AND frn=@b", "ti");
            SqliteCommand Prepare(string sql, string signature)
            {
                var cmd = cn.CreateCommand();
                cmd.CommandText = sql;
                for (int i = 0; i < signature.Length; i++)
                    cmd.Parameters.Add("@" + (char)('a' + i), signature[i] switch
                    {
                        't' => SqliteType.Text,
                        'b' => SqliteType.Blob,
                        _ => SqliteType.Integer
                    });
                cmd.Prepare();
                return cmd;
            }
        }

        public void DeleteBatch(SqliteTransaction tx,List<int> ids,int start,int end)
        {
            if(end-start<48){
                for(int i=start;i<end;i++)Delete(tx,ids[i]);
                return;
            }
            // IDs come from the local integer primary key. Keep the original DELETE
            // triggers for shared bodies, posting retirement and the failure ledger.
            var list=new StringBuilder(12*(end-start));
            for(int i=start;i<end;i++){
                if(i!=start)list.Append(',');
                list.Append(ids[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            using var cmd=tx.Connection!.CreateCommand();
            cmd.Transaction=tx;
            string body=_shared!=null?"body_ref":"doc_text";
            cmd.CommandText=$"""
                DELETE FROM ocr_pending WHERE (vol,frn) IN (SELECT vol,frn FROM docs WHERE id IN ({list}));
                DELETE FROM {body} WHERE id IN ({list});
                DELETE FROM docs WHERE id IN ({list});
                """;
            cmd.ExecuteNonQuery();
        }

        public void Delete(SqliteTransaction tx, int id)
        {
            _delete.Transaction = tx;
            _delete.Parameters[0].Value = id;
            _delete.ExecuteNonQuery();
        }

        public void Dequeue(SqliteTransaction tx, string vol, long frn)
        {
            _dequeue.Transaction = tx;
            _dequeue.Parameters[0].Value = vol;
            _dequeue.Parameters[1].Value = frn;
            _dequeue.ExecuteNonQuery();
        }

        public void RecordFailure(SqliteTransaction tx, in Candidate c)
        {
            _failSave.Transaction = tx;
            _failSave.Parameters[0].Value = c.Volume;
            _failSave.Parameters[1].Value = c.Frn;
            _failSave.Parameters[2].Value = c.Size;
            _failSave.Parameters[3].Value = c.Mtime;
            _failSave.Parameters[4].Value = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _failSave.ExecuteNonQuery();
        }

        public void ClearFailure(SqliteTransaction tx, in Candidate c)
        {
            _failClear.Transaction = tx;
            _failClear.Parameters[0].Value = c.Volume;
            _failClear.Parameters[1].Value = c.Frn;
            _failClear.ExecuteNonQuery();
        }

        private void Queue(SqliteTransaction tx, in Candidate c)
        {
            _queue.Transaction = tx;
            _queue.Parameters[0].Value = c.Volume;
            _queue.Parameters[1].Value = c.Frn;
            _queue.Parameters[2].Value = c.Path;
            _queue.ExecuteNonQuery();
        }

        public void RequeueImage(SqliteTransaction tx, in Candidate c)
        {
            _revise.Transaction = tx;
            _revise.Parameters[0].Value = c.OcrRevision;
            _revise.Parameters[1].Value = c.Prior;
            _revise.ExecuteNonQuery();
            Queue(tx, c);
        }

        public long Insert(SqliteTransaction tx, in Candidate c, in Payload data)
        {
            long id = _nextId++;
            int rc = SQLitePCL.raw.sqlite3_bind_int64(_docStmt, 1, id);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_text(_docStmt, 2, c.Volume);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_int64(_docStmt, 3, c.Frn);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_text(_docStmt, 4, c.Ext);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_int64(_docStmt, 5, c.Size);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_int64(_docStmt, 6, c.Mtime);
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_int64(_docStmt, 7, NameKey(c.Name, c.Serial));
            if (rc == 0) rc = SQLitePCL.raw.sqlite3_bind_int(_docStmt, 8, c.OcrRevision);
            if (rc != SQLitePCL.raw.SQLITE_OK) { SQLitePCL.raw.sqlite3_reset(_docStmt); SqliteException.ThrowExceptionForRC(rc, _db); }
            rc = SQLitePCL.raw.sqlite3_step(_docStmt);
            SQLitePCL.raw.sqlite3_reset(_docStmt);
            if (rc != SQLitePCL.raw.SQLITE_DONE) SqliteException.ThrowExceptionForRC(rc, _db);

            if (c.Deferred || data.QueueOcr) Queue(tx, c);
            if (data.Data is not null && _shared != null) _shared.Insert(tx,id,data.Data);
            else if (data.Data is not null)
            {
                _text!.Transaction = tx;
                _text.Parameters[0].Value = id;
                _text.Parameters[1].Value = data.Data;
                _text.ExecuteNonQuery();
            }
            return id;
        }

        public void Dispose()
        {
            _delete.Dispose();
            _docStmt.Dispose();
            _text?.Dispose();
            _shared?.Dispose();
            _queue.Dispose();
            _revise.Dispose();
            _dequeue.Dispose();
            _failSave.Dispose();
            _failClear.Dispose();
        }
    }

    /// <summary>Span-based extension classification for the matching hot loop: no per-node string allocation.</summary>
    private static class ExtLookup
    {
        private static readonly string[] Names;
        private static readonly bool[] Whitelisted;
        private static readonly bool[] Image,OcrContainer;
        private static readonly int[] Groups,Revisions;
        private static readonly int[] Slots;

        static ExtLookup()
        {
            Names = ContentExtractor.Extensions;
            Whitelisted = new bool[Names.Length];
            Image = new bool[Names.Length];
            OcrContainer = new bool[Names.Length];
            Groups = new int[Names.Length];Revisions=new int[Names.Length];
            int size = 1;
            while (size < Names.Length * 2) size <<= 1;
            Slots = new int[size];
            for (int i = 0; i < Names.Length; i++)
            {
                string ext = Names[i];
                Groups[i] = RebuildWorkEstimate.Group(ext);Revisions[i]=ContentFormats.OcrRevisionFor(ext,true);
                Whitelisted[i] = ContentFormats.DefaultIndexExts.Contains(ext);
                Image[i] = ContentFormats.ImageExts.Contains(ext);
                OcrContainer[i] = ext=="pdf" || ContentFormats.OcrOfficeContainer(ext);
                int slot = (int)(Hash(ext) & (uint)(size - 1));
                while (Slots[slot] != 0) slot = (slot + 1) & (size - 1);
                Slots[slot] = i + 1;
            }
        }

        private static uint Hash(ReadOnlySpan<char> text)
        {
            uint hash = 2166136261u;
            foreach (char raw in text)
            {
                char c = raw is >= 'A' and <= 'Z' ? (char)(raw + 32) : raw;
                hash = (hash ^ c) * 16777619u;
            }
            return hash;
        }

        private static bool SameIgnoreCase(string name, ReadOnlySpan<char> ext)
        {
            for (int i = 0; i < name.Length; i++)
            {
                char a = name[i], b = ext[i];
                if (a is >= 'A' and <= 'Z') a = (char)(a + 32);
                if (b is >= 'A' and <= 'Z') b = (char)(b + 32);
                if (a != b) return false;
            }
            return true;
        }

        public static int Revision(ReadOnlySpan<char> ext,bool ocr)
        {
            if(!ocr)return 0;
            int i=FindEntry(ext);
            return i<0?ContentFormats.OcrRevisionFor(ext,true):Revisions[i];
        }

        public static bool Accept(ReadOnlySpan<char> ext,TypePolicy policy,out int group,out bool ocrContainer)
        {
            int i=FindEntry(ext);
            group=i<0?-1:Groups[i];
            ocrContainer=policy.Ocr&&i>=0&&OcrContainer[i];
            return i>=0&&policy.Chooses(Names[i],Whitelisted[i])&&(policy.Ocr||!Image[i]);
        }
        public static string? Find(ReadOnlySpan<char> ext)
        {
            int i=FindEntry(ext);
            return i<0?null:Names[i];
        }
        private static int FindEntry(ReadOnlySpan<char> ext)
        {
            if(ext.Length==0)return -1;
            int mask = Slots.Length - 1;
            int slot = (int)(Hash(ext) & (uint)mask);
            while (true)
            {
                int entry = Slots[slot];
                if(entry==0)return -1;
                string name=Names[entry-1];
                if(name.Length==ext.Length&&SameIgnoreCase(name,ext))return entry-1;
                slot = (slot + 1) & mask;
            }
        }
    }

    private readonly object _ocrAdmission = new();

    private void StartBackgroundOcr(IndexEngine index, ExitWorkRegistry.WorkLease? parent = null)
    {
        ExitWorkRegistry.WorkLease? tracked;
        CancellationTokenSource ocrCts;
        lock (_ocrAdmission)
        {
            if (OcrBusy||TypeScopePending) return;
            tracked = ExitWork?.TryStart(WorkKind.Ocr, _lifetime.Token, parent);
            if (ExitWork != null && tracked == null) return;
            ocrCts = new CancellationTokenSource();
            _ocrCts = ocrCts;
            Volatile.Write(ref _ocrRunning, 1);
        }
        InvalidateQueries();
        _ = Task.Run(() =>
        {
            using var admitted = tracked;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(tracked?.Token ?? _lifetime.Token, ocrCts.Token);
            var token = linked.Token;
            bool acquired = false;
            try
            {
                _writeGate.Wait(token);
                acquired = true;
                var ocrWatch = Stopwatch.StartNew();
                BeginContentProgress(OcrStage,PendingOcr,PendingOcr*.045+1);
                ProcessOcrQueue(index,token,CurrentTypePolicy);
                Log.Current.Info($"Background OCR recognition finished in {ocrWatch.ElapsedMilliseconds:N0} ms.");
                using (var publication = Open())
                {
                    BeginPositionProgress(publication,PendingOcr);
                    PublishPostingsWhenDirty(publication,index,token,final:PendingOcr==0);
                }
                Log.Current.Info($"Background OCR and publication finished in {ocrWatch.ElapsedMilliseconds:N0} ms.");
                if (ExitWork?.FinishCurrent == true && PendingOcr > 0)
                    tracked?.Fail(L10n.T("还有未完成的 OCR 识别。", "Some queued OCR work has not finished."));
            }
            catch (OperationCanceledException)
            {
                SetStatus(L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained."));
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                SetStatus(L10n.T("索引已停止，已保存的进度已保留。", "Indexing stopped; saved progress is retained."));
            }
            catch (Exception ex)
            {
                var cause=ex is AggregateException ag && ag.Flatten().InnerExceptions.OfType<IndexMemoryPressureException>().FirstOrDefault() is {} memory
                    ? memory : ex.GetBaseException();
                _storageNotice = StorageFailure(cause);
                tracked?.Fail(_storageNotice ?? cause.Message);
                Log.Current.Warn($"Background OCR interrupted with {PendingOcr} pending: {ex}");
                SetStatus(_storageNotice ?? L10n.T("后台文字识别已中断：", "Background OCR interrupted: ") + ex.Message);
            }
            finally
            {
                if (acquired)
                {
                    if (DbExists()) RefreshCounters();
                    EndContentProgress();
                }
                lock (_ocrAdmission)
                {
                    if (ReferenceEquals(_ocrCts, ocrCts)) _ocrCts = null;
                    ocrCts.Dispose();
                    Volatile.Write(ref _ocrRunning, 0);
                }
                Details.ClearActive();
                if (PendingTotal == 0) Details.ClearPending();
                Details.InvalidateFailedCache();
                ClearStoppingIfIdle();
                if (acquired) _writeGate.Release();
                NotifyChanged();
            }
        });
    }

    private void PopulatePendingDetails(SqliteConnection cn, IndexEngine index, IEnumerable<Plan> plans, TypePolicy scope, bool ocr, bool includeUnextracted)
    {
        const int cap = 5000;
        var items = new List<(string Path, string Name, string Ext, long Size, IndexingOcrKind Ocr)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (includeUnextracted)
        {
            foreach (var plan in plans)
            {
                if (items.Count >= cap) break;
                var vol = plan.Volume;
                HashSet<(long Frn, long Mtime, long Size)>? knownMissing = null;
                if (plan.CheckCandidates)
                {
                    var cache = MissingCacheFor(vol);
                    lock (_confirmedMissingGate)
                        if (cache.Count > 0) knownMissing = new HashSet<(long, long, long)>(cache);
                }
                lock (vol)
                {
                    if (!plan.IsStable(index)) continue;
                    for (int i = 0; i < plan.Count && items.Count < cap; i++)
                    {
                        if (!plan.Work[i]) continue;
                        var node = plan.Nodes[i];
                        if (knownMissing != null && knownMissing.Contains((node.Frn, node.Modified, node.Size))) continue;
                        string path = vol.GetPath(i);
                        if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                        string name = plan.Names[i];
                        string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                        items.Add((path, name, ext, node.Size, IndexingDetailTracker.ClassifyOcr(ext, node.Size, ocr)));
                    }
                }
            }
        }

        if (ocr && items.Count < cap)
        {
            try
            {
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "SELECT p.vol, p.frn, p.path, d.ext, d.size FROM ocr_pending p " +
                    "LEFT JOIN docs d ON d.vol=p.vol AND d.frn=p.frn " +
                    "WHERE (d.id IS NULL OR d.ext IN (" + scope.SqlExtensions + ")) " +
                    $"ORDER BY p.retry_after, p.vol, p.frn LIMIT {cap - items.Count}";
                using var rd = cmd.ExecuteReader();
                while (rd.Read() && items.Count < cap)
                {
                    string volStr = rd.GetString(0);
                    long frn = rd.GetInt64(1);
                    string path = rd.IsDBNull(2) ? "" : rd.GetString(2);
                    string ext = rd.IsDBNull(3) ? "" : rd.GetString(3);
                    long size = rd.IsDBNull(4) ? 0 : rd.GetInt64(4);
                    string name = "";
                    if (volStr.Length > 0 && index.GetVolume(volStr[0]) is { } vol)
                    {
                        lock (vol)
                        {
                            if (vol.TryGetIndex(frn, out int idx) && (uint)idx < (uint)vol.Count)
                            {
                                path = vol.GetPath(idx);
                                name = vol.GetName(idx);
                                if (size <= 0) size = vol.Nodes[idx].Size;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                    if (size <= 0) size = TryFileLength(path);
                    if (string.IsNullOrEmpty(name)) name = Path.GetFileName(path);
                    if (string.IsNullOrEmpty(ext)) ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                    items.Add((path, name, ext, size, IndexingDetailTracker.ClassifyOcr(ext, size, true)));
                }
            }
            catch { }
        }

        Details.SetPendingItems(items);
    }

    private void RequeueLargeImagesIfUpgraded(SqliteConnection cn, IndexEngine index, TypePolicy scope)
    {
        if (!scope.Ocr) return;
        const string marker = "large_img_v1";
        if (string.Equals(Scalar(cn, "SELECT stamp FROM sync_state WHERE id=3") as string, marker, StringComparison.Ordinal))
            return;
        var candidates = new List<(long DocId, string Vol, long Frn, string Ext, long Size)>();
        using (var query = cn.CreateCommand())
        {
            query.CommandText = "SELECT f.doc, d.vol, d.frn, d.ext, d.size FROM ocr_failed f INNER JOIN docs d ON d.id=f.doc WHERE f.issue=3";
            using var rd = query.ExecuteReader();
            while (rd.Read())
            {
                string ext = rd.GetString(3);
                long size = rd.GetInt64(4);
                if (!ContentFormats.ImageExts.Contains(ext) || size > ContentFormats.MaxImageBytes) continue;
                candidates.Add((rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), ext, size));
            }
        }
        using var tx = cn.BeginTransaction();
        int requeued = 0;
        if (candidates.Count > 0)
        {
            using var del = cn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM ocr_failed WHERE doc=@d";
            var pDoc = del.Parameters.Add("@d", SqliteType.Integer);
            using var ins = cn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO ocr_pending(vol,frn,path,retry_after) VALUES(@v,@f,@p,0)";
            var pVol = ins.Parameters.Add("@v", SqliteType.Text);
            var pFrn = ins.Parameters.Add("@f", SqliteType.Integer);
            var pPath = ins.Parameters.Add("@p", SqliteType.Text);
            foreach (var item in candidates)
            {
                string path = "";
                if (item.Vol.Length > 0 && index.GetVolume(item.Vol[0]) is { } vol)
                {
                    lock (vol)
                    {
                        if (vol.TryGetIndex(item.Frn, out int idx) && (uint)idx < (uint)vol.Count)
                            path = vol.GetPath(idx);
                    }
                }
                if (string.IsNullOrEmpty(path)) continue;
                pDoc.Value = item.DocId;
                del.ExecuteNonQuery();
                pVol.Value = item.Vol;
                pFrn.Value = item.Frn;
                pPath.Value = path;
                ins.ExecuteNonQuery();
                requeued++;
            }
        }
        using (var mark = cn.CreateCommand())
        {
            mark.Transaction = tx;
            mark.CommandText = "INSERT OR REPLACE INTO sync_state(id,stamp) VALUES(3,@s)";
            mark.Parameters.AddWithValue("@s", marker);
            mark.ExecuteNonQuery();
        }
        tx.Commit();
        if (requeued > 0)
        {
            RefreshCounters(cn);
            PopulatePendingDetails(cn, index, Array.Empty<Plan>(), scope, ocr: true, includeUnextracted: false);
            Log.Current.Info($"Requeued {requeued:N0} large image(s) for lossless scaled/tiled OCR.");
        }
    }

    private static long TryFileLength(string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static void ReadOcrCoverage(SqliteConnection cn, TypePolicy scope, ContentSyncReport report)
    {
        if (!scope.Ocr) return;
        using var command = cn.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FILTER(WHERE f.issue IN (1,3)),COUNT(*) FILTER(WHERE f.issue=2)" +
            " FROM ocr_failed f INNER JOIN docs d ON d.id=f.doc WHERE d.ext IN (" + scope.SqlExtensions + ")";
        using var rows = command.ExecuteReader();
        if (rows.Read()) { report.InvalidOcr = rows.GetInt64(0); report.OcrMetadata = rows.GetInt64(1); }
    }

    private static void SaveOcrIssue(SqliteConnection cn, SqliteTransaction tx, long doc, QueuedOcrIssue issue, long when)
    {
        using var save = cn.CreateCommand();
        save.Transaction = tx;
        save.CommandText = """
            INSERT INTO ocr_failed(doc,issue,attempts,last_try) VALUES(@doc,@issue,1,@time)
            ON CONFLICT(doc) DO UPDATE SET issue=excluded.issue, attempts=ocr_failed.attempts+1, last_try=excluded.last_try
            """;
        save.Parameters.AddWithValue("@doc", doc);
        save.Parameters.AddWithValue("@issue", (int)issue);
        save.Parameters.AddWithValue("@time", when);
        save.ExecuteNonQuery();
    }

    internal Func<string, string, CancellationToken, QueuedOcrResult>? OcrForValidation { get; set; }

    private readonly record struct OcrRow(string Vol, long Frn, int Id, long Size, long Mtime);
    private readonly record struct OcrInput(OcrRow Row, string Path, string Name, string Ext, uint Serial, bool Supported, bool MissingOnDisk = false)
    {
        internal bool Heavy => !MissingOnDisk && (Row.Size >= 8 * 1024 * 1024 || Ext is "pdf" or "tiff" or "tif" || ContentFormats.OcrOfficeContainer(Ext));
    }

    private OcrInput ResolveOcrInput(IndexEngine index, OcrRow row)
    {
        string path = "", name = "";
        uint serial = 0;
        if (row.Id != 0 && index.GetVolume(row.Vol[0]) is { } vol)
        {
            lock (vol)
            {
                if (vol.TryGetIndex(row.Frn, out int i) && (uint)i < (uint)vol.Count)
                {
                    var node = vol.Nodes[i];
                    if (node.Frn == row.Frn && node.Size == row.Size && node.Modified == row.Mtime &&
                        !node.IsOffline && !node.IsEncrypted && !node.IsCloudPlaceholder &&
                        (node.Flags & NodeFlags.IsSymlink) == 0)
                    {
                        serial = vol.Serial;
                        path = vol.GetPath(i);
                        name = vol.GetName(i);
                    }
                }
            }
        }
        string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        bool isOcr = ext == "pdf" || ContentFormats.OcrOfficeContainer(ext) || ContentFormats.ImageExts.Contains(ext);
        bool missing = OcrForValidation == null && row.Id != 0 && path.Length > 0 && ConfirmMissing(path);
        return new(row, path, name, ext, serial, isOcr, missing);
    }

    internal int? OcrLaneLimitForValidation { get; set; }

    private void ProcessOcrQueue(IndexEngine index,CancellationToken ct,TypePolicy scope,bool required=false,bool catchUp=false)
    {
        string stage=catchUp?L10n.T("补建已有文件（OCR）","Existing files (OCR)"):OcrStage;
        IndexDiskSpace.Require(_dbPath);
        using var cn = Open();
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(cn.Handle));
        BeforeContentWrite(cn, ct);
        EnsureOcrLedger(cn);
        if (required) Exec(cn, "PRAGMA synchronous=FULL");
        long nextId = 1 + Convert.ToInt64(Scalar(cn, "SELECT seq FROM sqlite_sequence WHERE name='docs'"));
        using var writer = new PostingWriter(cn, nextId);
        int completed = 0, empty = 0, retry = 0, invalid = 0, metadata = 0, stale = 0, workerFailures = 0;
        long eligibleAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rasterMemo=new ContentFormats.RasterMemo();
        long nextNotification=0;
        long firstPending=PendingOcr;
        var observed=new ObservedStageRate();
        long ocrStart=ActiveContentTicks;
        const double coldItemSeconds=.045;
        UpdateContentProgress(stage,0,firstPending,firstPending*coldItemSeconds+1,
            firstPending*coldItemSeconds+1,true,firstPending,0);
        SetStatus(stage);
        bool FinishQueue() => required || ExitWork?.FinishCurrent == true;
        bool ContinueNormally() => !IsBusy&&!TypeScopePending&&(!BlockNewUpdates||ExitWork!=null);
        while ((FinishQueue() || ContinueNormally()) && OcrEnabled)
        {
            YieldIfBusy(ct);
            int windowSize=RebuildFlow.Current.Ocr*32;
            var rows = new List<OcrRow>(windowSize);
            using (var select = cn.CreateCommand())
            {
                select.CommandText = "SELECT p.vol,p.frn,d.id,d.size,d.mtime FROM ocr_pending p " +
                    "LEFT JOIN docs d ON d.vol=p.vol AND d.frn=p.frn " +
                    "WHERE (d.id IS NULL OR d.ext IN (" + scope.SqlExtensions + ")) " +
                    "AND p.retry_after <= @now ORDER BY p.retry_after,p.vol,p.frn LIMIT @window";
                select.Parameters.AddWithValue("@window",windowSize);
                select.Parameters.AddWithValue("@now", eligibleAt);
                using var rd = select.ExecuteReader();
                while (rd.Read()) rows.Add(new(rd.GetString(0), rd.GetInt64(1), rd.IsDBNull(2) ? 0 : rd.GetInt32(2),
                    rd.IsDBNull(3) ? 0 : rd.GetInt64(3), rd.IsDBNull(4) ? 0 : rd.GetInt64(4)));
            }
            if (rows.Count == 0) break;
            var work = rows.Select(row => ResolveOcrInput(index, row)).ToArray();
            bool Admitted() => (FinishQueue() || ContinueNormally()) && OcrEnabled;
            int Window() => OcrLaneLimitForValidation ?? RebuildFlow.Current.Ocr;
            bool Pair(OcrInput a, OcrInput b)
            {
                if(!a.Heavy&&!b.Heavy)return true;
                var free=IndexMemoryPressure.Read().Free;
                // WinRT decodes at most one page plus one prefetched page per document.
                // Large Office archives can simultaneously hold a much larger unpacked working set.
                long overhead=Math.Min(640*RebuildFlow.MiB,2*(a.Row.Size+b.Row.Size));
                if(a.Heavy&&b.Heavy)
                    return free>=(ContentFormats.OcrOfficeContainer(a.Ext)||ContentFormats.OcrOfficeContainer(b.Ext)
                        ?3500:1856)*RebuildFlow.MiB+overhead;
                return free>=1152*RebuildFlow.MiB+overhead;
            }
            QueuedOcrResult Extract(OcrInput input, CancellationToken token)
            {
                YieldIfBusy(token);
                RebuildFlow.Current.Pace(token);
                long displaySize = input.Row.Size > 0 ? input.Row.Size : TryFileLength(input.Path);
                var ocrKind = IndexingDetailTracker.ClassifyOcr(input.Ext, displaySize, true);
                if (!input.MissingOnDisk && input.Path.Length > 0)
                    Details.BeginItem(input.Path, input.Name, input.Ext, displaySize, ocrKind);
                QueuedOcrResult res = default;
                try
                {
                    res = input.Row.Id == 0 || input.MissingOnDisk ? default :
                        !input.Supported ? new(null, QueuedOcrIssue.Retry) :
                        OcrForValidation is { } fixture ? fixture(input.Path, input.Ext, token) :
                        ContentFormats.ExtractQueuedForIndex(input.Path, input.Ext, token, SetStatus, rasterMemo);
                    return res;
                }
                finally
                {
                    // Release immediately when this worker finishes recognition so Tab 1 stays strictly
                    // locked to live concurrent workers (never piling up behind a slow head-of-line image).
                    if (!input.MissingOnDisk && input.Path.Length > 0)
                        Details.CompleteItem(input.Path, input.Name, input.Ext, displaySize, ocrKind,
                            succeeded: res.Issue == QueuedOcrIssue.None);
                }
            }
            void WriteSingle(OcrInput input, QueuedOcrResult extracted)
            {
                var (row, path, name, ext, serial, isOcr, missingOnDisk) = input;
                long displaySize = row.Size > 0 ? row.Size : TryFileLength(path);
                var ocrKind = IndexingDetailTracker.ClassifyOcr(ext, displaySize, true);
                ct.ThrowIfCancellationRequested();
                if (missingOnDisk)
                {
                    BeforeContentWrite(cn, ct);
                    using (var tx = cn.BeginTransaction())
                    {
                        writer.Delete(tx, row.Id);
                        tx.Commit();
                    }
                    Interlocked.Decrement(ref _lastIndexedDocs);
                    Interlocked.Decrement(ref _pendingOcr);
                    stale++;
                    Details.CompleteItem(path, name, ext, displaySize, ocrKind, succeeded: false);
                    Progress();
                    return;
                }
                QueuedOcrResult result = ContentFormats.RecheckOcrSource(path, extracted);
                if (result.Issue == QueuedOcrIssue.Engine)
                {
                    Details.CompleteItem(path, name, ext, displaySize, ocrKind, succeeded: false);
                    throw new OcrEngineUnavailableException();
                }
                workerFailures = result.Issue == QueuedOcrIssue.Worker ? workerFailures + 1 :
                    isOcr ? 0 : workerFailures;

                BeforeContentWrite(cn, ct);
                using var tx2 = cn.BeginTransaction();
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (result.Issue is QueuedOcrIssue.Retry or QueuedOcrIssue.Worker)
                {
                    SaveOcrIssue(cn, tx2, row.Id, result.Issue, now);
                    using var schedule = cn.CreateCommand();
                    schedule.Transaction = tx2;
                    schedule.CommandText = "UPDATE ocr_pending SET retry_after=@time WHERE vol=@vol AND frn=@frn";
                    schedule.Parameters.AddWithValue("@time", now + 600);
                    schedule.Parameters.AddWithValue("@vol", row.Vol);
                    schedule.Parameters.AddWithValue("@frn", row.Frn);
                    schedule.ExecuteNonQuery();
                    tx2.Commit();
                    retry++;
                    if (result.Issue == QueuedOcrIssue.Worker && workerFailures % 3 == 0)
                    {
                        ContentFormats.ReleaseIdleOcr();
                        int seconds = 1 << Math.Min(4, workerFailures / 3 - 1);
                        Log.Current.Warn($"OCR worker failed {workerFailures} times in a row; retry rows retained, continuing in {seconds}s.");
                        SetStatus(L10n.T($"识别进程暂时无响应，{seconds} 秒后继续处理其他文件。",
                            $"OCR worker unresponsive; continuing with other files in {seconds}s."));
                        for (int tick = 0; tick < seconds * 5 && Admitted(); tick++)
                        {
                            if (ct.WaitHandle.WaitOne(200)) ct.ThrowIfCancellationRequested();
                            IndexDiskSpace.CheckPauseSignal();
                        }
                    }
                }
                else
                {
                    long docId = row.Id;
                    if (!string.IsNullOrEmpty(result.Text))
                    {
                        writer.Delete(tx2, row.Id);
                        docId = writer.Insert(tx2, new(row.Vol, row.Frn, 0, ext, row.Size, row.Mtime, name, path, false, serial, ContentFormats.OcrRevisionFor(ext, true)),
                            new(Compress(result.Text), string.Empty, string.Empty));
                        if (result.Issue == QueuedOcrIssue.None) completed++;
                    }
                    else
                    {
                        writer.Dequeue(tx2, row.Vol, row.Frn);
                        if (docId == 0) stale++;
                        else if (result.Issue == QueuedOcrIssue.None) empty++;
                    }
                    if (result.Issue != QueuedOcrIssue.None)
                    {
                        SaveOcrIssue(cn, tx2, docId, result.Issue, now);
                        if (result.Issue == QueuedOcrIssue.Metadata) metadata++;
                        else invalid++;
                    }
                    else if (docId != 0 && string.IsNullOrEmpty(result.Text))
                    {
                        using var clear = cn.CreateCommand();
                        clear.Transaction = tx2;
                        clear.CommandText = "DELETE FROM ocr_failed WHERE doc=@doc";
                        clear.Parameters.AddWithValue("@doc", docId);
                        clear.ExecuteNonQuery();
                    }
                    tx2.Commit();
                    MaybePublishPostings(cn,index,ct);
                    Interlocked.Decrement(ref _pendingOcr);
                }
                Details.CompleteItem(path, name, ext, displaySize, ocrKind,
                    succeeded: result.Issue == QueuedOcrIssue.None);
                if (result.Issue is QueuedOcrIssue.Retry or QueuedOcrIssue.Worker)
                    Details.AppendPendingItem(path, name, ext, displaySize, ocrKind);
                Progress();
            }
            void Progress(){
                long remaining=PendingOcr;
                long consumed=(long)completed+empty+retry+invalid+metadata+stale;
                // Ignore initialization cost of the first successful worker request.
                if(consumed==1)ocrStart=ActiveContentTicks;
                else observed.Observe(consumed-1,(ActiveContentTicks-ocrStart)/(double)Stopwatch.Frequency);
                long currentPassRemaining=Math.Max(0,remaining-retry);
                double estimate=observed.Remaining(currentPassRemaining,currentPassRemaining*coldItemSeconds);
                UpdateContentProgress(stage,consumed,firstPending,estimate,estimate,
                    !observed.HasObservation,remaining,observed.ItemsPerSecond);
                if(remaining==0||consumed==1||Environment.TickCount64>=nextNotification){
                    nextNotification=Environment.TickCount64+150;
                    SetStatus(L10n.T($"文字识别 {consumed:N0}/{firstPending:N0}", $"OCR {consumed:N0}/{firstPending:N0}"));
                    NotifyChanged();
                }
            }
            // Coalesce completed short image jobs and terminal non-text/invalid/metadata/missing outcomes.
            var ready=new List<(OcrInput Input,QueuedOcrResult Result)>(64);
            long started=0;
            void FlushReady(){
                if(ready.Count==0)return;
                if(ready.Count==1){
                    WriteSingle(ready[0].Input,ready[0].Result);
                    ready.Clear();
                    return;
                }
                BeforeContentWrite(cn,ct);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                int batchCompleted=0, batchEmpty=0, batchInvalid=0, batchMetadata=0, batchStale=0, batchDeleted=0;
                bool insertedText=false;
                var fallback=new List<(OcrInput Input,QueuedOcrResult Result)>();
                using(var group=cn.BeginTransaction()){
                    foreach(var (input,rawResult) in ready){
                        ct.ThrowIfCancellationRequested();
                        if(input.MissingOnDisk){
                            writer.Delete(group,input.Row.Id);
                            batchDeleted++;batchStale++;
                            continue;
                        }
                        var result = ContentFormats.RecheckOcrSource(input.Path, rawResult);
                        if(result.Issue is QueuedOcrIssue.Engine or QueuedOcrIssue.Retry or QueuedOcrIssue.Worker){
                            fallback.Add((input, result));
                            continue;
                        }
                        var (row,path,name,ext,serial,_,_)=input;
                        long docId=row.Id;
                        if(!string.IsNullOrEmpty(result.Text)){
                            writer.Delete(group,row.Id);
                            docId=writer.Insert(group,new(row.Vol,row.Frn,0,ext,row.Size,row.Mtime,name,path,false,serial,ContentFormats.OcrRevisionFor(ext,true)),
                                new(Compress(result.Text),string.Empty,string.Empty));
                            insertedText=true;
                            if(result.Issue==QueuedOcrIssue.None)batchCompleted++;
                        }else{
                            writer.Dequeue(group,row.Vol,row.Frn);
                            if(docId==0)batchStale++;
                            else if(result.Issue==QueuedOcrIssue.None)batchEmpty++;
                        }
                        if(result.Issue!=QueuedOcrIssue.None){
                            SaveOcrIssue(cn,group,docId,result.Issue,now);
                            if(result.Issue==QueuedOcrIssue.Metadata)batchMetadata++;
                            else batchInvalid++;
                        }else if(docId!=0 && string.IsNullOrEmpty(result.Text)){
                            using var clear=cn.CreateCommand();
                            clear.Transaction=group;
                            clear.CommandText="DELETE FROM ocr_failed WHERE doc=@doc";
                            clear.Parameters.AddWithValue("@doc",docId);
                            clear.ExecuteNonQuery();
                        }
                    }
                    group.Commit();
                }
                int handled = ready.Count - fallback.Count;
                if(handled>0){
                    completed+=batchCompleted;empty+=batchEmpty;invalid+=batchInvalid;metadata+=batchMetadata;stale+=batchStale;
                    if(batchCompleted>0||batchEmpty>0||batchInvalid>0||batchMetadata>0)workerFailures=0;
                    if(batchDeleted>0)Interlocked.Add(ref _lastIndexedDocs,-batchDeleted);
                    Interlocked.Add(ref _pendingOcr,-handled);
                    if(insertedText)MaybePublishPostings(cn,index,ct);
                    Progress();
                }
                ready.Clear();
                foreach(var f in fallback)WriteSingle(f.Input,f.Result);
            }
            void Commit(OcrInput input,QueuedOcrResult result){
                bool batchable = input.MissingOnDisk ||
                    (!input.Heavy && input.Row.Id!=0 && result.Issue is QueuedOcrIssue.None or QueuedOcrIssue.Invalid or QueuedOcrIssue.Metadata or QueuedOcrIssue.SizeLimit &&
                     (result.Text is null || result.Text.Length <= 32768));
                if(firstPending<8||PendingOcr==firstPending||!batchable){
                    FlushReady();WriteSingle(input,result);return;
                }
                if(ready.Count==0)started=Environment.TickCount64;
                ready.Add((input,result));
                int maxBatch = result.Text is { Length: > 0 } ? Math.Min(16, RebuildFlow.Current.Parsers * 2) : 64;
                if(ready.Count>=maxBatch||Environment.TickCount64-started>=120)FlushReady();
            }
            if (!OrderedOcrWindow.Drain(work, Window, Pair, Admitted, Extract, Commit, ct)) return;
            FlushReady();
        }
        Log.Current.Info($"OCR totals: extracted={completed}, noText={empty}, retry={retry}, invalid={invalid}, metadata={metadata}, stale={stale}, remaining={PendingOcr}.");
        RefreshCounters();
    }

}
