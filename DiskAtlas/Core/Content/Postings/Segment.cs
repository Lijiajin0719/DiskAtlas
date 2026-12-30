using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Content;

namespace DiskAtlas.Core.Content.Postings;

internal sealed class SegmentBuilder(string path,NativeTokenizer tokenizer,int startSegment=0,CancellationToken cancellation=default,Action? checkSpace=null,bool independentLex=false,Action<SegmentProgress>? progress=null,bool inlineSingletons=false,bool adaptive=false)
{
    private const int PosBits=25, DocBits=14, TermShift=40;
    private const ulong PosMask=(1UL<<PosBits)-1, DocMask=(1UL<<DocBits)-1;
    private static readonly int SegmentPositions=Math.Clamp(
        int.TryParse(Environment.GetEnvironmentVariable("QF_POSTLAB_SEGMENT_POSITIONS"),out var x)?x:4_000_000,500_000,4_000_000);
    private const int BlockDocs=64, BlockPositions=10_000;
    private readonly TermRuns _runs=new();
    private int _pos;
    private long _nextProgress;
    private Action<double>? _documentProgress;
    private void ReportProgress(double documentFraction,long flushed,long buffered,bool writing)
    {
        if(progress is null)return;
        long now=Environment.TickCount64;
        if(now<_nextProgress)return;
        _nextProgress=now+300;
        progress(new(documentFraction,flushed,buffered,writing));
    }
    private readonly List<DocMeta> _docs=[];
    private readonly List<int> _globalIds=[];
    private const int SpellingShift=12, SpellingPage=1<<SpellingShift;
    private readonly List<ReadOnlyMemory<byte>[]> _spellings=[];
    private Memory<byte> _unused;
    private LexBuilder _lex=new(path,independentLex?0:startSegment);
    public readonly List<int> LexEnds=[];
    private int _groupBegin;
    private readonly Dictionary<ulong,int> _hash=[];
    private readonly Dictionary<(ulong,string),int> _collisions=[];
    public readonly List<string> Segments=[];
    public long MaxTermCount {get;private set;}
    public long MaxPositions {get;private set;}
    public long SumPositions {get;private set;}
    public long LargestFrame {get;private set;}
    public long LogicalBufferBytes=>_runs.AllocatedBytes;
    public long AllocatedPeak {get;private set;}
    internal long InlineCount { get; private set; }
    internal long DfOnePostingBytes { get; private set; }
    internal long SelectedInlineBytes { get; private set; }
    internal long ConsideredInlineBytes { get; private set; }
    internal int AdaptiveSegments { get; private set; }

    private static int VarBytes(uint x)=> x<128?1:x<16384?2:x<2097152?3:x<268435456?4:5;
    private static int Saving(ulong occurrence)
    {
        uint local=(uint)Local(occurrence),field=(uint)((occurrence>>PosBits)&1),pos=(uint)(occurrence&PosMask);
        int payload=(32-System.Numerics.BitOperations.LeadingZeroCount(pos)+7)/8;
        return 12+2*VarBytes(local)+payload-VarBytes((local<<1)|field)-VarBytes(pos);
    }

    // Charge for positions, all dictionaries, raw lexicon spelling and document descriptors.
    // This deliberate overestimate is a selection heuristic, not a capacity claim.
    private bool ActivateInline()
    {
        if(!inlineSingletons)return false;
        if(!adaptive)return true;
        long saving=0,estimate=2L*_pos+16L*_globalIds.Count+16L*_docs.Count;
        for(int i=0;i<_globalIds.Count;i++)
        {
            estimate+=Spelling(i).Length;
            if(_runs.TryGetSingleton(i,out ulong one))saving+=Saving(one);
        }
        ConsideredInlineBytes+=saving;
        if(saving<64*1024 || saving*100<estimate*6)return false;
        SelectedInlineBytes+=saving;AdaptiveSegments++;
        return true;
    }

    public long BufferedPositions=>_pos;
    internal static string Prepare(string text)=>ContentText.TokenizeForIndex(text);
    private const int MaxReplayTerms=262144;
    private readonly Dictionary<long,(int Start,int Count)> _bodies=[];
    private readonly List<int> _replayTerms=[];

    internal delegate int TokenizeBody(Action<NativeTokenizer.ReadOnlySpanToken> receive,Action<double>? report);
    internal void Add(Doc document)=>Add(document,null,null);
    internal void AddStored(int id,string header,long? key,TokenizeBody tokenize)=>
        Add(new Doc(id,header,string.Empty),key,tokenize);

    private void Add(Doc document,long? key,TokenizeBody? tokenize)
    {
        cancellation.ThrowIfCancellationRequested();
        if(_lex.Count>=350_000)SealLexicon();
        else if(_pos>=SegmentPositions||_docs.Count>=16_380)Flush();
        int local=_docs.Count;
        if(local!=0&&_docs[^1].Id>=document.Id)throw new InvalidDataException("nonascending docs");
        int h=tokenizer.RunDocument(document.Header,t=>AddToken(t,local,0));
        if(progress is not null)_documentProgress??=f=>ReportProgress(f,0,_pos,false);
        int b;
        if(tokenize is null)
            b=tokenizer.RunDocument(document.Body,t=>AddToken(t,local,1),_documentProgress);
        else if(key is null)
            b=tokenize(t=>AddToken(t,local,1),_documentProgress);
        else if(_bodies.TryGetValue(key.Value,out var slice))
        {
            // unicode61 emits one token per consecutive position; only the document prefix changes.
            b=slice.Count;
            for(int pos=0;pos<b;pos++)
            {
                AddPosition(_replayTerms[slice.Start+pos],local,1,pos);
                if((pos&32767)==32767)_documentProgress?.Invoke((pos+1)/(double)b);
            }
        }
        else
        {
            if(_bodies.Count>=2048||_replayTerms.Count>=MaxReplayTerms)ClearReplay();
            int start=_replayTerms.Count;
            b=tokenize(t=>
            {
                int id=AddToken(t,local,1);
                if(_replayTerms.Count<MaxReplayTerms)_replayTerms.Add(id);
            },_documentProgress);
            if(_replayTerms.Count-start==b)_bodies.Add(key.Value,(start,b));
            else ClearReplay();
        }
        _docs.Add(new(document.Id,h,b,document.Version));
        SumPositions+=h+b;
    }
    private void ClearReplay()
    {
        _bodies.Clear();
        _replayTerms.Clear();
    }
    private int AddToken(NativeTokenizer.ReadOnlySpanToken t,int doc,int field)
    {
        // Hash lookup is only a short-list lookup. Verify every candidate's full UTF-8 bytes.
        var bytes=t.Bytes;
        ulong h=14695981039346656037UL;
        foreach(byte x in bytes){h^=x;h*=1099511628211UL;}
        ref int slot=ref CollectionsMarshal.GetValueRefOrAddDefault(_hash,h,out bool known);
        int i;
        if(!known)i=slot=AddNewToken(bytes);
        else if(!Spelling(i=slot).Span.SequenceEqual(bytes))
        {
            string s=Encoding.UTF8.GetString(bytes);
            if(!_collisions.TryGetValue((h,s),out i))
            {
                i=AddNewToken(bytes);_collisions.Add((h,s),i);
            }
        }
        AddPosition(i,doc,field,t.Position);
        return i;
    }
    private void AddPosition(int i,int doc,int field,int position)
    {
        if((_pos&4095)==0)cancellation.ThrowIfCancellationRequested();
        if((uint)position>PosMask||(uint)doc>DocMask||_globalIds[i]>=1<<24)throw new InvalidDataException("segment key bound");
        if(_pos>=27_000_000)throw new InvalidDataException("single document or segment oversized");
        _runs.Add(i,((ulong)(uint)doc<<(PosBits+1))|((ulong)(uint)field<<PosBits)|(uint)position);
        _pos++;
    }
    private ref ReadOnlyMemory<byte> Spelling(int id)=>ref _spellings[id>>SpellingShift][id&(SpellingPage-1)];
    private int AddNewToken(ReadOnlySpan<byte> bytes)
    {
        int i=_globalIds.Count;
        if((i>>SpellingShift)==_spellings.Count)_spellings.Add(new ReadOnlyMemory<byte>[SpellingPage]);
        if(bytes.Length>32768)Spelling(i)=bytes.ToArray();
        else
        {
            if(_unused.Length<bytes.Length)_unused=new byte[65536];
            bytes.CopyTo(_unused.Span);
            Spelling(i)=_unused[..bytes.Length];
            _unused=_unused[bytes.Length..];
        }
        var spelling=Encoding.UTF8.GetString(bytes);
        _globalIds.Add(_groupBegin==Segments.Count?_lex.AddFresh(spelling):_lex.Add(spelling));
        _runs.NewTerm();
        return i;
    }
    private void FinishLex()
    {
        checkSpace?.Invoke();
        _lex.Write(path,startSegment+Segments.Count,cancellation);
        LexEnds.Add(startSegment+Segments.Count);
        _groupBegin=Segments.Count;
        _lex=new LexBuilder(path,0);
    }
    // Lexicon sorting and posting encoding only read the completed dictionaries.
    // Both files must be durable before the manifest is allowed to reference either.
    private void SealLexicon()
    {
        if(_docs.Count!=0 && _lex.Count>=24000 && RebuildFlow.Current.Pack>=3){
            checkSpace?.Invoke();
            int end=startSegment+Segments.Count+1;
            var lex=_lex;
            var writing=Task.Run(()=>lex.Write(path,end,cancellation),cancellation);
            try{Flush();}finally{writing.GetAwaiter().GetResult();}
            LexEnds.Add(end);_groupBegin=Segments.Count;_lex=new LexBuilder(path,0);
        }else{
            Flush();
            if(Segments.Count>_groupBegin||LexEnds.Count==0)FinishLex();
        }
    }
    internal void Finish()=>SealLexicon();

    private void Flush()
    {
        if(_docs.Count==0)return;
        AllocatedPeak=Math.Max(AllocatedPeak,LogicalBufferBytes);
        MaxPositions=Math.Max(MaxPositions,_pos);MaxTermCount=Math.Max(MaxTermCount,_globalIds.Count);
        cancellation.ThrowIfCancellationRequested();
        int[] globals=_globalIds.ToArray(), order=Enumerable.Range(0,_globalIds.Count).ToArray();
        // The first segment of each lexicon already assigns IDs in encounter order.
        if(_groupBegin!=Segments.Count)Array.Sort(globals,order);
        else for(int k=1;k<globals.Length;k++)if(globals[k]<globals[k-1]){Array.Sort(globals,order);break;}
        cancellation.ThrowIfCancellationRequested();
        string id="segment-"+(startSegment+Segments.Count).ToString("000");
        string stem=Path.Combine(path,id);
        using var posts=new BlockFile.Draft(stem+".post");
        using var postW=new BinaryWriter(posts,Encoding.UTF8,leaveOpen:true);
        using var dict=new BlockFile.Draft(stem+".dic");
        using var dw=new BinaryWriter(dict,Encoding.UTF8,leaveOpen:true);
        bool useInline=ActivateInline();
        dw.Write(useInline?"QFPLAB04":"QFPLAB03");dw.Write(_docs.Count);dw.Write(_globalIds.Count);
        int prevId=0;
        foreach(var x in _docs)
        {
            IntCodec.PutVar(dw,(uint)(x.Id-prevId));IntCodec.PutVar(dw,(uint)x.H);IntCodec.PutVar(dw,(uint)x.B);IntCodec.PutVar(dw,(uint)x.Generation);
            prevId=x.Id;
        }
        int termFenceCount=(_globalIds.Count+31)/32;
        long fenceOffset=dict.Position;
        for(int i=0;i<termFenceCount;i++){dw.Write(0);dw.Write(0L);dw.Write(0L);}
        var fences=new List<(int Term,long Offset,long Posting)>(termFenceCount);
        int termNumber=0,lastTerm=0;
        long written=0,nextPulse=32768;
        using var frame=new MemoryStream(16_384);
        using var fw=new BinaryWriter(frame,Encoding.UTF8,leaveOpen:true);
        List<uint> gaps=new(BlockDocs),hcounts=new(BlockDocs),bcounts=new(BlockDocs);
        List<uint> hp=new(BlockPositions),bp=new(BlockPositions);
        for(int at=0;at<order.Length;at++)
        {
            if ((termNumber & 255) == 0) { cancellation.ThrowIfCancellationRequested();checkSpace?.Invoke(); }
            int term=globals[at];

            bool more=true;
            long termOffset=posts.Position; int termDf=0, termBlocks=0;
            if(termNumber++%32==0)
            { fences.Add((term,dict.Position,termOffset)); lastTerm=term; }
            if(useInline&&_runs.TryGetSingleton(order[at],out ulong occurrence))
            {
                uint local=(uint)Local(occurrence),field=(uint)((occurrence>>PosBits)&1),pos=(uint)(occurrence&PosMask);
                IntCodec.PutVar(dw,(uint)(term-lastTerm));
                IntCodec.PutVar(dw,0);
                IntCodec.PutVar(dw,(local<<1)|field);
                IntCodec.PutVar(dw,pos);
                lastTerm=term;InlineCount++;
                if(progress is not null && ++written>=nextPulse)
                {
                    nextPulse=written+32768;
                    ReportProgress(0,written,_pos-written,true);
                }
                continue;
            }
            var cursor=_runs.Open(order[at]);
            do
            {
                int first=Local(cursor.Current),last=first;
                gaps.Clear();hcounts.Clear();bcounts.Clear();hp.Clear();bp.Clear();
                do
                {
                    int local=Local(cursor.Current);gaps.Add((uint)(local-last));last=local; termDf++;
                    int b0=bp.Count,h0=hp.Count;
                    uint lastH=0,lastB=0;
                    do
                    {
                        ulong x=cursor.Current; uint p=(uint)(x&PosMask);
                        if(((x>>PosBits)&1)==0){hp.Add(p-lastH);lastH=p;}
                        else {bp.Add(p-lastB);lastB=p;}
                    }while((more=cursor.Advance())&&Local(cursor.Current)==local);
                    hcounts.Add((uint)(hp.Count-h0));bcounts.Add((uint)(bp.Count-b0));
                }while(more&&gaps.Count<BlockDocs&&hp.Count+bp.Count<BlockPositions);
                frame.SetLength(0);
                IntCodec.Encode(fw,CollectionsMarshal.AsSpan(gaps));IntCodec.Encode(fw,CollectionsMarshal.AsSpan(hcounts));
                IntCodec.Encode(fw,CollectionsMarshal.AsSpan(bcounts));
                int frequencyBytes=checked((int)frame.Length);
                IntCodec.Encode(fw,CollectionsMarshal.AsSpan(hp));IntCodec.Encode(fw,CollectionsMarshal.AsSpan(bp));
                int size=checked((int)frame.Length);
                LargestFrame=Math.Max(LargestFrame,size);
                IntCodec.PutVar(postW,(uint)size);IntCodec.PutVar(postW,(uint)frequencyBytes);
                IntCodec.PutVar(postW,(uint)first);IntCodec.PutVar(postW,(uint)last);
                IntCodec.PutVar(postW,(uint)gaps.Count);IntCodec.PutVar(postW,(uint)hp.Count);IntCodec.PutVar(postW,(uint)bp.Count);
                postW.Write(frame.GetBuffer().AsSpan(0,size));
                termBlocks++;
                if(progress is not null)
                {
                    written+=hp.Count+bp.Count;
                    if(written>=nextPulse)
                    {
                        nextPulse=written+32768;
                        ReportProgress(0,written,_pos-written,true);
                    }
                }
            }while(more);
            IntCodec.PutVar(dw,(uint)(term-lastTerm));IntCodec.PutVar(dw,(uint)termDf);
            IntCodec.PutVar(dw,checked((uint)(posts.Position-termOffset)));IntCodec.PutVar(dw,(uint)termBlocks);
            if(termDf==1)DfOnePostingBytes+=posts.Position-termOffset;
            lastTerm=term;
        }
        if(fences.Count!=termFenceCount)throw new InvalidDataException("term fence count");
        dw.Flush();dict.Position=fenceOffset;
        foreach(var e in fences){dw.Write(e.Term);dw.Write(e.Offset);dw.Write(e.Posting);}
        postW.Flush();dw.Flush();
        posts.Publish(cancellation);
        dict.Publish(cancellation);
        Segments.Add(id);
        ClearReplay();
        _pos=0;_runs.Clear();_docs.Clear();_spellings.Clear();_unused=default;
        _hash.Clear();_collisions.Clear();_globalIds.Clear();
    }
    private static int Local(ulong x)=>(int)((x>>(PosBits+1))&DocMask);
}

internal readonly record struct SegmentProgress(double DocumentFraction,long Written,long Buffered,bool Writing);

internal readonly record struct Doc(int Id,string Header,string Body,int Version=1);
internal readonly record struct DocMeta(int Id,int H,int B,int Generation)
{
    internal int Length=>checked(H+B);
}
internal readonly record struct TermMeta(int Df,long Offset,long Length,int Blocks,int InlineDocField=-1,int InlinePosition=-1);
internal sealed class TermHit
{
    internal int Hc,Bc,DocLength;
    internal List<int>? Header,Body;
    internal int Count(int column)=>column==0?Hc:column==1?Bc:checked(Hc+Bc);
}
internal sealed class Manifest
{
    public int Version {get;set;}=2;
    public int[] LexEnds {get;set;}=[];
    public string[] Segments {get;set;}=[];
    public int[] Deleted {get;set;}=[];
    public string Lexicon {get;set;}="";
    public static void Commit(string root,Manifest m)
    {
        string temp=Path.Combine(root,"CURRENT.tmp"), live=Path.Combine(root,"CURRENT.json");
        m.Lexicon=LexBuilder.Name(m.Segments.Length);
        using var bundle=PackedBase.TryOpen(root);
        bool MissingLexicon(int end)
        {
            string path=Path.Combine(root,LexBuilder.Name(end));
            return bundle?.Locate(path,out _)!=true && !File.Exists(path);
        }
        if(m.LexEnds.Length==0||m.LexEnds[^1]!=m.Segments.Length||m.LexEnds.Any(MissingLexicon))
            throw new InvalidDataException("manifest missing lexicon");
        using(var outFile=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(outFile,m);outFile.Flush(true);
        }
        File.Move(temp,live,overwrite:true);
    }
}
internal sealed class SegmentReader : IDisposable
{
    internal readonly DocMeta[] Docs;
    private Stream _posts=null!,_headers=null!;
    private readonly string _path;
    private bool _headersOpen,_postsOpen;
    private BinaryReader _r=null!,_hr=null!;
    private readonly int[] _fenceIds,_cacheIds=new int[32];
    private readonly long[] _fenceOffsets,_postingBase;
    private readonly TermMeta[] _metaCache=new TermMeta[32];
    private readonly int _terms;
    private readonly bool _inlineSingletons;
    private readonly bool _headersIsBlock;
    private readonly long _postLength;
    private readonly BlockFile.Meta? _headerMeta,_postMeta;
    private int _cached=-1,_cachedCount;
    private readonly PackedBase? _bundle;
    internal SegmentReader(string path,bool suspend=false,PackedBase? bundle=null)
    {
        _path=path;_bundle=bundle;
        _headers=BlockFile.Open(path+".dic",8192,bundle:_bundle);
        if(_headers is BlockFile hbf){_headerMeta=hbf.FileMeta;_headersIsBlock=true;}
        var r=_hr=new BinaryReader(_headers);
        _headersOpen=true;
        try
        {
            string tag=r.ReadString();
            _inlineSingletons=tag=="QFPLAB04";
            if(!_inlineSingletons&&tag!="QFPLAB03")throw new InvalidDataException("segment tag");
            int n=r.ReadInt32(), terms=r.ReadInt32();
            if(n is <0 or >100_000||terms is <0 or >16_777_216||((terms+31)/32)*20L>_headers.Length)throw new InvalidDataException("descriptor bounds");
            Docs=new DocMeta[n];int id=0;
            for(int j=0;j<n;j++)
            {
                id+=C(r);
                Docs[j]=new(id,C(r),C(r),C(r));
            }
            _terms=terms;
            int blocks=(terms+31)/32;
            _fenceIds=new int[blocks];_fenceOffsets=new long[blocks];_postingBase=new long[blocks];
            long begin=_headers.Position+20L*blocks;
            for(int j=0;j<blocks;j++)
            {
                _fenceIds[j]=r.ReadInt32();_fenceOffsets[j]=r.ReadInt64();_postingBase[j]=r.ReadInt64();
                if(_fenceOffsets[j]<begin||_fenceOffsets[j]>=_headers.Length||(j>0&&_fenceIds[j]<=_fenceIds[j-1]))
                    throw new InvalidDataException("segment term fences");
            }
            _posts=BlockFile.Open(path+".post",16384,_headersIsBlock,_bundle);
            if(_posts is BlockFile pbf)_postMeta=pbf.FileMeta;
            _postLength=_posts.Length;
            _r=new BinaryReader(_posts);_postsOpen=true;
        }
        catch{Dispose();throw;}
        if(suspend)Dispose();
    }
    private static int C(BinaryReader r)=>checked((int)V(r));
    private static uint V(BinaryReader r)
    {
        uint x=0;
        for(int shift=0;shift<=28;shift+=7)
        {
            byte b=r.ReadByte();x|=(uint)(b&127)<<shift;
            if(b<128)return x;
        }
        throw new InvalidDataException("long varint");
    }

    internal bool TryMeta(int term,out TermMeta m)
    {
        m=default;
        int i=Array.BinarySearch(_fenceIds,term);
        if(i<0)i=~i-1;
        if(i<0)return false;
        if(i!=_cached)
        {
            ActivateDictOnly();
            _headers.Position=_fenceOffsets[i];
            int id=_fenceIds[i];
            long post=_postingBase[i];
            int n=Math.Min(32,_terms-i*32);
            for(int j=0;j<n;j++)
            {
                id=checked(id+C(_hr));
                _cacheIds[j]=id;
                int df=C(_hr);
                if(df==0&&_inlineSingletons)
                {
                    int docField=C(_hr),position=C(_hr);
                    int local=docField>>1;
                    if((uint)local>=(uint)Docs.Length||
                       (uint)position>=(uint)((docField&1)==0?Docs[local].H:Docs[local].B))
                        throw new InvalidDataException("inline occurrence bounds");
                    _metaCache[j]=new(1,post,0,0,docField,position);
                }
                else
                {
                    int len=C(_hr),blocks=C(_hr);
                    if(df<=0||len<=0||blocks<=0||post<0||len>_postLength-post)
                        throw new InvalidDataException("term metadata bounds");
                    _metaCache[j]=new(df,post,len,blocks);
                    post+=len;
                }
            }
            _cached=i;_cachedCount=n;
        }
        int slot=Array.BinarySearch(_cacheIds,0,_cachedCount,term);
        if(slot<0)return false;
        m=_metaCache[slot];return true;
    }
    internal void Read(int term,Dictionary<int,TermHit> hits,bool wantPositions,
                       Dictionary<int,(int Generation,int Seg)>? active,int segment,int? seek,
                       Dictionary<int,TermHit>? filter=null,int minDoc=int.MinValue,int maxDoc=int.MaxValue)
    {
        if(!TryMeta(term,out var m))return;
        ReadMeta(m,hits,wantPositions,active,segment,seek,filter,minDoc,maxDoc);
    }
    internal void ReadMeta(in TermMeta m,Dictionary<int,TermHit> hits,bool wantPositions,
                           Dictionary<int,(int Generation,int Seg)>? active,int segment,int? seek,
                           Dictionary<int,TermHit>? filter=null,int minDoc=int.MinValue,int maxDoc=int.MaxValue)
    {
        if(m.InlineDocField>=0)
        {
            var doc=Docs[m.InlineDocField>>1];
            if((seek is not null&&seek!=doc.Id)||
               (filter is not null&&!filter.ContainsKey(doc.Id))||
               (active is not null&&(!active.TryGetValue(doc.Id,out var now)||now!=(doc.Generation,segment))))return;
            if(!hits.TryGetValue(doc.Id,out var h))hits[doc.Id]=h=new(){DocLength=doc.Length};
            if((m.InlineDocField&1)==0)
            {
                h.Hc++;
                if(wantPositions)(h.Header??=new List<int>(1)).Add(m.InlinePosition);
            }
            else
            {
                h.Bc++;
                if(wantPositions)(h.Body??=new List<int>(1)).Add(m.InlinePosition);
            }
            return;
        }
        EnsurePosts();
        _posts.Seek(m.Offset,SeekOrigin.Begin);
        Span<uint> da=stackalloc uint[64],ha=stackalloc uint[64],ba=stackalloc uint[64];
        for(int block=0;block<m.Blocks;block++)
        {
            int size=C(_r),freqSize=C(_r),first=C(_r),last=C(_r),n=C(_r),nh=C(_r),nb=C(_r);
            if(size<0||size>16*1024*1024||freqSize<3||freqSize>size||first>last||last>=Docs.Length||n is <1 or >64||nh+nb<0||nh+nb>25_000_000)
                throw new InvalidDataException("block limits");
            if((seek is int key && (key<Docs[first].Id||key>Docs[last].Id))||
               (filter is not null && (Docs[last].Id<minDoc||Docs[first].Id>maxDoc)))
            { _posts.Seek(size,SeekOrigin.Current); continue; }
            bool deferPos=wantPositions && filter is not null && size>freqSize && filter.Count<m.Blocks*2;
            int readBytes=(wantPositions&&!deferPos)?size:freqSize;
            var body=ArrayPool<byte>.Shared.Rent(Math.Max(readBytes,1));
            uint[]? hg=null,bg=null;
            try
            {
                _posts.ReadExactly(body.AsSpan(0,readBytes));
                if(!wantPositions && readBytes<size)_posts.Seek(size-readBytes,SeekOrigin.Current);
                var input=body.AsSpan(0,readBytes);int cursor=0;
                IntCodec.Decode(input,ref cursor,da[..n]);IntCodec.Decode(input,ref cursor,ha[..n]);IntCodec.Decode(input,ref cursor,ba[..n]);
                if(cursor!=freqSize)throw new InvalidDataException("frequency section length");
                if(deferPos)
                {
                    bool anyMatch=false;
                    int checkLocal=first;
                    for(int j=0;j<n;j++)
                    {
                        checkLocal+=checked((int)da[j]);
                        if((uint)checkLocal>=(uint)Docs.Length)throw new InvalidDataException("doc reference");
                        int docId=Docs[checkLocal].Id;
                        if(docId>=minDoc && docId<=maxDoc && filter!.ContainsKey(docId) &&
                           (seek is null||seek==docId) &&
                           (active==null||(active.TryGetValue(docId,out var now)&&now==(Docs[checkLocal].Generation,segment))))
                        {
                            anyMatch=true;
                            break;
                        }
                    }
                    if(!anyMatch)
                    {
                        _posts.Seek(size-freqSize,SeekOrigin.Current);
                        continue;
                    }
                    int posBytes=size-freqSize;
                    if(posBytes>body.Length)
                    {
                        ArrayPool<byte>.Shared.Return(body);
                        body=ArrayPool<byte>.Shared.Rent(posBytes);
                    }
                    _posts.ReadExactly(body.AsSpan(0,posBytes));
                    var posInput=body.AsSpan(0,posBytes);int posCursor=0;
                    hg=ArrayPool<uint>.Shared.Rent(Math.Max(1,nh));bg=ArrayPool<uint>.Shared.Rent(Math.Max(1,nb));
                    IntCodec.Decode(posInput,ref posCursor,hg.AsSpan(0,nh));IntCodec.Decode(posInput,ref posCursor,bg.AsSpan(0,nb));
                    if(posCursor!=posBytes)throw new InvalidDataException("frame length");
                }
                else if(wantPositions)
                {
                    hg=ArrayPool<uint>.Shared.Rent(Math.Max(1,nh));bg=ArrayPool<uint>.Shared.Rent(Math.Max(1,nb));
                    IntCodec.Decode(input,ref cursor,hg.AsSpan(0,nh));IntCodec.Decode(input,ref cursor,bg.AsSpan(0,nb));
                    if(cursor!=size)throw new InvalidDataException("frame length");
                }
                int ih=0,ib=0,local=first;
                for(int j=0;j<n;j++)
                {
                    local+=checked((int)da[j]);if((uint)local>=(uint)Docs.Length)throw new InvalidDataException("doc reference");
                    var doc=Docs[local];int hc=checked((int)ha[j]),bc=checked((int)ba[j]);
                    if(ih+hc>nh||ib+bc>nb)throw new InvalidDataException("position sizes");
                    if((seek is null||seek==doc.Id)&&
                       (filter is null||filter.ContainsKey(doc.Id))&&
                       (active==null||active.TryGetValue(doc.Id,out var now)&&now==(doc.Generation,segment)))
                    {
                        if(!hits.TryGetValue(doc.Id,out var h))hits[doc.Id]=h=new(){DocLength=doc.Length};
                        h.Hc+=hc;h.Bc+=bc;
                        if(wantPositions)
                        {
                            if(hc>0)Copy(ref h.Header,hg.AsSpan(ih,hc),doc.H);
                            if(bc>0)Copy(ref h.Body,bg.AsSpan(ib,bc),doc.B);
                        }
                    }
                    ih+=hc;ib+=bc;
                }
                if(ih!=nh||ib!=nb||local!=last)throw new InvalidDataException("bad block totals");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(body);
                if(hg!=null)ArrayPool<uint>.Shared.Return(hg);
                if(bg!=null)ArrayPool<uint>.Shared.Return(bg);
            }
        }
        if(_posts.Position!=m.Offset+m.Length)throw new InvalidDataException("term byte length");
        static void Copy(ref List<int>? to,ReadOnlySpan<uint> gaps,int docLength)
        {
            to??=new List<int>(gaps.Length);
            int start=to.Count,last=0;
            CollectionsMarshal.SetCount(to,checked(start+gaps.Length));
            var target=CollectionsMarshal.AsSpan(to).Slice(start);
            for(int i=0;i<gaps.Length;i++)
            {
                last=checked(last+(int)gaps[i]);if(last>=docLength)throw new InvalidDataException("position beyond field");
                target[i]=last;
            }
        }
    }
    internal void ActivateDictOnly()
    {
        if(_headersOpen)return;
        _headers=BlockFile.Open(_path+".dic",8192,bundle:_bundle,cached:_headerMeta);
        _hr=new BinaryReader(_headers);_headersOpen=true;
    }
    private void EnsurePosts()
    {
        if(_postsOpen)return;
        _posts=BlockFile.Open(_path+".post",16384,_headersIsBlock,_bundle,cached:_postMeta);
        _r=new BinaryReader(_posts);_postsOpen=true;
    }
    internal void Activate()=>ActivateDictOnly();
    public void Dispose()
    {
        if(_headersOpen){_headersOpen=false;_hr.Dispose();_headers.Dispose();}
        if(_postsOpen){_postsOpen=false;_r.Dispose();_posts.Dispose();}
    }
}
