using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiskAtlas.Core.Content.Postings;
internal sealed record Phrase(string Text,bool Prefix=false,int Column=-1);
internal sealed record Recipe(string Label,string Match,Phrase[] P,Func<int[],bool> MatchDoc,int[]? ScoreIds=null,int Near=0,Func<int[],int,bool>? Score=null,bool MatchAll=false,bool NoRank=false,int[]? MustIds=null);
internal readonly record struct Ranked(int Id,double Score);
internal sealed class PostingReader : IDisposable
{
    private readonly PackedBase? _bundle;
    private static int ReadLanes=>Math.Clamp(Environment.ProcessorCount,4,
        DiskAtlas.Infra.IndexMemoryPressure.Read().Free>=2500L*1024*1024?12:6);
    private SegmentReader[] _r;
    private string[] _names;
    private readonly ReaderWindow<SegmentReader> _segments=new(32,s=>s.Activate());
    private readonly ReaderWindow<DiskLex> _lexicons=new(16,l=>l.Activate());
    private readonly NativeTokenizer _tokenizer;
    private DiskLex[] _lex;
    private int[] _ends;
    private readonly Dictionary<int,(int Generation,int Seg)>? _active;
    private readonly Dictionary<int,DocMeta>? _docs;
    private int _count;
    private int _maxDocId;
    public double Average{get;private set;}
    private long _totalLength;
    internal PostingReader(string root,NativeTokenizer tokenizer,Manifest? manifest=null)
    {
        _tokenizer=tokenizer;
        var m=manifest??System.Text.Json.JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(Path.Combine(root,"CURRENT.json")))??throw new InvalidDataException("manifest");
        if(m.Version!=2||m.Segments.Any(s=>!System.Text.RegularExpressions.Regex.IsMatch(s,"^segment-[0-9]{3,6}$")))throw new InvalidDataException("manifest version");
        if(m.Lexicon!=LexBuilder.Name(m.Segments.Length))throw new InvalidDataException("manifest lexicon");
        _names=m.Segments;
        _ends=m.LexEnds;
        if(_ends.Length==0||_ends[^1]!=m.Segments.Length||_ends[0]<0||
            _ends.Zip(_ends.Skip(1)).Any(x=>x.First>=x.Second))throw new InvalidDataException("lexicon groups");
        _bundle=PackedBase.TryOpen(root);
        try
        {
            if(_bundle==null && _ends.Length>=8)
            {
                _lex=new DiskLex[_ends.Length]; _r=new SegmentReader[m.Segments.Length];
                try {
                    Parallel.For(0,_lex.Length+_r.Length,new ParallelOptions{MaxDegreeOfParallelism=ReadLanes},i=>{
                        if(i<_lex.Length)_lex[i]=new DiskLex(Path.Combine(root,LexBuilder.Name(_ends[i])),true);
                        else {int j=i-_lex.Length;_r[j]=new SegmentReader(Path.Combine(root,m.Segments[j]),true);}
                    });
                } catch(AggregateException e){throw e.Flatten().InnerExceptions[0];}
            }
            else {
            _lex=_ends.Select(e=>new DiskLex(Path.Combine(root,LexBuilder.Name(e)),true,_bundle)).ToArray();
            _r=m.Segments.Select(s=>new SegmentReader(Path.Combine(root,s),true,_bundle)).ToArray();
            }
        }
        catch{_bundle?.Dispose();throw;}
        bool disjoint=m.Deleted.Length==0;
        int prevId=0;
        long lengths=0;
        foreach(var segment in _r)
        {
            foreach(var doc in segment.Docs)
            {
                if(doc.Id<=prevId)disjoint=false;
                if(doc.Id>_maxDocId)_maxDocId=doc.Id;
                prevId=doc.Id;
                lengths+=doc.Length;
            }
        }
        if(disjoint)
        {
            _totalLength=lengths;
            _count=_r.Sum(r=>r.Docs.Length);
            Average=_count==0?0:(double)lengths/_count;
            return;
        }

        _active=[];
        _docs=[];
        var deleted=new HashSet<int>(m.Deleted);
        for(int si=0;si<_r.Length;si++)
        {
            foreach(var doc in _r[si].Docs)
            {
                if(deleted.Contains(doc.Id))continue;
                if(_active.TryGetValue(doc.Id,out var prev)&&prev.Generation>=doc.Generation)continue;
                _active[doc.Id]=(doc.Generation,si);_docs[doc.Id]=doc;
            }
        }
        _count=_docs.Count;
        _totalLength=_docs.Values.Sum(d=>(long)d.Length);
        Average=_count==0?0:(double)_totalLength/_count;
    }
    internal (int Segments,int Lexicons) OpenWindowCounts=>(_segments.Count,_lexicons.Count);
    private sealed class ReaderWindow<T>(int capacity, Action<T> activate) where T:class, IDisposable
    {
        private readonly Dictionary<T,LinkedListNode<T>> _open=[];
        private readonly LinkedList<T> _recent=[];
        internal int Count=>_open.Count;
        internal void Touch(T item)
        {
            if(_open.TryGetValue(item,out var n)){activate(item);_recent.Remove(n);_recent.AddFirst(n);return;}
            if(_open.Count==capacity){var tail=_recent.Last!;_recent.RemoveLast();_open.Remove(tail.Value);tail.Value.Dispose();}
            activate(item);_open[item]=_recent.AddFirst(item);
        }
    }

    internal bool TryExtend(string root,Manifest m)
    {
        if(_active!=null||m.Version!=2||m.Deleted.Length!=0||m.Segments.Length<=_r.Length||
           m.LexEnds.Length<=_ends.Length||!m.Segments.AsSpan(0,_r.Length).SequenceEqual(_names)||
           !m.LexEnds.AsSpan(0,_ends.Length).SequenceEqual(_ends)||m.LexEnds[^1]!=m.Segments.Length||
           m.Lexicon!=LexBuilder.Name(m.Segments.Length))return false;
        if(m.Segments.Skip(_r.Length).Any(n=>!System.Text.RegularExpressions.Regex.IsMatch(n,"^segment-[0-9]{3,6}$")) ||
            m.LexEnds.Zip(m.LexEnds.Skip(1)).Any(p=>p.First>=p.Second))throw new InvalidDataException("Invalid posting segment extension");
        var added=m.Segments.Skip(_r.Length).Select(s=>new SegmentReader(Path.Combine(root,s),true)).ToArray();
        int last=_r.Length==0||_r[^1].Docs.Length==0?0:_r[^1].Docs[^1].Id;
        int count=0;long total=0;
        foreach(var s in added)foreach(var d in s.Docs){if(d.Id<=last)return false;last=d.Id;total+=d.Length;count++;}
        var lex=m.LexEnds.Skip(_ends.Length).Select(e=>new DiskLex(Path.Combine(root,LexBuilder.Name(e)),true)).ToArray();
        _recentRanks.Clear();_r=[.._r,..added];_lex=[.._lex,..lex];_ends=m.LexEnds;_names=m.Segments;
        if(last>_maxDocId)
        {
            _maxDocId=last;
            if(_retiredBits!=null)
            {
                if(_maxDocId<=16_777_216)
                {
                    int need=(_maxDocId>>6)+1;
                    if(need>_retiredBits.Length)Array.Resize(ref _retiredBits,need);
                }
                else _retiredBits=null;
            }
        }
        _count+=count;_totalLength+=total;Average=_count==0?0:(double)_totalLength/_count;return true;
    }

    internal Dictionary<int,TermHit> Term(string token,bool prefix,bool positions,int? seek=null,CancellationToken cancellation=default)
    {
        var result=new Dictionary<int,TermHit>();
        int group=-1, end=0;
        int[] ids=[];
        for(int i=0;i<_r.Length;i++)
        {
            if(i>=end)
            {
                group++;end=_ends[group];
                var lex=_lex[group];
                if(prefix)
                {
                    if(!lex.MightContain(token,true)){ids=[];}
                    else{_lexicons.Touch(lex);ids=lex.Prefix(token).ToArray();Array.Sort(ids);}
                }
                else if(lex.TryFindCached(token,out int cachedKey))
                {
                    ids=cachedKey<0?[]:[cachedKey];
                }
                else if(!lex.MightContain(token,false))
                {
                    ids=[];
                }
                else
                {
                    _lexicons.Touch(lex);
                    int key=lex.Find(token);ids=key<0?[]:[key];
                }
            }
            if(ids.Length==0){i=end-1;continue;}
            if(seek is int doc)
            {
                if(_active!=null && (!_active.TryGetValue(doc,out var state)||state.Seg!=i))continue;
                if(_active==null && (_r[i].Docs.Length==0||doc<_r[i].Docs[0].Id||doc>_r[i].Docs[^1].Id))continue;
            }
            _segments.Touch(_r[i]);
            foreach(int key in ids){cancellation.ThrowIfCancellationRequested();_r[i].Read(key,result,positions,_active,i,seek); }
        }
        if(prefix&&positions)Normalize(result);
        return result;
    }
    private static void Normalize(Dictionary<int,TermHit> result)
    {
        {
            foreach(var t in result.Values)
            {
                t.Header=Unique(t.Header);t.Body=Unique(t.Body);
                t.Hc=t.Header?.Count??0;t.Bc=t.Body?.Count??0;
            }
        }
        static List<int>? Unique(List<int>? a)
        {
            if(a==null||a.Count<2)return a;
            a.Sort();
            int j=1;
            for(int i=1;i<a.Count;i++)if(a[i]!=a[j-1])a[j++]=a[i];
            if(j<a.Count)a.RemoveRange(j,a.Count-j);
            return a;
        }
    }

    internal IEnumerable<(string Term,int Id,int Field,int Pos)> Vocab()
    {
        foreach(string term in _lex.SelectMany(l=>{_lexicons.Touch(l);return l.All().Select(x=>x.Text);}).Distinct(StringComparer.Ordinal))
            foreach(var (id,one) in Term(term,false,true).OrderBy(x=>x.Key))
            {
                if(one.Header!=null)foreach(int a in one.Header)yield return (term,id,0,a);
                if(one.Body!=null)foreach(int a in one.Body)yield return (term,id,1,a);
            }
    }

    private Dictionary<int,TermHit> PhraseCounts(Phrase p,bool positions,CancellationToken cancellation)
    {
        string[] tokens=_tokenizer.Terms(p.Text);
        if(tokens.Length==0)return [];
        // Independent lexicons can be visited concurrently. Never share the packed-base stream.
        if(_bundle==null && _ends.Length>=64 && _active==null && tokens.Length<=32 && _r.All(s=>s.Docs.Length>0))
        {
            var parts=new Dictionary<int,TermHit>?[_ends.Length];
            try
            {
                Parallel.For(0,parts.Length,new ParallelOptions{MaxDegreeOfParallelism=ReadLanes,CancellationToken=cancellation},group=>{
                    var lex=_lex[group];
                    int[] keys=new int[tokens.Length];int[]? prefixIds=null;
                    uint needOpen=0;
                    for(int j=0;j<tokens.Length;j++)
                    {
                        if(p.Prefix&&j==tokens.Length-1)
                        {
                            if(!lex.MightContain(tokens[j],true))return;
                            needOpen|=1u<<j;
                        }
                        else if(lex.TryFindCached(tokens[j],out int cachedKey))
                        {
                            if(cachedKey<0)return;
                            keys[j]=cachedKey;
                        }
                        else
                        {
                            if(!lex.MightContain(tokens[j],false))return;
                            needOpen|=1u<<j;
                        }
                    }
                    if(needOpen!=0)
                    {
                        try {
                            lex.Activate();
                            for(int j=0;j<tokens.Length;j++){
                                if((needOpen&(1u<<j))==0)continue;
                                if(p.Prefix&&j==tokens.Length-1){
                                    prefixIds=lex.Prefix(tokens[j]).ToArray();
                                    if(prefixIds.Length==0)return;
                                    Array.Sort(prefixIds);
                                }else if((keys[j]=lex.Find(tokens[j]))<0)return;
                            }
                        } finally {lex.Dispose();}
                    }
                    Dictionary<int,TermHit> result=new();
                    List<int>? dead=null;
                    Span<int> dfs=keys.Length>1?stackalloc int[keys.Length]:default;
                    Span<int> ord=keys.Length>1?stackalloc int[keys.Length]:default;
                    var metas=keys.Length>1?new TermMeta[keys.Length]:null;
                    for(int i=group==0?0:_ends[group-1];i<_ends[group];i++){
                        cancellation.ThrowIfCancellationRequested();
                        var seg=_r[i];
                        try {
                            if(keys.Length==1)
                            {
                                if(prefixIds==null)
                                {
                                    if(seg.TryMeta(keys[0],out var m0))
                                        seg.ReadMeta(m0,result,positions,null,i,null);
                                }
                                else foreach(int k in prefixIds)
                                {
                                    cancellation.ThrowIfCancellationRequested();
                                    if(seg.TryMeta(k,out var mk))
                                        seg.ReadMeta(mk,result,positions,null,i,null);
                                }
                                continue;
                            }
                            MatchPhraseInSegment(seg,i,keys,prefixIds,positions,p,result,ref dead,dfs,ord,metas!,cancellation);
                        } finally {seg.Dispose();}
                    }
                    if(keys.Length==1&&positions&&prefixIds!=null)Normalize(result);
                    parts[group]=result;
                });
            } catch(AggregateException e){throw e.Flatten().InnerExceptions[0];}
            var merged=new Dictionary<int,TermHit>(parts.Sum(x=>x?.Count??0));
            foreach(var part in parts)if(part!=null)foreach(var row in part)merged.Add(row.Key,row.Value);
            return merged;
        }
        if(tokens.Length==1)return Term(tokens[0],p.Prefix,positions,cancellation:cancellation);
        if(_active==null && tokens.Length<=32)
        {
            var seqResult=new Dictionary<int,TermHit>();
            int[] keys=new int[tokens.Length];
            int[]? prefixIds=null;
            Span<int> dfs=stackalloc int[tokens.Length];
            Span<int> ord=stackalloc int[tokens.Length];
            var metas=new TermMeta[tokens.Length];
            List<int>? dead=null;
            int groupStart=0;
            for(int g=0;g<_ends.Length;g++)
            {
                int groupEnd=_ends[g];
                var lex=_lex[g];
                prefixIds=null;
                uint needOpen=0;
                bool lexMiss=false;
                for(int j=0;j<tokens.Length;j++)
                {
                    if(p.Prefix&&j==tokens.Length-1)
                    {
                        if(!lex.MightContain(tokens[j],true)){lexMiss=true;break;}
                        needOpen|=1u<<j;
                    }
                    else if(lex.TryFindCached(tokens[j],out int cachedKey))
                    {
                        if(cachedKey<0){lexMiss=true;break;}
                        keys[j]=cachedKey;
                    }
                    else
                    {
                        if(!lex.MightContain(tokens[j],false)){lexMiss=true;break;}
                        needOpen|=1u<<j;
                    }
                }
                if(!lexMiss && needOpen!=0)
                {
                    _lexicons.Touch(lex);
                    for(int j=0;j<tokens.Length;j++)
                    {
                        if((needOpen&(1u<<j))==0)continue;
                        if(p.Prefix&&j==tokens.Length-1)
                        {
                            prefixIds=lex.Prefix(tokens[j]).ToArray();
                            if(prefixIds.Length==0){lexMiss=true;break;}
                            Array.Sort(prefixIds);
                        }
                        else if((keys[j]=lex.Find(tokens[j]))<0){lexMiss=true;break;}
                    }
                }
                if(!lexMiss)
                {
                    for(int i=groupStart;i<groupEnd;i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var seg=_r[i];
                        _segments.Touch(seg);
                        MatchPhraseInSegment(seg,i,keys,prefixIds,positions,p,seqResult,ref dead,dfs,ord,metas,cancellation);
                    }
                }
                groupStart=groupEnd;
            }
            return seqResult;
        }
        var sets=new Dictionary<int,TermHit>[tokens.Length];
        for(int i=0;i<tokens.Length;i++)
        {
            sets[i]=Term(tokens[i],p.Prefix&&i==tokens.Length-1,true,cancellation:cancellation);
            if(sets[i].Count==0)return [];
        }
        var keep=new Dictionary<int,TermHit>();
        Intersect(sets,keep,positions,cancellation,p);
        return keep;
    }
    private static void MatchPhraseInSegment(SegmentReader seg,int segIndex,int[] keys,int[]? prefixIds,bool positions,Phrase p,
        Dictionary<int,TermHit> result,ref List<int>? dead,Span<int> dfs,Span<int> ord,TermMeta[] metas,CancellationToken cancellation)
    {
        List<TermMeta>? segPrefixMetas=null;
        for(int j=0;j<keys.Length;j++)
        {
            ord[j]=j;
            if(prefixIds!=null && j==keys.Length-1)
            {
                int sumDf=0;
                foreach(int k in prefixIds)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if(seg.TryMeta(k,out var mk))
                    {
                        (segPrefixMetas??=new()).Add(mk);
                        sumDf+=mk.Df;
                    }
                }
                if(sumDf==0)return;
                dfs[j]=sumDf;
            }
            else
            {
                if(!seg.TryMeta(keys[j],out var mj))return;
                metas[j]=mj;
                dfs[j]=mj.Df;
            }
        }
        for(int a=1;a<keys.Length;a++)
        {
            int curOrd=ord[a],curDf=dfs[curOrd],b=a-1;
            while(b>=0 && dfs[ord[b]]>curDf){ord[b+1]=ord[b];b--;}
            ord[b+1]=curOrd;
        }
        int t0=ord[0];
        var cands=new Dictionary<int,TermHit>(Math.Min(dfs[t0],4096));
        if(prefixIds!=null && t0==keys.Length-1)
        {
            foreach(var mk in segPrefixMetas!)
            {
                cancellation.ThrowIfCancellationRequested();
                seg.ReadMeta(mk,cands,true,null,segIndex,null);
            }
            Normalize(cands);
        }
        else seg.ReadMeta(metas[t0],cands,true,null,segIndex,null);
        if(cands.Count==0)return;
        int minDoc=int.MaxValue,maxDoc=int.MinValue;
        dead?.Clear();
        foreach(var (docId,cand) in cands)
        {
            if(p.Column==1)cand.Header=null;
            else if(cand.Header!=null && t0>0)ShiftStarts(ref cand.Header,t0);
            if(p.Column==0)cand.Body=null;
            else if(cand.Body!=null && t0>0)ShiftStarts(ref cand.Body,t0);
            if(cand.Header==null && cand.Body==null)(dead??=new()).Add(docId);
            else { if(docId<minDoc)minDoc=docId; if(docId>maxDoc)maxDoc=docId; }
        }
        if(dead!=null)foreach(int id in dead)cands.Remove(id);
        if(cands.Count==0)return;
        for(int step=1;step<keys.Length;step++)
        {
            cancellation.ThrowIfCancellationRequested();
            int tk=ord[step];
            var next=new Dictionary<int,TermHit>(Math.Min(cands.Count,dfs[tk]));
            if(prefixIds!=null && tk==keys.Length-1)
            {
                foreach(var mk in segPrefixMetas!)
                {
                    cancellation.ThrowIfCancellationRequested();
                    seg.ReadMeta(mk,next,true,null,segIndex,null,cands,minDoc,maxDoc);
                }
                Normalize(next);
            }
            else seg.ReadMeta(metas[tk],next,true,null,segIndex,null,cands,minDoc,maxDoc);
            if(next.Count==0){cands.Clear();return;}
            int nextMin=int.MaxValue,nextMax=int.MinValue;
            dead?.Clear();
            foreach(var (docId,cand) in cands)
            {
                if(!next.TryGetValue(docId,out var hit))
                {
                    (dead??=new()).Add(docId);
                    continue;
                }
                if(cand.Header!=null)IntersectField(ref cand.Header,hit.Header,tk);
                if(cand.Body!=null)IntersectField(ref cand.Body,hit.Body,tk);
                if(cand.Header==null && cand.Body==null)(dead??=new()).Add(docId);
                else { if(docId<nextMin)nextMin=docId; if(docId>nextMax)nextMax=docId; }
            }
            if(dead!=null)foreach(int id in dead)cands.Remove(id);
            if(cands.Count==0)return;
            minDoc=nextMin;maxDoc=nextMax;
        }
        foreach(var (docId,cand) in cands)
        {
            cand.Hc=cand.Header?.Count??0;
            cand.Bc=cand.Body?.Count??0;
            if(!positions){cand.Header=null;cand.Body=null;}
            result.Add(docId,cand);
        }
    }
    private static void ShiftStarts(ref List<int>? list,int delta)
    {
        var a=list!;
        var span=CollectionsMarshal.AsSpan(a);
        int w=0;
        for(int i=0;i<span.Length;i++)
        {
            int v=span[i]-delta;
            if(v>=0)span[w++]=v;
        }
        if(w==0)list=null;
        else if(w<a.Count)a.RemoveRange(w,a.Count-w);
    }
    private static void IntersectField(ref List<int>? starts,List<int>? other,int delta)
    {
        if(other==null||other.Count==0){starts=null;return;}
        var a=starts!;
        var s1=CollectionsMarshal.AsSpan(a);
        var s2=CollectionsMarshal.AsSpan(other);
        int i=0,j=0,w=0;
        while(i<s1.Length&&j<s2.Length)
        {
            int goal=s1[i]+delta,v=s2[j];
            if(goal<v){i++;continue;}
            if(goal>v){j++;continue;}
            s1[w++]=s1[i];
            i++;j++;
        }
        if(w==0)starts=null;
        else if(w<a.Count)a.RemoveRange(w,a.Count-w);
    }
    private static void Intersect(Dictionary<int,TermHit>[] sets,Dictionary<int,TermHit> keep,bool positions,CancellationToken cancellation,Phrase p)
    {
        int anchor=0;
        for(int i=1;i<sets.Length;i++)if(sets[i].Count<sets[anchor].Count)anchor=i;
        TermHit[] hits=new TermHit[sets.Length];
        foreach(var (id,anchorHit) in sets[anchor])
        {
            cancellation.ThrowIfCancellationRequested();
            hits[anchor]=anchorHit;bool pass=true;
            for(int i=0;i<sets.Length;i++)
            {
                if(i==anchor)continue;
                if(!sets[i].TryGetValue(id,out hits[i]!)){pass=false;break;}
            }
            if(!pass)continue;
            var first=hits[0];
            var found=new TermHit {DocLength=first.DocLength};
            if(p.Column!=1)found.Hc=Count(0,positions,ref found.Header);
            if(p.Column!=0)found.Bc=Count(1,positions,ref found.Body);
            if(found.Hc+found.Bc!=0)keep.Add(id,found);
            int Count(int field,bool retain,ref List<int>? outList)
            {
                var starts=field==0?first.Header:first.Body;
                if(starts==null)return 0;
                int count=0;
                if(hits.Length==2)
                {
                    var follow=field==0?hits[1].Header:hits[1].Body;
                    if(follow==null)return 0;
                    var sFirst=CollectionsMarshal.AsSpan(starts);
                    var sSecond=CollectionsMarshal.AsSpan(follow);
                    int i=0,j=0;
                    while(i<sFirst.Length&&j<sSecond.Length)
                    {
                        int n=sFirst[i]+1,m=sSecond[j];
                        if(n<m){i++;continue;}
                        if(n>m){j++;continue;}
                        count++;if(retain)(outList??=[]).Add(sFirst[i]);
                        i++;j++;
                    }
                    return count;
                }
                int[] offsets=new int[hits.Length];
                foreach(int start in starts)
                {
                    bool yes=true;
                    for(int j=1;j<hits.Length;j++)
                    {
                        var hay=field==0?hits[j].Header:hits[j].Body;
                        if(hay==null)return 0;
                        int k=offsets[j], goal=start+j;
                        while(k<hay.Count&&hay[k]<goal)k++;
                        if(k==hay.Count)return count;
                        offsets[j]=k;
                        if(hay[k]!=goal){yes=false;break;}
                    }
                    if(yes){count++;if(retain)(outList??=[]).Add(start);}
                }
                return count;
            }
        }
    }

    private readonly HashSet<int> _retired=[];
    private ulong[]? _retiredBits;
    private long _retiredLength;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsRetired(int id)
    {
        if(_retired.Count==0)return false;
        if(_retiredBits is { } bits && (uint)id<(uint)(bits.Length<<6))
            return (bits[id>>6]&(1UL<<(id&63)))!=0;
        return _retired.Contains(id);
    }
    private void MarkRetired(int id,int length)
    {
        if(!_retired.Add(id))return;
        _retiredLength+=length;
        if(_retiredBits is null && _maxDocId is >0 and <=16_777_216)
            _retiredBits=new ulong[(_maxDocId>>6)+1];
        if(_retiredBits is { } bits && (uint)id<(uint)(bits.Length<<6))
            bits[id>>6]|=1UL<<(id&63);
    }
    internal void Retire(int id)
    {
        _recentRanks.Clear();if(IsRetired(id))return;
        if(_docs!=null)
        {
            if(_docs.TryGetValue(id,out var d))MarkRetired(id,d.Length);
            return;
        }
        int lo=0,hi=_r.Length-1;
        while(lo<=hi)
        {
            int k=lo+((hi-lo)>>1);var docs=_r[k].Docs;
            if(docs.Length==0||id>docs[^1].Id){lo=k+1;continue;}
            if(id<docs[0].Id){hi=k-1;continue;}
            int l=0,h=docs.Length-1;
            while(l<=h){int j=l+((h-l)>>1);var d=docs[j];if(id<d.Id)h=j-1;else if(id>d.Id)l=j+1;else{MarkRetired(id,d.Length);return;}}
            break;
        }
    }
    internal void RetireBulk(List<int> ids,CancellationToken token=default)
    {
        if(ids.Count==0)return;
        _recentRanks.Clear();
        if(_docs!=null)
        {
            foreach(int id in ids)
            {
                if(!IsRetired(id) && _docs.TryGetValue(id,out var d))MarkRetired(id,d.Length);
            }
            return;
        }
        ids.Sort();
        int idx=0,total=ids.Count;
        for(int si=0;si<_r.Length && idx<total;si++)
        {
            token.ThrowIfCancellationRequested();
            var docs=_r[si].Docs;
            if(docs.Length==0)continue;
            int minSeg=docs[0].Id,maxSeg=docs[^1].Id;
            while(idx<total && ids[idx]<minSeg)idx++;
            int di=0;
            while(idx<total && ids[idx]<=maxSeg)
            {
                int id=ids[idx++];
                if(IsRetired(id))continue;
                if(di<docs.Length && docs[di].Id<id)
                {
                    int lo=di,hi=docs.Length-1;
                    while(lo<=hi)
                    {
                        int mid=lo+((hi-lo)>>1);
                        int cur=docs[mid].Id;
                        if(cur<id)lo=mid+1;
                        else if(cur>id)hi=mid-1;
                        else { MarkRetired(id,docs[mid].Length); di=mid+1; goto nextId; }
                    }
                    di=lo;
                }
                else if(di<docs.Length && docs[di].Id==id)
                {
                    MarkRetired(id,docs[di].Length);
                    di++;
                }
            nextId:;
            }
        }
    }

    // Only called under the service generation gate. Keep global scores independent of scope.
    private readonly List<(string Key,Ranked[] Rows)> _recentRanks=[];
    internal Ranked[] Unsorted(Recipe query,string key,CancellationToken token)
    {
        int i=_recentRanks.FindIndex(x=>x.Key==key);
        if(i>=0){var item=_recentRanks[i];_recentRanks.RemoveAt(i);_recentRanks.Add(item);return item.Rows;}
        var rows=Search(query,out _,cancellation:token,sort:false);
        if(rows.Length>1)Array.Sort(rows,static (a,b)=>a.Id.CompareTo(b.Id));
        if(rows.Length<=750000 && key.Length<=4096){
            while(_recentRanks.Count>=8 || _recentRanks.Sum(x=>x.Rows.Length)+rows.Length>750000)_recentRanks.RemoveAt(0);
            _recentRanks.Add((key,rows));
        }
        return rows;
    }

    internal Ranked[] Search(Recipe query,out double firstPageMs,int limit=200,int? fromId=null,int? toId=null,CancellationToken cancellation=default,bool sort=true)
    {
        long start=System.Diagnostics.Stopwatch.GetTimestamp();
        int count=_count-_retired.Count;
        if(count==0){firstPageMs=System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;return [];}
        bool[]? isMust=null;
        if(!query.MatchAll && query.MustIds is { Length:>0 } mustArr)
        {
            isMust=new bool[query.P.Length];
            foreach(int m in mustArr)if((uint)m<(uint)isMust.Length)isMust[m]=true;
        }
        var sets=new Dictionary<int,TermHit>[query.P.Length];
        for(int i=0;i<query.P.Length;i++)
        {
            sets[i]=PhraseCounts(query.P[i],query.Near>0,cancellation);
            if(isMust!=null && isMust[i] && sets[i].Count==0)
            {
                firstPageMs=System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                return [];
            }
        }
        int[] idx=query.ScoreIds??Enumerable.Range(0,sets.Length).ToArray();
        double avg=(double)(_totalLength-_retiredLength)/count;
        var dfs=new double[sets.Length];
        bool hasRetired=_retired.Count>0;
        for(int i=0;i<sets.Length;i++)
        {
            int n=0, col=query.P[i].Column;
            foreach(var kv in sets[i])
                if((!hasRetired || !IsRetired(kv.Key)) && kv.Value.Count(col)>0)n++;
            double val=Math.Log((count-n+0.5)/(n+0.5));dfs[i]=val<=0?0.000001:val;
        }
        var found=new List<Ranked>();
        IEnumerable<int> candidates;
        if(query.MatchAll)
            candidates=_docs?.Keys.AsEnumerable()??_r.SelectMany(r=>r.Docs.Select(d=>d.Id));
        else if(query.MustIds is { Length:>0 } mustList)
        {
            int best=mustList[0];
            for(int m=1;m<mustList.Length;m++)
                if(sets[mustList[m]].Count<sets[best].Count)best=mustList[m];
            candidates=sets[best].Keys;
        }
        else
            candidates=idx.Length==1?sets[idx[0]].Keys.AsEnumerable():idx.SelectMany(i=>sets[i].Keys).Distinct();
        var h=new int[sets.Length];var b=new int[sets.Length];var combined=new int[sets.Length];
        foreach(var id in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            if(hasRetired && IsRetired(id))continue;
            if((fromId.HasValue&&id<fromId)||(toId.HasValue&&id>toId))continue;
            int docLength=0;
            for(int j=0;j<sets.Length;j++)
            {
                if(!sets[j].TryGetValue(id,out var t)){h[j]=b[j]=combined[j]=0;continue;}
                docLength=t.DocLength;
                h[j]=query.P[j].Column==1?0:t.Hc;
                b[j]=query.P[j].Column==0?0:t.Bc;
                combined[j]=h[j]+b[j];
            }
            if(!query.MatchDoc(combined))continue;
            if(query.Near>0)
            {
                if(sets.Length!=2||!FilterNear(0,ref h[0],ref h[1])&&!FilterNearBodyOnly())continue;
                _=FilterNear(1,ref b[0],ref b[1]);
                bool FilterNearBodyOnly(){var a=b[0];var z=b[1];return FilterNear(1,ref a,ref z);}
                bool FilterNear(int col,ref int a,ref int z)
                {
                    var left=col==0?sets[0][id].Header:sets[0][id].Body;
                    var right=col==0?sets[1][id].Header:sets[1][id].Body;
                    a=z=0;if(left==null||right==null)return false;
                    int j=0,i=0;
                    foreach(int n in left)
                    {
                        while(j<right.Count&&right[j]<n-query.Near-1)j++;
                        if(j<right.Count&&right[j]<=n+query.Near+1)a++;
                    }
                    foreach(int n in right)
                    {
                        while(i<left.Count&&left[i]<n-query.Near-1)i++;
                        if(i<left.Count&&left[i]<=n+query.Near+1)z++;
                    }
                    return a>0&&z>0;
                }
            }
            double score=0,D=docLength;
            if(!query.NoRank)foreach(int j in idx)
            {
                if(query.Score != null && !query.Score(combined,j)) continue;
                double f=8.0*h[j]+b[j];
                score+=dfs[j] * ((f * (1.2 + 1.0)) / (f + 1.2 * (1.0 - 0.75 + 0.75 * D / avg)));
            }
            found.Add(new(id,-1.0*score));
        }
        if(sort)found.Sort((x,y)=>{int c=x.Score.CompareTo(y.Score);return c!=0?c:x.Id.CompareTo(y.Id);});
        firstPageMs=System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return found.ToArray();
    }
    public void Dispose(){foreach(var x in _r)x.Dispose();foreach(var l in _lex)l.Dispose();_bundle?.Dispose();}
}

