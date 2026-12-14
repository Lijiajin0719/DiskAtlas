namespace DiskAtlas.Core.Insights;

/// <summary>Caps that keep insight scans within bounded memory.</summary>
public static class InsightLimits
{
    public const int MaxScanNodes = 6_000_000;

    public const int MaxGrowthRows = 60;

    public const int MaxGroups = 200;

    public const int MaxCoverageRows = 4_000;

    public const int HealthSampleSize = 200;
}

/// <summary>Core-layer size formatting so results can be formatted off the UI thread.</summary>
public static class InsightFormat
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} B" : $"{value:0.##} {units[unit]}";
    }
}

/// <summary>Files with the same name scattered across directories.</summary>
public sealed class NameClan
{
    public string Name = string.Empty;

    public List<ClanMember> Members { get; } = new();

    public long TotalSize => Members.Sum(m => m.Size);

    /// <summary>Likely current version: newest non-empty file.</summary>
    public ClanMember? Newest => Members
        .Where(m => m.Size > 0)
        .OrderByDescending(m => m.Modified)
        .ThenByDescending(m => m.Size)
        .FirstOrDefault();
}

public sealed class ClanMember
{
    public string Path = string.Empty;
    public long Size;
    public DateTime Modified;
    public bool IsDirectory;
}

/// <summary>Versions of the same document, detected by name suffix.</summary>
public sealed class VersionGroup
{
    public string Stem = string.Empty;

    public string Extension = string.Empty;

    public List<VersionEntry> Versions { get; } = new();

    public IReadOnlyList<VersionEntry> Intermediates =>
        Versions.OrderBy(v => v.Modified).SkipLast(1).ToList();
}

public sealed class VersionEntry
{
    public string Path = string.Empty;
    public string Name = string.Empty;
    public long Size;
    public DateTime Modified;

    public string Label = string.Empty;
}

public sealed class GrowthEntry
{
    public string Directory = string.Empty;

    public long AddedBytes;
    public int AddedCount;

    /// <summary>Always 0: USN delete events carry no size and the node is already a tombstone.</summary>
    public long RemovedBytes;

    public int RemovedCount;

    public long NetBytes => AddedBytes - RemovedBytes;
}

public sealed class QueryBudgetReport
{
    public long Scanned;
    public long ElapsedMs;
    public int Hits;
    public bool Truncated;
    public int MaxResults;

    public double NanosPerNode => Scanned > 0 ? (ElapsedMs * 1_000_000.0) / Scanned : 0;

    public string Verdict { get; set; } = string.Empty;
}

[Flags]
public enum MatchReason
{
    None = 0,
    FileName = 1,
    PathSegment = 2,
    Fuzzy = 4,
    Wildcard = 8,
    Filter = 16,
    Recent = 32,
    FrequentlyUsed = 64,
}

public sealed class CoverageEntry
{
    public string Directory = string.Empty;
    public CoverageState State;
    public int ObjectEstimate;
}

public enum CoverageState
{
    Indexed = 0,
    ExcludedByRule = 1,
    PermissionDenied = 2,
    ReadError = 3,
    NotScanned = 4,
    UnsupportedFileSystem = 5,
}

public sealed class HealthReport
{
    public int SampledNodes;
    public int MissingOnDisk;
    public int SampledDirectories;
    public int UnindexedFiles;

    /// <summary>Missing/sampled; above 3% suggests rebuilding the index.</summary>
    public double DriftRatio => SampledNodes > 0 ? (double)MissingOnDisk / SampledNodes : 0;

    public DateTime CheckedAt = DateTime.Now;
    public string Summary = string.Empty;
    public List<string> Samples { get; } = new();
}

public sealed class ImpactReport
{
    public int ScannedProjects;
    public int TotalReferences;

    public List<ImpactReference> References { get; } = new();

    public bool Truncated;
}

public sealed class ImpactReference
{
    public string SourcePath = string.Empty;
    public string TargetPath = string.Empty;

    public string Kind = string.Empty;
}

public sealed class OperationForecast
{
    public int ItemCount;
    public long TotalBytes;

    public double EstimatedSeconds;

    public int ExpectedFailures;

    public long ReclaimBytes;

    public string Summary = string.Empty;

    public bool LowConfidence;
}

public sealed class WorkspaceSnapshot
{
    public string Name = string.Empty;
    public string QueryText = string.Empty;
    public string SortKey = "name";
    public bool SortDescending;
    public DateTime SavedAt = DateTime.Now;

    /// <summary>Must stay settable: System.Text.Json ignores get-only properties on deserialize.</summary>
    public List<string> SelectedPaths { get; set; } = new();
}
