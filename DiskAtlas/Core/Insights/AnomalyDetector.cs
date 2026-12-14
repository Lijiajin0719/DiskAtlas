using DiskAtlas.Core.Stats;

namespace DiskAtlas.Core.Insights;

/// <summary>
/// Flags hours where many files share the same mtime; copies may preserve mtime, so this reflects
/// which files changed, not when. Causes are listed, not asserted.
/// </summary>
public sealed class AnomalyAlert
{
    public DateTime HourBucket;

    public int AffectedFiles;

    public string TopCategory = "其他";

    public string TopDirectory = string.Empty;

    /// <summary>Low at 1x threshold, medium at 2x, high at 4x.</summary>
    public string Severity = "低";

    public List<string> Samples { get; } = new();

    public string Summary = string.Empty;
}

/// <summary>One linear scan over node mtime; run on a background thread.</summary>
public static class AnomalyDetector
{
    /// <summary>Files per hour bucket that trigger an alert.</summary>
    public const int DefaultThresholdFiles = 5000;

    /// <summary>Matches change-log retention.</summary>
    public static readonly TimeSpan ScanWindow = TimeSpan.FromDays(7);

    public const int MaxSamples = 10;

    /// <summary>Returns alerts above the threshold, largest first.</summary>
    public static List<AnomalyAlert> Scan(
        IndexEngine engine,
        int thresholdFiles = DefaultThresholdFiles,
        CancellationToken ct = default)
    {
        if (thresholdFiles <= 0)
        {
            thresholdFiles = DefaultThresholdFiles;
        }

        DateTime now = DateTime.Now;
        DateTime windowStart = now - ScanWindow;
        long sinceFileTime = windowStart.ToFileTimeUtc();

        // At most 7x24 hour buckets.
        var buckets = new Dictionary<long, Bucket>(240);

        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var nodes = volume.Nodes;
            int count = Math.Min(nodes.Count, InsightLimits.MaxScanNodes);

            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var node = nodes[i];
                if (node.Frn == 0 || node.IsDirectory)
                {
                    continue;
                }

                long modified = node.Modified;
                if (modified <= 0 || modified < sinceFileTime)
                {
                    continue;
                }

                DateTime time;
                try
                {
                    time = DateTime.FromFileTimeUtc(modified).ToLocalTime();
                }
                catch
                {
                    continue;   // Invalid FILETIME: drop this record only.
                }

                long bucketKey = time.Ticks - (time.Ticks % TimeSpan.TicksPerHour);
                if (!buckets.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new Bucket { Hour = new DateTime(bucketKey, DateTimeKind.Local) };
                    buckets[bucketKey] = bucket;
                }

                bucket.Total++;

                // Names are pooled; Classify only needs the extension.
                FileKind kind = FileClassifier.Classify(volume.GetName(i), isDirectory: false);
                if ((uint)kind < (uint)bucket.Categories.Length)
                {
                    bucket.Categories[(int)kind]++;
                }

                if (bucket.Dirs is not null)
                {
                    string dir = volume.GetDirectory(i);
                    if (dir.Length > 0)
                    {
                        if (bucket.Dirs.TryGetValue(dir, out int hits))
                        {
                            bucket.Dirs[dir] = hits + 1;
                        }
                        else if (bucket.Dirs.Count < MaxTrackedDirsPerBucket)
                        {
                            bucket.Dirs[dir] = 1;
                        }
                        else
                        {
                            bucket.DirCapped = true;
                        }
                    }
                }

                // GetPath allocates per call, so samples are capped.
                if (bucket.Samples.Count < MaxSamples)
                {
                    bucket.Samples.Add(volume.GetPath(i));
                }
            }
        }

        var alerts = new List<AnomalyAlert>();
        foreach (var bucket in buckets.Values)
        {
            if (bucket.Total < thresholdFiles)
            {
                continue;
            }

            alerts.Add(BuildAlert(bucket, thresholdFiles));
        }

        return alerts
            .OrderByDescending(a => a.AffectedFiles)
            .ThenByDescending(a => a.HourBucket)
            .ToList();
    }

    /// <summary>Caps directory tracking per bucket during build-hour floods.</summary>
    private const int MaxTrackedDirsPerBucket = 4096;

    private sealed class Bucket
    {
        public DateTime Hour;
        public int Total;
        public readonly int[] Categories = new int[Enum.GetValues<FileKind>().Length];
        public Dictionary<string, int>? Dirs = new(StringComparer.OrdinalIgnoreCase);
        public bool DirCapped;
        public readonly List<string> Samples = new(MaxSamples);
    }

    private static AnomalyAlert BuildAlert(Bucket bucket, int thresholdFiles)
    {
        int topKindIndex = 0;
        for (int k = 1; k < bucket.Categories.Length; k++)
        {
            if (bucket.Categories[k] > bucket.Categories[topKindIndex])
            {
                topKindIndex = k;
            }
        }

        string topCategory = bucket.Categories[topKindIndex] > 0
            ? FileClassifier.Label((FileKind)topKindIndex)
            : "其他";

        string topDirectory = string.Empty;
        if (bucket.Dirs is { Count: > 0 })
        {
            topDirectory = bucket.Dirs
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .First().Key;
        }

        string severity = bucket.Total >= thresholdFiles * 4 ? "高"
            : bucket.Total >= thresholdFiles * 2 ? "中"
            : "低";

        var alert = new AnomalyAlert
        {
            HourBucket = bucket.Hour,
            AffectedFiles = bucket.Total,
            TopCategory = topCategory,
            TopDirectory = topDirectory,
            Severity = severity,
        };

        alert.Samples.AddRange(bucket.Samples);

        string where = topDirectory.Length > 0 ? (L10n.IsEnglish ? $", mostly in {topDirectory}" : $"，集中在 {topDirectory}") : string.Empty;
        alert.Summary =
            (L10n.IsEnglish ? $"{bucket.Total:N0} files share a modification time in the hour starting {bucket.Hour:MM-dd HH:mm}" : $"{bucket.Hour:MM-dd HH:mm} 这一小时内共有 {bucket.Total:N0} 个文件的修改时间落点相同") +
            (L10n.IsEnglish ? $" (mostly {FileClassifier.DisplayLabel(topCategory)}{where}). Common causes include " : $"（以{topCategory}为主{where}）。这通常是批量写入造成的，常见原因包括：") +
            L10n.T("备份/还原工具、编译或安装过程、同步盘批量同步、杀毒软件扫描或加密，", "backup or restore jobs, builds, installers, large sync operations and security scans. ") +
            L10n.T("也可能是勒索软件在加密文件；请核对当时正在运行的程序，并抽查上方的样本文件。", "Encryption or ransomware can also cause this. Check running apps and the sample files.");

        return alert;
    }
}

internal static class InsightLabels
{
    internal static string Severity(string value) => !L10n.IsEnglish ? value : value switch
    {
        "高" => "High", "中" => "Medium", "低" => "Low", _ => value
    };
}
