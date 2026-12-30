using System.Text.Json;

namespace DiskAtlas.Core.Content;

internal static class OcrBorrowEvidence
{
    private static readonly bool On=Environment.GetEnvironmentVariable("QF_EXPERIMENT_OCR_BORROW_EVIDENCE")=="1";
    private static long _borrowed,_maxActive,_badAdmissions,_legacy,_native,_pairedPages,_pairedRequests,_denied,_returned,_waitingDenied;
    internal static void Admit(int active,int admittedLimit,bool borrowed,bool serialDocument)
    {
        if(!On)return;
        if(borrowed)Interlocked.Increment(ref _borrowed);
        if(active>admittedLimit || borrowed && !serialDocument)Interlocked.Increment(ref _badAdmissions);
        long old;
        do {old=Interlocked.Read(ref _maxActive); if(active<=old)return;}
        while(Interlocked.CompareExchange(ref _maxActive,active,old)!=old);
    }
    internal static void Denied(bool hasWaitingDocument)
    {
        if(!On)return;
        Interlocked.Increment(ref _denied);
        if(hasWaitingDocument)Interlocked.Increment(ref _waitingDenied);
    }
    internal static void Returned()
    {
        if(On)Interlocked.Increment(ref _returned);
    }
    internal static void Worker(bool native)
    {
        if(On)Interlocked.Increment(ref (native ? ref _native : ref _legacy));
    }
    internal static void Child(string line)
    {
        if(!On||line.Length>1000||!line.StartsWith('{'))return;
        try
        {
            using var json=JsonDocument.Parse(line);
            if(json.RootElement.TryGetProperty("pairedPages",out var n) && n.TryGetInt64(out long pages) && pages is >0 and <=192)
            {
                Interlocked.Add(ref _pairedPages,pages);Interlocked.Increment(ref _pairedRequests);
            }
        }
        catch(JsonException){}catch(InvalidOperationException){}
    }
    internal static object Snapshot()=>new{Borrowed=Interlocked.Read(ref _borrowed),MaxActive=Interlocked.Read(ref _maxActive),
        AdmissionViolations=Interlocked.Read(ref _badAdmissions), LegacyRequests=Interlocked.Read(ref _legacy),
        NativeRequests=Interlocked.Read(ref _native),PairedPages=Interlocked.Read(ref _pairedPages),PairedRequests=Interlocked.Read(ref _pairedRequests),Denied=Interlocked.Read(ref _denied),WaitingDenied=Interlocked.Read(ref _waitingDenied),Returned=Interlocked.Read(ref _returned)};
    internal static bool Expect(bool paired) => On && Interlocked.Read(ref _badAdmissions)==0 && Interlocked.Read(ref _maxActive)<=2 &&
        Interlocked.Read(ref _borrowed)==Interlocked.Read(ref _returned) &&
        (paired ? Interlocked.Read(ref _borrowed)>0 && Interlocked.Read(ref _pairedPages)>0 &&
            Interlocked.Read(ref _native)>0 && Interlocked.Read(ref _legacy)==0 && Interlocked.Read(ref _pairedRequests)<=Interlocked.Read(ref _borrowed)
        : Interlocked.Read(ref _borrowed)==0 && Interlocked.Read(ref _pairedPages)==0 && Interlocked.Read(ref _native)==0 && Interlocked.Read(ref _legacy)>0);
}
