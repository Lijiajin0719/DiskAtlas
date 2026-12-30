using System.Collections;
using System.Diagnostics;
using System.IO.Enumeration;
using DiskAtlas.Core.Volume;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    internal static string PreparingStage=>L10n.T("准备清理","Preparing cleanup");
    internal static string LookupStage=>L10n.T("核对旧索引","Checking existing entries");
    internal static string CleanupStage=>L10n.T("清理失效索引","Removing stale entries");
    internal static string CheckingPaths=>L10n.T("核对索引路径","Checking indexed paths");
    private static string CatchUpStage=>L10n.T("补建已有文件","Indexing existing files");
    private static string NewStage=>L10n.T("索引新增文件","Indexing new files");
    internal event Action<long,double>? EntriesRemoved;
    private IndexService? _host;
    private AppConfig? _hostConfig;
    private SemaphoreSlim? _fileGate;
    internal static void BindFileIndex(IndexService service,AppConfig config,SemaphoreSlim gate)
    {
        var content=service.Content;
        content._host=service;
        content._hostConfig=config;
        content._fileGate=gate;
    }

    private static readonly DateTime _processStartUtc = DateTime.UtcNow;

    // A saved filename snapshot can be older than the application session. Refresh once
    // under the normal file-index lock. Never enable the user's periodic sync timer.
    private HashSet<char> CatchUpNames(IndexEngine engine,SqliteConnection cn,ContentSyncReport report,
        IProgress<(string,int,int)>? progress,CancellationToken ct,bool auto=false)
    {
        var fresh=new HashSet<char>();
        if(_host is not {} host||_fileGate is not {} gate||_hostConfig is not {} cfg||
           host.IsPaused||host.ActiveRebuild!=null||!gate.Wait(750,ct))return fresh;
        try{
            SetStatus(L10n.T("核对文件变更…","Checking file changes…"));
            foreach(var volume in host.Volumes.Volumes.ToArray()){
                ct.ThrowIfCancellationRequested();
                if(!volume.Indexed||!volume.IsNtfs||volume.IsNetwork||volume.NextUsn<=0||
                   volume.JournalId==0||engine.GetVolume(volume.Letter) is not {} current||
                   current.Serial!=volume.Serial)continue;
                try{
                    using var journal=UsnJournal.TryOpen(volume.Root,false);
                    if(!journal.IsOpen||!journal.Query(out var data,out _)||
                       (long)data.UsnJournalId!=volume.JournalId||volume.NextUsn<data.FirstUsn||
                       volume.NextUsn>data.NextUsn)continue;
                    long target=data.NextUsn;
                    if(target>volume.NextUsn){
                        RetireJournalDeletes(journal,volume,current,cn,report,progress,target,ct);
                    }
                    long initial=volume.NextUsn;
                    string stage=L10n.T($"同步 {volume.Letter} 盘变更",$"Syncing {volume.Letter} changes");
                    var watch=Stopwatch.StartNew();
                    while(volume.NextUsn<target){
                        ct.ThrowIfCancellationRequested();
                        long before=volume.NextUsn;
                        ChangeProgress(stage,before-initial,target-initial,watch);
                        var change=host.Volumes.Sync(volume,new JournalPulse(bytes=>{
                            ChangeProgress(stage,Math.Min(target-initial,before-initial+bytes),target-initial,watch);
                        }));
                        if(change.NeedsRebuild||change.Error.Length!=0||volume.NextUsn<=before)break;
                    }
                    if(volume.NextUsn>=target)fresh.Add(volume.Letter);
                }catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){
                    Log.Current.Warn($"Checking filename changes on {volume.Letter}: {e.Message}");
                }
            }
            if(engine.GetVolume('~') is { } previous && previous.Count>0){
                if(auto && previous.LastFullBuildUtc>=_processStartUtc && (DateTime.UtcNow-previous.LastFullBuildUtc).TotalSeconds<30){
                    fresh.Add('~');
                }else{
                    var roots=new List<string>();
                    if(host.RestrictedMode&&cfg.IndexUserProfile)roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                    roots.AddRange(cfg.IncludeDirectories);
                    if(roots.Count!=0&&roots.All(Directory.Exists)){
                        var excludes=cfg.ExcludedDirectories.Where(p=>!string.IsNullOrWhiteSpace(p))
                            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        UpdateContentProgress(CheckingPaths,0,0,0,0,true,PendingOcr);
                        var updated=host.Volumes.BuildScan('~',previous.Root,roots,excludes,null,ct);
                        ct.ThrowIfCancellationRequested();
                        if(updated!=null&&ReferenceEquals(engine.GetVolume('~'),previous)){
                            engine.ReplaceVolume('~',updated);
                            fresh.Add('~');
                        }
                    }
                }
            }
        }finally{gate.Release();}
        return fresh;
    }

    private sealed class JournalPulse(Action<long> report):IProgress<ScanWork>
    {
        private long next;
        public void Report(ScanWork work){
            long now=Environment.TickCount64;
            if(now<next&&work.BytesDone<work.BytesTotal)return;
            next=now+120;
            report(work.BytesDone);
        }
    }

    private void ChangeProgress(string stage,long bytes,long total,Stopwatch watch)
    {
        double rate=bytes/Math.Max(.001,watch.Elapsed.TotalSeconds);
        double left=rate>0?Math.Max(0,total-bytes)/rate:0;
        UpdateContentProgress(stage,bytes,total,left,left,bytes==0,PendingOcr,rate);
        SetStatus(stage);
    }

    // A read-only pass over the outstanding journal finds deleted FRNs without running
    // watchers, replaying renames or advancing the durable file checkpoint.
    private void RetireJournalDeletes(UsnJournal journal,VolumeInfo volume,VolumeIndex current,SqliteConnection cn,
        ContentSyncReport report,IProgress<(string,int,int)>? progress,long target,CancellationToken ct)
    {
        long cursor=volume.NextUsn,begin=cursor;
        byte[] buffer=new byte[512*1024];
        var ids=new HashSet<int>();
        using var lookup=cn.CreateCommand();
        lookup.CommandText="SELECT id FROM docs WHERE vol=@v AND frn=@f";
        lookup.Parameters.AddWithValue("@v",volume.Letter.ToString());
        var frn=lookup.Parameters.AddWithValue("@f",0L);
        string stage=L10n.T($"核对 {volume.Letter} 盘删除记录",$"Checking {volume.Letter} deletions");
        var watch=Stopwatch.StartNew();
        long nextTick=0;
        while(cursor<target){
            ct.ThrowIfCancellationRequested();
            var changes=journal.ReadIncremental(volume.JournalId,cursor,buffer,out long next);
            if(next<=cursor||journal.LastError!=0)break;
            foreach(var change in changes){
                if((change.Reason&0x200u)==0||change.IsDirectory||change.Usn>=target)continue;
                string? path=null;
                lock(current){
                    if(current.TryGetIndex(change.Frn,out int i)&&(uint)i<(uint)current.Count)
                        path=current.GetPath(i);
                }
                // A rename or replacement at the same path needs normal reconciliation.
                if(path!=null&&!ConfirmMissing(path))continue;
                frn.Value=change.Frn;
                if(lookup.ExecuteScalar() is long id)ids.Add(checked((int)id));
            }
            cursor=Math.Min(next,target);
            if(Environment.TickCount64>=nextTick||cursor==target){
                nextTick=Environment.TickCount64+120;
                ChangeProgress(stage,cursor-begin,target-begin,watch);
            }
        }
        if(ids.Count==0)return;
        BeforeContentWrite(cn,ct);
        Exec(cn,"UPDATE posting_checkpoint SET ready=0 WHERE id=1; DELETE FROM sync_state WHERE id=1");
        using var writer=new PostingWriter(cn,1);
        RetireEntries(cn,writer,ids.Order().ToList(),report,progress,ct);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="GetFileAttributesW",CharSet=System.Runtime.InteropServices.CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern uint PathAttributes(string path);

    private static bool ConfirmMissing(string path)
    {
        try{
            if(!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\",StringComparison.Ordinal))return false;
            if(path.Length>=248)path=@"\\?\"+Path.GetFullPath(path);
            if(PathAttributes(path)!=uint.MaxValue)return false;
            int error=System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            return error is 2 or 3 && Directory.Exists(Path.GetPathRoot(path));
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
        return false;
    }

    // No complete change journal: enumerate each indexed parent once, without reading
    // file bodies or walking unrelated subtrees. Recheck misses outside the volume lock.
    private void VerifyNames(Plan p,IndexEngine engine,CancellationToken token,Action<int> advance)
    {
        if(p.Prior==null)return;
        var v=p.Volume;
        int[] heads=new int[v.Directories.Count],links=new int[p.Count];
        var other=new List<int>();
        for(int i=0;i<p.Count;i++){
            if(p.Prior[i]==0)continue;
            int d=p.Nodes[i].DirId;
            if((uint)d>=(uint)heads.Length||p.Names[i].AsSpan().IndexOfAny('\\','/')>=0){other.Add(i);continue;}
            links[i]=heads[d];heads[d]=i+1;
        }
        void Check(int i){
            string path;
            lock(v){
                if(!p.IsStable(engine))throw ChangedVolume();
                int j=v.IndexOfFrn(p.Nodes[i].Frn);
                if((uint)j>=(uint)v.Count)return;
                path=v.GetPath(j);
            }
            if(!ConfirmMissing(path))return;
            lock(p)(p.Missing??=new BitArray(p.Count))[i]=true;
        }
        foreach(int i in other){token.ThrowIfCancellationRequested();Check(i);advance(1);}
        var options=new EnumerationOptions{AttributesToSkip=0,IgnoreInaccessible=false,RecurseSubdirectories=false,BufferSize=4096};
        int workers=Math.Clamp(RebuildFlow.Current.Parsers,4,12);
        void CheckDirectory(int d,HashSet<string> names){
            int start=heads[d];
            if(start==0)return;
            token.ThrowIfCancellationRequested();
            if(links[start-1]==0){Check(start-1);advance(1);return;}
            int count=0;
            for(int n=start;n!=0;n=links[n-1])count++;
            try{
                string directory;
                lock(v){
                    if(!p.IsStable(engine))throw ChangedVolume();
                    directory=v.Directories[d];
                }
                if(!Path.IsPathFullyQualified(directory)||directory.StartsWith(@"\\",StringComparison.Ordinal))return;
                names.Clear();
                try{
                    foreach(string name in new FileSystemEnumerable<string>(directory,
                        (ref FileSystemEntry file)=>file.FileName.ToString(),options)){
                        if((names.Count&1023)==0)token.ThrowIfCancellationRequested();
                        names.Add(name);
                    }
                }catch(DirectoryNotFoundException){names.Clear();}
                catch(Exception e)when(e is IOException or UnauthorizedAccessException or NotSupportedException){return;}
                for(int n=start;n!=0;n=links[n-1])if(!names.Contains(p.Names[n-1]))Check(n-1);
            }finally{advance(count);}
        }
        if(heads.Length<1024||workers==1){
            var names=new HashSet<string>(StringComparer.Ordinal);
            for(int d=0;d<heads.Length;d++)CheckDirectory(d,names);
        }else{
            try{
                Parallel.For(0,heads.Length,new ParallelOptions{CancellationToken=token,MaxDegreeOfParallelism=workers},
                    ()=>new HashSet<string>(StringComparer.Ordinal),(d,_,names)=>{CheckDirectory(d,names);return names;},_=>{});
            }catch(AggregateException ex){token.ThrowIfCancellationRequested();throw ex.Flatten().InnerExceptions[0];}
        }
    }

    private void RetireEntries(SqliteConnection cn,PostingWriter writer,List<int> ids,ContentSyncReport report,
        IProgress<(string,int,int)>? progress,CancellationToken ct)
    {
        if(ids.Count==0)return;
        long started=Stopwatch.GetTimestamp();
        int done=0;
        void Report(){
            double seconds=Stopwatch.GetElapsedTime(started).TotalSeconds;
            double rate=done/Math.Max(.001,seconds);
            double eta=done==0?0:(ids.Count-done)/rate;
            UpdateContentProgress(CleanupStage,done,ids.Count,eta,eta,done==0,PendingOcr,rate);
            SetStatus(L10n.T($"清理失效索引 {done:N0}/{ids.Count:N0}",$"Removing stale entries {done:N0}/{ids.Count:N0}"));
            progress?.Report(("remove",done,ids.Count));
        }
        Report();
        try{
            int batch=128;
            while(done<ids.Count){
                YieldIfBusy(ct);BeforeContentWrite(cn,ct);
                long begin=Stopwatch.GetTimestamp();
                int end=Math.Min(done+batch,ids.Count);
                using(var tx=cn.BeginTransaction()){
                    ct.ThrowIfCancellationRequested();
                    writer.DeleteBatch(tx,ids,done,end);
                    ct.ThrowIfCancellationRequested();
                    tx.Commit();
                }
                Interlocked.Add(ref _lastIndexedDocs,done-end);
                report.Deleted+=end-done;
                done=end;
                InvalidateQueries();
                Report();
                double ms=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                batch=Math.Clamp((int)(batch*100/Math.Max(1,ms)),128,2048);
            }
        }finally{
            if(done!=0){
                Log.Current.Info($"Text index cleanup: {done}/{ids.Count} committed in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
                try{EntriesRemoved?.Invoke(done,done/Math.Max(.001,Stopwatch.GetElapsedTime(started).TotalSeconds));}
                catch(InvalidOperationException){}
                NotifyChanged();
            }
        }
    }
}
