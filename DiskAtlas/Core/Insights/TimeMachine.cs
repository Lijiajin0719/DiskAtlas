using System.Diagnostics;
using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

/// <summary>Thrown when asOf predates the change log.</summary>
public sealed class TimeRangeException : Exception
{
    public DateTime OldestReplayable { get; }

    public TimeRangeException(string message, DateTime oldestReplayable)
        : base(message)
    {
        OldestReplayable = oldestReplayable;
    }
}

/// <summary>
/// Replays change-log events backwards from the current index to rebuild an earlier state.
/// Requests older than the log's first event are refused; restored items have unknown size and mtime.
/// </summary>
public static class TimeMachine
{
    /// <summary>Replays above this are refused; truncation would produce a wrong snapshot.</summary>
    public const int MaxReplayEvents = 2_000_000;

    /// <summary>Materialized snapshot cap for a full-volume reconstruct.</summary>
    public const int MaxReconstructEntries = 2_000_000;

    public sealed class HistoryEntry
    {
        public long Frn;
        public long ParentFrn;

        public string Name = string.Empty;

        /// <summary>Null when the attribute bit was not recorded.</summary>
        public bool? IsDirectory;

        public bool ExistedAt;

        public string? CurrentPath;

        /// <summary>Null when the parent chain is broken.</summary>
        public string? Directory;

        /// <summary>-1 for restored items (unknown).</summary>
        public long Size;

        /// <summary>FILETIME; 0 for restored items (unknown).</summary>
        public long Modified;

        /// <summary>True when Size/Modified are approximations.</summary>
        public bool Approximate;

        public string FullPath =>
            Directory is { Length: > 0 }
                ? (Directory.EndsWith('\\') ? Directory + Name : Directory + "\\" + Name)
                : Name;
    }

    public sealed class HistorySearchResult
    {
        public List<SearchHit> Hits { get; } = new();

        public string Error { get; set; } = string.Empty;

        /// <summary>Earliest replayable instant across the queried volumes.</summary>
        public DateTime OldestReplayable { get; set; } = DateTime.MaxValue;

        public long Scanned { get; set; }
        public long ElapsedMs { get; set; }
        public bool Truncated { get; set; }
    }

    /// <summary>MaxValue when the volume has no records, so nothing can be replayed.</summary>
    public static DateTime OldestReplayable(char letter) =>
        TimeTravelLog.Current.OldestEventTime(letter) ?? DateTime.MaxValue;

    public static List<HistoryEntry> Reconstruct(
        IndexEngine engine, char letter, DateTime asOf,
        string? scopePrefix = null, IProgress<double>? progress = null, CancellationToken ct = default)
        => ReconstructCore(engine, letter, asOf, scopePrefix, progress, ct, out _);

    public static List<HistoryEntry> Reconstruct(
        IndexEngine engine, char letter, DateTime asOf,
        string? scopePrefix, IProgress<double>? progress, CancellationToken ct, out bool truncated)
        => ReconstructCore(engine, letter, asOf, scopePrefix, progress, ct, out truncated);

    private static List<HistoryEntry> ReconstructCore(
        IndexEngine engine, char letter, DateTime asOf,
        string? scopePrefix, IProgress<double>? progress, CancellationToken ct, out bool truncated)
    {
        truncated = false;
        var vol = engine.GetVolume(letter)
            ?? throw new ArgumentException((L10n.IsEnglish ? $"Drive {letter}: is not indexed" : $"卷 {letter}: 不在索引中"));

        asOf = GuardRange(letter, asOf);
        var deltas = BuildDelta(CollectWindowEvents(letter, asOf));

        string? folderRoot = NormalizeScope(scopePrefix);
        var result = new List<HistoryEntry>();
        var byFrn = new Dictionary<long, HistoryEntry>();

        // Live nodes with the delta overlay applied.
        var nodes = vol.Nodes;
        int count = nodes.Count;
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((double)i / Math.Max(1, count));
            }

            var node = nodes[i];
            if (node.Frn == 0)
            {
                continue;
            }

            deltas.TryGetValue(node.Frn, out var delta);
            if (delta is { State: DeltaState.Removed })
            {
                continue;   // Created after asOf
            }

            string name = delta?.Name ?? vol.GetName(i);
            string directory = ResolveLiveDirectory(vol, i, node, delta);
            if (!InScope(directory, folderRoot))
            {
                continue;
            }

            var entry = new HistoryEntry
            {
                Frn = node.Frn,
                ParentFrn = delta is { HasParent: true } ? delta.ParentFrn : node.ParentFrn,
                Name = name,
                IsDirectory = node.IsDirectory,
                ExistedAt = true,
                CurrentPath = vol.GetPath(i),
                Directory = directory,
                Size = node.Size,
                Modified = node.Modified,
                Approximate = delta?.Approx ?? false,
            };
            result.Add(entry);
            byFrn[entry.Frn] = entry;

            if (result.Count >= MaxReconstructEntries)
            {
                truncated = true;
                break;
            }
        }

        // Items deleted after asOf, restored from their delete records.
        foreach (var (frn, delta) in deltas)
        {
            if (delta.State != DeltaState.Restored)
            {
                continue;
            }

            if (vol.TryGetIndex(frn, out int live) && live < count && nodes[live].Frn == frn)
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();

            string? directory = ResolveRestoredDirectory(vol, delta.ParentFrn, deltas);
            if (folderRoot is not null && (directory is null || !InScope(directory, folderRoot)))
            {
                continue;   // Unknown location cannot be scoped
            }

            var entry = new HistoryEntry
            {
                Frn = frn,
                ParentFrn = delta.ParentFrn,
                Name = delta.Name ?? string.Empty,
                IsDirectory = delta.HasAttributes ? (delta.Attributes & 0x0010) != 0 : null,
                ExistedAt = false,
                CurrentPath = null,
                Directory = directory,
                Size = -1,
                Modified = 0,
                Approximate = true,
            };
            result.Add(entry);
            byFrn[entry.Frn] = entry;

            if (result.Count >= MaxReconstructEntries)
            {
                truncated = true;
                break;
            }
        }

        // Resolve restored parents iteratively; give up after 8 passes.
        for (int pass = 0; pass < 8; pass++)
        {
            bool advanced = false;
            foreach (var entry in result)
            {
                if (entry.Directory is not null || entry.ExistedAt)
                {
                    continue;
                }
                if (byFrn.TryGetValue(entry.ParentFrn, out var parent) && parent.Directory is not null)
                {
                    entry.Directory = parent.FullPath;
                    advanced = true;
                }
            }
            if (!advanced)
            {
                break;
            }
        }

        progress?.Report(1);
        return result;
    }

    /// <summary>Searches the snapshot at asOf; restored items use NodeIndex -1.</summary>
    public static HistorySearchResult SearchAsOf(
        IndexEngine engine, Query query, DateTime asOf,
        int maxResults = 50_000, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new HistorySearchResult();

        foreach (char letter in InferLetters(engine, query))
        {
            DateTime oldest = OldestReplayable(letter);
            if (oldest < result.OldestReplayable)
            {
                result.OldestReplayable = oldest;
            }

            if (asOf < oldest)
            {
                result.Error = AppendLine(result.Error, DescribeOutOfRange(letter, asOf, oldest));
                continue;
            }

            try
            {
                SearchVolumeAsOf(engine, letter, query, asOf, maxResults, result, progress, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Error = AppendLine(result.Error, (L10n.IsEnglish ? $"Historical search failed for {letter}: {ex.Message}" : $"{letter}: 历史检索失败：{ex.Message}"));
            }

            if (result.Hits.Count >= maxResults)
            {
                result.Truncated = true;
                break;
            }
        }

        result.ElapsedMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static void SearchVolumeAsOf(
        IndexEngine engine, char letter, Query query, DateTime asOf,
        int maxResults, HistorySearchResult result, IProgress<double>? progress, CancellationToken ct)
    {
        var vol = engine.GetVolume(letter);
        if (vol is null)
        {
            return;
        }

        var deltas = BuildDelta(CollectWindowEvents(letter, asOf));
        string? folderRoot = NormalizeScope(query.FolderScope);
        bool hasPathFilter = query.HasPathFilter;

        var nodes = vol.Nodes;
        int count = nodes.Count;

        // Stream live nodes through the normal matchers using historical names.
        for (int i = 0; i < count; i++)
        {
            if ((i & 0x1FFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(Math.Min(0.95, (double)i / Math.Max(1, count)));
            }

            var node = nodes[i];
            if (node.Frn == 0)
            {
                continue;
            }

            deltas.TryGetValue(node.Frn, out var delta);
            if (delta is { State: DeltaState.Removed })
            {
                continue;   // Created after asOf
            }

            string name = delta?.Name ?? vol.GetName(i);
            string directory = ResolveLiveDirectory(vol, i, node, delta);
            if (folderRoot is not null && !SearchEngine.IsInsideFolder(directory, folderRoot))
            {
                continue;
            }

            string path = Combine(directory, name);
            bool matched = hasPathFilter
                ? SearchEngine.Matches(query, in node, path)
                : SearchEngine.MatchesNameOnly(query, in node, name);
            if (!matched)
            {
                continue;
            }

            result.Hits.Add(new SearchHit
            {
                Letter = letter,
                NodeIndex = i,
                Path = path,
                Name = name,
                Node = node,
            });
            if (result.Hits.Count >= maxResults)
            {
                result.Truncated = true;
                result.Scanned += i + 1;
                return;
            }
        }
        result.Scanned += count;

        // Restored deleted items use NodeIndex -1.
        foreach (var (frn, delta) in deltas)
        {
            if (delta.State != DeltaState.Restored)
            {
                continue;
            }

            if (vol.TryGetIndex(frn, out int live) && live < count && nodes[live].Frn == frn)
            {
                continue;   // Handled as a live node
            }

            ct.ThrowIfCancellationRequested();
            result.Scanned++;

            bool? isDir = delta.HasAttributes ? (delta.Attributes & 0x0010) != 0 : null;
            if (isDir is null && (query.WantsFile.HasValue || query.KindFilter.HasValue))
            {
                continue;   // Unknown directory flag cannot be filtered honestly
            }

            string? directory = ResolveRestoredDirectory(vol, delta.ParentFrn, deltas);
            if (folderRoot is not null && (directory is null || !SearchEngine.IsInsideFolder(directory, folderRoot)))
            {
                continue;   // Unknown location cannot be scoped
            }

            string name = delta.Name ?? string.Empty;
            string path = Combine(directory, name);

            var synth = new FileNode
            {
                Frn = frn,
                ParentFrn = delta.ParentFrn,
                Created = 0,
                Modified = 0,
                Size = -1,
                VolumeIndex = (byte)letter,
                DirId = -1,
                Flags = isDir == true ? NodeFlags.IsDirectory : NodeFlags.None,
            };

            bool matched = hasPathFilter
                ? SearchEngine.Matches(query, in synth, path)
                : SearchEngine.MatchesNameOnly(query, in synth, name);
            if (!matched)
            {
                continue;
            }

            result.Hits.Add(new SearchHit
            {
                Letter = letter,
                NodeIndex = -1,     // restored items are marked by -1
                Path = path,
                Name = name,
                Node = synth,
            });
            if (result.Hits.Count >= maxResults)
            {
                result.Truncated = true;
                return;
            }
        }

        progress?.Report(1);
    }


    private enum DeltaState : byte
    {
        Overlay = 0,
        Removed = 1,
        Restored = 2,
    }

    private sealed class Delta
    {
        public DeltaState State;
        public string? Name;
        public long ParentFrn;
        public bool HasParent;
        public ushort Attributes;
        public bool HasAttributes;
        public bool Approx;
    }

    /// <summary>Collects this volume's events after asOf; the log is append-ordered by time.</summary>
    private static List<TimeTravelLog.RawEvent> CollectWindowEvents(char letter, DateTime asOf)
    {
        var events = new List<TimeTravelLog.RawEvent>(4096);
        TimeTravelLog.Current.StreamRecords(asOf, e =>
        {
            if (e.Volume != letter)
            {
                return true;
            }

            events.Add(e);
            if (events.Count > MaxReplayEvents)
            {
                // Refuse rather than truncate.
                throw new InvalidOperationException(
                    (L10n.IsEnglish ? $"More than {MaxReplayEvents:N0} changes in this window. Choose a more recent asof: date." : $"时间窗内变更事件超过 {MaxReplayEvents:N0} 条，无法完整回放；请把 asof 时间点移近一些（缩短回放窗口）。"));
            }
            return true;
        }, provideNames: true);
        return events;
    }

    /// <summary>Replays events newest to oldest; the oldest event for each FRN wins.</summary>
    private static Dictionary<long, Delta> BuildDelta(List<TimeTravelLog.RawEvent> events)
    {
        var deltas = new Dictionary<long, Delta>();
        for (int i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (!deltas.TryGetValue(e.Frn, out var d))
            {
                deltas[e.Frn] = d = new Delta();
            }

            switch (e.Kind)
            {
                case ChangeKind.Created:
                    // Born after asOf: not in the snapshot
                    d.State = DeltaState.Removed;
                    d.Name = null;
                    d.HasParent = false;
                    break;
                case ChangeKind.Deleted:
                    // Alive at asOf: restore from the delete record
                    d.State = DeltaState.Restored;
                    d.Name = e.Name;
                    d.ParentFrn = e.ParentFrn;
                    d.HasParent = true;
                    if (e.Attributes != 0)
                    {
                        d.Attributes = e.Attributes;
                        d.HasAttributes = true;
                    }
                    break;
                case ChangeKind.Renamed:
                    // Applied newest first, the name settles on the asOf side
                    d.Name = e.Name;
                    d.ParentFrn = e.ParentFrn;
                    d.HasParent = true;
                    if (e.Attributes != 0)
                    {
                        d.Attributes = e.Attributes;
                        d.HasAttributes = true;
                    }
                    break;
                case ChangeKind.Modified:
                    // Content changed after asOf: size/mtime become approximations
                    d.Approx = true;
                    break;
            }
        }
        return deltas;
    }

    /// <summary>
    /// Directory at asOf: the historical parent when still alive, otherwise the current one.
    /// GetDirectory returns a directory node's own path, so it is stepped up one level here.
    /// </summary>
    private static string ResolveLiveDirectory(VolumeIndex vol, int index, in FileNode node, Delta? delta)
    {
        if (delta is { HasParent: true } && delta.ParentFrn != node.ParentFrn &&
            vol.TryGetIndex(delta.ParentFrn, out int parentIndex))
        {
            var parent = vol.Nodes[parentIndex];
            if (parent.Frn != 0 && parent.IsDirectory)
            {
                string dir = vol.GetPath(parentIndex);
                if (dir.Length > 0)
                {
                    return dir;
                }
            }
        }

        if (!node.IsDirectory)
        {
            return vol.GetDirectory(index);
        }

        string ownPath = vol.GetDirectory(index);
        if (ownPath.Length == 0)
        {
            return string.Empty;
        }

        int slash = ownPath.LastIndexOf('\\');
        if (slash < 0)
        {
            return string.Empty;
        }

        if (slash == 2)
        {
            return vol.Root;   // "D:\proj" sits directly under the root
        }

        return ownPath.Substring(0, slash);
    }

    /// <summary>Walks the delta chain up to 8 levels; null when the chain breaks.</summary>
    private static string? ResolveRestoredDirectory(VolumeIndex vol, long parentFrn, Dictionary<long, Delta> deltas)
    {
        var chain = new List<string>(4);
        long current = parentFrn;

        for (int hop = 0; hop < 8; hop++)
        {
            if (vol.TryGetIndex(current, out int index))
            {
                var node = vol.Nodes[index];
                // A reused FRN that is now a file means the old parent is gone
                if (node.Frn != 0 && node.IsDirectory)
                {
                    string dir = vol.GetPath(index);
                    if (dir.Length == 0)
                    {
                        return null;
                    }
                    for (int k = chain.Count - 1; k >= 0; k--)
                    {
                        dir = dir.EndsWith('\\') ? dir + chain[k] : dir + "\\" + chain[k];
                    }
                    return dir;
                }
            }

            if (deltas.TryGetValue(current, out var d) &&
                d.State == DeltaState.Restored && d.HasParent && d.Name is { Length: > 0 })
            {
                chain.Add(d.Name);
                current = d.ParentFrn;
                continue;
            }

            return null;   // Broken chain
        }

        return null;       // Too deep
    }

    private static DateTime GuardRange(char letter, DateTime asOf)
    {
        // Future timestamps clamp to now.
        if (asOf > DateTime.Now)
        {
            asOf = DateTime.Now;
        }

        DateTime oldest = OldestReplayable(letter);
        if (asOf < oldest)
        {
            throw new TimeRangeException(DescribeOutOfRange(letter, asOf, oldest), oldest);
        }

        return asOf;
    }

    private static string DescribeOutOfRange(char letter, DateTime asOf, DateTime oldest) =>
        oldest == DateTime.MaxValue
            ? (L10n.IsEnglish ? $"No change history for drive {letter}:. Cannot reconstruct the {asOf:yyyy-MM-dd HH:mm} snapshot. History is off or was cleared." : $"超出可回溯范围：卷 {letter}: 没有任何可回溯的变更记录（变更历史未启用或已被清空），无法重建 {asOf:yyyy-MM-dd HH:mm} 的历史快照。")
            : (L10n.IsEnglish ? $"Drive {letter}: retains history back to {oldest:yyyy-MM-dd HH:mm} (7 days). Cannot reconstruct {asOf:yyyy-MM-dd HH:mm}. Pick a more recent date." : $"超出可回溯范围：卷 {letter}: 的变更日志最早只能回溯到 {oldest:yyyy-MM-dd HH:mm}（保留期 7 天），无法重建 {asOf:yyyy-MM-dd HH:mm} 的历史快照，请用更近的时间点。");

    /// <summary>No trailing separator is added; IsInsideFolder checks the boundary itself.</summary>
    private static string? NormalizeScope(string? scopePrefix)
    {
        if (string.IsNullOrWhiteSpace(scopePrefix))
        {
            return null;
        }

        string normalized = PathUtil.Normalize(scopePrefix.Trim());
        return normalized.Length == 0 ? null : normalized;
    }

    private static bool InScope(string? directory, string? folderRoot) =>
        folderRoot is null || (directory is not null && SearchEngine.IsInsideFolder(directory, folderRoot));

    private static string Combine(string? directory, string name) =>
        directory is { Length: > 0 }
            ? (directory.EndsWith('\\') ? directory + name : directory + "\\" + name)
            : name;

    private static string AppendLine(string error, string line) =>
        error.Length == 0 ? line : error + Environment.NewLine + line;

    /// <summary>Uses the drive letter from FolderScope or PathContains; otherwise all volumes.</summary>
    private static List<char> InferLetters(IndexEngine engine, Query query)
    {
        var single = new List<char>(1);

        string? scope = query.FolderScope;
        if (scope is { Length: >= 2 } && scope[1] == ':' && char.IsLetter(scope[0]))
        {
            single.Add(char.ToUpperInvariant(scope[0]));
            return single;
        }

        if (query.PathContains is { Length: > 0 })
        {
            foreach (var fragment in query.PathContains.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (fragment.Length >= 2 && fragment[1] == ':' && char.IsLetter(fragment[0]))
                {
                    single.Add(char.ToUpperInvariant(fragment[0]));
                    return single;
                }
            }
        }

        return engine.Letters;
    }
}
