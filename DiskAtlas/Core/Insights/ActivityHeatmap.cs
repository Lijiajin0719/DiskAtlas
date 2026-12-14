namespace DiskAtlas.Core.Insights;

/// <summary>
/// Read-only snapshot built on a background thread; all times are local.
/// </summary>
public sealed class HeatmapData
{
    /// <summary>Per-day counts in ascending local date order; Renamed is tracked separately.</summary>
    public List<(DateTime Day, int Created, int Deleted, int Modified, int Renamed)> Daily { get; } = new();

    /// <summary>7x24 change-event counts; row 0 is Monday, columns are local hours.</summary>
    public int[,] WeekHour { get; } = new int[7, 24];

    /// <summary>Directories with the most events; empty without an engine to resolve FRNs.</summary>
    public List<(string Dir, int Count)> TopDirs { get; } = new();

    /// <summary>Window start, clamped to the log retention period.</summary>
    public DateTime WindowStart { get; set; }

    public DateTime WindowEnd { get; set; }

    /// <summary>Total events counted; each rename contributes two raw records.</summary>
    public int TotalEvents { get; set; }

    /// <summary>True when the requested window exceeds the 7-day log retention.</summary>
    public bool WindowClamped { get; set; }

    /// <summary>True when directory tracking was capped, so counts are lower bounds.</summary>
    public bool TopDirsApproximate { get; set; }
}

/// <summary>
/// Streams the change log once instead of materializing names; memory scales with the window, not the event count.
/// </summary>
public static class ActivityHeatmap
{
    /// <summary>Same as TimeTravelLog retention; larger windows are clamped.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);

    public const int MaxTopDirs = 200;

    /// <summary>Distinct directories tracked before new ones are dropped.</summary>
    private const int MaxTrackedDirs = 20_000;

    /// <summary>Aggregates activity; passing an engine also resolves top directories.</summary>
    public static HeatmapData Build(
        IndexEngine? engine = null,
        char? letter = null,
        TimeSpan window = default,
        CancellationToken ct = default)
    {
        var data = new HeatmapData();

        if (window <= TimeSpan.Zero)
        {
            window = MaxWindow;
        }
        else if (window > MaxWindow)
        {
            window = MaxWindow;
            data.WindowClamped = true;
        }

        DateTime end = DateTime.Now;
        DateTime start = end - window;
        data.WindowStart = start;
        data.WindowEnd = end;
        char? volumeFilter = letter is null ? null : char.ToUpperInvariant(letter.Value);

        var dayIndex = new Dictionary<DateTime, int>(16);
        for (DateTime day = start.Date; day <= end.Date; day = day.AddDays(1))
        {
            dayIndex[day] = data.Daily.Count;
            data.Daily.Add((day, 0, 0, 0, 0));
        }

        // Keys are pooled VolumeIndex.Directories strings; no name allocations.
        Dictionary<string, int>? dirHits = engine is null
            ? null
            : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool dirsCapped = false;

        int events = 0;
        int total = 0;
        bool cancelled = false;

        TimeTravelLog.Current.StreamRecords(start, raw =>
        {
            unchecked
            {
                events++;
            }

            if ((events & 0x7FF) == 0 && ct.IsCancellationRequested)
            {
                cancelled = true;
                return false;
            }

            if (volumeFilter is not null && raw.Volume != volumeFilter.Value)
            {
                return true;
            }

            total++;

            DateTime day = raw.Time.Date;
            if (dayIndex.TryGetValue(day, out int di))
            {
                var row = data.Daily[di];
                switch (raw.Kind)
                {
                    case ChangeKind.Created:
                        row.Created++;
                        break;
                    case ChangeKind.Deleted:
                        row.Deleted++;
                        break;
                    case ChangeKind.Modified:
                        row.Modified++;
                        break;
                    case ChangeKind.Renamed:
                        row.Renamed++;
                        break;
                }
                data.Daily[di] = row;
            }

            // Monday = 0
            if ((uint)raw.Time.Hour < 24)
            {
                data.WeekHour[((int)raw.Time.DayOfWeek + 6) % 7, raw.Time.Hour]++;
            }

            // Unresolvable parents are skipped rather than guessed.
            if (dirHits is not null && !dirsCapped)
            {
                string? dir = ResolveParentDirectory(engine!, raw.Volume, raw.ParentFrn);
                if (dir is not null)
                {
                    if (dirHits.TryGetValue(dir, out int count))
                    {
                        dirHits[dir] = count + 1;
                    }
                    else if (dirHits.Count < MaxTrackedDirs)
                    {
                        dirHits[dir] = 1;
                    }
                    else
                    {
                        dirsCapped = true;
                    }
                }
            }

            return true;
        });

        if (cancelled)
        {
            ct.ThrowIfCancellationRequested();
        }

        data.TotalEvents = total;
        data.TopDirsApproximate = dirsCapped;

        if (dirHits is { Count: > 0 })
        {
            foreach (var (dir, count) in dirHits
                         .OrderByDescending(kv => kv.Value)
                         .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                         .Take(MaxTopDirs))
            {
                data.TopDirs.Add((dir, count));
            }
        }

        return data;
    }

    /// <summary>Resolves a parent FRN to a pooled directory path; null when unknown.</summary>
    private static string? ResolveParentDirectory(IndexEngine engine, char volumeLetter, long parentFrn)
    {
        if (parentFrn == 0)
        {
            return null;
        }

        var volume = engine.GetVolume(volumeLetter);
        if (volume is null)
        {
            return null;
        }

        if (!volume.TryGetIndex(parentFrn, out int parentIndex))
        {
            return null;
        }

        var nodes = volume.Nodes;
        if ((uint)parentIndex >= (uint)nodes.Count)
        {
            return null;
        }

        var parent = nodes[parentIndex];
        if (parent.Frn == 0 || !parent.IsDirectory)
        {
            return null;
        }

        // For directory nodes GetPath returns their own full path.
        string dir = volume.GetPath(parentIndex);
        return dir.Length == 0 ? null : dir;
    }
}
