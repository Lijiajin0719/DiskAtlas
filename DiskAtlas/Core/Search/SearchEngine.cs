using DiskAtlas.Core.Stats;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace DiskAtlas.Core.Search;
public static class Wildcard
{
    public static bool IsMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool ignoreCase)
    {
        int inputIndex = 0;
        int patternIndex = 0;
        int starIndex = -1;
        int starInput = 0;

        while (inputIndex < input.Length)
        {
            if (patternIndex < pattern.Length && (pattern[patternIndex] == '?' || CharEqual(input[inputIndex], pattern[patternIndex], ignoreCase)))
            {
                inputIndex++;
                patternIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starInput = inputIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                inputIndex = ++starInput;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    private static bool CharEqual(char a, char b, bool ignoreCase) =>
        a == b || (ignoreCase && char.ToLowerInvariant(a) == char.ToLowerInvariant(b));
}

public static class Fuzzy
{
    public static bool IsSubsequence(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool ignoreCase)
    {
        if (pattern.Length == 0)
        {
            return true;
        }

        int position = 0;
        for (int i = 0; i < input.Length && position < pattern.Length; i++)
        {
            char a = ignoreCase ? char.ToLowerInvariant(input[i]) : input[i];
            char b = ignoreCase ? char.ToLowerInvariant(pattern[position]) : pattern[position];
            if (a == b)
            {
                position++;
            }
        }

        return position == pattern.Length;
    }
}

public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y) => Compare(x, y, out _);

    internal int Compare(string? x, string? y, out bool endedEarly)
    {
        endedEarly = false;
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }

        // A shared prefix can end midway through a number; compare that run in full.
        int prefix = x.AsSpan().CommonPrefixLength(y);
        while (prefix > 0 && char.IsDigit(x[prefix - 1])) prefix--;
        int ix = prefix;
        int iy = prefix;
        while (ix < x.Length && iy < y.Length)
        {
            char cx = x[ix];
            char cy = y[iy];
            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                // Compare digit runs by trimmed length, then digit-wise.
                int startX = ix;
                int startY = iy;
                while (ix < x.Length && char.IsDigit(x[ix]))
                {
                    ix++;
                }
                while (iy < y.Length && char.IsDigit(y[iy]))
                {
                    iy++;
                }

                int digitsX = startX;
                while (digitsX < ix && x[digitsX] == '0')
                {
                    digitsX++;
                }
                int digitsY = startY;
                while (digitsY < iy && y[digitsY] == '0')
                {
                    digitsY++;
                }

                int comparison = (ix - digitsX).CompareTo(iy - digitsY);
                if (comparison != 0)
                {
                    return comparison;
                }
                for (int k = 0; k < ix - digitsX; k++)
                {
                    comparison = x[digitsX + k].CompareTo(y[digitsY + k]);
                    if (comparison != 0)
                    {
                        return comparison;
                    }
                }
                continue;
            }

            int charComparison = cx == cy ? 0 : char.ToLowerInvariant(cx).CompareTo(char.ToLowerInvariant(cy));
            if (charComparison != 0)
            {
                return charComparison;
            }

            ix++;
            iy++;
        }

        endedEarly = ix < x.Length || iy < y.Length;
        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}

public sealed class SearchHit
{
    public char Letter;
    public int NodeIndex;
    // Large result sets rarely display more than a few dozen paths. The table is
    // immutable for existing IDs; subtree moves replace it, preserving this snapshot.
    private object _path = string.Empty;
    public string Path
    {
        get
        {
            object source = Volatile.Read(ref _path);
            if (source is string path) return path;
            string resolved = ((DirectoryTable)source).Compose(Node.DirId,Node.IsDirectory ? null : Name);
            Interlocked.CompareExchange(ref _path,resolved,source);
            return resolved;
        }
        set => _path = value;
    }
    internal void DeferPath(DirectoryTable table) => _path = table;
    internal DirectoryTable? DeferredDirectory => Volatile.Read(ref _path) as DirectoryTable;
    public string Name = string.Empty;

    /// <summary>Cached lowercase extension for ext sort; never affects matching.</summary>
    public string? ExtSortKey;

    /// <summary>Match context, 60 chars each side, single line; only content: queries set it.</summary>
    public string? ContentSnippet;

    /// <summary>Deterministic relevance score for sort:relevance only; never part of matching.</summary>
    public int Score;

    public FileNode Node { get; set; }

    /// <summary>Set for hits added by the assist pass; always appended after first-round hits.</summary>
    public bool FromAssist;
}

public sealed class SearchResult
{
    public List<SearchHit> Hits { get; } = new();
    public Query Query { get; set; } = new();
    public long ElapsedMs { get; set; }
    public bool Truncated { get; set; }
    public long Scanned { get; set; }

    public int AssistHits { get; set; }

    public string AssistReason { get; set; } = string.Empty;

    public long AssistScanNodes { get; set; }

    public bool TagFilterApplied { get; set; }

    public int ContentScanned { get; set; }

    public int ContentMatched { get; set; }

    public bool ContentCapped { get; set; }

    public int ContentSkipped { get; set; }

    public int ContentSizeProbed { get; set; }

    public string Error { get; set; } = string.Empty;

    /// <summary>Set when attr: filters need extended attribute data the loaded index never collected.</summary>
    public bool ExtendedAttributesUncollected { get; set; }

    public bool DuplicatesFilterTruncated { get; set; }

    public int DuplicatesKept { get; set; }
}

public sealed class SearchEngine
{
    private readonly IndexEngine _index;

    public SearchEngine(IndexEngine index)
    {
        _index = index;
        _shared = Shared.GetValue(index, static _ => new SharedState());
    }

    /// <summary>Normalized path prefixes ending in a backslash; matching paths are skipped.</summary>
    public List<string> IgnorePaths { get; } = new();

    public bool ChineseAssistEnabled { get; set; } = true;

    /// <summary>Include hidden items; defaults to true so direct callers keep prior behavior.</summary>
    public bool ShowHiddenFiles { get; set; } = true;

    public bool ShowSystemFiles { get; set; } = true;

    private NodeFlags BlockedFlags =>
        (ShowHiddenFiles ? NodeFlags.None : NodeFlags.IsHidden) |
        (ShowSystemFiles ? NodeFlags.None : NodeFlags.IsSystem);

    private static byte BlockedDirBits(NodeFlags blocked) =>
        (byte)(((blocked & NodeFlags.IsHidden) != 0 ? 1 : 0) |
                ((blocked & NodeFlags.IsSystem) != 0 ? 2 : 0));

    /// <summary>NTFS flags hidden/system on the directory itself, so the ancestor bitmask must be checked too.</summary>
    internal bool VisibleForStats(in FileNode node, byte[] mask) =>
        IsVisible(node, BlockedFlags, BlockedDirBits(BlockedFlags),mask);

    private static bool IsVisible(in FileNode node, NodeFlags blocked, byte blockedBits, byte[] dirMask)
    {
        if (blocked == NodeFlags.None)
        {
            return true;
        }

        if ((node.Flags & blocked) != 0)
        {
            return false;
        }

        int dirId = node.DirId;
        return (uint)dirId >= (uint)dirMask.Length || (dirMask[dirId] & blockedBits) == 0;
    }

    /// <summary>Assist pass runs only when first-round hits are below this count.</summary>
    public const int AssistThreshold = 200;

    public const int AssistMaxHits = 2000;

    public const long AssistMaxScanNodes = 8_000_000;

    /// <summary>Hard time budget for the assist scan; node budgets cannot cap a slow scan.</summary>
    public const int AssistTimeBudgetMs = 800;

    public bool IsIgnored(string path)
    {
        var spans = IgnorePaths;
        if (spans.Count == 0)
        {
            return false;
        }

        foreach (var prefix in spans)
        {
            if (path.AsSpan().StartsWith(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Leaves 1..4 cores for the UI and allows only one full scan at a time (see Run).</summary>
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    internal int? ScanWorkerLimit { get; set; }

    public static int SearchDegreeOfParallelism
    {
        get
        {
            if (_forceSingleThread) return 1;
            int cores = Environment.ProcessorCount;
            int reserve = Math.Clamp(cores / 4, 1, 4);
            return Math.Max(1, cores - reserve);
        }
    }

    /// <summary>Test hook: forces single-threaded scans without changing output.</summary>
    public static bool _forceSingleThread;

    internal ExitWorkRegistry? ExitWork { get; set; }

    public SearchResult Run(Query query, int maxResults = 50_000, CancellationToken ct = default)
        => Run(query, maxResults, ct, progress: null, onPartial: null);

    /// <summary>Searches with progress and partial-result callbacks; both fire on worker threads.</summary>
    public SearchResult Run(
        Query query,
        int maxResults,
        CancellationToken ct,
        IProgress<double>? progress,
        Action<IReadOnlyList<SearchHit>>? onPartial)
    {
        using var work = ExitWork?.TryStart(WorkKind.Search, ct);
        if (ExitWork != null && work == null) return new SearchResult { Query = query };
        Interlocked.Increment(ref _shared.ActiveQueries);
        try { return RunCore(query, maxResults, work?.Token ?? ct, progress, onPartial); }
        catch (Exception ex)
        {
            work?.Fail(ex.Message);
            throw;
        }
        finally { Interlocked.Decrement(ref _shared.ActiveQueries); }
    }

    internal bool IsRunning => Volatile.Read(ref _shared.ActiveQueries) != 0;

    private static bool IsDateScan(Query q) =>
        (q.MinModified.HasValue || q.MaxModified.HasValue || q.MinCreated.HasValue || q.MaxCreated.HasValue) &&
        !q.HasTerms && !q.HasPathFilter && q.FolderScope == null && !q.HasTagFilter &&
        !q.HasAttributeFilter && !q.HasContentFilter && !q.DuplicatesOnly &&
        q.Extensions.Count == 0 && q.ExcludedExtensions.Count == 0 && q.KindFilter == null &&
        q.MinSize == null && q.MaxSize == null && q.MinNameLength == null && q.MaxNameLength == null &&
        q.NameStartsWith == null && q.NameEndsWith == null && q.NameExact == null;

    private SearchResult RunCore(
        Query query,
        int maxResults,
        CancellationToken ct,
        IProgress<double>? progress,
        Action<IReadOnlyList<SearchHit>>? onPartial)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new SearchResult
        {
            Query = query,
        };

        bool matchAll = query.IsEmpty;
        var letters = _index.Letters;

        NodeFlags blocked = BlockedFlags;
        byte blockedBits = BlockedDirBits(blocked);

        // Attribute filters need extended attribute data; the set is checked so mixed queries are caught too.
        result.ExtendedAttributesUncollected =
            !_index.ExtendedAttributesCollected &&
            query.Attributes.Any(QueryParser.IsExtendedAttribute);
        maxResults = Math.Max(1,maxResults);
        long scanned = 0;
        // Content queries need final sizes and matching text before a row can count as a peer.
        var dupeCounts = query.DuplicatesOnly && !query.HasContentFilter
            ? new ConcurrentDictionary<string,int>(StringComparer.Ordinal) : null;
        bool hasPath = query.HasPathFilter;
        string? fragment = query.PathContainsParts.Length == 1 &&
            !query.PathContainsParts[0].Contains('\\') ? query.PathContainsParts[0] : null;
        string? folder = query.FolderScope?.TrimEnd('\\');
        bool needsPath = hasPath || IgnorePaths.Count != 0 || query.Tags.Count != 0;
        bool simplePath = fragment != null && query.PathNotContainsParts.Length == 0 && folder == null &&
            !query.MinDepth.HasValue && !query.MaxDepth.HasValue && IgnorePaths.Count == 0 && !query.HasTagFilter &&
            query.KindFilter == null && !query.OrGroups.Any(group => group.Any(term => term.MatchPath || term.PathSegments != null));
        var plain = !needsPath && !query.HasFilters &&
            query.OrGroups is [[{ Mode: MatchMode.Substring, PathSegments: null } term]] ? term : null;
        var comparison = plain?.CaseSensitive == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int workers = Math.Clamp(ScanWorkerLimit ?? int.MaxValue, 1, SearchDegreeOfParallelism);
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers };
        bool gated = false;
        try
        {
            _scanGate.Wait(ct);
            gated = true;
            const int chunkSize = 8192;
            var volumes = letters.Select(_index.GetVolume).OfType<VolumeIndex>().ToArray();
            var snapshots = volumes.Select(v =>
            {
                lock (v)
                    return (v.Letter, v.Nodes, v.Names, v.Directories, v.Root, v.Count,
                        Mask: blocked == NodeFlags.None ? Array.Empty<byte>() : v.DirVisibilityMask);
            }).ToArray();
            var jobs = new List<(int volume,int start)>();
            var first = new int[volumes.Length+1];
            for (int v=0;v<volumes.Length;v++)
            {
                first[v] = jobs.Count;
                for (int i=0; i<snapshots[v].Count;i+=chunkSize) jobs.Add((v,i));
            }
            first[^1]=jobs.Count;
            // One bit per candidate; no large per-volume hit lists for broad searches.
            var chunks = new ulong[]?[jobs.Count];
            int candidates = 0;
            var pathMasks = fragment == null && folder == null ? null :
                snapshots.Select(v => new byte[v.Directories.Count]).ToArray();
            int completed=0;
            string PathFor(int v, int i, in FileNode node, string name)
            {
                var snap = snapshots[v];
                if (node.DirId<0) return name;
                if ((uint)node.DirId >= (uint)snap.Directories.Count)
                    return snap.Root.EndsWith('\\') ? snap.Root+name : snap.Root+"\\"+name;
                return node.IsDirectory ? snap.Directories[node.DirId] : snap.Directories.Compose(node.DirId,name);
            }
            if (pathMasks!=null)
            {
                Parallel.For(0,jobs.Count, options, job =>
                {
                    var (v,start) = jobs[job];
                    int n=first[v+1]-first[v];
                    var table=snapshots[v].Directories;
                    var mask=pathMasks[v];
                    int left=(int)((long)mask.Length*(job-first[v])/n);
                    int right=(int)((long)mask.Length*(job-first[v]+1)/n);
                    for (int d = left; d < right; d++)
                    {
                        if ((d & 1023) == 0) ct.ThrowIfCancellationRequested();
                        if (folder != null && !IsInsideFolder(table[d], folder)) continue;
                        mask[d] = (byte)(fragment == null || table.ContainsPart(d, fragment) ? 2 : 1);
                    }
                });
            }
            if (IsDateScan(query))
            {
                // Recent and the quick panel can reject rows without paging in filenames.
                long minModified = query.MinModified ?? long.MinValue, maxModified = query.MaxModified ?? long.MaxValue;
                long minCreated = query.MinCreated ?? long.MinValue, maxCreated = query.MaxCreated ?? long.MaxValue;
                bool? files = query.WantsFile;
                var order = FieldOf(query.SortKey);
                bool localTop = maxResults <= 64 && order is SortField.Modified or SortField.Created;
                bool reverse = localTop && query.SortDescending;
                Parallel.For(0, jobs.Count, options, job =>
                {
                    var (v, start) = jobs[job];
                    var snap = snapshots[v];
                    var nodes = CollectionsMarshal.AsSpan(snap.Nodes);
                    int end = Math.Min(start + chunkSize, Math.Min(snap.Count, nodes.Length));
                    int found = 0;
                    ulong[]? ids = null;
                    // One extra candidate keeps the global merge's truncation sentinel.
                    var top = localTop ? new PriorityQueue<int, (long Time, int Index)>(maxResults + 1) : null;
                    int step = reverse ? -1 : 1;
                    for (int i = reverse ? end - 1 : start; i >= start && i < end; i += step)
                    {
                        if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                        ref readonly var node = ref nodes[i];
                        if (node.Modified < minModified || node.Modified > maxModified ||
                            node.Created < minCreated || node.Created > maxCreated || node.Frn == 0 ||
                            (files.HasValue && files.Value == node.IsDirectory) ||
                            !IsVisible(node, blocked, blockedBits, snap.Mask)) continue;
                        long time = order == SortField.Modified ? node.Modified : node.Created;
                        var key = reverse ? (time, i) : (~time, ~i);
                        if (top != null && top.Count > maxResults && top.TryPeek(out _, out var cutoff) &&
                            key.CompareTo(cutoff) <= 0) continue;
                        if (needsPath && IsIgnored(PathFor(v, i, node, i < snap.Names.Count ? snap.Names[i] : string.Empty))) continue;
                        found++;
                        if (top == null)
                            (ids ??= new ulong[chunkSize / 64])[(i - start) >> 6] |= 1UL << (i & 63);
                        else if (top.Count <= maxResults) top.Enqueue(i, key);
                        else top.EnqueueDequeue(i, key);
                    }

                    if (top != null)
                    {
                        foreach (var (i, _) in top.UnorderedItems)
                            (ids ??= new ulong[chunkSize / 64])[(i - start) >> 6] |= 1UL << (i & 63);
                    }
                    chunks[job] = ids;
                    Interlocked.Add(ref candidates, found);
                    Interlocked.Add(ref scanned, end - start);
                    int n = Interlocked.Increment(ref completed);
                    if ((n & 31) == 0) progress?.Report(0.95 * n / jobs.Count);
                });
            }
            else if (matchAll && !needsPath && !query.HasContentFilter)
            {
                // A volume may consume the entire global budget. Stop only after
                // collecting one extra row to distinguish exact fit from truncation.
                Parallel.For(0,volumes.Length,options,v =>
                {
                    var snap=snapshots[v];
                    var nodes=CollectionsMarshal.AsSpan(snap.Nodes);
                    int found=0,visited=0;
                    for(int job=first[v];job<first[v+1] && found<=maxResults;job++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int start=jobs[job].start;
                        var ids = new ulong[chunkSize / 64];
                        int end=Math.Min(start+chunkSize,nodes.Length);
                        for(int i=start;i<end && found<=maxResults;i++)
                        {
                            visited++;
                            ref readonly var node=ref nodes[i];
                            if (node.Frn==0 || !IsVisible(node,blocked,blockedBits,snap.Mask)) continue;
                            ids[(i - start) >> 6] |= 1UL << (i & 63);
                            found++;
                        }
                        chunks[job]=ids;
                    }
                    Interlocked.Add(ref candidates, found);
                    Interlocked.Add(ref scanned,visited);
                });
            }
            else Parallel.For(0,jobs.Count,options, job =>
            {
                var (v,start) = jobs[job];
                var snap = snapshots[v];
                int end=Math.Min(snap.Count,start+chunkSize);
                var nodes=CollectionsMarshal.AsSpan(snap.Nodes);
                ulong[]? ids = null;
                int found = 0;
                for(int i=start;i<end && i<nodes.Length;i++)
                {
                    if ((i&1023)==0) ct.ThrowIfCancellationRequested();
                    string name = i < snap.Names.Count ? snap.Names[i] : string.Empty;
                    if (plain != null && name.AsSpan().Contains(plain.Text, comparison) == plain.Negate) continue;
                    ref readonly var node = ref nodes[i];
                    if (node.Frn == 0 || !IsVisible(node, blocked, blockedBits, snap.Mask)) continue;
                    bool checkPath = needsPath;
                    if (pathMasks != null)
                    {
                        if ((uint)node.DirId < (uint)pathMasks[v].Length)
                        {
                            byte state = pathMasks[v][node.DirId];
                            if (state == 0 || (state == 1 && !name.Contains(fragment!, StringComparison.OrdinalIgnoreCase))) continue;
                            // A separator-free fragment cannot straddle a directory boundary.
                            if (simplePath && !node.IsDirectory && !name.Contains('\\')) checkPath = false;
                        }
                        else if (folder != null && !IsInsideFolder(snap.Root, folder)) continue;
                    }
                    if (plain == null && !matchAll && (!hasPath || !checkPath) && !MatchesNameOnly(query, node, name)) continue;
                    if (checkPath)
                    {
                        string path = PathFor(v,i,node,name);
                        if ((hasPath && !Matches(query,node,path)) || IsIgnored(path)) continue;
                        if (query.Tags.Count != 0 && !DiskAtlas.Core.Insights.TagStore.IsTagged(path,query.Tags)) continue;
                    }
                    if (dupeCounts != null)
                    {
                        if(node.IsDirectory) continue;
                        dupeCounts.AddOrUpdate(DuplicateKey(name,node.Size,query.DuplicatesMode),1,static (_,n)=>n+1);
                    }
                    (ids ??= new ulong[chunkSize / 64])[(i - start) >> 6] |= 1UL << (i & 63);
                    found++;
                }
                chunks[job]=ids;
                Interlocked.Add(ref candidates, found);
                Interlocked.Add(ref scanned,end-start);
                int n=Interlocked.Increment(ref completed);
                if ((n&31)==0) progress?.Report(0.95*n/jobs.Count);
            });

            // Consume spare capacity across volumes. Duplicate counts must be final before filtering.
            var pos=(int[])first.Clone();
            var offset=new int[volumes.Length];
            bool more=true;
            // Up to 500 probes can yield no readable file. Leave room for those and
            // a sentinel beyond the read budget; the display limit is applied last.
            int budget = query.HasContentFilter
                ? QueryParser.ContentFileCeiling + MaxSizeProbesPerQuery + 1 : maxResults;
            int unknownContentRows = 0;
            var selected = new List<(int Volume,int Index)>();
            SearchHit Materialize(int v, int i, SearchHit? spare = null)
            {
                var snap=snapshots[v];
                var node=snap.Nodes[i];
                string name=i<snap.Names.Count ? snap.Names[i] : string.Empty;
                var hit = spare ?? new SearchHit();
                hit.Letter = snap.Letter;
                hit.NodeIndex = i;
                hit.Node = node;
                hit.Name = name;
                hit.ExtSortKey = null;
                hit.Score = matchAll ? 0 : ScoreHit(query, name, string.Empty);
                if ((uint)node.DirId<(uint)snap.Directories.Count) hit.DeferPath(snap.Directories);
                else hit.Path=PathFor(v,i,node,name);
                return hit;
            }
            // Explicit sort directives must select the global top K, even if the
            // largest or most recent item falls after the display limit.
            PriorityQueue<SearchHit,SearchHit>? ranked=null;
            SearchHit? spare = null;
            if (!string.IsNullOrEmpty(query.SortKey) && !query.HasContentFilter && candidates > budget)
            {
                var field=FieldOf(query.SortKey);
                var paths = field == SortField.Path && candidates >= 2048 ? new PathOrder(candidates) : null;
                var extensions = field == SortField.Ext ? new ExtensionCache() : null;
                ranked=new(budget, Comparer<SearchHit>.Create((x,y)=>
                {
                    int cmp=paths?.Compare(x, y) ?? CompareFieldOnly(x, y, field, extensions);
                    if(cmp==0) cmp=x.NodeIndex.CompareTo(y.NodeIndex);
                    if(cmp==0) cmp=x.Letter.CompareTo(y.Letter);
                    return query.SortDescending ? cmp : -cmp;
                }));
            }
            bool direct = ranked == null && matchAll && !query.HasContentFilter;
            if (direct) result.Hits.Capacity = Math.Min(budget, candidates);
            else if (ranked == null) selected.Capacity = Math.Min(budget, candidates);
            while(more && (!result.Truncated || ranked!=null))
            {
                more=false;
                for (int v=0;v<volumes.Length;v++)
                {
                    var snap=snapshots[v];
                    while(pos[v]<first[v+1])
                    {
                        var ids = chunks[pos[v]];
                        int word = offset[v];
                        if (ids != null)
                            while (word < ids.Length && ids[word] == 0) word++;
                        if (ids == null || word == ids.Length)
                        {
                            ct.ThrowIfCancellationRequested();
                            pos[v]++;
                            offset[v] = 0;
                            continue;
                        }
                        offset[v] = word;
                        ulong bits = ids[word];
                        ids[word] = bits & (bits - 1);
                        int i = jobs[pos[v]].start + 64 * word + System.Numerics.BitOperations.TrailingZeroCount(bits);
                        if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                        if (i>=snap.Nodes.Count) continue;
                        var node=snap.Nodes[i];
                        if(node.Frn==0) continue;
                        string name=i<snap.Names.Count ? snap.Names[i] : string.Empty;
                        if(dupeCounts!=null && (!dupeCounts.TryGetValue(DuplicateKey(name,node.Size,query.DuplicatesMode),out int copies) || copies<2)) continue;
                        if (ranked!=null)
                        {
                            var hit = Materialize(v, i, spare);
                            if (ranked.Count<budget) ranked.Enqueue(hit,hit);
                            else { spare = ranked.EnqueueDequeue(hit, hit); result.Truncated = true; }
                            more=true;
                            break;
                        }
                        if(query.HasContentFilter)
                        {
                            if (node.IsDirectory || (node.Size == 0 && node.SizeIsKnown)) continue;
                            string ext=VolumeIndex.ExtensionOf(name);
                            if(Array.IndexOf(QueryParser.ContentTextExtensions,ext)<0) continue;
                            if(node.Size>(OfficeText.IsSupported(ext)?QueryParser.ContentOfficeMaxFileBytes:QueryParser.ContentMaxFileBytes)) continue;
                            // Keep walking: known-size candidates after this point remain searchable.
                            if (node.Size <= 0 && ++unknownContentRows > MaxSizeProbesPerQuery)
                            {
                                result.ContentCapped = true;
                                continue;
                            }
                        }
                        if ((direct ? result.Hits.Count : selected.Count) >= budget) { result.Truncated=true; break; }
                        if (direct) result.Hits.Add(Materialize(v, i));
                        else selected.Add((v, i));
                        more=true;
                        break;
                    }
                    if(result.Truncated && ranked==null) break;
                }
            }
            // Materialize paths only for final rows; independent sections preserve merge order.
            if (ranked != null)
            {
                result.Hits.Capacity = ranked.Count;
                foreach (var entry in ranked.UnorderedItems) result.Hits.Add(entry.Element);
            }
            else if (selected.Count != 0)
            {
                result.Hits.Capacity = selected.Count;
                CollectionsMarshal.SetCount(result.Hits, selected.Count);
                try
                {
                    Parallel.For(0, (selected.Count + 2047) / 2048, options, section =>
                    {
                        var rows = CollectionsMarshal.AsSpan(result.Hits);
                        for (int p = section * 2048; p < Math.Min(rows.Length, (section + 1) * 2048); p++)
                        {
                            var (v, i) = selected[p];
                            rows[p] = Materialize(v, i);
                        }
                    });
                }
                catch
                {
                    result.Hits.Clear();
                    throw;
                }
            }
            if (onPartial!=null && result.Hits.Count>0 && query.ContentTerms.Count==0 &&
                (sw.ElapsedMilliseconds>=70 || result.Hits.Count<AssistThreshold))
                onPartial(result.Hits.Take(512).ToList());
        }
        catch (OperationCanceledException) { result.Hits.Clear(); return result; }
        catch (Exception ex) { result.Error=ex.Message; }
        finally { if (gated) _scanGate.Release(); }

        result.Scanned = scanned;
        if (ChineseAssistEnabled &&
            result.Hits.Count < AssistThreshold &&
            result.Hits.Count < maxResults &&
            !query.HasOperation &&
            !query.AsOf.HasValue &&
            !HasCaseSensitiveTerm(query) &&
            !ct.IsCancellationRequested)
        {
            RunAssistPass(query, result, maxResults, ct, progress);
        }

        // content: second stage — reads only files already narrowed by name matching.
        if (query.ContentTerms.Count > 0)
        {
            // A candidate cap is not a display truncation: the latter depends on surviving rows.
            result.ContentCapped |= result.Truncated;
            result.Truncated = false;
            ApplyContentFilter(query, result, progress, ct, Math.Clamp(ScanWorkerLimit ?? 4, 1, 4));
        }

        if (query.Tags.Count > 0)
        {
            result.TagFilterApplied = true;
            result.Hits.RemoveAll(hit => !DiskAtlas.Core.Insights.TagStore.IsTagged(hit.Path, query.Tags));
        }

        if (query.DuplicatesOnly)
        {
            ApplyDuplicatesFilter(query, result, maxResults, dupeCounts);
        }

        if (!string.IsNullOrEmpty(query.SortKey))
        {
            try { Sort(result.Hits, query.SortKey, query.SortDescending, null, false, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                result.Hits.Clear();
                return result;
            }
        }

        if (result.Hits.Count > maxResults)
        {
            result.Hits.RemoveRange(maxResults,result.Hits.Count-maxResults);
            result.Truncated = true;
        }
        result.ElapsedMs = sw.ElapsedMilliseconds;
        progress?.Report(1d);
        return result;
    }

    /// <summary>Keeps hits whose duplicate group has 2+ members; directories never match.</summary>
    private static void ApplyDuplicatesFilter(
        Query query, SearchResult result, int maxResults,
        ConcurrentDictionary<string, int>? globalCounts)
    {
        var counts = globalCounts ?? new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        if (globalCounts is null)
        {
            foreach (var hit in result.Hits)
                if (!hit.Node.IsDirectory)
                    counts.AddOrUpdate(DuplicateKey(hit, query.DuplicatesMode), 1, static (_, n) => n + 1);
        }
        result.DuplicatesFilterTruncated = false;

        result.Hits.RemoveAll(hit => !IsDuplicateHit(hit, query.DuplicatesMode, counts));

        result.DuplicatesKept = result.Hits.Count;
    }

    private static bool IsDuplicateHit(
        SearchHit hit, DupeMode mode, ConcurrentDictionary<string, int> counts) =>
        !hit.Node.IsDirectory &&
        counts.TryGetValue(DuplicateKey(hit.Name, hit.Node.Size, mode), out int count) && count >= 2;

    private static string DuplicateKey(SearchHit hit, DupeMode mode) =>
        DuplicateKey(hit.Name, hit.Node.Size, mode);

    private static string DuplicateKey(string name, long size, DupeMode mode) => mode switch
    {
        DupeMode.NameOnly => name.ToLowerInvariant(),
        DupeMode.SizeOnly => size.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => name.ToLowerInvariant() + "\u0000" +
             size.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Bound metadata attempts, including failed lookups on slow shares.</summary>
    private const int MaxSizeProbesPerQuery = 500;

    private static bool TryProbeSize(string path, out long size)
    {
        try
        {
            // No path-only cache: a file can grow, shrink, or be replaced between searches.
            size = new FileInfo(path).Length;
            return true;
        }
        catch
        {
            size = 0;
            return false;
        }
    }

    /// <summary>Caps the per-file read at 512 KB; content hits sit near the head.</summary>
    private const int ContentReadHeadBytes = 512 * 1024;

    public const int ContentContextChars = 60;

    /// <summary>Applies content: to hits with file/byte budgets; overflow sets ContentCapped.</summary>
    private static void ApplyContentFilter(Query query, SearchResult result, IProgress<double>? progress, CancellationToken ct, int workers)
    {
        var hits = result.Hits;
        var candidates = new List<int>();
        long plannedBytes = 0;
        bool capped = result.ContentCapped;
        int attempts = 0;

        for (int index = 0; index < hits.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var hit = hits[index];
            if (hit.Node.IsDirectory || (hit.Node.Size == 0 && hit.Node.SizeIsKnown))
            {
                continue;
            }

            long size = hit.Node.Size;
            string extension = VolumeIndex.ExtensionOf(hit.Name);
            if (Array.IndexOf(QueryParser.ContentTextExtensions, extension) < 0) continue;
            if (size <= 0)
            {
                if (attempts >= MaxSizeProbesPerQuery)
                {
                    capped = true;
                    continue;
                }
                attempts++;
                if (!TryProbeSize(hit.Path, out long probedSize))
                {
                    result.ContentSkipped++;
                    continue;
                }
                var node = hit.Node;
                node.Size = probedSize;
                node.Flags |= NodeFlags.SizeKnown;
                hit.Node = node;
                size = probedSize;
                result.ContentSizeProbed++;
            }

            bool office = OfficeText.IsSupported(extension);
            long fileCap = office ? QueryParser.ContentOfficeMaxFileBytes : QueryParser.ContentMaxFileBytes;
            if (size <= 0 || size > fileCap)
            {
                continue;
            }

            // Office files are charged 4 MB against the budget regardless of size.
            long planned = office ? Math.Min(size, 4L * 1024 * 1024) : size;
            if (candidates.Count >= QueryParser.ContentFileCeiling ||
                plannedBytes + planned > QueryParser.ContentByteBudget)
            {
                capped = true;
                break;
            }

            plannedBytes += planned;
            candidates.Add(index);
        }

        if (candidates.Count == 0)
        {
            result.ContentScanned = 0;
            result.ContentMatched = 0;
            result.ContentCapped = capped;
            hits.Clear();
            progress?.Report(1d);
            return;
        }

        progress?.Report(0.02d);

        var matched = new bool[hits.Count];
        var snippets = new string?[hits.Count];
        int scanned = 0;
        int skipped = 0;

        System.Threading.Tasks.Parallel.ForEach(
            System.Collections.Concurrent.Partitioner.Create(0, candidates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
            range =>
            {
                for (int k = range.Item1; k < range.Item2; k++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    int index = candidates[k];
                    string? text = ReadTextHead(hits[index].Path);
                    Interlocked.Increment(ref scanned);
                    if (text is null)
                    {
                        Interlocked.Increment(ref skipped);
                        continue;
                    }

                    int position = FirstContentMatch(text, query.ContentTerms);
                    if (position < 0)
                    {
                        continue;
                    }

                    matched[index] = true;
                    snippets[index] = BuildContentSnippet(text, position, query.ContentTerms[0]);
                }
            });

        var survivors = new List<SearchHit>();
        for (int index = 0; index < hits.Count; index++)
        {
            if (!matched[index])
            {
                continue;
            }

            var hit = hits[index];
            hit.ContentSnippet = snippets[index];
            survivors.Add(hit);
        }

        result.ContentScanned = scanned;
        result.ContentMatched = survivors.Count;
        result.ContentSkipped += skipped;
        result.ContentCapped = capped;
        hits.Clear();
        hits.AddRange(survivors);
        progress?.Report(1d);
    }

    /// <summary>Case-insensitive AND; returns the earliest match position, or -1 if a term is missing.</summary>
    private static int FirstContentMatch(string text, IReadOnlyList<string> terms)
    {
        int first = -1;
        foreach (string term in terms)
        {
            int position = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (position < 0)
            {
                return -1;
            }

            if (first < 0 || position < first)
            {
                first = position;
            }
        }

        return first;
    }

    private static string BuildContentSnippet(string text, int position, string term)
    {
        int start = Math.Max(0, position - ContentContextChars);
        int end = Math.Min(text.Length, position + term.Length + ContentContextChars);
        string slice = text[start..end]
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace('\t', ' ')
            .Trim();
        return (start > 0 ? "…" : string.Empty) + slice + (end < text.Length ? "…" : string.Empty);
    }

    /// <summary>Reads the file head with shared access; binary returns null. Decoding tries BOM, UTF-16 sniff, strict UTF-8, then GB18030.</summary>
    private static string? ReadTextHead(string path)
    {
        try
        {
            string extension = VolumeIndex.ExtensionOf(path);
            if (OfficeText.IsSupported(extension))
            {
                return OfficeText.TryExtract(path);
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            long length = stream.Length;
            if (length <= 0 || length > QueryParser.ContentMaxFileBytes)
            {
                return null;
            }

            int count = (int)Math.Min(length, ContentReadHeadBytes);
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(buffer, read, count - read);
                if (got <= 0)
                {
                    break;
                }

                read += got;
            }

            if (read == 0)
            {
                return null;
            }

            return DecodeText(buffer, read);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Throws on invalid bytes, used to decide that the input is not UTF-8.</summary>
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static System.Text.Encoding? _gb18030;

    /// <summary>GB18030 encoder (GBK/GB2312 compatible); .NET Core needs the CodePages provider registered.</summary>
    private static System.Text.Encoding? GetGb18030()
    {
        if (_gb18030 is not null)
        {
            return _gb18030;
        }

        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            _gb18030 = System.Text.Encoding.GetEncoding(54936);   // GB18030
        }
        catch
        {
            _gb18030 = null;
        }

        return _gb18030;
    }

    /// <summary>Bytes to text: BOM first, then BOM-less UTF-16 sniff, strict UTF-8, GB18030, finally Big5.</summary>
    internal static string? DecodeText(byte[] buffer, int read)
    {
        // UTF-32 BOM must be tested before UTF-16 (FF FE 00 00 also matches UTF-16LE).
        if (read >= 4 && buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0 && buffer[3] == 0)
        {
            return System.Text.Encoding.UTF32.GetString(buffer, 4, read - 4);
        }
        if (read >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xFE && buffer[3] == 0xFF)
        {
            return new System.Text.UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(buffer, 4, read - 4);
        }

        if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            return System.Text.Encoding.UTF8.GetString(buffer, 3, read - 3);
        }

        if (read >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            return System.Text.Encoding.Unicode.GetString(buffer, 2, read - 2);
        }

        if (read >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            return System.Text.Encoding.BigEndianUnicode.GetString(buffer, 2, read - 2);
        }

        int sniff = Math.Min(read, 4096);
        int nulEven = 0;
        int nulOdd = 0;
        for (int i = 0; i < sniff; i++)
        {
            if (buffer[i] != 0)
            {
                continue;
            }

            if ((i & 1) == 0)
            {
                nulEven++;
            }
            else
            {
                nulOdd++;
            }
        }

        // BOM-less UTF-16 has a NUL every other byte; the 1/8 threshold avoids binary false positives.
        if (nulOdd > sniff / 8 && nulEven == 0)
        {
            return System.Text.Encoding.Unicode.GetString(buffer, 0, read);
        }

        if (nulEven > sniff / 8 && nulOdd == 0)
        {
            return System.Text.Encoding.BigEndianUnicode.GetString(buffer, 0, read);
        }

        for (int i = 0; i < sniff; i++)
        {
            if (buffer[i] == 0)
            {
                return null;
            }
        }

        try
        {
            return StrictUtf8.GetString(buffer, 0, read);
        }
        catch (System.Text.DecoderFallbackException)
        {
            // Not valid UTF-8: retry as GB18030, the common Chinese code page.
        }

        var gb = GetGb18030();
        if (gb is not null)
        {
            try
            {
                string decoded = gb.GetString(buffer, 0, read);
                if (decoded.IndexOf('\uFFFD') < 0)
                {
                    return decoded;
                }
            }
            catch
            {
            }
        }

        // Traditional-Chinese fallback: try Big5 when GB18030 yields replacement chars.
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            string big5 = System.Text.Encoding.GetEncoding(950).GetString(buffer, 0, read);
            if (big5.IndexOf('\uFFFD') < 0)
            {
                return big5;
            }
        }
        catch
        {
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>Case-insensitive prefix match on a directory boundary, allocation-free.</summary>
    internal static bool IsInsideFolder(string directory, string folderRoot)
    {
        if (folderRoot.Length == 0 || directory.Length < folderRoot.Length)
        {
            return false;
        }

        if (!directory.AsSpan().StartsWith(folderRoot.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A drive root already ends in a backslash, so no separator check is needed.
        if (folderRoot[^1] == '\\')
        {
            return true;
        }

        return directory.Length == folderRoot.Length || directory[folderRoot.Length] == '\\';
    }

    public static bool Matches(Query query, in FileNode node, string path)
    {
        bool isDirectory = node.IsDirectory;

        if (query.WantsFile.HasValue && query.WantsFile.Value != !isDirectory)
        {
            return false;
        }

        if (query.Attributes.Count > 0 && !MatchesAttributes(query, node))
        {
            return false;
        }

        if (query.FolderScope is { Length: > 1 } scope && !IsInsideFolder(path, scope.Substring(0, scope.Length - 1)))
        {
            return false;
        }

        int slash = path.LastIndexOf('\\');
        ReadOnlySpan<char> nameSpan = path.AsSpan(slash + 1);
        if (!MatchesNamePredicates(query, nameSpan))
        {
            return false;
        }

        if (query.MinDepth.HasValue || query.MaxDepth.HasValue)
        {
            int depth = DepthOf(path);
            if (query.MinDepth.HasValue && depth < query.MinDepth.Value)
            {
                return false;
            }
            if (query.MaxDepth.HasValue && depth > query.MaxDepth.Value)
            {
                return false;
            }
        }

        if (!MatchGroups(query, path))
        {
            return false;
        }

        // kind: runs after name matching to limit Classify allocations.
        if (query.KindFilter is { } wantKind &&
            DiskAtlas.Core.Stats.FileClassifier.Classify(path, isDirectory) != wantKind)
        {
            return false;
        }

        if (query.Extensions.Count > 0 && !MatchesAnyExtension(path, query.Extensions))
        {
            return false;
        }

        if (query.ExcludedExtensions.Count > 0 && MatchesAnyExtension(path, query.ExcludedExtensions))
        {
            return false;
        }

        if (query.PathContainsParts.Length > 0)
        {
            bool hitAny = false;
            foreach (var fragment in query.PathContainsParts)
            {
                if (path.AsSpan().Contains(fragment.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    hitAny = true;
                    break;
                }
            }
            if (!hitAny)
            {
                return false;
            }
        }

        if (query.PathNotContainsParts.Length > 0)
        {
            foreach (var fragment in query.PathNotContainsParts)
            {
                if (path.AsSpan().Contains(fragment.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (query.MinSize.HasValue || query.MaxSize.HasValue)
        {
            long size = node.Size;
            if (size < 0)
            {
                return false;
            }
            if (query.MinSize.HasValue && size < query.MinSize.Value)
            {
                return false;
            }
            if (query.MaxSize.HasValue && size > query.MaxSize.Value)
            {
                return false;
            }
        }

        if (query.MinModified.HasValue || query.MaxModified.HasValue)
        {
            long modified = node.Modified;
            if (query.MinModified.HasValue && modified < query.MinModified.Value)
            {
                return false;
            }
            if (query.MaxModified.HasValue && modified > query.MaxModified.Value)
            {
                return false;
            }
        }

        if (query.MinCreated.HasValue || query.MaxCreated.HasValue)
        {
            long created = node.Created;
            if (query.MinCreated.HasValue && created < query.MinCreated.Value)
            {
                return false;
            }
            if (query.MaxCreated.HasValue && created > query.MaxCreated.Value)
            {
                return false;
            }
        }

        return true;
    }

    public static bool MatchesNameOnly(Query query, in FileNode node, string name)
    {
        bool isDirectory = node.IsDirectory;

        if (query.WantsFile.HasValue && query.WantsFile.Value != !isDirectory)
        {
            return false;
        }

        if (query.Attributes.Count > 0 && !MatchesAttributes(query, node))
        {
            return false;
        }

        if (!MatchesNamePredicates(query, name.AsSpan()))
        {
            return false;
        }

        if (!MatchGroupsNameOnly(query, name.AsSpan()))
        {
            return false;
        }

        if (query.KindFilter is { } wantKind &&
            DiskAtlas.Core.Stats.FileClassifier.Classify(name, isDirectory) != wantKind)
        {
            return false;
        }

        if (query.Extensions.Count > 0 && !MatchesAnyExtension(name, query.Extensions))
        {
            return false;
        }

        if (query.ExcludedExtensions.Count > 0 && MatchesAnyExtension(name, query.ExcludedExtensions))
        {
            return false;
        }

        if (query.MinSize.HasValue || query.MaxSize.HasValue)
        {
            long size = node.Size;
            if (size < 0)
            {
                return false;
            }
            if (query.MinSize.HasValue && size < query.MinSize.Value)
            {
                return false;
            }
            if (query.MaxSize.HasValue && size > query.MaxSize.Value)
            {
                return false;
            }
        }

        if (query.MinModified.HasValue || query.MaxModified.HasValue)
        {
            long modified = node.Modified;
            if (query.MinModified.HasValue && modified < query.MinModified.Value)
            {
                return false;
            }
            if (query.MaxModified.HasValue && modified > query.MaxModified.Value)
            {
                return false;
            }
        }

        if (query.MinCreated.HasValue || query.MaxCreated.HasValue)
        {
            long created = node.Created;
            if (query.MinCreated.HasValue && created < query.MinCreated.Value)
            {
                return false;
            }
            if (query.MaxCreated.HasValue && created > query.MaxCreated.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchGroupsNameOnly(Query query, ReadOnlySpan<char> name)
    {
        if (query.OrGroups.Count == 0)
        {
            return true;
        }

        foreach (var group in query.OrGroups)
        {
            bool groupMatched = true;
            foreach (var term in group)
            {
                // Path terms pass the name prefilter and are re-checked by Matches.
                bool matched = term.PathSegments is not null || TermMatches(term, name);
                if (term.Negate)
                {
                    if (matched)
                    {
                        groupMatched = false;
                        break;
                    }
                }
                else if (!matched)
                {
                    groupMatched = false;
                    break;
                }
            }

            if (groupMatched)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Everything-style name predicates (startwith/endwith/exact/len), zero-allocation.</summary>
    private static bool MatchesNamePredicates(Query query, ReadOnlySpan<char> name)
    {
        if (query.NameStartsWith is { Length: > 0 } startsWith &&
            !name.StartsWith(startsWith.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.NameEndsWith is { Length: > 0 } endsWith &&
            !name.EndsWith(endsWith.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.NameExact is { Length: > 0 } exact &&
            !name.Equals(exact.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (query.MinNameLength.HasValue && name.Length < query.MinNameLength.Value)
        {
            return false;
        }

        if (query.MaxNameLength.HasValue && name.Length > query.MaxNameLength.Value)
        {
            return false;
        }

        return true;
    }

    /// <summary>Directory depth relative to the volume root (C:\a.txt = 0).</summary>
    internal static int DepthOf(string path)
    {
        int depth = -1;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '\\')
            {
                depth++;
            }
        }

        return Math.Max(0, depth);
    }

    /// <summary>Deterministic, allocation-free relevance score; computed once per hit.</summary>
    internal static int ScoreHit(Query query, string name, string path)
    {
        if (query.OrGroups.Count == 0)
        {
            return 0;
        }

        if (query.OrGroups is [[var single]])
            return (single.Negate ? 0 : TermScore(single, name, path)) + LengthBonus(name.Length);

        int bestGroup = 0;
        foreach (var group in query.OrGroups)
        {
            int groupScore = 0;
            foreach (var term in group)
            {
                if (term.Negate)
                {
                    continue;
                }

                groupScore += TermScore(term, name, path);
            }

            if (groupScore > bestGroup)
            {
                bestGroup = groupScore;
            }
        }

        return bestGroup + LengthBonus(name.Length);
    }

    private static readonly int[] LengthBonuses = Enumerable.Range(0, 256)
        .Select(length => (int)Math.Round(80 * Math.Exp(-Math.Abs(length - 24) / 40.0))).ToArray();

    private static int LengthBonus(int length) => length < LengthBonuses.Length ? LengthBonuses[length] : 0;

    private static int TermScore(QueryTerm term, string name, string path)
    {
        if (term.PathSegments is not null)
        {
            return 60;
        }

        switch (term.Mode)
        {
            case MatchMode.Substring:
                int first = name.IndexOf(term.Text, StringComparison.OrdinalIgnoreCase);
                if (first < 0) return 90;
                if (first == 0) return name.Length == term.Text.Length ? 1000 : 700;
                if (name[first - 1] is ' ' or '_' or '-' or '.' or '(' or '[' or '{' or '\\' or '/') return 520;

                // Only the second and third non-overlapping occurrences add a bonus.
                int score = 320;
                int position = first;
                for (int extra = 0; extra < 2; extra++)
                {
                    position = name.IndexOf(term.Text, position + term.Text.Length, StringComparison.OrdinalIgnoreCase);
                    if (position < 0) break;
                    score += 45;
                }
                return score;

            case MatchMode.Wildcard:
                // Wildcards get a fixed bias when the name starts with the literal prefix.
                var literal = term.Text.AsSpan().TrimStart("*?");
                return literal.Length > 0 && name.AsSpan().StartsWith(literal, StringComparison.OrdinalIgnoreCase)
                    ? 340
                    : 180;

            case MatchMode.Fuzzy:
                return 200;

            case MatchMode.Regex:
                return 160;

            default:
                return 0;
        }
    }

    // Full-pinyin assist cache; the key includes the index signature, so any index change invalidates it.
    private readonly record struct AssistKey(string Keyword, string Raw, int Limit, bool Hidden, bool System, string Exclusions, string Signature);

    private sealed class SharedState
    {
        internal int ActiveQueries;
        internal readonly ConcurrentDictionary<AssistKey, List<SearchHit>> AssistCache = new();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IndexEngine, SharedState> Shared = new();
    private readonly SharedState _shared;

    internal int ReleaseStaleAssistEntries()
    {
        var cache = _shared.AssistCache;
        if (cache.IsEmpty || IsRunning) return 0;
        int removed = 0;
        var keys = cache.Keys;
        string signature = IndexSignature();
        foreach (var key in keys)
        {
            if (key.Signature != signature && cache.TryRemove(key, out _)) removed++;
        }
        return removed;
    }

    private const int MaxAssistCacheEntries = 24;

    internal string IndexSignature()
    {
        var builder = new System.Text.StringBuilder(128);
        foreach (char letter in _index.Letters)
        {
            var volume = _index.GetVolume(letter);
            builder.Append(volume?.Generation).Append(letter).Append(':').Append(volume?.Revision ?? 0)
                .Append(':').Append(volume?.Nodes.Count ?? 0).Append('|');
        }
        return builder.ToString();
    }

    private static bool MatchGroups(Query query, string path)
    {
        if (query.OrGroups.Count == 0)
        {
            return true;
        }

        int slash = path.LastIndexOf('\\');
        ReadOnlySpan<char> name = path.AsSpan(slash + 1);

        foreach (var group in query.OrGroups)
        {
            bool groupMatched = true;
            foreach (var term in group)
            {
                ReadOnlySpan<char> target = term.MatchPath ? path.AsSpan() : name;
                bool matched = TermMatches(term, target);
                if (term.Negate)
                {
                    if (matched)
                    {
                        groupMatched = false;
                        break;
                    }
                }
                else if (!matched)
                {
                    groupMatched = false;
                    break;
                }
            }

            if (groupMatched)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TermMatches(QueryTerm term, ReadOnlySpan<char> text)
    {
        if (term.PathSegments is { Length: > 0 } segments)
        {
            return MatchesPathSegments(text, segments);
        }

        switch (term.Mode)
        {
            case MatchMode.Substring:
                return text.Contains(term.Text.AsSpan(), term.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            case MatchMode.Wildcard:
                return Wildcard.IsMatch(text, term.Text.AsSpan(), !term.CaseSensitive);
            case MatchMode.Fuzzy:
                return Fuzzy.IsSubsequence(text, term.Text.AsSpan(), !term.CaseSensitive);
            case MatchMode.Regex:
                if (term.Expression is null)
                {
                    return false;
                }

                try
                {
                    // Span overload avoids a ToString() allocation per candidate; regex timeouts count as no match.
                    return term.Expression.IsMatch(text);
                }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    /// <summary>Matches each segment in order after the previous one; no adjacency required.</summary>
    private static bool MatchesPathSegments(ReadOnlySpan<char> path, string[] segments)
    {
        int cursor = 0;
        foreach (string segment in segments)
        {
            if (segment.Length == 0)
            {
                continue;
            }

            if (cursor >= path.Length)
            {
                return false;
            }

            int index = path.Slice(cursor).IndexOf(segment.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            cursor += index + segment.Length;
        }

        return true;
    }

    public static bool MatchesTerm(QueryTerm term, ReadOnlySpan<char> text) => TermMatches(term, text);

    private static bool MatchesAnyExtension(string path, List<string> extensions)
    {
        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        if (dot < 0 || dot <= slash || dot == path.Length - 1)
        {
            return false;
        }

        ReadOnlySpan<char> extension = path.AsSpan(dot + 1);
        foreach (var candidate in extensions)
        {
            if (extension.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private enum SortField
    {
        None = 0,
        Name,
        Path,
        Size,
        Ext,
        Modified,
        Created,
        Type,
        Drive,

        Relevance,
    }

    public static void Sort(List<SearchHit> hits, string key, bool descending, string? secondaryKey = null, bool secondaryDescending = false) =>
        Sort(hits, key, descending, secondaryKey, secondaryDescending, CancellationToken.None);

    internal static void Sort(List<SearchHit> hits, string key, bool descending, string? secondaryKey, bool secondaryDescending, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int comparisons = 0;
        // Primary key, then secondary key, then NodeIndex for a stable total order.
        SortField primary = FieldOf(key);
        SortField? secondary = string.IsNullOrEmpty(secondaryKey) ? null : FieldOf(secondaryKey);

        var paths = primary == SortField.Path && hits.Count >= 2048 ? new PathOrder(hits.Count) : null;
        var extensions = primary == SortField.Ext || secondary == SortField.Ext ? new ExtensionCache() : null;
        var comparer = Comparer<SearchHit>.Create((a, b) =>
        {
            if ((++comparisons & 4095) == 0) token.ThrowIfCancellationRequested();
            int comparison = paths?.Compare(a, b) ?? CompareFieldOnly(a, b, primary, extensions);
            if (comparison == 0 && secondary is not null)
            {
                comparison = CompareFieldOnly(a, b, secondary.Value, extensions);
                if (secondaryDescending)
                {
                    comparison = -comparison;
                }
            }

            if (comparison == 0)
            {
                comparison = a.NodeIndex.CompareTo(b.NodeIndex);
            }

            return descending ? -comparison : comparison;
        });

        try { hits.Sort(comparer); }
        catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    // Compare directory prefixes once per row pair without allocating every full path.
    private sealed class PathOrder(int count)
    {
        private readonly (DirectoryTable? table, string?[] prefixes)[] _cache = new (DirectoryTable?, string?[])[128];
        private int _remaining = count;

        private string? Prefix(SearchHit hit)
        {
            var table = hit.DeferredDirectory;
            if (table == null || hit.Node.IsDirectory || hit.Letter >= _cache.Length) return null;
            ref var entry = ref _cache[hit.Letter];
            if (entry.table == null)
            {
                int size = table.Count;
                if (size > _remaining) return null;
                entry = (table, new string?[size]);
                _remaining -= size;
            }
            int id = hit.Node.DirId;
            if (!ReferenceEquals(entry.table, table) || (uint)id >= (uint)entry.prefixes.Length) return null;
            ref string? prefix = ref entry.prefixes[id];
            if (prefix == null)
            {
                string path = table[id];
                prefix = table.Parent(id) < 0 && (path.Length == 0 || path.EndsWith('\\')) ? path : path + "\\";
            }
            return prefix;
        }

        public int Compare(SearchHit a, SearchHit b)
        {
            string? left = Prefix(a), right = Prefix(b);
            var natural = NaturalComparer.Instance;
            int order = natural.Compare(left ?? a.Path, right ?? b.Path, out bool endedEarly);
            if (order == 0)
                return natural.Compare(left != null ? a.Name : string.Empty, right != null ? b.Name : string.Empty);
            // A child folder and a file in its parent can interleave.
            if (endedEarly && (order < 0 ? left : right) != null)
                return natural.Compare(a.Path, b.Path);
            return order;
        }
    }

    private static SortField FieldOf(string? key) => key?.ToLowerInvariant() switch
    {
        "name" => SortField.Name,
        "path" => SortField.Path,
        "size" => SortField.Size,
        "ext" => SortField.Ext,
        "modified" => SortField.Modified,
        "created" => SortField.Created,
        "type" => SortField.Type,
        "drive" => SortField.Drive,
        "relevance" or "rank" or "score" => SortField.Relevance,
        _ => SortField.None,
    };

    private static string ExtensionOf(SearchHit hit, ExtensionCache extensions)
    {
        // A deferred file's suffix is already in its leaf. Explicit paths remain authoritative.
        string path = hit.DeferredDirectory != null && !hit.Node.IsDirectory ? hit.Name : hit.Path;
        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        if (dot < 0 || dot <= slash || dot == path.Length - 1)
            return string.Empty;
        return extensions.Lower(path, dot + 1);
    }

    /// <summary>Compares a single field; the NodeIndex tiebreak is added by <see cref="Sort"/>.</summary>
    private static int CompareFieldOnly(SearchHit a, SearchHit b, SortField field, ExtensionCache? extensions)
    {
        return field switch
        {
            SortField.Name => NaturalComparer.Instance.Compare(a.Name, b.Name),
            SortField.Path => NaturalComparer.Instance.Compare(a.Path, b.Path),
            SortField.Size => a.Node.Size.CompareTo(b.Node.Size),
            SortField.Ext => string.CompareOrdinal(
                a.ExtSortKey ??= ExtensionOf(a, extensions!),
                b.ExtSortKey ??= ExtensionOf(b, extensions!)),
            SortField.Modified => a.Node.Modified.CompareTo(b.Node.Modified),
            SortField.Created => a.Node.Created.CompareTo(b.Node.Created),
            SortField.Type => (a.Node.IsDirectory ? 1 : 0).CompareTo(b.Node.IsDirectory ? 1 : 0),
            SortField.Drive => a.Letter.CompareTo(b.Letter),
            SortField.Relevance => a.Score.CompareTo(b.Score),
            _ => 0,
        };
    }

    private static string NameOf(string path)
    {
        int slash = path.LastIndexOf('\\');
        return slash >= 0 ? path.Substring(slash + 1) : path;
    }


    /// <summary>Assist matching is case-insensitive, so skip it when the query demands case.</summary>
    private static bool HasCaseSensitiveTerm(Query query)
    {
        foreach (var group in query.OrGroups)
        {
            foreach (var term in group)
            {
                if (term.CaseSensitive)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Finds the single positive substring term the assist pass may replace.</summary>
    private static bool TryFindAssistKeyword(Query query, out int termIndex, out QueryTerm term)
    {
        termIndex = -1;
        term = null!;
        if (query.OrGroups.Count != 1)
        {
            return false;
        }

        var group = query.OrGroups[0];
        for (int i = 0; i < group.Count; i++)
        {
            var candidate = group[i];
            if (candidate.Negate ||
                candidate.Mode != MatchMode.Substring ||
                candidate.PathSegments is not null ||
                candidate.Text.Length == 0)
            {
                continue;
            }

            if (termIndex >= 0)
            {
                return false;   // Multiple positive terms: cannot safely replace one.
            }

            termIndex = i;
            term = candidate;
        }

        return termIndex >= 0;
    }

    private static Query BuildAssistFilterQuery(Query query, int termIndex)
    {
        var clone = query.Clone();
        if (clone.OrGroups.Count > 0)
        {
            var group = clone.OrGroups[0];
            if (termIndex >= 0 && termIndex < group.Count)
            {
                group.RemoveAt(termIndex);
            }

            if (group.Count == 0)
            {
                clone.OrGroups.RemoveAt(0);
            }
        }

        return clone;
    }

    /// <summary>Second pass: variant folding for CJK, pinyin/word forms for ASCII; all other predicates still apply.</summary>
    private void RunAssistPass(
        Query query, SearchResult result, int maxResults, CancellationToken ct, IProgress<double>? progress)
    {
        if (!TryFindAssistKeyword(query, out int termIndex, out QueryTerm keywordTerm))
        {
            return;
        }

        string keyword = keywordTerm.Text.Trim();
        if (keyword.Length == 0)
        {
            return;
        }

        bool cjk = ChineseVariant.ContainsCjk(keyword);
        string simplified = cjk ? ChineseVariant.ToSimplified(keyword) : keyword;
        string traditional = cjk ? ChineseVariant.ToTraditional(keyword) : keyword;
        bool asciiLetters = PinyinMatcher.IsPureAsciiLetters(keyword);
        string initials = asciiLetters ? keyword.ToLowerInvariant() : keyword;
        if (!cjk && !asciiLetters)
        {
            return;
        }

        // Pinyin initials are short; longer pure-letter queries must split into valid syllables.
        bool fullPinyin = false;
        if (asciiLetters && !cjk && keyword.Length > PinyinMatcher.MaxInitialsQueryLength)
        {
            fullPinyin = PinyinFullMatcher.IsPotentialFullPinyin(keyword);
            if (!fullPinyin)
            {
                return;
            }
        }

        AssistKey? assistCacheKey = null;
        if (fullPinyin && !query.HasContentFilter)
        {
            assistCacheKey = new AssistKey(keyword, query.Raw, maxResults, ShowHiddenFiles, ShowSystemFiles, string.Join('|', IgnorePaths), IndexSignature());
            if (_shared.AssistCache.TryGetValue(assistCacheKey.Value, out var cached))
            {
                result.AssistScanNodes = 0;
                if (cached.Count > 0)
                {
                    result.Hits.AddRange(cached);
                    result.AssistHits = cached.Count;
                }

                result.AssistReason = cached.Count > 0
                    ? (L10n.IsEnglish ? $"{cached.Count} full pinyin matches (cached)" : $"拼音全拼 {cached.Count} 项（缓存）")
                    : L10n.T("拼音全拼无命中（缓存）", "No full pinyin matches (cached)");
                progress?.Report(0.99);
                return;
            }
        }

        // Assist scan budget is at most 2x the first-round scan.
        long scanBudget = result.Scanned > 0
            ? Math.Min(AssistMaxScanNodes, Math.Max(64, result.Scanned * 2))
            : AssistMaxScanNodes;

        Query filterQuery = BuildAssistFilterQuery(query, termIndex);

        var seen = new HashSet<long>();
        foreach (var hit in result.Hits)
        {
            seen.Add(HitKey(hit.Letter, hit.NodeIndex));
        }

        int cap = Math.Min(AssistMaxHits, Math.Max(1, maxResults - result.Hits.Count));
        var added = new List<SearchHit>(Math.Min(cap, 256));
        long assistScanned = 0;
        int tradHits = 0, pinyinHits = 0, stemHits = 0, fullPinyinHits = 0;
        bool stop = false;
        // Time budget in TickCount64; the pinyin NFA scan can take tens of seconds on 5M nodes.
        long assistStarted = Environment.TickCount64;
        bool assistTimedOut = false;
        NodeFlags blocked = BlockedFlags;
        byte blockedBits = BlockedDirBits(blocked);

        foreach (char letter in _index.Letters)
        {
            var volume = _index.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            int cursor = 0;
            while (!stop)
            {
                lock (volume)
                {
                    var nodes = volume.Nodes;
                    int count = nodes.Count;
                    if (cursor >= count)
                    {
                        break;
                    }

                    byte[] dirMask = blocked == NodeFlags.None ? Array.Empty<byte>() : volume.DirVisibilityMask;
                    int take = Math.Min(8192, count - cursor);
                    var nodeSpan = CollectionsMarshal.AsSpan(nodes);
                    for (int k = 0; k < take; k++)
                    {
                        if ((k & 0xFFF) == 0)
                        {
                            if (ct.IsCancellationRequested || assistScanned >= scanBudget)
                            {
                                stop = true;
                                break;
                            }
                            if (Environment.TickCount64 - assistStarted >= AssistTimeBudgetMs)
                            {
                                stop = true;
                                assistTimedOut = true;
                                break;
                            }
                        }

                        int i = cursor + k;
                        ref readonly var node = ref nodeSpan[i];
                        if (node.Frn == 0)
                        {
                            continue;
                        }

                        string name = volume.GetName(i);
                        int kind = 0;
                        if (cjk)
                        {
                            if (VariantNameContains(name, simplified, traditional))
                            {
                                kind = 1;
                            }
                        }
                        else if (fullPinyin)
                        {
                            if (PinyinFullMatcher.Matches(name, keyword))
                            {
                                kind = 4;
                            }
                        }
                        else if (PinyinMatcher.MatchesInitials(name, initials))
                        {
                            kind = 2;
                        }
                        else if (EnglishStem.Matches(name, keyword))
                        {
                            kind = 3;
                        }

                        if (kind == 0)
                        {
                            continue;
                        }

                        string fullPath = volume.GetPath(i);
                        if (filterQuery.FolderScope is { Length: > 1 } scope &&
                            !IsInsideFolder(volume.GetDirectory(i), scope[..^1]))
                        {
                            continue;
                        }

                        bool matches = filterQuery.HasPathFilter
                            ? Matches(filterQuery, node, fullPath)
                            : MatchesNameOnly(filterQuery, node, name);
                        if (!matches || IsIgnored(fullPath) || !IsVisible(node, blocked, blockedBits, dirMask) ||
                            !seen.Add(HitKey(letter, i)))
                        {
                            continue;
                        }

                        added.Add(new SearchHit
                        {
                            Letter = letter,
                            NodeIndex = i,
                            Path = fullPath,
                            Name = name,
                            Node = node,
                            FromAssist = true,
                        });

                        switch (kind)
                        {
                            case 1: tradHits++; break;
                            case 2: pinyinHits++; break;
                            case 4: fullPinyinHits++; break;
                            default: stemHits++; break;
                        }

                        if (added.Count >= cap)
                        {
                            stop = true;
                            break;
                        }
                    }

                    cursor += take;
                    assistScanned += take;
                }

                if (stop)
                {
                    break;
                }
            }

            if (stop)
            {
                break;
            }
        }

        if (assistCacheKey is not null && !assistTimedOut && !ct.IsCancellationRequested)
        {
            if (_shared.AssistCache.Count >= MaxAssistCacheEntries)
            {
                _shared.AssistCache.Clear();
            }
            _shared.AssistCache[assistCacheKey.Value] = added;
        }

        result.AssistScanNodes = assistScanned;
        if (assistTimedOut && added.Count == 0)
        {
            // Timed out with nothing found: report the timeout instead of plain "no matches".
            result.AssistReason = (L10n.IsEnglish ? $"Extra search stopped after {assistScanned:N0} entries (time limit: {AssistTimeBudgetMs} ms)" : $"补充检索超时（已扫 {assistScanned:N0} 节点 / 预算 {AssistTimeBudgetMs}ms），已停止");
            return;
        }
        if (added.Count == 0)
        {
            return;
        }

        result.Hits.AddRange(added);
        result.AssistHits = added.Count;

        var parts = new List<string>(3);
        if (tradHits > 0)
        {
            parts.Add((L10n.IsEnglish ? $"Chinese variants: {tradHits}" : $"简繁互通 {tradHits} 项"));
        }
        if (pinyinHits > 0)
        {
            parts.Add((L10n.IsEnglish ? $"Pinyin initials: {pinyinHits}" : $"拼音首字母 {pinyinHits} 项"));
        }
        if (fullPinyinHits > 0)
        {
            parts.Add((L10n.IsEnglish ? $"Full pinyin: {fullPinyinHits}" : $"拼音全拼 {fullPinyinHits} 项"));
        }
        if (stemHits > 0)
        {
            parts.Add((L10n.IsEnglish ? $"English word forms: {stemHits}" : $"英文词形 {stemHits} 项"));
        }

        result.AssistReason = (L10n.IsEnglish ? $"{added.Count} extra matches ({string.Join(" / ", parts)})" : $"补充检索 {added.Count} 项（{string.Join(" / ", parts)}）");
        progress?.Report(0.99);
    }

    private static bool VariantNameContains(string name, string keywordSimplified, string keywordTraditional)
    {
        if (!name.AsSpan().ContainsAnyInRange((char)0x3400,(char)0xfaff) || !ChineseVariant.ContainsCjk(name))
        {
            return false;
        }

        string nameSimplified = ChineseVariant.ToSimplified(name);
        string nameTraditional = ChineseVariant.ToTraditional(name);


        return nameSimplified.AsSpan().Contains(keywordSimplified.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               nameTraditional.AsSpan().Contains(keywordTraditional.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               nameSimplified.AsSpan().Contains(keywordTraditional.AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               nameTraditional.AsSpan().Contains(keywordSimplified.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks attr: filters (AND); encrypted/sparse/cloud/notindexed live in Flags2.</summary>
    private static bool MatchesAttributes(Query query, in FileNode node)
    {
        foreach (string attribute in query.Attributes)
        {
            bool present = attribute switch
            {
                "compressed" => (node.Flags & NodeFlags.IsCompressed) != 0,
                "hidden" => (node.Flags & NodeFlags.IsHidden) != 0,
                "system" => (node.Flags & NodeFlags.IsSystem) != 0,
                "symlink" => (node.Flags & NodeFlags.IsSymlink) != 0,
                "offline" => (node.Flags & NodeFlags.IsOffline) != 0,
                "encrypted" => node.IsEncrypted,
                "sparse" => node.IsSparse,
                "cloud" => node.IsCloudPlaceholder,
                "notindexed" => node.IsNotContentIndexed,
                _ => false,
            };

            if (!present)
            {
                return false;
            }
        }

        return true;
    }

    private static long HitKey(char letter, int nodeIndex) => ((long)(byte)letter << 32) | (uint)nodeIndex;
}
