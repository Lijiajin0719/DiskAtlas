using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

/// <summary>Advanced-search assistant constraints (must contain / one of / exclude).</summary>
public sealed class ContentAdvancedOptions
{
    public List<string> IncludeAll { get; set; } = new();
    public List<string> IncludeAny { get; set; } = new();
    public List<string> Exclude { get; set; } = new();
    public bool Exact { get; set; }
    public bool SameParagraph { get; set; }
    public int MaxGap { get; set; }
}

public sealed class ContentQuery
{
    public string Text { get; set; } = string.Empty;
    /// <summary>0 = exact or phrase, 1 = fuzzy prefix, 2 = regex.</summary>
    public int Mode { get; set; }
    public bool CaseSensitive { get; set; }
    public bool Regex => Mode == 2;
    public bool Fuzzy => Mode == 1;
    public List<string>? Exts { get; set; }
    public char? Volume { get; set; }
    public string Folder { get; set; } = string.Empty;
    public string NameFilter { get; set; } = string.Empty;
    public string NameExpr { get; set; } = string.Empty;
    public string DirExpr { get; set; } = string.Empty;
    public string TypeExpr { get; set; } = string.Empty;
    public string SizeExpr { get; set; } = string.Empty;
    public string MtimeExpr { get; set; } = string.Empty;
    public bool Reverse { get; set; }
    public bool MixedZh { get; set; }
    public ContentAdvancedOptions? Advanced { get; set; }
    /// <summary>0 = bm25 rank then modified, 1 = modified desc, 2 = modified asc, 3 = name, 4 = size desc, 5 = size asc, 6 = type, 7 = directory.</summary>
    public int Sort { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; } = 200;
}

public sealed class ContentHit
{
    public int DocId;
    public char Volume;
    public long Frn;
    public int NodeIndex;
    public string Name = string.Empty;
    public string Dir = string.Empty;
    public string Path = string.Empty;
    public string Ext = string.Empty;
    public long Size;
    public long ModifiedFileTime;
    public double Rank;
    private string? _snippet;
    private string? _body;
    private ContentIndexService? _source;
    private List<string>? _terms;

    public string Snippet
    {
        get => _snippet ??= ContentText.MakeSnippet(Content, _terms ?? new(), 160);
        set => _snippet = value;
    }

    public string Content
    {
        get => _body ?? _source?.GetContent(DocId) ?? string.Empty;
        set => _body = value;
    }

    internal void Attach(ContentIndexService source, List<string> terms)
    {
        _source = source;
        _terms = terms;
    }
}

public sealed class ContentResult
{
    public List<ContentHit> Hits { get; } = new();
    public int Total { get; set; }
    public double ElapsedMs { get; set; }
    public string Error { get; set; } = string.Empty;
    public bool PartialIndex { get; set; }
    public bool Capped { get; set; }
}

public sealed class ContentSyncReport
{
    public long Scanned;
    public long Extracted;
    public long Deleted;
    public long Failed;
    public long Reused;
    public long Unsupported;
    public long PendingOcr;
    public long InvalidOcr;
    public long OcrMetadata;
    public long Visited;
    public long Submitted;
    public double DiscoveryMs;
    public double ExtractionMs;
    public double WriteMs;
    public double CommitMs;
    public double MaintenanceMs;
    public double ElapsedMs;
    public bool Skipped;
    public bool Rebuilt;
}

/// <summary>Plain-text + Office/ODF extraction matching the existing content: whitelist.</summary>
public static class ContentExtractor
{
    public const long MaxTextBytes = 4L * MaxChars + 4;
    public const long MaxOfficeBytes = 64L * 1024 * 1024;
    public const int MaxChars = 20_000_000;

    public static readonly string[] Extensions = ContentFormats.SupportedExtensions;

    public static string? Extract(string path, string extLower, bool ocr = true) =>
        ContentFormats.Extract(path, extLower, ocr);

    public static string? ReadPlain(string path, CancellationToken token = default)
    {
        byte[]? rented = null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            int want = (int)Math.Min(RandomAccess.GetLength(handle), MaxTextBytes);
            if (want <= 0) return string.Empty;
            if (want >= BoundedPlain.SwitchBytes)
            {
                using var stream = new FileStream(handle, FileAccess.Read);
                return BoundedPlain.Read(stream, want, MaxChars, token);
            }
            byte[] buffer = want > 1024 * 1024 ? new byte[want] : rented = ArrayPool<byte>.Shared.Rent(want);
            int got = 0;
            while (got < want)
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(got, want - got), got);
                if (read <= 0) break;
                got += read;
            }
            var data = buffer.AsSpan(0, got);
            return ContentFormats.Clean(ContentFormats.DecodeText(data));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
}

public sealed class SqlArgs
{
    public readonly List<(string Name, object Value)> Items = new();
    public string Add(object value)
    {
        string n = "@p" + Items.Count;
        Items.Add((n, value));
        return n;
    }
    public void Bind(SqliteCommand cmd)
    {
        foreach (var (n, v) in Items) cmd.Parameters.AddWithValue(n, v);
    }
}

/// <summary>
/// Full-text content index merged with the existing DiskAtlas file index:
/// docs stores only (volume, FRN, ext, size, mtime) fingerprints — names, paths and
/// directories are always resolved from the live VolumeIndex, so no second file
/// metadata index is maintained. Text is Brotli-compressed and FTS5 is contentless.
/// </summary>
public sealed partial class ContentIndexService : IDisposable
{


    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _schemaGate = new();
    private readonly SemaphoreSlim _writeGate = new(1);
    private volatile bool _schemaReady;
    private volatile bool _searchSchemaReady;
    private int _syncRunning;
    private int _ocrRunning;
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;
    private int _autoClaimed;
    private long _pendingOcr;
    private long _pendingExtract;
    internal Func<bool>? YieldToFileIndex { get; set; }
    internal ExitWorkRegistry? ExitWork { get; set; }
    public bool OcrBusy => Volatile.Read(ref _ocrRunning) != 0;
    public long PendingOcr => Interlocked.Read(ref _pendingOcr);
    internal long PendingExtract => Interlocked.Read(ref _pendingExtract);
    internal long PendingTotal => PendingOcr + PendingExtract;
    private long _invalidOcr;
    internal long InvalidOcr => OcrEnabled ? Interlocked.Read(ref _invalidOcr) : 0;
    private long _ocrMetadata;
    internal long OcrMetadata => OcrEnabled ? Interlocked.Read(ref _ocrMetadata) : 0;
    private volatile string _status = string.Empty;
    private long _lastIndexedDocs;
    private long _lastIndexedBytes;

    public ContentIndexService(string? dbPath = null) : this(dbPath, false) { }

    internal ContentIndexService(string? dbPath, bool deferOpening)
    {
        _dbPath = dbPath ?? Paths.ContentIndexFile;
        _connectionString = ConnectionString();
        if (deferOpening) _openingSavedIndex = 1;
        else if (DbExists()) RefreshCounters();
    }

    internal IndexingDetailTracker Details { get; } = new();

    internal void PrioritizePendingFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Details.PromotePending(path);
        if (!DbExists()) return;
        try
        {
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "UPDATE ocr_pending SET retry_after = -@now WHERE path = @path";
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("@path", path);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    internal bool RetryFailedFile(long docId, string path)
    {
        if (docId <= 0 || string.IsNullOrEmpty(path) || !DbExists()) return false;
        try
        {
            using var cn = Open();
            using var tx = cn.BeginTransaction();
            string? vol = null;
            long frn = 0;
            using (var sel = cn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT vol, frn FROM docs WHERE id=@id";
                sel.Parameters.AddWithValue("@id", docId);
                using var rd = sel.ExecuteReader();
                if (rd.Read()) { vol = rd.GetString(0); frn = rd.GetInt64(1); }
            }
            if (string.IsNullOrEmpty(vol)) return false;
            using (var del = cn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM ocr_failed WHERE doc=@id";
                del.Parameters.AddWithValue("@id", docId);
                del.ExecuteNonQuery();
            }
            using (var ins = cn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO ocr_pending(vol,frn,path,retry_after) VALUES(@v,@f,@p,-@now)";
                ins.Parameters.AddWithValue("@v", vol);
                ins.Parameters.AddWithValue("@f", frn);
                ins.Parameters.AddWithValue("@p", path);
                ins.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                ins.ExecuteNonQuery();
            }
            tx.Commit();
            RefreshCounters(cn);
            Details.RemoveFailedAndQueuePending(path);
            NotifyChanged();
            return true;
        }
        catch { return false; }
    }

    public string DbPath => _dbPath;
    public bool HasIndex => DbExists();
    public bool IsBusy => Volatile.Read(ref _syncRunning) == 1;

    public string Status => _status;
    public long IndexedDocs => Interlocked.Read(ref _lastIndexedDocs);
    public long IndexedBytes => Interlocked.Read(ref _lastIndexedBytes);
    public event Action<string>? StatusChanged;
    public event Action? Changed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        CloseCache();
        lock (_postingGenerationGate) ResetPostingReader();
        try
        {
            using var cn = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(cn);
        }
        catch (SqliteException) { }
    }

    private string ConnectionString() => new SqliteConnectionStringBuilder
    {
        DataSource = _dbPath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = true,
        DefaultTimeout = 5
    }.ToString();

    private SqliteConnection Open(bool reader = false)
    {
        var cn = new SqliteConnection(_connectionString);
        try
        {
            cn.Open();
            if (reader)
            {
                if (IndexedDocs >= 20_000)
                {
                    int cacheKb = IndexMemoryPressure.Read().Free >= 1024L * 1024 * 1024 ? 16384 : 4096;
                    Exec(cn, $"PRAGMA cache_size=-{cacheKb};");
                }
                return cn;
            }
            using var pragma = cn.CreateCommand();
            if (PhysicalLength(_dbPath) == 0)
            {
                // Each table and index needs a root page even before the first document.
                pragma.CommandText = EffectiveDatabaseLimit < 32L * 16384 ? "PRAGMA page_size=4096" : "PRAGMA page_size=16384";
                pragma.ExecuteNonQuery();
            }
            long pageSize = Convert.ToInt64(Scalar(cn, "PRAGMA page_size"));
            long checkpointPages = (16L * 1024 * 1024) / pageSize;
            pragma.CommandText = $"PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-4096; PRAGMA temp_store=FILE; PRAGMA wal_autocheckpoint={checkpointPages}; PRAGMA journal_size_limit=67108864;";
            pragma.ExecuteNonQuery();
            ApplyDatabaseBudget(cn, pageSize);
            return cn;
        }
        catch { cn.Dispose(); throw; }
    }

    private void EnsureSchema()
    {
        if (_schemaReady) return;
        lock (_schemaGate)
        {
            if (_schemaReady) return;
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            bool legacy = Scalar(cn, "SELECT type FROM sqlite_master WHERE name='doc_text'") as string == "table";
            cmd.CommandText = """
                PRAGMA auto_vacuum=INCREMENTAL;
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA temp_store=FILE;
                CREATE TABLE IF NOT EXISTS docs(
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    vol TEXT NOT NULL,
                    frn INTEGER NOT NULL,
                    ext TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    mtime INTEGER NOT NULL,
                    nkey INTEGER NOT NULL DEFAULT 0,
                    ocr_rev INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(vol, frn));
                CREATE TABLE IF NOT EXISTS sync_state(id INTEGER PRIMARY KEY, stamp TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS ocr_pending(vol TEXT NOT NULL, frn INTEGER NOT NULL, path TEXT NOT NULL,
                    retry_after INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(vol, frn));
                CREATE TABLE IF NOT EXISTS content_failed(vol TEXT NOT NULL, frn INTEGER NOT NULL, size INTEGER NOT NULL, mtime INTEGER NOT NULL, tried INTEGER NOT NULL, PRIMARY KEY(vol, frn));
                """ + (legacy ? PostingSchema : SharedBody.Schema + PostingSchema.Replace(" ON doc_text "," ON body_ref ",StringComparison.Ordinal));
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('docs') WHERE name='nkey'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE docs ADD COLUMN nkey INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
            }
            foreach (var (table, column) in new[] { ("docs", "ocr_rev"), ("ocr_pending", "retry_after") })
            {
                cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) continue;
                cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
            }
            _searchSchemaReady = _schemaReady = true;
        }
    }

    private bool _ocrLedgerReady;
    private void EnsureOcrLedger(SqliteConnection cn)
    {
        if (_ocrLedgerReady) return;
        IndexDiskSpace.Require(_dbPath);
        using var tx = cn.BeginTransaction();
        using var cmd = cn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ocr_failed(doc INTEGER PRIMARY KEY, issue INTEGER NOT NULL,
                attempts INTEGER NOT NULL, last_try INTEGER NOT NULL);
            CREATE TRIGGER IF NOT EXISTS ocr_clear_failure AFTER DELETE ON docs
                BEGIN DELETE FROM ocr_failed WHERE doc=OLD.id; END;
            CREATE INDEX IF NOT EXISTS ocr_due ON ocr_pending(retry_after,vol,frn);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
        _ocrLedgerReady = true;
    }

    private void EnsureSearchSchema()
    {
        if (_searchSchemaReady) return;
        lock (_schemaGate)
        {
            if (_searchSchemaReady) return;
            using (var cn = Open(reader: true))
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT d.nkey,d.ext,t.zdata,g.folder FROM docs d
                    LEFT JOIN doc_text t ON t.id=d.id CROSS JOIN posting_checkpoint g CROSS JOIN posting_live l LIMIT 0
                    """;
                try
                {
                    using var read = cmd.ExecuteReader();
                    _searchSchemaReady = true;
                    return;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { }
            }
            EnsureSchema();
        }
    }

    private bool DbExists() => File.Exists(_dbPath);

    private bool ReplaceIfCurrent(string previous, string next)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _status, next, previous), previous)) return false;
        try { StatusChanged?.Invoke(next); } catch { }
        return true;
    }

    private void SetStatus(string text)
    {
        _status = text;
        try { StatusChanged?.Invoke(text); } catch { }
    }

    private void RefreshCounters()
    {
        try
        {
            using var cn = Open(reader: true);
            RefreshCounters(cn);
        }
        catch { }
    }

    private void RefreshCounters(SqliteConnection cn)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM docs";
        Interlocked.Exchange(ref _lastIndexedDocs, Convert.ToInt64(cmd.ExecuteScalar() ?? 0));
        cmd.CommandText = "SELECT COUNT(*) FROM ocr_pending";
        Interlocked.Exchange(ref _pendingOcr, Convert.ToInt64(cmd.ExecuteScalar() ?? 0));
        if (OcrEnabled)
        {
            try
            {
                cmd.CommandText = "SELECT COUNT(*) FILTER(WHERE issue IN (1,3)),COUNT(*) FILTER(WHERE issue=2) FROM ocr_failed";
                using var failures = cmd.ExecuteReader();
                if (failures.Read())
                {
                    Interlocked.Exchange(ref _invalidOcr, failures.GetInt64(0));
                    Interlocked.Exchange(ref _ocrMetadata, failures.GetInt64(1));
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table: ocr_failed", StringComparison.Ordinal))
            {
                // The previous format acquires the ledger on its next write.
            }
        }
        Interlocked.Exchange(ref _lastIndexedBytes, new FileInfo(_dbPath).Length);
    }

    private static byte[] Compress(string text)
    {
        int n = Encoding.UTF8.GetByteCount(text);
        if(n>1024*1024)return CompressLarge(text,n);
        int max = BrotliEncoder.GetMaxCompressedLength(n);
        byte[]? src = null, dest = null;
        Span<byte> raw = n <= 4096 ? stackalloc byte[n] : n > 1024 * 1024 ? new byte[n] : (src = ArrayPool<byte>.Shared.Rent(n));
        Span<byte> z = max <= 4096 ? stackalloc byte[max] : max > 1024 * 1024 ? new byte[max] : (dest = ArrayPool<byte>.Shared.Rent(max));
        try
        {
            int size = Encoding.UTF8.GetBytes(text, raw);
            if (!BrotliEncoder.TryCompress(raw[..size], z, out int used, quality: 1, window: 20))
                throw new InvalidDataException("Unable to compress text.");
            return z[..used].ToArray();
        }
        finally
        {
            if (src is not null) ArrayPool<byte>.Shared.Return(src, true);
            if (dest is not null) ArrayPool<byte>.Shared.Return(dest, true);
        }
    }

    private static byte[] CompressLarge(string text,int utf8Size)
    {
        byte[] raw=ArrayPool<byte>.Shared.Rent(32*1024), compressed=ArrayPool<byte>.Shared.Rent(32*1024);
        var chunks=new List<byte[]>(Math.Max(4,utf8Size/(128*1024)));
        var repeat = new FarRepeatBody(text, null, text.Length, utf8Size);
        var utf8=Encoding.UTF8.GetEncoder();
        var brotli=new BrotliEncoder(1,20);
        try
        {
            ReadOnlySpan<char> input=text.AsSpan();
            int outputSize=0;
            bool encoderDone=false;
            do
            {
                utf8.Convert(input,raw.AsSpan(0,32*1024),true,out int chars,out int produced,out encoderDone);
                input=input[chars..];
                var bytes=raw.AsSpan(0,produced);
                OperationStatus result;
                do
                {
                    result=brotli.Compress(bytes,compressed.AsSpan(0,32*1024),out int used,out int written,encoderDone);
                    if(result==OperationStatus.InvalidData ||
                        used==0 && written==0 && (bytes.Length>0||result==OperationStatus.DestinationTooSmall))
                        throw new InvalidDataException("Unable to compress text.");
                    bytes=bytes[used..];
                    if(written>0){
                        outputSize+=written;
                        if(outputSize>=repeat.Witness && repeat.Check(outputSize,text.Length-input.Length) is byte[] smaller) return smaller;
                        chunks.Add(compressed.AsSpan(0,written).ToArray());
                    }
                }while(bytes.Length>0||result==OperationStatus.DestinationTooSmall);
                if(encoderDone&&result!=OperationStatus.Done)throw new InvalidDataException("Incomplete Brotli output.");
            }while(!encoderDone);
            var output=new byte[outputSize];
            int offset=0;
            foreach(var chunk in chunks){chunk.CopyTo(output,offset);offset+=chunk.Length;}
            return output;
        }
        finally
        {
            brotli.Dispose();
            ArrayPool<byte>.Shared.Return(raw,clearArray:true);
            ArrayPool<byte>.Shared.Return(compressed,clearArray:true);
        }
    }

    internal static byte[] CompressPrefix(StringBuilder text,int length)
    {
        if(length<=4096)return Compress(text.ToString(0,length));
        const int directLimit=1024*1024;
        int estimatedBytes=length;
        if(length<=directLimit)
        {
            int bytes=0,remain=length;bool high=false;
            foreach(var m in text.GetChunks())
            {
                var chars=m.Span[..Math.Min(m.Length,remain)];
                if(chars.Length==0)continue;
                bytes+=Encoding.UTF8.GetByteCount(chars);
                if(high&&char.IsLowSurrogate(chars[0]))bytes-=2;
                high=char.IsHighSurrogate(chars[^1]);
                if(bytes>directLimit+2 || (remain-=chars.Length)==0)break;
            }
            if(bytes<=directLimit)return Compress(text.ToString(0,length));
            estimatedBytes=bytes;
        }
        const int block=32*1024;
        var utf8=Encoding.UTF8.GetEncoder();var brotli=new BrotliEncoder(1,20);
        byte[] raw=ArrayPool<byte>.Shared.Rent(block),z=ArrayPool<byte>.Shared.Rent(block);
        char[] input=ArrayPool<char>.Shared.Rent(block+1);
        var output=new List<byte[]>(Math.Max(4,estimatedBytes/(128*1024)));
        var repeat = new FarRepeatBody(null, text, length, estimatedBytes);
        int total=0,buffered=0,left=length;
        var en=text.GetChunks();
        ReadOnlyMemory<char> src=ReadOnlyMemory<char>.Empty;
        try
        {
            bool done;
            do
            {
                while(buffered<block+1 && left>0)
                {
                    if(src.IsEmpty){if(!en.MoveNext())throw new InvalidDataException("Missing text chunk.");src=en.Current;continue;}
                    int take=Math.Min(src.Length,Math.Min(left,block+1-buffered));
                    src.Span[..take].CopyTo(input.AsSpan(buffered,take));
                    src=src[take..];buffered+=take;left-=take;
                }
                utf8.Convert(input.AsSpan(0,buffered),raw.AsSpan(0,block),left==0,out int usedChars,out int got,out bool consumed);
                buffered-=usedChars;
                if(buffered>0)input.AsSpan(usedChars,buffered).CopyTo(input);
                done=left==0&&consumed&&buffered==0;
                var next=raw.AsSpan(0,got);
                OperationStatus status;
                do
                {
                    status=brotli.Compress(next,z.AsSpan(0,block),out int used,out int written,done);
                    if(status==OperationStatus.InvalidData||used==0&&written==0&&(next.Length>0||status==OperationStatus.DestinationTooSmall))
                        throw new InvalidDataException("Unable to compress text.");
                    next=next[used..];
                    if(written>0){
                        total+=written;
                        if(total>=repeat.Witness && repeat.Check(total,length-left-buffered) is byte[] smaller) return smaller;
                        output.Add(z.AsSpan(0,written).ToArray());
                    }
                }while(next.Length>0||status==OperationStatus.DestinationTooSmall);
                if(done&&status!=OperationStatus.Done)throw new InvalidDataException("Incomplete Brotli output.");
            }while(!done);
            var packed=new byte[total];int offset=0;
            foreach(var chunk in output){chunk.CopyTo(packed,offset);offset+=chunk.Length;}
            return packed;
        }
        finally
        {
            brotli.Dispose();ArrayPool<char>.Shared.Return(input,true);
            ArrayPool<byte>.Shared.Return(raw,true);ArrayPool<byte>.Shared.Return(z,true);
        }
    }

    private static byte[]? ReadPackedPlain(string path,CancellationToken token)
    {
        try
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,32*1024,FileOptions.SequentialScan);
            return BoundedPlain.Read(file,Math.Min(file.Length,ContentExtractor.MaxTextBytes),ContentExtractor.MaxChars,token,CompressPrefix);
        }
        catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }


    private static string Decompress(byte[]? z)
    {
        if (z is null || z.Length == 0) return string.Empty;
        try
        {
            using var ms = new MemoryStream(z);
            using var br = new BrotliStream(ms, CompressionMode.Decompress);
            using var reader = new StreamReader(br, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch { return string.Empty; }
    }

    private sealed record PreviewBody(byte[] Packed,string Text);
    private volatile PreviewBody? _lastPreview;

    public string? GetContent(int docId)
    {
        if (!DbExists()) return null;
        try
        {
            EnsureSearchSchema();
            using var cn = Open(reader: true);
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT d.ext,t.zdata FROM docs d JOIN doc_text t ON t.id=d.id WHERE d.id=@id";
            cmd.Parameters.AddWithValue("@id", docId);
            using var reader=cmd.ExecuteReader();
            if(!reader.Read() || !CurrentTypePolicy.Selectable.Contains(reader.GetString(0),StringComparer.Ordinal) || reader.IsDBNull(1))return null;
            var packed=SQLitePCL.raw.sqlite3_column_blob(reader.Handle,1);
            if(_lastPreview is { } prior && packed.SequenceEqual(prior.Packed))return prior.Text;
            var copy=packed.ToArray();
            reader.Close();
            string text=Decompress(copy);
            if(copy.Length<=524288 && text.Length<=1048576 && text.Length>0)
                _lastPreview=new PreviewBody(copy,text);
            return text;
        }
        catch { return null; }
    }


    // ------------------------------------------------- filter expression helpers
    private static void ParseSizeExpr(string expr, out long? min, out long? max)
    {
        min = null; max = null;
        var m = Regex.Match(expr ?? string.Empty,
            @"^\s*(>=|<=|>|<|=)?\s*(\d+(?:\.\d+)?)\s*([kmgt]?b?)\s*(?:[~\-]\s*(\d+(?:\.\d+)?)\s*([kmgt]?b?)\s*)?$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return;
        double Unit(string u) => u.ToLowerInvariant() switch
        {
            "k" or "kb" => 1024d, "m" or "mb" => 1024d * 1024, "g" or "gb" => 1024d * 1024 * 1024,
            "t" or "tb" => 1024d * 1024 * 1024 * 1024, _ => 1d,
        };
        double v1 = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) * Unit(m.Groups[3].Value);
        if (m.Groups[4].Success)
        {
            double v2 = double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) * Unit(m.Groups[5].Value);
            min = (long)Math.Min(v1, v2); max = (long)Math.Max(v1, v2);
            return;
        }
        string op = m.Groups[1].Value;
        switch (op)
        {
            case ">": min = (long)v1 + 1; break;
            case ">=": min = (long)v1; break;
            case "<": max = Math.Max(0, (long)v1 - 1); break;
            case "<=": max = (long)v1; break;
            default:
                double unit = Unit(m.Groups[3].Value);
                min = (long)Math.Max(0, v1 - unit * 0.005);
                max = (long)(v1 + unit * 0.005);
                break;
        }
    }

    private static DateTime? ParseDatePoint(string tok, bool endOfRange)
    {
        var m = Regex.Match(tok.Trim(), @"^(\d{4})(?:[-/](\d{1,2})(?:[-/](\d{1,2})(?:[ T](\d{1,2}):(\d{1,2})(?::(\d{1,2}))?)?)?)?$");
        if (!m.Success) return null;
        try
        {
            int year = int.Parse(m.Groups[1].Value);
            if (!m.Groups[2].Success)
                return endOfRange ? new DateTime(year, 12, 31, 23, 59, 59, DateTimeKind.Local) : new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Local);
            int month = int.Parse(m.Groups[2].Value);
            if (!m.Groups[3].Success)
            {
                var start = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Local);
                return endOfRange ? start.AddMonths(1).AddSeconds(-1) : start;
            }
            int day = int.Parse(m.Groups[3].Value);
            if (!m.Groups[4].Success)
            {
                var start = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
                return endOfRange ? start.AddDays(1).AddSeconds(-1) : start;
            }
            return new DateTime(year, month, day, int.Parse(m.Groups[4].Value),
                m.Groups[5].Success ? int.Parse(m.Groups[5].Value) : 0,
                m.Groups[6].Success ? int.Parse(m.Groups[6].Value) : 0, DateTimeKind.Local);
        }
        catch { return null; }
    }

    private static void ParseDateExpr(string expr, out long? from, out long? to)
    {
        from = null; to = null;
        expr = (expr ?? string.Empty).Trim();
        if (expr.Length == 0) return;
        string op = string.Empty;
        foreach (var p in new[] { ">=", "<=", ">", "<", "=" })
            if (expr.StartsWith(p, StringComparison.Ordinal)) { op = p; expr = expr.Substring(p.Length).Trim(); break; }
        long Ft(DateTime? d) => d is DateTime dt ? dt.ToFileTimeUtc() : 0;
        int tilde = expr.IndexOf('~');
        if (tilde >= 0)
        {
            string l = expr.Substring(0, tilde).Trim(), r = expr.Substring(tilde + 1).Trim();
            if (l.Length > 0) { var d = ParseDatePoint(l, false); if (d is not null) from = Ft(d); }
            if (r.Length > 0) { var d = ParseDatePoint(r, true); if (d is not null) to = Ft(d); }
            return;
        }
        var range = Regex.Match(expr, @"^(.+?)\s+-\s+(.+)$");
        if (range.Success)
        {
            var a = ParseDatePoint(range.Groups[1].Value, false);
            var b = ParseDatePoint(range.Groups[2].Value, true);
            if (a is not null) from = Ft(a);
            if (b is not null) to = Ft(b);
            return;
        }
        if (op == ">") { var d = ParseDatePoint(expr, true); if (d is not null) from = Ft(d) + 1; return; }
        if (op == ">=") { var d = ParseDatePoint(expr, false); if (d is not null) from = Ft(d); return; }
        if (op == "<") { var d = ParseDatePoint(expr, false); if (d is not null) to = Ft(d) - 1; return; }
        if (op == "<=") { var d = ParseDatePoint(expr, true); if (d is not null) to = Ft(d); return; }
        var one = ParseDatePoint(expr, false);
        if (one is not null) { from = Ft(one); to = Ft(ParseDatePoint(expr, true)); }
    }

    private static List<string> ResolveTypeExpr(string expr, string[] known)
    {
        var list = new List<string>();
        foreach (var ext in known)
        {
            string hay = ext + " " + ext.TrimStart('.');
            if (ContentText.EvalTextFilter(expr, hay)) list.Add(ext);
        }
        return list;
    }
}

/// <summary>Tokenizer, query parser/compiler and list-filter parser (mirrors the AnyTXT-parity engine).</summary>
public static partial class ContentText
{
    public static bool IsCjkChar(char c) =>
        ChineseVariant.IsCjk(c) ||
        c is >= '\u2E80' and <= '\u2EFF' or >= '\u2F00' and <= '\u2FDF' or
            >= '\u3100' and <= '\u312F' or >= '\u3200' and <= '\u32FF' or
            >= '\u3040' and <= '\u30FF' or >= '\uAC00' and <= '\uD7AF' or >= '\uFF66' and <= '\uFF9F';

    public static string TokenizeForIndex(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int count = 0;
        foreach (char c in text)
            if (c >= '\u2e80' && IsCjkChar(c)) count++;
        if (count == 0) return text;
        return string.Create(text.Length + count * 2, text, static (dest, source) =>
        {
            int pos = 0;
            foreach (char c in source)
            {
                if (c >= '\u2e80' && IsCjkChar(c))
                {
                    dest[pos++] = ' ';
                    dest[pos++] = c;
                    dest[pos++] = ' ';
                }
                else dest[pos++] = c;
            }
        });
    }

    public static string TermToFts(string term, bool fuzzy)
    {
        string spaced = TokenizeForIndex(term).Trim();
        if (spaced.Length == 0) return string.Empty;
        var tokens = spaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return string.Empty;
        string phrase = string.Join(" ", tokens.Select(t => t.Replace("\"", "\"\"")));
        string expr = "\"" + phrase + "\"";
        if (fuzzy)
        {
            char last = tokens[^1][^1];
            if (!IsCjkChar(last)) expr += "*";
        }
        return expr;
    }

    // ---- query AST ----
    private enum TokKind { Term, Phrase, And, Or, Not, LParen, RParen }

    private readonly record struct Tok(TokKind Kind, string Text);

    public abstract record QNode;
    public sealed record QTerm(string Text) : QNode;
    public sealed record QPhrase(string Text) : QNode;
    public sealed record QNot(QNode Inner) : QNode;
    public sealed record QAnd(QNode Left, QNode Right) : QNode;
    public sealed record QOr(QNode Left, QNode Right) : QNode;
    public sealed class NeedSqlException : Exception { }

    private static List<Tok> Lex(string text)
    {
        var list = new List<Tok>();
        int i = 0, n = text.Length;
        while (i < n)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c is '(' or '（') { list.Add(new Tok(TokKind.LParen, "(")); i++; continue; }
            if (c is ')' or '）') { list.Add(new Tok(TokKind.RParen, ")")); i++; continue; }
            if (c == '&') { list.Add(new Tok(TokKind.And, "&")); i++; continue; }
            if (c == '|') { list.Add(new Tok(TokKind.Or, "|")); i++; continue; }
            if (c == '!') { list.Add(new Tok(TokKind.Not, "!")); i++; continue; }
            if (c == '"')
            {
                int j = i + 1;
                var sb = new StringBuilder();
                while (j < n && text[j] != '"') sb.Append(text[j++]);
                list.Add(new Tok(TokKind.Phrase, sb.ToString()));
                i = j < n ? j + 1 : n;
                continue;
            }
            int k = i;
            while (k < n && !char.IsWhiteSpace(text[k]) && "()（）&|!\"".IndexOf(text[k]) < 0) k++;
            string word = text.Substring(i, k - i);
            i = k;
            if (word == "AND") list.Add(new Tok(TokKind.And, word));
            else if (word == "OR") list.Add(new Tok(TokKind.Or, word));
            else if (word == "NOT") list.Add(new Tok(TokKind.Not, word));
            else list.Add(new Tok(TokKind.Term, word));
        }
        return list;
    }

    private sealed class Parser
    {
        private readonly List<Tok> _t;
        private int _pos;
        public Parser(List<Tok> t) { _t = t; }
        private TokKind? Peek => _pos < _t.Count ? _t[_pos].Kind : null;
        private Tok Take() => _t[_pos++];

        public QNode? Parse()
        {
            if (_t.Count == 0) return null;
            return ParseOr();
        }

        private QNode? ParseOr()
        {
            var node = ParseAnd();
            while (Peek == TokKind.Or)
            {
                Take();
                var right = ParseAnd();
                if (right is null) break;
                node = node is null ? right : new QOr(node, right);
            }
            return node;
        }

        private QNode? ParseAnd()
        {
            var node = ParseUnary();
            while (Peek is TokKind k)
            {
                if (k == TokKind.And)
                {
                    Take();
                    var right = ParseUnary();
                    if (right is null) break;
                    node = node is null ? right : new QAnd(node, right);
                }
                else if (k is TokKind.Term or TokKind.Phrase or TokKind.Not or TokKind.LParen)
                {
                    var right = ParseUnary();
                    if (right is null) break;
                    node = node is null ? right : new QAnd(node, right);
                }
                else break;
            }
            return node;
        }

        private QNode? ParseUnary()
        {
            if (Peek == TokKind.Not)
            {
                Take();
                var inner = ParseUnary();
                return inner is null ? null : new QNot(inner);
            }
            return ParsePrimary();
        }

        private QNode? ParsePrimary()
        {
            switch (Peek)
            {
                case TokKind.LParen:
                    Take();
                    var node = ParseOr();
                    if (Peek == TokKind.RParen) Take();
                    return node;
                case TokKind.Term:
                    return new QTerm(Take().Text);
                case TokKind.Phrase:
                    return new QPhrase(Take().Text);
                case TokKind.And:
                case TokKind.Or:
                case TokKind.RParen:
                    Take();
                    return ParsePrimary();
                default:
                    return null;
            }
        }
    }

    public static QNode? ParseQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return new Parser(Lex(text!)).Parse();
    }

    private static bool ContainsNot(QNode? n) => n switch
    {
        QNot => true,
        QAnd a => ContainsNot(a.Left) || ContainsNot(a.Right),
        QOr o => ContainsNot(o.Left) || ContainsNot(o.Right),
        _ => false,
    };

    public static string CompileFts(QNode? node, bool fuzzy)
    {
        if (node is null) return string.Empty;
        switch (node)
        {
            case QTerm t: return TermToFts(t.Text, fuzzy);
            case QPhrase p: return TermToFts(p.Text, false);
            case QAnd a:
                if (a.Right is QNot rn)
                {
                    string left = CompileFts(a.Left, fuzzy);
                    string inner = CompileFts(rn.Inner, fuzzy);
                    if (left.Length == 0) throw new NeedSqlException();
                    return inner.Length == 0 ? left : $"({left} NOT {inner})";
                }
                if (a.Left is QNot) throw new NeedSqlException();
                string l = CompileFts(a.Left, fuzzy), r = CompileFts(a.Right, fuzzy);
                if (l.Length == 0) return r;
                if (r.Length == 0) return l;
                return $"({l} AND {r})";
            case QOr o:
                if (ContainsNot(o)) throw new NeedSqlException();
                string lo = CompileFts(o.Left, fuzzy), ro = CompileFts(o.Right, fuzzy);
                if (lo.Length == 0) return ro;
                if (ro.Length == 0) return lo;
                return $"({lo} OR {ro})";
            case QNot _:
                throw new NeedSqlException();
            default:
                return string.Empty;
        }
    }

    public static (string Sql, List<(string, object)> Params) CompileSql(QNode? node, bool fuzzy)
    {
        var pars = new List<(string, object)>();
        string Walk(QNode? n)
        {
            switch (n)
            {
                case null: return "1=1";
                case QTerm t:
                case QPhrase p:
                {
                    string text = n is QTerm tq ? tq.Text : ((QPhrase)n).Text;
                    string expr = TermToFts(text, n is QTerm && fuzzy);
                    if (expr.Length == 0) return "1=1";
                    string pn = "@AST" + pars.Count;
                    pars.Add((pn, expr));
                    return $"(d.id IN (SELECT rowid FROM docs_fts WHERE docs_fts MATCH {pn}))";
                }
                case QAnd a:
                {
                    string l = Walk(a.Left), r = Walk(a.Right);
                    return $"({l} AND {r})";
                }
                case QOr o:
                    return $"({Walk(o.Left)} OR {Walk(o.Right)})";
                case QNot nt:
                {
                    if (nt.Inner is QTerm qt)
                    {
                        string expr = TermToFts(qt.Text, fuzzy);
                        if (expr.Length == 0) return "1=1";
                        string pn = "@AST" + pars.Count;
                        pars.Add((pn, expr));
                        return $"(d.id NOT IN (SELECT rowid FROM docs_fts WHERE docs_fts MATCH {pn}))";
                    }
                    return $"(NOT {Walk(nt.Inner)})";
                }
                default:
                    return "1=1";
            }
        }
        return (Walk(node), pars);
    }

    /// <summary>Replace @AST placeholders with fresh named parameters in the target SqlArgs.</summary>
    public static string BindAst(string sql, SqlArgs target, List<(string, object)> astParams)
    {
        string result = sql;
        foreach (var (pn, pv) in astParams.OrderByDescending(x => x.Item1.Length))
        {
            string fresh = target.Add(pv);
            result = result.Replace(pn, fresh);
        }
        return result;
    }

    public static List<string> ExtractTerms(QNode? node, bool positiveOnly = true)
    {
        var terms = new List<string>();
        void Walk(QNode? n, bool negated)
        {
            switch (n)
            {
                case QTerm t:
                    if ((!negated || !positiveOnly) && t.Text.Trim().Length > 0) terms.Add(t.Text.Trim());
                    break;
                case QPhrase p:
                    if ((!negated || !positiveOnly) && p.Text.Trim().Length > 0) terms.Add(p.Text.Trim());
                    break;
                case QNot nt: Walk(nt.Inner, !negated); break;
                case QAnd a: Walk(a.Left, negated); Walk(a.Right, negated); break;
                case QOr o: Walk(o.Left, negated); Walk(o.Right, negated); break;
            }
        }
        Walk(node, false);
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool AdvancedMatch(string content, ContentAdvancedOptions adv)
    {
        if (string.IsNullOrEmpty(content)) return false;
        string low = content.ToLowerInvariant();
        bool Has(string term)
        {
            if (adv.Exact && !ContainsCjk(term))
            {
                string pat = @"(?<![0-9A-Za-z_])" + Regex.Escape(term) + @"(?![0-9A-Za-z_])";
                return Regex.IsMatch(content, pat, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            return low.Contains(term.ToLowerInvariant(), StringComparison.Ordinal);
        }
        var all = adv.IncludeAll.Where(t => t.Length > 0).ToList();
        var any = adv.IncludeAny.Where(t => t.Length > 0).ToList();
        foreach (var t in all) if (!Has(t)) return false;
        if (any.Count > 0 && !any.Any(Has)) return false;
        foreach (var t in adv.Exclude.Where(t => t.Length > 0)) if (Has(t)) return false;
        if (adv.SameParagraph && all.Count >= 2)
        {
            bool ok = false;
            foreach (var line in content.Split('\n'))
            {
                string ll = line.ToLowerInvariant();
                if (all.All(t => ll.Contains(t.ToLowerInvariant(), StringComparison.Ordinal))) { ok = true; break; }
            }
            if (!ok) return false;
        }
        if (adv.MaxGap > 0 && all.Count >= 2 && !adv.SameParagraph)
        {
            int min = int.MaxValue, max = 0;
            foreach (var t in all)
            {
                int p = low.IndexOf(t.ToLowerInvariant(), StringComparison.Ordinal);
                if (p < 0) return false;
                if (p < min) min = p;
                if (p + t.Length > max) max = p + t.Length;
            }
            if (max - min > adv.MaxGap) return false;
        }
        return true;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (char c in s) if (ChineseVariant.IsCjk(c)) return true;
        return false;
    }

    public static string MakeSnippet(string content, List<string> terms, int width = 160)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        string low = content.ToLowerInvariant();
        int pos = -1;
        foreach (var term in terms)
        {
            if (string.IsNullOrEmpty(term)) continue;
            int p = low.IndexOf(term.ToLowerInvariant(), StringComparison.Ordinal);
            if (p >= 0 && (pos < 0 || p < pos)) pos = p;
        }
        if (pos < 0)
        {
            string flat = Regex.Replace(content, @"\s+", " ").Trim();
            return flat.Length <= width ? flat : flat.Substring(0, width);
        }
        int half = Math.Max(width / 2, 20);
        int start = Math.Max(0, pos - half);
        int end = Math.Min(content.Length, pos + (terms.Count > 0 ? terms[0].Length : 0) + half);
        string snip = content.Substring(start, end - start).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        snip = Regex.Replace(snip, @"\s+", " ").Trim();
        if (start > 0) snip = "..." + snip;
        if (end < content.Length) snip += "...";
        return snip;
    }

    // ---- file-name / path filter expression (same syntax as the query operators) ----
    public static bool EvalTextFilter(string? expr, string? text)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        var toks = Lex(expr!);
        if (toks.Count == 0) return true;
        string hay = (text ?? string.Empty).ToLowerInvariant();
        int pos = 0;
        TokKind? Peek() => pos < toks.Count ? toks[pos].Kind : null;
        Tok Take() => toks[pos++];
        bool Primary()
        {
            var k = Peek();
            if (k is null) return true;
            if (k == TokKind.LParen) { Take(); bool v = OrExpr(); if (Peek() == TokKind.RParen) Take(); return v; }
            if (k == TokKind.Term || k == TokKind.Phrase) return hay.Contains(Take().Text.ToLowerInvariant(), StringComparison.Ordinal);
            Take();
            return true;
        }
        bool Unary() => Peek() == TokKind.Not ? !UnaryAfterTake() : Primary();
        bool UnaryAfterTake() { Take(); return Unary(); }
        bool AndExpr()
        {
            bool v = Unary();
            while (Peek() is TokKind k)
            {
                if (k == TokKind.And) { Take(); v = Unary() && v; }
                else if (k is TokKind.Term or TokKind.Phrase or TokKind.Not or TokKind.LParen) v = Unary() && v;
                else break;
            }
            return v;
        }
        bool OrExpr()
        {
            bool v = AndExpr();
            while (Peek() == TokKind.Or) { Take(); v = AndExpr() || v; }
            return v;
        }
        try { return OrExpr(); } catch { return true; }
    }
}
