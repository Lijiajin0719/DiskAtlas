using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

// The queue always admits one job. Memory pressure reduces the amount of work in flight,
// not the document, page or token limits. Only an actual failed allocation uses retry logic.
internal readonly record struct RebuildFlow(int Parsers,int Heavy,int Ocr,int Pack,long ParseBytes,long QueueBytes,int DelayMs)
{
    internal const long MiB=1024*1024;
    internal static RebuildFlow At(long free,int cpu,bool searching=false)
    {
        long mb=Math.Clamp(free/MiB,0,65536);
        int cores=Math.Max(1,cpu-(searching?Math.Max(2,cpu/2):2));
        int workers=Math.Min(cores,(int)Math.Clamp((mb-256)/245,1,16));
        int heavy=Math.Min(workers,(int)Math.Clamp(mb/1250,1,4));
        // A raster worker normally uses a fraction of a parser's worst-case budget.
        // Leave room for the desktop, reduce admissions immediately when free memory falls.
        int slots=mb<1152?1:mb<1856?2:mb<2688?3:4;
        int lanes=Math.Min(Math.Max(1,cores/2),slots);
        if(searching)lanes=Math.Min(2,lanes);
        return new(workers,heavy,lanes,Math.Min(mb>=2048?8:4,workers),
            Math.Clamp((mb-256)/6,2,768)*MiB,Math.Clamp((mb-256)/60,1,96)*MiB,
            mb<192?140:mb<384?45:mb<768?12:mb<1280?3:0);
    }

    private static int _searching;
    internal static void QueryStarted()=>Interlocked.Increment(ref _searching);
    internal static void QueryFinished()=>Interlocked.Decrement(ref _searching);
    internal static readonly AsyncLocal<long?> TestAvailableBytes=new();
    internal static RebuildFlow Current=>At(TestAvailableBytes.Value??IndexMemoryPressure.Read().Free,Environment.ProcessorCount,Volatile.Read(ref _searching)>0);
    internal void Pace(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(DelayMs>0 && token.WaitHandle.WaitOne(DelayMs))token.ThrowIfCancellationRequested();
    }
}

