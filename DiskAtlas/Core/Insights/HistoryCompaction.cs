using System.Buffers.Binary;
namespace DiskAtlas.Core.Insights;

internal static class HistoryCompaction
{
    // Record is synchronized by the desktop's existing log lock. The caller closes the
    // append stream before entering and reopens it in finally, including on I/O failure.
    internal static void Compact(string path,int cap)
    {
        var cutoff=DateTime.Now.AddDays(-7);
        long[] counts=new long[256];
        const int header=30;
        byte[] block=new byte[1024*1024];
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            bool rewrite=false;
            using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,1,FileOptions.SequentialScan)){
                Walk(null);
                if(!rewrite)return;
                input.Position=0;
                using var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,256*1024,FileOptions.SequentialScan);
                Walk(output);
                output.Flush(true);
                void Walk(FileStream? target){
                    int trailing=0;
                    while(true){
                        int n=input.Read(block.AsSpan(trailing));
                        if(n==0){
                            if(trailing!=0)throw new InvalidDataException("Truncated history record");
                            return;
                        }
                        int length=n+trailing,pos=0,run=0;
                        while(length-pos>=header){
                            int size=header+BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(pos+28));
                            if(size>length-pos)break;
                            long stamp=BinaryPrimitives.ReadInt64LittleEndian(block.AsSpan(pos));
                            int drive=block[pos+16];
                            bool keep=(ulong)stamp<=2650467743999999999UL && DateTime.FromFileTimeUtc(stamp).ToLocalTime()>=cutoff;
                            if(target==null){
                                if(!keep||++counts[drive]>cap)rewrite=true;
                            }else if(!keep||counts[drive]-->cap){
                                if(pos>run)target.Write(block.AsSpan(run,pos-run));
                                run=pos+size;
                            }
                            pos+=size;
                        }
                        if(target!=null&&pos>run)target.Write(block.AsSpan(run,pos-run));
                        trailing=length-pos;
                        if(trailing!=0)block.AsSpan(pos,trailing).CopyTo(block);
                    }
                }
            }
            File.Move(temp,path,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
