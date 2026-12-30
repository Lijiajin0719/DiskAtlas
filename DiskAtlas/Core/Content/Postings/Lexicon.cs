using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
namespace DiskAtlas.Core.Content.Postings;

internal sealed class LexBuilder
{
    private readonly Dictionary<string,int> _ids=new(StringComparer.Ordinal);
    public LexBuilder(string path,int start)
    {
        if(start==0)return;
        var current=JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(Path.Combine(path,"CURRENT.json")))!;
        using var bundle=PackedBase.TryOpen(path);
        using var prior=new DiskLex(Path.Combine(path,current.Lexicon),bundle:bundle);
        foreach(var row in prior.All())_ids.Add(row.Text,row.Id);
    }
    // The first segment has already compared every UTF-8 spelling byte for byte.
    // Defer the second hash table until a later segment actually needs a cross-segment lookup.
    private List<KeyValuePair<string,int>>? _first;
    public int Count=>_first?.Count??_ids.Count;
    internal int AddFresh(string text)
    {
        if(_ids.Count!=0)return Add(text);
        var list=_first??=new();
        int id=list.Count;
        list.Add(new(text,id));
        return id;
    }
    public int Add(string text)
    {
        if(_first is {} prior){
            _ids.EnsureCapacity(prior.Count);
            foreach(var item in prior)_ids.Add(item.Key,item.Value);
            _first=null;
        }
        int next=_ids.Count;
        ref int id=ref CollectionsMarshal.GetValueRefOrAddDefault(_ids,text,out bool found);
        if(!found)id=next;
        return id;
    }
    // Sort compact ordinal prefixes before comparing whole strings. Non-ASCII
    // boundaries and equal prefixes are always resolved by CompareOrdinal.
    internal static void SortTerms(KeyValuePair<string,int>[] terms,CancellationToken cancellation)
    {
        static int Compare(KeyValuePair<string,int> a,KeyValuePair<string,int> b)=>string.CompareOrdinal(a.Key,b.Key);
        if(terms.Length<32768 || DiskAtlas.Infra.IndexMemoryPressure.Read().Free<1536L*1024*1024){
            Array.Sort(terms,Compare);return;
        }
        var key=new ulong[terms.Length];
        for(int i=0;i<terms.Length;i++){
            if((i&8191)==0)cancellation.ThrowIfCancellationRequested();
            var s=terms[i].Key;
            ulong code=0;
            for(int j=0;j<Math.Min(9,s.Length);j++){
                int v=s[j]+1;
                code|=(ulong)Math.Min(127,v)<<(56-j*7);
                if(v>=127)break;
            }
            key[i]=code;
        }
        Array.Sort(key,terms);
        var comparer=Comparer<KeyValuePair<string,int>>.Create(Compare);
        for(int i=0;i<key.Length;){
            int j=i+1;
            while(j<key.Length&&key[j]==key[i])j++;
            if(j-i>1)Array.Sort(terms,i,j-i,comparer);
            i=j;
        }
    }
    public void Write(string folder,int next,CancellationToken cancellation=default)
    {
        var terms=_first?.ToArray()??_ids.ToArray();
        SortTerms(terms,cancellation);
        using var f=new BlockFile.Draft(Path.Combine(folder,Name(next)));
        using(var w=new BinaryWriter(f,Encoding.UTF8,true))
        {
            w.Write("QFLEX01");
            w.Write(terms.Length);
            w.Write((terms.Length+31)/32);
            long ptr=f.Position;w.Write(0L);
            var index=new List<(string First,long Offset)>((terms.Length+31)/32);
            byte[] prior=new byte[256],cur=new byte[256];
            for(int i=0;i<terms.Length;i+=32)
            {
                cancellation.ThrowIfCancellationRequested();
                index.Add((terms[i].Key,f.Position));
                int n=Math.Min(32,terms.Length-i);w.Write((byte)n);
                int previous=0;
                for(int j=0;j<n;j++)
                {
                    string text=terms[i+j].Key;
                    if(!Encoding.UTF8.TryGetBytes(text,cur,out int length))
                    {
                        cur=Encoding.UTF8.GetBytes(text);length=cur.Length;
                    }
                    int shared=prior.AsSpan(0,previous).CommonPrefixLength(cur.AsSpan(0,length));
                    IntCodec.PutVar(w,(uint)shared);IntCodec.PutVar(w,(uint)(length-shared));
                    w.Write(cur.AsSpan(shared,length-shared));IntCodec.PutVar(w,(uint)terms[i+j].Value);
                    (prior,cur)=(cur,prior);previous=length;
                }
            }
            long table=f.Position;
            foreach(var item in index){w.Write(item.First);w.Write(item.Offset);}
            w.Flush();f.Position=ptr;w.Write(table);
        }
        f.Publish(cancellation);
    }
    public static string Name(int count)=>"lex-"+count.ToString("000")+".dat";
}
internal readonly record struct LexTerm(string Text,int Id);
internal sealed class DiskLex : IDisposable
{
    private Stream _f=null!;
    private readonly string _file;
    private bool _open;
    private BinaryReader _r=null!;
    private readonly char[] _keys;
    private readonly int[] _starts;
    private readonly long[] _offset;
    private readonly PackedBase? _bundle;
    private readonly BlockFile.Meta? _fileMeta;
    private readonly int _count;
    private readonly LexTerm[][] _cache=new LexTerm[32][];
    private readonly int[] _cached=Enumerable.Repeat(-1,32).ToArray();
    public DiskLex(string file,bool suspend=false,PackedBase? bundle=null)
    {
        _file=file;_bundle=bundle;_open=true;
        _f=BlockFile.Open(file,8192,bundle:_bundle);
        if(_f is BlockFile bf)_fileMeta=bf.FileMeta;
        _r=new BinaryReader(_f,Encoding.UTF8,true);
        try
        {
            if(_r.ReadString()!="QFLEX01")throw new InvalidDataException("lexicon tag");
            _count=_r.ReadInt32();int blocks=_r.ReadInt32();long index=_r.ReadInt64();
            if(_count is <0 or >16_777_216||blocks!=(_count+31)/32||index<_f.Position||index>_f.Length)
                throw new InvalidDataException("lexicon lengths");
            _f.Position=index;
            long capacity=_f.Length-index-9L*blocks;
            if(capacity<0||capacity>int.MaxValue)throw new InvalidDataException("lexicon fence lengths");
            _keys=new char[(int)capacity];_starts=new int[blocks+1];_offset=new long[blocks];
            ReadFences(index);
            if(_f.Position!=_f.Length)throw new InvalidDataException("trailing lexicon fence");
        }
        catch{Dispose();throw;}
        if(suspend)Dispose();
    }
    private void ReadFences(long index)
    {
        var pool=System.Buffers.ArrayPool<byte>.Shared;
        byte[] buf=pool.Rent(256);
        try
        {
            for(int i=0;i<_offset.Length;i++)
            {
                int n=_r.Read7BitEncodedInt();
                if(n<0||n>_f.Length-_f.Position-8)throw new InvalidDataException("lexicon fence size");
                if(n>buf.Length){var next=pool.Rent(n);pool.Return(buf);buf=next;}
                _f.ReadExactly(buf.AsSpan(0,n));
                _starts[i+1]=_starts[i]+Encoding.UTF8.GetChars(buf.AsSpan(0,n),_keys.AsSpan(_starts[i]));
                _offset[i]=_r.ReadInt64();
                if(_offset[i]<19||_offset[i]>=index||(i>0&&(Fence(i-1).SequenceCompareTo(Fence(i))>=0||_offset[i]<=_offset[i-1])))
                    throw new InvalidDataException("lexicon fence");
            }
        }
        finally{pool.Return(buf,true);}
    }
    private LexTerm[] Block(int i)
    {
        int cache=i&31;
        if(_cached[cache]==i)return _cache[cache];
        _f.Position=_offset[i];
        int n=_r.ReadByte();
        if(n!=Math.Min(32,_count-i*32))throw new InvalidDataException("lexicon block count");
        var rows=new LexTerm[n];
        var pool=System.Buffers.ArrayPool<byte>.Shared;
        byte[] token=pool.Rent(128);
        int priorLength=0;
        try
        {
            for(int j=0;j<n;j++)
            {
                int keep=ReadInteger(_r), len=ReadInteger(_r), total=checked(keep+len);
                if(keep>priorLength||total>2_000_000)throw new InvalidDataException("lexicon token size");
                if(total>token.Length)
                {
                    var grown=pool.Rent(total);token.AsSpan(0,keep).CopyTo(grown);
                    pool.Return(token);token=grown;
                }
                _f.ReadExactly(token.AsSpan(keep,len));
                int id=ReadInteger(_r);
                if(id>=_count)throw new InvalidDataException("lexicon term ID");
                rows[j]=new(Encoding.UTF8.GetString(token.AsSpan(0,total)),id);
                priorLength=total;
            }
        }
        finally{pool.Return(token);}
        _cached[cache]=i;_cache[cache]=rows;
        return rows;
    }
    private ReadOnlySpan<char> Fence(int i)=>_keys.AsSpan(_starts[i],_starts[i+1]-_starts[i]);
    private int For(string text)
    {
        int lo=0,hi=_offset.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)>>1;
            if(Fence(mid).SequenceCompareTo(text.AsSpan())<=0)lo=mid+1;else hi=mid;
        }
        return Math.Max(0,lo-1);
    }
    internal bool MightContain(string text,bool prefix)
    {
        if(_offset.Length==0)return false;
        var first=Fence(0);
        int cmp=first.SequenceCompareTo(text.AsSpan());
        return cmp<=0 || (prefix && first.StartsWith(text.AsSpan()));
    }
    internal bool TryFindCached(string text,out int id)
    {
        id=-1;
        if(_offset.Length==0)return true;
        if(Fence(0).SequenceCompareTo(text.AsSpan())>0)return true;
        int block=For(text), slot=block&31;
        if(_cached[slot]!=block)return false;
        id=SearchBlock(_cache[slot],text);
        return true;
    }
    private static int SearchBlock(LexTerm[] rows,string text)
    {
        int lo=0,hi=rows.Length-1;
        while(lo<=hi)
        {
            int mid=(lo+hi)>>1;
            int cmp=string.CompareOrdinal(rows[mid].Text,text);
            if(cmp==0)return rows[mid].Id;
            if(cmp<0)lo=mid+1;else hi=mid-1;
        }
        return -1;
    }
    public int Find(string text)
    {
        if(_offset.Length==0)return -1;
        if(Fence(0).SequenceCompareTo(text.AsSpan())>0)return -1;
        return SearchBlock(Block(For(text)),text);
    }
    public IEnumerable<int> Prefix(string text)
    {
        if(!MightContain(text,true))yield break;
        for(int i=For(text);i<_offset.Length;i++)
            foreach(var row in Block(i))
            {
                if(row.Text.StartsWith(text,StringComparison.Ordinal))yield return row.Id;
                else if(StringComparer.Ordinal.Compare(row.Text,text)>0)yield break;
            }
    }
    public IEnumerable<LexTerm> All()
    { for(int i=0;i<_offset.Length;i++)foreach(var r in Block(i))yield return r; }
    internal void Activate()
    {
        if(_open)return;
        _f=BlockFile.Open(_file,8192,bundle:_bundle,cached:_fileMeta);
        _r=new BinaryReader(_f,Encoding.UTF8,true);_open=true;
    }
    public void Dispose(){if(!_open)return;_open=false;_r.Dispose();_f.Dispose();}
    internal static int ReadInteger(BinaryReader r)
    {
        uint x=0;
        for(int s=0;s<=28;s+=7)
        {
            byte b=r.ReadByte();
            x|=(uint)(b&127)<<s;
            if(b<128)return checked((int)x);
        }
        throw new InvalidDataException("invalid lexicon varint");
    }
}
