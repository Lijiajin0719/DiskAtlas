using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;
using DiskAtlas.Core.Content.Postings;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    private const string LivePostingSchema = """
        CREATE TABLE IF NOT EXISTS posting_live(id INTEGER PRIMARY KEY CHECK(id=1), high INTEGER NOT NULL, manifest TEXT NOT NULL);
        INSERT OR IGNORE INTO posting_live VALUES(1,0,'');
        CREATE TABLE IF NOT EXISTS posting_gone(seq INTEGER PRIMARY KEY, doc INTEGER NOT NULL UNIQUE);
        CREATE TRIGGER IF NOT EXISTS posting_retire AFTER DELETE ON docs
        WHEN OLD.id <= (SELECT high FROM posting_live WHERE id=1) BEGIN
            INSERT OR IGNORE INTO posting_gone(doc) VALUES(OLD.id);
        END;
        """;

    private sealed record LiveView(string Folder,int High,string Json,bool Ready,bool Ocr);
    private LiveView ReadLiveView(SqliteConnection cn,SqliteTransaction? tx=null)
    {
        using var cmd=cn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT c.folder,l.high,l.manifest,c.ready,EXISTS(SELECT 1 FROM ocr_pending) FROM posting_checkpoint c,posting_live l WHERE c.id=1 AND l.id=1";
        using var r=cmd.ExecuteReader();
        if(!r.Read()) throw new InvalidDataException("Missing index checkpoint");
        return new(r.GetString(0),r.GetInt32(1),r.GetString(2),r.GetBoolean(3),r.GetBoolean(4));
    }

    private long _nextPostingCheck;
    private bool _liveInitialized;
    private int _commitsUntilProbe;
    private long _lastPublishMs;
    private int _lastPublishedId;
    private int _deferredPublicationCount;
    private const int LiveBatch = 32768;
    private void PrepareLivePostings(SqliteConnection cn,CancellationToken ct)
    {
        if(_liveInitialized)return;
        var v=ReadLiveView(cn);
        if(v.Json.Length!=0)
        {
            if(!IsPostingFolderName(v.Folder))throw new InvalidDataException("Invalid live index folder");
            var m=JsonSerializer.Deserialize<Manifest>(v.Json) ?? throw new InvalidDataException("Invalid live manifest");
            var dir=LiveDirectory(v.Folder);
            RemoveUncommitted(dir,m);
            }
        else if(IsPostingFolderName(v.Folder))
        {
            string dir=LiveDirectory(v.Folder);
            var m=JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(dir,"CURRENT.json"))) ?? throw new InvalidDataException("Invalid legacy manifest");
            if(m.Version!=2 || m.Segments.Any(s=>!Regex.IsMatch(s,"^segment-[0-9]{3,6}$")))throw new InvalidDataException("Invalid legacy segment");
            // The application replaces content with a new monotonically increasing document ID.
            // Compare old membership with live SQL IDs once; absent IDs cannot supply hits or BM25 statistics.
            using var tx=cn.BeginTransaction();
            int high=0;
            if(v.Ready && m.Deleted.Length==0)
                high=Convert.ToInt32(ScalarInTransaction(cn,tx,"SELECT IFNULL(MAX(id),0) FROM docs"));
            else
            {
                using var retire=cn.CreateCommand();retire.Transaction=tx;
                retire.CommandText="INSERT OR IGNORE INTO posting_gone(doc) VALUES(@id)";
                var id=retire.Parameters.AddWithValue("@id",0);
                using var rows=cn.CreateCommand();rows.Transaction=tx;rows.CommandText="SELECT id FROM docs ORDER BY id";
                using var r=rows.ExecuteReader();bool has=r.Read();
                var oldGone=m.Deleted.ToHashSet();
                using var bundle=PackedBase.TryOpen(dir);
                foreach(string seg in m.Segments)
                {
                    using var sr=new SegmentReader(Path.Combine(dir,seg),bundle:bundle);
                    foreach(var d in sr.Docs)
                    {
                        if(d.Id<=high)throw new InvalidDataException("Legacy checkpoint has nonmonotonic document IDs");
                        high=d.Id;if((high&511)==0)ct.ThrowIfCancellationRequested();
                        while(has && r.GetInt32(0)<d.Id)has=r.Read();
                        if(!has || r.GetInt32(0)!=d.Id || oldGone.Contains(d.Id))
                        { id.Value=d.Id;retire.ExecuteNonQuery(); }
                    }
                }
            }
            m.Deleted=[];ct.ThrowIfCancellationRequested();
            using var c=cn.CreateCommand();c.Transaction=tx;
            c.CommandText="UPDATE posting_live SET high=@h,manifest=@m WHERE id=1";
            c.Parameters.AddWithValue("@h",high);c.Parameters.AddWithValue("@m",JsonSerializer.Serialize(m));c.ExecuteNonQuery();
            tx.Commit();
        }
        _lastPublishedId=ReadLiveView(cn).High;
        _liveInitialized=true;
    }

    private static object? ScalarInTransaction(SqliteConnection cn,SqliteTransaction tx,string sql)
    {
        using var c=cn.CreateCommand();c.Transaction=tx;c.CommandText=sql;return c.ExecuteScalar();
    }

    private string LiveDirectory(string key)
    {
        if(!IsPostingFolderName(key))throw new InvalidDataException("Invalid Posting generation key");
        string dir=Path.Combine(PostingsRoot,key);
        if((File.GetAttributes(PostingsRoot)&FileAttributes.ReparsePoint)!=0 ||
           (File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0 || !File.Exists(Path.Combine(dir,PostingMark)))
            throw new IOException("Untrusted live index directory");
        return dir;
    }

    private static void RemoveUncommitted(string dir,Manifest m)
    {
        var keep=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in m.Segments){keep.Add(s+".dic");keep.Add(s+".post");}
        foreach(var e in m.LexEnds)keep.Add(LexBuilder.Name(e));
        foreach(var file in Directory.EnumerateFiles(dir))
        {
            string n=Path.GetFileName(file);
            if(!keep.Contains(n) && Regex.IsMatch(n,@"^(?:segment-[0-9]{3,6}\.(?:dic|post)|lex-[0-9]{3,6}\.dat)(?:(?:\.pack)?\.tmp)?$|^CURRENT\.tmp$") &&
                (File.GetAttributes(file)&FileAttributes.ReparsePoint)==0)File.Delete(file);
        }
    }

    private void MaybePublishPostings(SqliteConnection cn,IndexEngine index,CancellationToken ct)
    {
        PrepareLivePostings(cn,ct);
        long now=Environment.TickCount64;
        if(now<_nextPostingCheck && ++_commitsUntilProbe<32)return;
        _nextPostingCheck=now+1500;_commitsUntilProbe=0;
        int max=Convert.ToInt32(Scalar(cn,"SELECT IFNULL(MAX(id),0) FROM docs"));
        if(max<=_lastPublishedId || _lastPublishedId>0 && max-_lastPublishedId<LiveBatch && now-_lastPublishMs<30000)return;
        try { AppendLivePostings(cn,index,ct,_lastPublishedId==0?256:LiveBatch); }
        catch(LiveRevisionChanged) { _nextPostingCheck=now+30000;_commitsUntilProbe=-256; }

    }

    private void PublishPostingsWhenDirty(SqliteConnection cn,IndexEngine index,CancellationToken ct,bool final=true)
    {
        PrepareLivePostings(cn,ct);
        var current=ReadLiveView(cn);
        if(final && current.Ready && current.Json.Length!=0)return;
        try { while(AppendLivePostings(cn,index,ct,_lastPublishedId==0?256:LiveBatch))ct.ThrowIfCancellationRequested(); }
        catch(LiveRevisionChanged) { throw ChangedVolume(); }
        if(!final)return;
        var v=ReadLiveView(cn);
        lock(_postingGenerationGate)
        {
            ct.ThrowIfCancellationRequested();
            if(v.Json.Length>0)
            {
                // CURRENT is for pre-live readers. SQLite is authoritative for current readers.
                var m=JsonSerializer.Deserialize<Manifest>(v.Json)!;
                using var dead=cn.CreateCommand();dead.CommandText="SELECT doc FROM posting_gone ORDER BY doc";
                using(var r=dead.ExecuteReader()){var gone=new List<int>();while(r.Read())gone.Add(r.GetInt32(0)); m.Deleted=gone.ToArray();}
                Manifest.Commit(LiveDirectory(v.Folder),m);
            }
            Exec(cn,"UPDATE posting_checkpoint SET ready=NOT EXISTS(SELECT 1 FROM posting_gone JOIN docs ON docs.id=doc) WHERE id=1");
        }
        InvalidateQueries();
    }

    private sealed class LiveRevisionChanged : Exception { }

    private sealed class PostingInput(SqliteDataReader reader,NativeTokenizer words,CancellationToken token)
    {
        private static readonly SearchValues<byte> Breaks=SearchValues.Create(" \r\n\t\f!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~"u8);
        private readonly byte[] _plain=new byte[65536];

        // Only split where unicode61 sees a separator or our CJK preprocessing inserts one.
        private static int Boundary(ReadOnlySpan<byte> data)
        {
            int split=data.LastIndexOfAny(Breaks)+1;
            int half=data.Length/2;
            if(split>=half)return split;
            int cjk=PreparedUtf8.NextCjk(data[half..]);
            return cjk<0?split:half+cjk+3;
        }

        internal int Tokenize(Action<NativeTokenizer.ReadOnlySpanToken> receive,Action<double>? progress)
        {
            // SQLite owns this span until the next Read; GetBytes on a joined BLOB can copy the entire row.
            ReadOnlySpan<byte> source=SQLitePCL.raw.sqlite3_column_blob(reader.Handle,6);
            // Fast path: most bodies decompress within 64 KB in a single native call with zero handle alloc/dispose.
            if(source.Length>0 && source.Length<=49152 && BrotliDecoder.TryDecompress(source,_plain,out int fastWritten))
            {
                ReadOnlySpan<byte> fastChunk=_plain.AsSpan(0,fastWritten);
                if(fastChunk.StartsWith(Encoding.UTF8.Preamble))fastChunk=fastChunk[Encoding.UTF8.Preamble.Length..];
                if(!System.Text.Unicode.Utf8.IsValid(fastChunk))throw new InvalidDataException("Invalid UTF-8 document body");
                return words.RunDocumentUtf8(fastChunk,receive,progress,0);
            }
            int length=source.Length,buffered=0,expanded=0,position=0;
            var plain=_plain;
            using var decoder=new BrotliDecoder();
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var status=decoder.Decompress(source[..Math.Min(65536,source.Length)],plain.AsSpan(buffered),out int used,out int written);
                source=source[used..];buffered+=written;expanded+=written;
                if(expanded>ContentExtractor.MaxTextBytes || status==OperationStatus.InvalidData ||
                   status==OperationStatus.NeedMoreData && source.IsEmpty ||
                   status==OperationStatus.Done && !source.IsEmpty)
                    throw new InvalidDataException("Damaged compressed document body");
                if(status==OperationStatus.NeedMoreData && buffered<plain.Length)continue;
                bool done=status==OperationStatus.Done;
                int split=done?buffered:Boundary(plain.AsSpan(0,buffered));
                if(split==0&&!done)
                {
                    Array.Resize(ref plain,checked(plain.Length*2));
                    continue;
                }
                ReadOnlySpan<byte> chunk=plain.AsSpan(0,split);
                if(expanded==buffered && chunk.StartsWith(Encoding.UTF8.Preamble))chunk=chunk[Encoding.UTF8.Preamble.Length..];
                if(!System.Text.Unicode.Utf8.IsValid(chunk))throw new InvalidDataException("Invalid UTF-8 document body");
                position+=words.RunDocumentUtf8(chunk,receive,done&&expanded==buffered?progress:null,position);
                if(done)return position;
                buffered-=split;plain.AsSpan(split,buffered).CopyTo(plain);
                progress?.Invoke(Math.Min(.99,(length-source.Length)/(double)length));
            }
        }
    }

    private bool AppendLivePostings(SqliteConnection cn,IndexEngine index,CancellationToken ct,int limit)
    {
        var v=ReadLiveView(cn);
        using var cmd=cn.CreateCommand();
        bool shared=Scalar(cn,"SELECT type FROM sqlite_master WHERE name='doc_text'") as string=="view";
        cmd.CommandText=shared ? """
            SELECT d.id,d.vol,d.frn,d.size,d.mtime,d.nkey,b.zdata,r.k
            FROM docs d LEFT JOIN body_ref r ON r.id=d.id LEFT JOIN body_data b ON b.k=r.k
            WHERE d.id>@h ORDER BY d.id LIMIT @limit
            """ : """
            SELECT d.id,d.vol,d.frn,d.size,d.mtime,d.nkey,t.zdata
            FROM docs d LEFT JOIN doc_text t ON t.id=d.id WHERE d.id>@h ORDER BY d.id LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@h",v.High);cmd.Parameters.AddWithValue("@limit",limit);
        using var rd=cmd.ExecuteReader();
        if(!rd.Read())return false;
        long began=ActiveContentTicks;
        string key=v.Json.Length==0?Guid.NewGuid().ToString("N"):v.Folder;
        Directory.CreateDirectory(PostingsRoot);
        if((File.GetAttributes(PostingsRoot)&FileAttributes.ReparsePoint)!=0)throw new IOException("Untrusted Posting root");
        if(v.Json.Length==0)
        {
            lock(_postingGenerationGate)DeleteUnusedPostingFolders(null);
            string newDir=Directory.CreateDirectory(Path.Combine(PostingsRoot,key)).FullName;
            File.WriteAllText(Path.Combine(newDir,PostingMark),"QuickFind full-text generation");
        }
        string dir=LiveDirectory(key);
        var previous=v.Json.Length==0?new Manifest():JsonSerializer.Deserialize<Manifest>(v.Json)!;
        bool committed=false;
        try
        {
            int high=v.High, count=0;
            var deferred=new List<int>();
            long rawSourceBytes=0,activeSourceBytes=0;
            int processedDocs=0;
            bool appendEnding=false;
            bool trackPosition=PositionProgressActive;
            long nextProgress=Environment.TickCount64+300;
            using var words=new NativeTokenizer();
            if(trackPosition)BeginInFlightPosition();
            void SegmentWork(SegmentProgress pulse)
            {
                long bytes=rawSourceBytes+(appendEnding?0:(long)(activeSourceBytes*pulse.DocumentFraction));
                PositionWorkInFlight(processedDocs,bytes,(ActiveContentTicks-began)/(double)System.Diagnostics.Stopwatch.Frequency,
                    pulse.Buffered,pulse.Writing,pulse.Written);
            }
            var b=new SegmentBuilder(dir,words,startSegment:previous.Segments.Length,cancellation:ct,checkSpace:CheckProfileBudget,
                independentLex:true,progress:trackPosition?SegmentWork:null,
                inlineSingletons:true,adaptive:true);
            SegmentBuilder.TokenizeBody tokenize=new PostingInput(rd,words,ct).Tokenize;
            char lastVolChar='\0';
            VolumeIndex? lastVol=null;
            do
            {
                ct.ThrowIfCancellationRequested();
                if((count++ & 127)==0)
                {
                    CheckProfileBudget();IndexDiskSpace.Require(dir,64*1024*1024);
                    RebuildFlow.Current.Pace(ct);
                }
                high=rd.GetInt32(0);
                var volBlob=SQLitePCL.raw.sqlite3_column_blob(rd.Handle,1);
                char volChar=volBlob.Length>0?(char)volBlob[0]:'\0';
                var vol=volChar==lastVolChar&&lastVol!=null?lastVol:(lastVol=index.GetVolume(lastVolChar=volChar))??throw new LiveRevisionChanged();
                long frn=rd.GetInt64(2);
                string name;
                lock(vol)
                {
                    if(!vol.TryGetIndex(frn,out int i)||(uint)i>=(uint)vol.Count||vol.Nodes[i].Frn!=frn||
                        vol.Nodes[i].Size!=rd.GetInt64(3)||vol.Nodes[i].Modified!=rd.GetInt64(4))
                    { deferred.Add(high);continue; }
                    name=vol.GetName(i);long nk=rd.GetInt64(5);
                    if(nk!=0&&nk!=NameKey(name,vol.Serial)){deferred.Add(high);continue;}
                }
                bool hasBody=!rd.IsDBNull(6);
                activeSourceBytes=hasBody?Math.Clamp(rd.GetInt64(3),0,ContentExtractor.MaxTextBytes):0;
                long? bodyKey=shared&&!rd.IsDBNull(7)?rd.GetInt64(7):null;
                if(bodyKey!=null&&!hasBody)throw new InvalidDataException("Missing shared document body");
                if(hasBody)b.AddStored(high,name,bodyKey,tokenize);
                else b.Add(new Doc(high,name,string.Empty));
                rawSourceBytes+=activeSourceBytes;
                processedDocs=count;
                if(trackPosition && Environment.TickCount64>=nextProgress)
                {
                    nextProgress=Environment.TickCount64+300;
                    PositionWorkInFlight(count,rawSourceBytes,(ActiveContentTicks-began)/(double)System.Diagnostics.Stopwatch.Frequency,b.BufferedPositions);
                }
            }while(rd.Read());
            rd.Close();
            appendEnding=true;
            if(trackPosition)PositionWorkInFlight(count,rawSourceBytes,(ActiveContentTicks-began)/(double)System.Diagnostics.Stopwatch.Frequency,b.BufferedPositions);
            if(count>deferred.Count || v.Json.Length==0)b.Finish();
            var next=new Manifest { Segments=[..previous.Segments,..b.Segments],LexEnds=[..previous.LexEnds,..b.LexEnds] };
            next.Lexicon=LexBuilder.Name(next.Segments.Length);
            string json=JsonSerializer.Serialize(next);
            ct.ThrowIfCancellationRequested();
            lock(_postingGenerationGate)
            {
                ct.ThrowIfCancellationRequested();
                using var tx=cn.BeginTransaction();using var save=cn.CreateCommand();save.Transaction=tx;
                save.CommandText="UPDATE posting_live SET high=@h,manifest=@m WHERE id=1; UPDATE posting_checkpoint SET folder=@f,ready=0 WHERE id=1";
                save.Parameters.AddWithValue("@f",key);save.Parameters.AddWithValue("@m",json);save.Parameters.AddWithValue("@h",high);
                save.ExecuteNonQuery();
                if(deferred.Count>0)
                {
                    // Retired IDs with retained bodies force retry even if file metadata later reverts.
                    save.CommandText="INSERT OR IGNORE INTO posting_gone(doc) VALUES(@doc)";save.Parameters.Clear();
                    var doc=save.Parameters.AddWithValue("@doc",0);
                    foreach(int id in deferred){doc.Value=id;save.ExecuteNonQuery();}
                }
                tx.Commit();committed=true;
            }
            _deferredPublicationCount+=deferred.Count;
            _lastPublishedId=high;_lastPublishMs=Environment.TickCount64;InvalidateQueries();
            RecordPositionProgress(count,(ActiveContentTicks-began)/(double)System.Diagnostics.Stopwatch.Frequency,rawSourceBytes,b.SumPositions);
            NotifyChanged();return true;
        }
        finally
        {
            if(!committed)
            {
                if(previous.Segments.Length==0)DeletePostingFolder(dir);
                else RemoveUncommitted(dir,previous);
            }
        }
    }
}
