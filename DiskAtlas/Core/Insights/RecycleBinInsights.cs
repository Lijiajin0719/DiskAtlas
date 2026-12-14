
namespace DiskAtlas.Core.Insights;

/// <summary>One aggregation bucket, shared by month, SID, size and directory breakdowns.</summary>
public sealed class RecycleBinBucket
{
    public string Label = string.Empty;

    public long Bytes;

    public int Count;
}

public sealed class RecycleBinSummary
{
    public long TotalBytes;

    public int TotalCount;

    /// <summary>Label is yyyy-MM, ascending; unknown dates go to "unknown".</summary>
    public List<RecycleBinBucket> ByMonth { get; } = new();

    public List<RecycleBinBucket> TopDirectories { get; } = new();

    public List<RecycleBinBucket> BySid { get; } = new();

    public List<RecycleBinBucket> BySizeBucket { get; } = new();

    /// <summary>Fixed age buckets: this week, 7-30, 30-90, 90+ days, unknown.</summary>
    public List<RecycleBinBucket> ByAge { get; } = new();

    /// <summary>Capped at MaxTrackedEntries; when truncated, no bulk cleaning is offered.</summary>
    public List<RecycleEntryInfo> Entries { get; } = new();

    public bool EntriesTruncated;

    public int UnknownTimeCount;

    public DateTime ScannedAt = DateTime.Now;

    public int RootsScanned;

    public string Note = string.Empty;
}

/// <summary>Read-only aggregation over $I recycle-bin entries; moves and deletes nothing.</summary>
public static class RecycleBinInsights
{
    private static readonly string[] SizeBucketLabels =
    {
        "< 1 MB", "1 - 10 MB", "10 - 100 MB", "100 MB - 1 GB", "≥ 1 GB", L10n.T("未知", "Unknown"),
    };

    public static readonly string[] AgeBucketLabels =
    {
        L10n.T("本周内", "This week"), L10n.T("7 - 30 天", "7–30 days"), L10n.T("30 - 90 天", "30–90 days"), L10n.T("90 天以上", "90+ days"), L10n.T("时间未知", "Unknown date"),
    };

    public const int MaxTrackedEntries = 20_000;

    public static RecycleBinSummary Scan(IEnumerable<string>? recycleRoots = null, CancellationToken ct = default)
    {
        var summary = new RecycleBinSummary();
        List<string> roots = recycleRoots is null
            ? RecycleRestorer.DiscoverRecycleRoots()
            : recycleRoots.Where(Directory.Exists).ToList();
        summary.RootsScanned = roots.Count;

        List<RecycleEntryInfo> entries;
        try
        {
            entries = RecycleRestorer.EnumerateEntries(roots);
        }
        catch (Exception ex)
        {
            summary.Note = L10n.T("枚举回收站失败：", "Could not list Recycle Bin items: ") + ex.Message;
            return summary;
        }

        var months = new Dictionary<string, RecycleBinBucket>(StringComparer.Ordinal);
        var directories = new Dictionary<string, RecycleBinBucket>(StringComparer.OrdinalIgnoreCase);
        var sids = new Dictionary<string, RecycleBinBucket>(StringComparer.OrdinalIgnoreCase);
        var ages = new RecycleBinBucket[AgeBucketLabels.Length];
        for (int i = 0; i < ages.Length; i++)
        {
            ages[i] = new RecycleBinBucket { Label = AgeBucketLabels[i] };
        }

        var sizes = new RecycleBinBucket[SizeBucketLabels.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            sizes[i] = new RecycleBinBucket { Label = SizeBucketLabels[i] };
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            long bytes = Math.Max(0, entry.Size);
            summary.TotalCount++;
            summary.TotalBytes += bytes;

            string month = entry.DeletedAtUtc == DateTime.MinValue
                ? L10n.T("未知", "Unknown")
                : entry.DeletedAtUtc.ToLocalTime().ToString("yyyy-MM");
            Add(months, month, bytes);

            string directory = DirectoryOf(entry.OriginalPath);
            // Unknown origins still count, or the breakdown would not add up to the total.
            Add(directories, directory.Length > 0 ? directory : L10n.T("（原目录未知）", "(Original folder unknown)"), bytes);

            Add(sids, string.IsNullOrEmpty(entry.Sid) ? L10n.T("(未知)", "(Unknown)") : entry.Sid, bytes);

            int bucket = SizeBucketOf(bytes);
            sizes[bucket].Count++;
            sizes[bucket].Bytes += bytes;

            if (entry.DeletedAtUtc == DateTime.MinValue)
            {
                summary.UnknownTimeCount++;
            }

            int age = AgeBucketOf(entry.DeletedAtUtc);
            ages[age].Count++;
            ages[age].Bytes += bytes;

            if (summary.Entries.Count < MaxTrackedEntries)
            {
                summary.Entries.Add(entry);
            }
            else
            {
                summary.EntriesTruncated = true;
            }
        }

        if (summary.EntriesTruncated)
        {
            summary.Note = (summary.Note.Length > 0 ? summary.Note + L10n.T("；", "; ") : string.Empty) +
                           (L10n.IsEnglish ? $"Details cover only the first {MaxTrackedEntries:N0} items. Totals include all {summary.TotalCount:N0}. " : $"明细只跟踪前 {MaxTrackedEntries:N0} 项（分档统计仍按全部 {summary.TotalCount:N0} 项计算），") +
                           L10n.T("因此本页不提供按明细的批量清理", "Bulk cleanup from these details is disabled.");
        }

        summary.ByMonth.AddRange(months.Values
            .OrderBy(bucket => bucket.Label == L10n.T("未知", "Unknown") ? 1 : 0)
            .ThenBy(bucket => bucket.Label, StringComparer.Ordinal));
        summary.TopDirectories.AddRange(directories.Values
            .OrderByDescending(bucket => bucket.Bytes)
            .ThenBy(bucket => bucket.Label, StringComparer.OrdinalIgnoreCase)
            .Take(20));
        summary.BySid.AddRange(sids.Values
            .OrderByDescending(bucket => bucket.Count)
            .ThenBy(bucket => bucket.Label, StringComparer.OrdinalIgnoreCase));
        summary.BySizeBucket.AddRange(sizes);
        summary.ByAge.AddRange(ages);

        return summary;
    }

    /// <summary>Bucket index: 0 = this week, 1 = 7-30 days, 2 = 30-90, 3 = 90+, 4 = unknown.</summary>
    private static int AgeBucketOf(DateTime deletedAtUtc)
    {
        if (deletedAtUtc == DateTime.MinValue)
        {
            return 4;
        }

        double days = (DateTime.UtcNow - deletedAtUtc).TotalDays;
        return days switch
        {
            < 7 => 0,
            < 30 => 1,
            < 90 => 2,
            _ => 3,
        };
    }

    /// <summary>Entries at least N days old; unknown-age entries are never returned.</summary>
    public static List<RecycleEntryInfo> OlderThan(RecycleBinSummary summary, int days)
    {
        if (summary is null || summary.EntriesTruncated)
        {
            return new List<RecycleEntryInfo>();
        }

        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, days));
        return summary.Entries
            .Where(entry => entry.DeletedAtUtc != DateTime.MinValue && entry.DeletedAtUtc <= cutoff)
            .OrderBy(entry => entry.DeletedAtUtc)
            .ToList();
    }

    private static void Add(Dictionary<string, RecycleBinBucket> map, string label, long bytes)
    {
        if (!map.TryGetValue(label, out var bucket))
        {
            bucket = new RecycleBinBucket { Label = label };
            map[label] = bucket;
        }

        bucket.Count++;
        bucket.Bytes += bytes;
    }

    private static string DirectoryOf(string originalPath)
    {
        if (string.IsNullOrEmpty(originalPath))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetDirectoryName(originalPath) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int SizeBucketOf(long bytes) => bytes switch
    {
        < 1024L * 1024L => 0,
        < 10L * 1024 * 1024 => 1,
        < 100L * 1024 * 1024 => 2,
        < 1024L * 1024 * 1024 => 3,
        >= 0 => 4,
    };

}
