using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    internal const long WalSoftBytes = 64L * 1024 * 1024;
    internal const long WalHardBytes = 256L * 1024 * 1024;
    internal const long DatabaseBudgetBytes = 14_500_000_000L;
    internal const long TotalIndexBudgetBytes = 15_000_000_000L;
    internal long DatabaseLimitBytes { get; init; } = DatabaseBudgetBytes;
    private long EffectiveDatabaseLimit => DatabaseLimitBytes;
    private long _lastWalCheck;

    private static string IndexBudgetNotice => L10n.T(
        "文字索引已暂停：达到容量预算。已保存的内容仍可搜索；请缩小索引范围或调整所选目录后更新。",
        "Text indexing paused: the size limit was reached. Saved contents are still searchable. Reduce the indexing scope or adjust its folders before trying again.");

    private static string IndexWriteFullNotice => L10n.T(
        "文字索引已暂停：容量预算已用尽或磁盘空间不足。已保存的内容仍可搜索。",
        "Text indexing paused: the index size limit or available disk space was reached. Saved contents are still searchable.");

    private static long PhysicalLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    private void ApplyDatabaseBudget(SqliteConnection cn, long pageSize)
    {
        long maximum = EffectiveDatabaseLimit;
        long pages = maximum / pageSize;
        if (pages < 1 || Convert.ToInt64(Scalar(cn, $"PRAGMA max_page_count={pages}")) > pages ||
            PhysicalLength(_dbPath) > maximum)
            throw new IOException(IndexBudgetNotice);
    }

    private string? StorageFailure(Exception ex) => ex switch
    {
        SqliteException { SqliteErrorCode: 13 } => IndexWriteFullNotice,
        IOException => ex.Message,
        _ => null
    };
    private int _openingSavedIndex;
    private Task? _startupWarmup;
    private volatile string? _storageNotice;

    internal bool OpeningSavedIndex => Volatile.Read(ref _openingSavedIndex) != 0;
    internal string? StorageNotice => _storageNotice;

    internal Task WaitForStartupAsync(CancellationToken token) =>
        _startupWarmup?.WaitAsync(token) ?? Task.CompletedTask;

    internal void StartExistingIndexWarmup(Log log)
    {
        if (Interlocked.CompareExchange(ref _openingSavedIndex, 2, 1) != 1) return;
        var tracked = ExitWork?.TryStart(WorkKind.OpeningIndex, _lifetime.Token);
        if (ExitWork != null && tracked == null)
        {
            Volatile.Write(ref _openingSavedIndex, 0);
            return;
        }
        _startupWarmup = Task.Run(() =>
        {
            using var admitted = tracked;
            var token = tracked?.Token ?? _lifetime.Token;
            bool acquired = false;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!DbExists()) return;
                _writeGate.Wait(token);
                acquired = true;
                using var cn = Open(reader: true);
                using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(cn.Handle));
                RefreshCounters(cn);
                token.ThrowIfCancellationRequested();
                if (PhysicalLength(_dbPath) + CheckpointGrowth(cn) > EffectiveDatabaseLimit)
                {
                    _storageNotice = IndexBudgetNotice;
                    log.Warn("Saved text index exceeds the size limit. Searches remain available; no checkpoint was attempted.");
                    return;
                }
                if (WalLength() >= WalSoftBytes)
                {
                    IndexDiskSpace.Require(_dbPath, CheckpointGrowth(cn));
                    if (!TryTruncateWal(cn, token))
                        log.Info("Text index WAL is still in use; startup left it intact.");
                }
                _storageNotice = null;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _storageNotice = ex is IOException ? ex.Message : L10n.T(
                    "已打开主窗口；文字索引暂不可用。请检查数据目录或磁盘空间后重试。",
                    "The main window is ready; the text index is temporarily unavailable. Check its data folder or free space and try again.");
                tracked?.Fail(ex.Message);
                log.Warn("Could not finish opening the saved text index: " + ex.Message);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally
            {
                if (acquired) _writeGate.Release();
                Volatile.Write(ref _openingSavedIndex, 0);
                log.Info($"Text index startup worker finished ({watch.ElapsedMilliseconds:N0} ms).");
                NotifyChanged();
            }
        });
    }

    private long WalLength()
    {
        try { return new FileInfo(_dbPath + "-wal").Length; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private long CheckpointGrowth(SqliteConnection cn)
    {
        long pages = Convert.ToInt64(Scalar(cn, "PRAGMA page_count"));
        long pageSize = Convert.ToInt64(Scalar(cn, "PRAGMA page_size"));
        return Math.Max(0, checked(pages * pageSize) - new FileInfo(_dbPath).Length);
    }

    private bool TryTruncateWal(SqliteConnection cn, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            Exec(cn, "PRAGMA busy_timeout=650");
            using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 1;
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var results = cmd.ExecuteReader();
            return results.Read() && results.GetInt32(0) == 0;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return false;
        }
        finally { Exec(cn, "PRAGMA busy_timeout=5000"); }
    }

    private long _checkedBudgetTick;
    private void CheckProfileBudget()
    {
        long now=Environment.TickCount64;
        if(now-Volatile.Read(ref _checkedBudgetTick)<900)return;
        string folder=Path.GetDirectoryName(Path.GetFullPath(_dbPath))!;
        bool activeProfile=string.Equals(Path.GetFullPath(_dbPath),Paths.ContentIndexFile,StringComparison.OrdinalIgnoreCase);
        if(!activeProfile){Volatile.Write(ref _checkedBudgetTick,now);return;}
        long db=0,generations=0,scratch=0;
        foreach(var f in new DirectoryInfo(folder).EnumerateFiles())
        {
            if((f.Attributes & FileAttributes.ReparsePoint)!=0)continue;
            try{db+=f.Length;}catch(FileNotFoundException){}
        }
        long Size(string path)
        {
            if(!Directory.Exists(path))return 0;
            var opt=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint};
            long size=0;
            foreach(var f in new DirectoryInfo(path).EnumerateFiles("*",opt))try{size+=f.Length;}catch(FileNotFoundException){}
            return size;
        }
        generations=Size(PostingsRoot);
        scratch=Size(Path.Combine(folder,"cache-tmp"));
        if(File.Exists(Path.Combine(folder,"pause-index.flag")))throw new IOException(L10n.T("索引已暂停，未完成：数据目录存在 pause-index.flag。","Index paused, not complete: remove pause-index.flag from the data folder to resume."));
        var total=db+generations+scratch;
        if(total>=TotalIndexBudgetBytes-384_000_000L)
            throw new IOException(L10n.T($"索引已暂停，未完成：文件和数据库 {db:N0} 字节，词位 {generations:N0} 字节，临时 {scratch:N0} 字节。已为未提交写入预留空间。",$"Index paused, not complete: database and other profile files {db:N0} bytes, positions {generations:N0}, temporary {scratch:N0}; space is reserved for pending writes."));
        if(IndexDiskSpace.Available(_dbPath) is long free && free<4_000_000_000L)
            throw new IOException(L10n.T("索引已暂停，未完成：数据盘剩余空间不足 4 GB。","Index paused, not complete: the data volume has less than 4 GB free."));
        Volatile.Write(ref _checkedBudgetTick,now);
    }

    private void BeforeContentWrite(SqliteConnection cn, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckProfileBudget();
        IndexDiskSpace.Require(_dbPath, 16L * 1024 * 1024);
        long bytes = WalLength();
        if (bytes >= WalHardBytes &&
            PhysicalLength(_dbPath) + bytes + PhysicalLength(_dbPath + "-shm") >= TotalIndexBudgetBytes)
        {
            IndexDiskSpace.Require(_dbPath, CheckpointGrowth(cn));
            if (TryTruncateWal(cn, token)) return;
            throw new IOException(IndexBudgetNotice);
        }
        if (bytes < WalSoftBytes) return;
        if (bytes < WalHardBytes)
        {
            if (Environment.TickCount64 - _lastWalCheck < 2000) return;
            _lastWalCheck = Environment.TickCount64;
            Exec(cn, "PRAGMA wal_checkpoint(PASSIVE)");
            return;
        }

        // Auto-checkpoint cannot recycle pages pinned by a reader.
        IndexDiskSpace.Require(_dbPath, CheckpointGrowth(cn));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (TryTruncateWal(cn, token)) return;
            if (attempt == 0 && token.WaitHandle.WaitOne(250)) token.ThrowIfCancellationRequested();
        }
        throw new IOException(L10n.T(
            "文字索引已暂停：其它查询仍占用索引，日志无法回收。等待查询结束后再更新，不会删除已保存内容。",
            "Text indexing paused: another search is holding the index log open. Update again after it finishes. Saved contents are intact."));
    }

    private void FinishOptionalWalMaintenance(SqliteConnection cn, CancellationToken token)
    {
        if (WalLength() < WalSoftBytes) return;
        if (!IndexDiskSpace.CanWrite(_dbPath, CheckpointGrowth(cn))) return;
        TryTruncateWal(cn, token);
    }
}

