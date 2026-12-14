namespace DiskAtlas.Core.Insights;

/// <summary>
/// Builds one file's change timeline from the USN log, limited to its 7-day retention.
/// NTFS reuses FRNs, so a Created event starts a new generation (Segment 0 = current).
/// </summary>
public static class FileBiography
{
    public sealed class Entry
    {
        public DateTime Time;

        public ChangeKind Kind;

        public string Name = string.Empty;

        /// <summary>Best-effort directory; null when it cannot be resolved without guessing.</summary>
        public string? ResolvedDir;

        /// <summary>0 = current FRN generation; larger values are older.</summary>
        public int Segment;

        /// <summary>Null for older records that lack the attribute bit.</summary>
        public bool? IsDirectory;
    }

    /// <summary>Same as TimeTravelLog retention.</summary>
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);

    /// <summary>Builds the timeline for a file identified by volume and FRN.</summary>
    public static List<Entry> Build(IndexEngine engine, char letter, long frn, string? pathHint, TimeSpan window)
    {
        if (window <= TimeSpan.Zero || window > MaxWindow)
        {
            window = MaxWindow;
        }

        DateTime since = DateTime.Now - window;
        var events = TimeTravelLog.TimelineOf(TimeTravelLog.Current.Query(null, since), frn)
            .Where(e => e.Volume == letter)   // FRNs repeat across volumes
            .ToList();

        var result = new List<Entry>(events.Count);
        if (events.Count == 0)
        {
            return result;
        }

        // Each Created event after the first starts a new generation.
        var generations = new int[events.Count];
        int genAsc = 0;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i].Kind == ChangeKind.Created && i > 0)
            {
                genAsc++;
            }
            generations[i] = genAsc;
        }
        int latestGen = genAsc;

        var volume = engine.GetVolume(letter);
        string? hintDir = null;
        string? hintName = null;
        if (pathHint is { Length: > 0 })
        {
            int slash = pathHint.LastIndexOf('\\');
            if (slash >= 0)
            {
                hintDir = pathHint.Substring(0, slash);
                hintName = pathHint.Substring(slash + 1);
            }
        }

        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            result.Add(new Entry
            {
                Time = e.Time,
                Kind = e.Kind,
                Name = e.Name,
                ResolvedDir = ResolveDir(volume, e, hintDir, hintName),
                Segment = latestGen - generations[i],
                IsDirectory = e.IsDirectory,
            });
        }

        return result;
    }

    private static string? ResolveDir(VolumeIndex? volume, ChangeEvent e, string? hintDir, string? hintName)
    {
        if (volume is not null && volume.TryGetIndex(e.ParentFrn, out int parentIndex))
        {
            string dir = volume.GetDirectory(parentIndex);
            if (dir.Length > 0)
            {
                return dir;
            }
        }

        // Reuse the hint only when names match; old-name events stay unresolved.
        if (hintDir is not null && hintName is not null &&
            string.Equals(hintName, e.Name, StringComparison.OrdinalIgnoreCase))
        {
            return hintDir;
        }

        return null;
    }
}
