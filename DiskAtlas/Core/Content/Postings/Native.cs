using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using DiskAtlas.Core.Content;

namespace DiskAtlas.Core.Content.Postings;

internal sealed unsafe class NativeTokenizer : IDisposable
{
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_open([MarshalAs(UnmanagedType.LPUTF8Str)]string name,out nint db);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_close(nint db);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int len,out nint stmt,nint tail);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_bind_pointer(nint stmt,int i,nint value,byte* type,nint destructor);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_step(nint stmt);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint stmt);
    [StructLayout(LayoutKind.Sequential)] private struct Api { public int Version;public nint Create,Find,Function; }
    [StructLayout(LayoutKind.Sequential)] private struct ApiTokenizer { public nint Create,Delete,Tokenize; }
    private nint _db,_worker;
    private ApiTokenizer _methods;
    private GCHandle _self;
    private Action<ReadOnlySpanToken>? _receive;
    private Exception? _failure;
    private int _pos, _encodedLength;
    private Action<double>? _inDocument;
    public readonly unsafe struct ReadOnlySpanToken(byte* pointer,int length,int pos)
    {
        public readonly int Position=pos;
        public ReadOnlySpan<byte> Bytes=>new(pointer,length);
    }
    internal NativeTokenizer()
    {
        Check(sqlite3_open(":memory:",out _db));
        Check(sqlite3_prepare_v2(_db,"SELECT fts5(?1)",-1,out nint st,0));
        nint fp=0;
        try
        {
            byte* pointerType=(byte*)Marshal.StringToCoTaskMemUTF8("fts5_api_ptr");
            try {Check(sqlite3_bind_pointer(st,1,(nint)(&fp),pointerType,0));if(sqlite3_step(st)!=100)throw new InvalidOperationException("FTS5 api query");}
            finally{sqlite3_finalize(st); Marshal.FreeCoTaskMem((nint)pointerType);}
        }
        catch{sqlite3_close(_db);_db=0;throw;}
        if(fp==0) throw new InvalidOperationException("missing native FTS5 API");
        var api=(Api*)fp;
        fixed(byte* name="unicode61\0"u8)
        {
            var find=(delegate* unmanaged[Cdecl]<nint,byte*,nint*,ApiTokenizer*,int>)api->Find;
            nint ctx=0;ApiTokenizer methods;
            Check(find(fp,name,&ctx,&methods));_methods=methods;
            fixed(byte* k="remove_diacritics\0"u8, v="0\0"u8)
            {
                byte** args=stackalloc byte*[2];args[0]=k;args[1]=v;
                nint token=0;
                Check(((delegate* unmanaged[Cdecl]<nint,byte**,int,nint*,int>)_methods.Create)(ctx,args,2,&token));_worker=token;
            }
        }
        _self=GCHandle.Alloc(this);
    }
    [UnmanagedCallersOnly(CallConvs=[typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Token(nint context,int flags,byte* value,int length,int first,int last)
    {
        var self=(NativeTokenizer)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if((flags&1)!=0)throw new InvalidDataException("unexpected colocated token in stock unicode61");
            ++self._pos;
            self._receive!(new(value,length,self._pos));
            if ((self._pos&32767)==32767 && self._inDocument is { } report)
                report(Math.Clamp(last/(double)self._encodedLength,0,1));
            return 0;
        }
        catch(Exception ex){self._failure=ex;return 1;}
    }

    public int RunPrepared(string text,Action<ReadOnlySpanToken> receive,bool query=false)=>
        RunUtf8(text,0,receive,query);

    internal int RunDocument(string source,Action<ReadOnlySpanToken> receive,Action<double>? progress=null)=>
        RunUtf8(source,PreparedUtf8.CountSpacing(source),receive,query:false,progress);

    private int RunUtf8(ReadOnlySpan<char> text,int separators,Action<ReadOnlySpanToken> receive,bool query,Action<double>? progress=null)
    {
        if(text.IsEmpty)return 0;
        int count=checked(Encoding.UTF8.GetByteCount(text)+separators);
        byte[]? rented=null;
        Span<byte> output=count<=1024?stackalloc byte[count]:(rented=ArrayPool<byte>.Shared.Rent(count));
        try
        {
            int n=separators==0?Encoding.UTF8.GetBytes(text,output):PreparedUtf8.EncodeSpaced(text,output);
            return RunEncoded(output[..n],receive,query,progress);
        }
        finally{if(rented is not null)ArrayPool<byte>.Shared.Return(rented);}
    }
    internal int RunDocumentUtf8(ReadOnlySpan<byte> text,Action<ReadOnlySpanToken> receive,Action<double>? progress,int position)
    {
        int first=PreparedUtf8.NextCjk(text);
        if(first<0)return RunEncoded(text,receive,false,progress,position);
        int size=text.Length+2*((text.Length-first)/3);
        byte[]? rented=null;
        Span<byte> buffer=size<=1024?stackalloc byte[size]:(rented=ArrayPool<byte>.Shared.Rent(size));
        try
        {
            int n=PreparedUtf8.SpaceUtf8(text,first,buffer);
            return RunEncoded(buffer[..n],receive,false,progress,position);
        }
        finally{if(rented!=null)ArrayPool<byte>.Shared.Return(rented,true);}
    }
    private int RunEncoded(ReadOnlySpan<byte> text,Action<ReadOnlySpanToken> receive,bool query,Action<double>? progress,int position=0)
    {
        if(text.IsEmpty)return 0;
        _receive=receive;_pos=position-1;_failure=null;_inDocument=progress;_encodedLength=text.Length;
        try
        {
            fixed(byte* p=text)
            {
                int rc=((delegate* unmanaged[Cdecl]<nint,nint,int,byte*,int,delegate* unmanaged[Cdecl]<nint,int,byte*,int,int,int,int>,int>)_methods.Tokenize)
                    (_worker,GCHandle.ToIntPtr(_self),query?1:4,p,text.Length,&Token);
                if(_failure!=null)throw new InvalidOperationException("token callback failed",_failure);
                Check(rc);return _pos+1-position;
            }
        }
        finally{_receive=null;_inDocument=null;}
    }
    public string[] Terms(string raw)
    {
        List<string> a=[];
        RunPrepared(ContentText.TokenizeForIndex(raw),t=>a.Add(Encoding.UTF8.GetString(t.Bytes)),true);
        return a.ToArray();
    }
    private static void Check(int rc){if(rc!=0)throw new InvalidOperationException("native tokenizer rc="+rc);}
    public void Dispose()
    {
        if(_worker!=0){((delegate* unmanaged[Cdecl]<nint,void>)_methods.Delete)(_worker);_worker=0;}
        if(_db!=0){sqlite3_close(_db);_db=0;}
        if(_self.IsAllocated)_self.Free();
    }
}

internal static class IntCodec
{
    internal static readonly long[] Groups=new long[3];
    internal static void PutVar(BinaryWriter w,uint x)
    {
        while(x>=128){w.Write((byte)(x|0x80));x>>=7;}w.Write((byte)x);
    }

    private static int VarBytes(uint x)=> x<128?1:x<16384?2:x<2097152?3:x<268435456?4:5;
    internal static void Encode(BinaryWriter w, ReadOnlySpan<uint> all)
    {
        Span<byte> bytes = stackalloc byte[1 + 128 * 5];
        for (int at = 0; at < all.Length; at += 128)
        {
            var g = all.Slice(at, Math.Min(128, all.Length - at));
            int v = 0; uint max = 0; ulong sum = 0;
            foreach (uint x in g) { v += VarBytes(x); if (x > max) max = x; sum += x; }
            int bw = 32 - BitOperations.LeadingZeroCount(max);
            int cost = 8 * v, mode = 0, p = 0;
            if (bw * g.Length < cost) { mode = 1; p = bw; cost = bw * g.Length; }
            int k0 = Math.Max(0, BitOperations.Log2(sum / (uint)g.Length + 1) - 2);
            for (int k = k0; k <= Math.Min(30, k0 + 3); k++)
            {
                int n = (k + 1) * g.Length;
                if (n >= cost || (max >> k) > 2048) continue;
                foreach (uint x in g) n += (int)(x >> k);
                if (n < cost) { mode = 2; p = k; cost = n; }
            }
            Groups[mode]++;
            bytes[0] = (byte)((mode << 6) | p);
            int used = 1;
            if (mode == 0)
            {
                foreach (uint num in g)
                {
                    uint x = num;
                    while (x >= 128) { bytes[used++] = (byte)(x | 128); x >>= 7; }
                    bytes[used++] = (byte)x;
                }
            }
            else if (mode == 2 || p != 0)
            {
                ulong bucket = 0; int bits = 0;
                if (mode == 1)
                {
                    foreach (uint x in g) Pack(bytes, ref used, ref bucket, ref bits, x, p);
                }
                else
                {
                    uint mask = (1U << p) - 1;
                    foreach (uint x in g)
                    {
                        int q = (int)(x >> p);
                        while (q > 24) { int z = Math.Min(32, q); Pack(bytes, ref used, ref bucket, ref bits, 0, z); q -= z; }
                        ulong payload = ((ulong)(x & mask) << 1) | 1;
                        Pack(bytes, ref used, ref bucket, ref bits, payload << q, q + 1 + p);
                    }
                }
                if (bits != 0) bytes[used++] = (byte)bucket;
            }
            w.Write(bytes[..used]);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void Pack(Span<byte> bytes, ref int used, ref ulong bucket, ref int bits, ulong x, int n)
    {
        bucket |= x << bits; bits += n;
        if (bits >= 32)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes[used..], (uint)bucket);
            used += 4; bucket >>= 32; bits -= 32;
        }
        while (bits >= 8) { bytes[used++] = (byte)bucket; bucket >>= 8; bits -= 8; }
    }

    internal static void Decode(ReadOnlySpan<byte> bytes,ref int at,Span<uint> all)
    {
        for(int pos=0;pos<all.Length;pos+=128)
        {
            var g=all.Slice(pos,Math.Min(128,all.Length-pos));
            int mode=bytes[at++], width=mode&63;mode>>=6;
            if(mode==0)
            {
                for(int i=0;i<g.Length;i++)
                {
                    int b=bytes[at++];uint x=(uint)b&127;int shift=7;
                    while((b&128)!=0){ if(shift>28)throw new InvalidDataException("invalid varint"); b=bytes[at++]; x|=((uint)b&127)<<shift;shift+=7;}
                    g[i]=x;
                }
            }
            else if(mode==1)
            {
                if(width>32)throw new InvalidDataException("bad bit width");
                ulong stash=0;int bits=0;
                var mask=(1UL<<width)-1;
                for(int i=0;i<g.Length;i++)
                {
                    while(bits<width){stash|=(ulong)bytes[at++]<<bits;bits+=8;}
                    g[i]=(uint)(stash&mask);stash>>=width;bits-=width;
                }
            }
            else if(mode==2)
            {
                if(width>30)throw new InvalidDataException("bad rice width");
                ulong stash=0;int bits=0;
                ulong mask=(1UL<<width)-1;
                for(int i=0;i<g.Length;i++)
                {
                    uint q=0;
                    while(stash==0){q+=(uint)bits;stash=bytes[at++];bits=8;if(q>4096)throw new InvalidDataException("bad rice unary");}
                    int zeros=BitOperations.TrailingZeroCount(stash);
                    q+=(uint)zeros;stash>>=zeros+1;bits-=zeros+1;
                    while(bits<width){stash|=(ulong)bytes[at++]<<bits;bits+=8;}
                    g[i]=(q<<width)|(uint)(stash&mask);stash>>=width;bits-=width;
                }
            }
            else throw new InvalidDataException("unrecognized codec");
        }
    }
}
