namespace DiskAtlas.Core.Content;

public enum ContentIndexTypeMode
{
    Default,
    All,
    Custom
}

public readonly record struct IndexProgressEstimate(
    string Stage,
    long Done,
    long Total,
    double ItemsPerSecond,
    TimeSpan? Remaining,
    bool Calibrating,
    bool Paused,
    long PendingOcr,
    TimeSpan Elapsed,
    bool Stalled);
