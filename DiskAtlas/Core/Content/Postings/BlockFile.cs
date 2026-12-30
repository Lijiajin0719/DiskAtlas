using DiskAtlas.Core.Content;
using DiskAtlas.Infra;
using DiskAtlas.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace DiskAtlas.Core.Content.Postings;

internal sealed class PackedBase : IDisposable
{
    private readonly Dictionary<string,(long Start,long Length)> _entries=new(StringComparer.Ordinal);
    internal readonly FileStream File;

    internal static PackedBase? TryOpen(string root)
    {
        string path=Path.Combine(root,"base.qfb");
        if(!System.IO.File.Exists(path))return null;
        if((System.IO.File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Invalid base path");
        var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.RandomAccess);
        try{return new PackedBase(f);}
        catch{f.Dispose();throw;}
    }

    private PackedBase(FileStream file)
    {
        File=file;
        Span<byte> h=stackalloc byte[44];file.ReadExactly(h);
        int size=BinaryPrimitives.ReadInt32LittleEndian(h[8..]);
        if(!h[..8].SequenceEqual("QFBASE01"u8)||size is <=0 or >32*1024*1024 || size>file.Length-h.Length)
            throw new InvalidDataException("Invalid base header");
        byte[] table=new byte[size];file.ReadExactly(table);
        if(!SHA256.HashData(table).AsSpan().SequenceEqual(h[12..]))throw new InvalidDataException("Base directory checksum");
        using var r=new BinaryReader(new MemoryStream(table));
        long start=file.Position;
        while(r.BaseStream.Position<size)
        {
            string name=r.ReadString();long length=r.ReadInt64();
            if(length<16||length>file.Length-start||name!=Path.GetFileName(name)||!_entries.TryAdd(name,(start,length)))
                throw new InvalidDataException("Invalid base member");
            start+=length;
        }
        if(start!=file.Length)throw new InvalidDataException("Truncated base file");
    }

    internal bool Locate(string path,out (long Start,long Length) entry)=>_entries.TryGetValue(Path.GetFileName(path),out entry);
    public void Dispose()=>File.Dispose();
}

internal sealed class BlockFile : Stream
{
    private const int Page = 16384;
    private static ReadOnlySpan<byte> Tag => "QFSEEK01"u8;
    internal sealed class Meta
    {
        internal readonly long Length;
        internal readonly byte[] Table;
        internal readonly long Origin;
        internal readonly long Stored;
        internal Meta(long length, byte[] table, long origin, long stored)
        { Length = length; Table = table; Origin = origin; Stored = stored; }
    }
    internal Meta FileMeta { get; }
    private readonly FileStream _file;
    private readonly byte[] _table;
    private readonly byte[] _buf;
    private readonly int _slots;
    private readonly int[] _pages;
    private readonly uint[] _stamp;
    private uint _clock;
    private int _curSlot = -1;
    private long _position;
    private bool _closed;
    public override long Length { get; }
    public override bool CanSeek => !_closed;
    public override bool CanRead => !_closed;
    public override bool CanWrite => false;
    public override long Position
    {
        get => _position;
        set { if ((ulong)value > (ulong)Length) throw new InvalidDataException("Index seek out of range"); _position = value; }
    }

    private static uint Check(ReadOnlySpan<byte> input)
    {
        Span<byte> hash=stackalloc byte[32];
        SHA256.HashData(input,hash);
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }

    internal static void Publish(string temp,string final,CancellationToken token)
    {
        Pack(temp,final,token);
        File.Delete(temp);
    }

    internal sealed class Draft(string target) : Stream
    {
        private const int Limit=64*1024;
        private Stream _raw=new MemoryStream(Limit);

        private Stream Reserve(int count)
        {
            if(_raw is MemoryStream buffer && buffer.Position+count>Limit)
            {
                var file=new FileStream(target+".tmp",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,Limit,FileOptions.DeleteOnClose);
                _raw=file;
                buffer.WriteTo(file);
                file.Position=buffer.Position;
                buffer.Dispose();
            }
            return _raw;
        }

        internal void Publish(CancellationToken token)
        {
            _raw.Position=0;
            Pack(_raw,target,token);
        }

        public override bool CanRead=>false;
        public override bool CanSeek=>_raw.CanSeek;
        public override bool CanWrite=>_raw.CanWrite;
        public override long Length=>_raw.Length;
        public override long Position { get=>_raw.Position; set=>_raw.Position=value; }
        public override long Seek(long offset,SeekOrigin origin)=>_raw.Seek(offset,origin);
        public override void Flush()=>_raw.Flush();
        public override void WriteByte(byte value)=>Reserve(1).WriteByte(value);
        public override void Write(ReadOnlySpan<byte> bytes)=>Reserve(bytes.Length).Write(bytes);
        public override void Write(byte[] bytes,int offset,int count)=>Write(bytes.AsSpan(offset,count));
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if(disposing)_raw.Dispose();
            base.Dispose(disposing);
        }
    }

    internal static void Pack(string source,string target,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        Pack(input,target,token);
    }

    private static void Pack(Stream input,string target,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string staging=target+".pack.tmp";
        var output=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536);
        try
        {
            using(output)Encode(input,output,token);
            token.ThrowIfCancellationRequested();
            File.Move(staging,target);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
    }

    private static void Encode(Stream input,FileStream output,CancellationToken token)
    {
        int size=checked((int)input.Length);
        int count=(int)((input.Length+Page-1)/Page);
        byte[] table=new byte[8*count];
        Span<byte> raw=stackalloc byte[Page], encoded=stackalloc byte[Page];
        output.Position=16+table.Length;
        int parallel=count<16?1:RebuildFlow.Current.Pack;
        if(parallel>1)
        {
            // Compress independent pages in a bounded window, keeping the original byte order and checksums.
            int window=Math.Min(32,count);
            var pool=ArrayPool<byte>.Shared;
            var src=pool.Rent(Page*window);var dst=pool.Rent(Page*window);
            int[] sizes=new int[window];
            try{
                for(int start=0;start<count;start+=window){
                    int n=Math.Min(window,count-start);
                    input.ReadExactly(src.AsSpan(0,Math.Min(n*Page,size-start*Page)));
                    Parallel.For(0,n,new ParallelOptions{MaxDegreeOfParallelism=parallel,CancellationToken=token},j=>{
                        var block=src.AsSpan(j*Page,Math.Min(Page,size-(start+j)*Page));
                        var target=dst.AsSpan(j*Page,Page);
                        if(!BrotliEncoder.TryCompress(block,target,out int made,quality:1,window:16)||made>=block.Length){
                            block.CopyTo(target);made=block.Length;
                        }
                        sizes[j]=made;
                        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8*(start+j)+4),Check(block));
                    });
                    for(int j=0;j<n;j++){
                        output.Write(dst.AsSpan(j*Page,sizes[j]));
                        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8*(start+j)),checked((int)output.Position));
                    }
                }
            }finally{pool.Return(src,true);pool.Return(dst,true);}
        }
        else for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            var bytes=raw[..Math.Min(Page,size-i*Page)];
            input.ReadExactly(bytes);
            if(BrotliEncoder.TryCompress(bytes,encoded,out int made,quality:1,window:16) && made<bytes.Length)
                output.Write(encoded[..made]);
            else output.Write(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8*i),checked((int)output.Position));
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8*i+4),Check(bytes));
        }
        output.Position=0;
        output.Write(Tag);
        Span<byte> header=stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header,size);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..],Check(table));
        output.Write(header);output.Write(table);output.Flush(true);
    }

    internal static Stream Open(string path,int buffer,bool? packed=null,PackedBase? bundle=null,Meta? cached=null)
    {
        if(cached!=null)
        {
            if(bundle!=null && cached.Origin!=0)
            {
                if(packed==false)throw new InvalidDataException("Mismatched base pair");
                return new BlockFile(bundle.File,cached);
            }
            var fc=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,buffer,FileOptions.RandomAccess);
            try { return new BlockFile(fc,cached); }
            catch { fc.Dispose();throw; }
        }
        if(bundle!=null && bundle.Locate(path,out var entry))
        {
            if(packed==false)throw new InvalidDataException("Mismatched base pair");
            return new BlockFile(bundle.File,entry.Start,entry.Length);
        }
        var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,buffer,FileOptions.RandomAccess);
        try
        {
            if(packed==false)return f;
            Span<byte> tag=stackalloc byte[8];
            if(f.ReadAtLeast(tag,8,false)==8 && tag.SequenceEqual(Tag))return new BlockFile(f);
            if(packed==true)throw new InvalidDataException("Missing packed index header");
            f.Position=0;
            return f;
        }
        catch { f.Dispose();throw; }
    }

    private readonly long _origin, _stored;
    private BlockFile(FileStream f,Meta meta)
    {
        _file=f;_origin=meta.Origin;_stored=meta.Stored;
        Length=meta.Length;_table=meta.Table;FileMeta=meta;
        _slots=(int)Math.Clamp((Length+Page-1)/Page,1,2);
        _buf=ArrayPool<byte>.Shared.Rent(Page*_slots);
        _pages=new int[_slots];Array.Fill(_pages,-1);
        _stamp=new uint[_slots];
    }
    private BlockFile(FileStream f,long origin=0,long? stored=null)
    {
        _file=f;_origin=origin;_stored=stored??f.Length;
        Span<byte> h=stackalloc byte[16];
        if(origin!=0)
        {
            f.Position=origin;f.ReadExactly(h);
            if(!h[..8].SequenceEqual(Tag))throw new InvalidDataException("Missing base member header");
        }
        else f.ReadExactly(h[8..]);
        Length=BinaryPrimitives.ReadInt32LittleEndian(h[8..]);
        if(Length<0)throw new InvalidDataException("Invalid logical index length");
        int count=(int)((Length+Page-1)/Page);
        if(16+8*count>_stored)throw new InvalidDataException("Index directory overrun");
        _table=new byte[8*count];f.ReadExactly(_table);
        if(Check(_table)!=BinaryPrimitives.ReadUInt32LittleEndian(h[12..]) || End(count-1)!=_stored)
            throw new InvalidDataException("Incomplete index directory");
        FileMeta=new Meta(Length,_table,_origin,_stored);
        _slots=(int)Math.Clamp(count,1,2);
        _buf=ArrayPool<byte>.Shared.Rent(Page*_slots);
        _pages=new int[_slots];Array.Fill(_pages,-1);
        _stamp=new uint[_slots];
    }
    private int End(int i) => i<0 ? 16+_table.Length : BinaryPrimitives.ReadInt32LittleEndian(_table.AsSpan(8*i));
    private int Load(int index)
    {
        if(_curSlot>=0 && _pages[_curSlot]==index)return _curSlot;
        int victim=0;
        uint oldest=uint.MaxValue;
        for(int s=0;s<_slots;s++)
        {
            if(_pages[s]==index){_stamp[s]=++_clock;_curSlot=s;return s;}
            if(_pages[s]<0){victim=s;oldest=0;}
            else if(_stamp[s]<oldest){oldest=_stamp[s];victim=s;}
        }
        int start=End(index-1), end=End(index);
        var raw=_buf.AsSpan(victim*Page,(int)Math.Min(Page,Length-(long)index*Page));
        if(start<16+_table.Length || end<=start || end>_stored || end-start>raw.Length)
            throw new InvalidDataException("Invalid index page bounds");
        _pages[victim]=-1;
        if(_curSlot==victim)_curSlot=-1;
        _file.Position=_origin+start;
        if(end-start==raw.Length)_file.ReadExactly(raw);
        else
        {
            Span<byte> data=stackalloc byte[end-start];_file.ReadExactly(data);
            if(!BrotliDecoder.TryDecompress(data,raw,out int wrote)||wrote!=raw.Length)
                throw new InvalidDataException("Invalid index page");
        }
        if(Check(raw)!=BinaryPrimitives.ReadUInt32LittleEndian(_table.AsSpan(8*index+4)))
            throw new InvalidDataException("Index page checksum mismatch");
        _pages[victim]=index;_stamp[victim]=++_clock;_curSlot=victim;
        return victim;
    }
    public override int ReadByte()
    {
        ObjectDisposedException.ThrowIf(_closed,this);
        if(_position==Length)return -1;
        int slot=Load((int)(_position/Page));
        return _buf[slot*Page+(int)(_position++%Page)];
    }
    public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_closed,this);
        int total=(int)Math.Min(Length-_position,buffer.Length);
        for(int done=0;done<total;)
        {
            int slot=Load((int)(_position/Page));
            int offset=(int)(_position%Page), n=Math.Min(total-done,Page-offset);
            _buf.AsSpan(slot*Page+offset,n).CopyTo(buffer[done..]);
            _position+=n;done+=n;
        }
        return total;
    }
    public override long Seek(long offset,SeekOrigin origin) => Position=checked(offset+(origin switch
    {
        SeekOrigin.Current=>Position, SeekOrigin.End=>Length, SeekOrigin.Begin=>0, _=>throw new ArgumentOutOfRangeException(nameof(origin))
    }));
    protected override void Dispose(bool disposing)
    {
        if(disposing&&!_closed)
        {
            _closed=true;ArrayPool<byte>.Shared.Return(_buf,true);
            if(_origin==0)_file.Dispose();
        }
        base.Dispose(disposing);
    }
    public override void Flush() { }
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
