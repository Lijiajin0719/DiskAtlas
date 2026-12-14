using System.Runtime.InteropServices;
using DiskAtlas.Core.Volume;

namespace DiskAtlas.Core;

/// <summary>On-demand Win32 stat used when MFT size/timestamps are unavailable.</summary>
public interface IFileSystemProbe
{
    bool TryStat(string fullPath, out long size, out long created, out long modified, out uint attributes);
}

/// <summary>
/// Multi-volume in-memory index with FRN path resolution and USN incremental updates.
/// Structural changes swap whole Lists; timestamp/size updates write fields in place (64-bit aligned, safe to read).
/// </summary>
public sealed class IndexEngine
{
    private const long RootFrn = 5;

    /// <summary>FRN layout: low 48 bits are the MFT record number, high 16 the sequence number.</summary>
    private const long FrnNumberMask = 0x0000FFFFFFFFFFFFL;

    private const int MaxDepth = 512;

    /// <summary>
    /// Tombstone compaction threshold, counted once per USN batch; 50k Frn==0 nodes waste ~2.4 MB.
    /// Compaction rebuilds the array (~100 ms on a 6.4M-node volume) on the sync thread.
    /// </summary>
    public const int TombstoneCompactThreshold = 50_000;

    /// <summary>True when the FRN is the root directory (MFT record 5, sequence ignored).</summary>
    public static bool IsRootFrn(long frn) => (frn & FrnNumberMask) == RootFrn;

    private readonly Dictionary<char, VolumeIndex> _volumes = new();
    private readonly object _gate = new();

    public event Action<char>? VolumeReplaced;

    public event Action<char>? VolumeRemoved;

    /// <summary>Optional Win32 probe; null disables stat fallback.</summary>
    public IFileSystemProbe? Probe { get; set; }

    /// <summary>
    /// Index file format version this index was loaded from (0 = built this run).
    /// Pre-v5 files carry no extended-attribute byte, so zero flags there mean "not collected", not "none".
    /// </summary>
    public int LoadedIndexFormatVersion { get; set; }

    /// <summary>True when any volume was built with extended attributes; the file version alone cannot tell.</summary>
    public bool ExtendedAttributesCollected
    {
        get
        {
            foreach (char letter in Letters)
            {
                if (GetVolume(letter)?.AttributeSchema >= 5)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public List<char> Letters
    {
        get
        {
            lock (_gate)
            {
                return _volumes.Keys.ToList();
            }
        }
    }

    public VolumeIndex? GetVolume(char letter)
    {
        lock (_gate)
        {
            return _volumes.TryGetValue(char.ToUpperInvariant(letter), out var vol) ? vol : null;
        }
    }

    public int VolumeCount
    {
        get
        {
            lock (_gate)
            {
                return _volumes.Count;
            }
        }
    }

    public long TotalNodes
    {
        get
        {
            lock (_gate)
            {
                long total = 0;
                foreach (var vol in _volumes.Values)
                {
                    total += vol.Nodes.Count;
                }
                return total;
            }
        }
    }

    public void ReplaceVolume(char letter, VolumeIndex volume)
    {
        letter = char.ToUpperInvariant(letter);
        lock (_gate)
        {
            _volumes[letter] = volume;
        }
        VolumeReplaced?.Invoke(letter);
    }

    public void RemoveVolume(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        lock (_gate)
        {
            _volumes.Remove(letter);
        }
        VolumeRemoved?.Invoke(letter);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _volumes.Clear();
        }
    }

    /// <summary>Removes all nodes under a path, children included.</summary>
    public int RemoveUnder(char letter, string directoryPath)
    {
        var volume = GetVolume(letter);
        if (volume is null)
        {
            return 0;
        }

        lock (volume.MutationGate)
        {
            return RemoveUnderCore(volume, directoryPath);
        }
    }

    private int RemoveUnderCore(VolumeIndex volume, string directoryPath)
    {
        string prefix = directoryPath.EndsWith("\\", StringComparison.Ordinal)
            ? directoryPath
            : directoryPath + "\\";
        string root = volume.Root;

        var dead = new bool[volume.Count];
        int removed = 0;
        for (int i=0; i<volume.Count; i++)
        {
            string path = volume.GetPath(i);
            if (path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path,directoryPath,StringComparison.OrdinalIgnoreCase))
            {
                dead[i]=true;
                removed++;
            }
        }
        if (removed>0)
        {
            Compact(volume,dead);
            VolumeReplaced?.Invoke(char.ToUpperInvariant(volume.Letter));
        }

        return removed;
    }

    /// <summary>Scans one directory into the volume index.</summary>
    public int AddDirectory(char letter, string directoryPath, string volumeRoot)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0;
        }

        var scanner = new DirectoryScanner(letter, volumeRoot);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var built = scanner.Scan(new[] { directoryPath }, excluded, null, CancellationToken.None);
        var existing = GetVolume(letter);
        if (existing is null)
        {
            ReplaceVolume(letter, built);
            return built.Count;
        }

        var nodes = existing.Nodes;
        var paths = existing.Paths;
        var map = existing.FrnToIndex;
        int added = 0;
        lock (existing.MutationGate)
        {
            for (int i = 0; i < built.Nodes.Count; i++)
            {
                long frn = built.Nodes[i].Frn;
                if (map.ContainsKey(frn))
                {
                    continue;
                }
                map[frn] = nodes.Count;
                nodes.Add(built.Nodes[i]);
                paths.Add(built.Paths[i]);
                added++;
            }
        }

        if (added > 0)
        {
            existing.Revision++;
            VolumeReplaced?.Invoke(char.ToUpperInvariant(letter));
        }

        return added;
    }

    /// <summary>
    /// Rebuilds full paths from stored names; incremental entries may hold full paths, so only the last segment is used.
    /// Compact swaps the lists wholesale, which keeps indexes valid during the unlocked traversal.
    /// </summary>
    public static void ResolvePaths(VolumeIndex vol)
    {
        // Hold the gate end to end: a Compact swap mid-resolve would write back a stale snapshot.
        lock (vol.MutationGate)
        {
            ResolvePathsCore(vol);
        }
    }

    internal static void ResolveNewVolume(VolumeIndex vol)
    {
        ResolvePathsCore(vol,true);
        vol.Nodes.TrimExcess();
        vol.PackDirectories();
    }

    private static void ResolvePathsCore(VolumeIndex vol, bool exclusive=false)
    {
        List<FileNode> nodes;
        List<string> rawNames;
        CompactFrnIndex frnToIndex;
        int count;
        lock (vol)
        {
            nodes = exclusive ? vol.Nodes : new List<FileNode>(vol.Nodes);
            rawNames = exclusive ? vol.Names : new List<string>(vol.Names.Count > 0 ? vol.Names : vol.Paths);
            frnToIndex = vol.FrnToIndex;
            count = nodes.Count;
        }

        if (count == 0)
        {
            return;
        }

        int directoryCount = 0;
        // Resolve directory nodes before sizing the path table.
        var dirResolved = new string[count];
        var chain = new List<int>(32);
        var state = new byte[count]; // 0=unvisited 1=resolved 2=orphan

        for (int i = 0; i < count; i++)
        {
            if (nodes[i].IsDirectory || (nodes[i].Flags & NodeFlags.IsVolumeRoot) != 0)
            {
                ResolveDir(i);
                directoryCount++;
            }
        }

        int capacity = Math.Min(directoryCount + 1, 1_000_000);
        var dirList = new List<string>(capacity) { vol.Root };
        var dirMap = new Dictionary<string, int>(capacity, StringComparer.OrdinalIgnoreCase) { [vol.Root] = 0 };
        const int rootDirId = 0;

        // Register resolved directory paths and assign DirId.
        for (int i = 0; i < count; i++)
        {
            var node = nodes[i];
            if (node.IsDirectory || (node.Flags & NodeFlags.IsVolumeRoot) != 0)
            {
                string dirPath = dirResolved[i];
                if (!string.IsNullOrEmpty(dirPath))
                {
                    if (!dirMap.TryGetValue(dirPath, out int dirId))
                    {
                        dirId = dirList.Count;
                        dirList.Add(dirPath);
                        dirMap[dirPath] = dirId;
                    }
                    node.DirId = dirId;
                }
                else
                {
                    node.DirId = rootDirId;
                }
                nodes[i] = node;
            }
        }

        // Files inherit their parent directory's DirId; no string building.
        // Siblings often share a parent. Verify the full FRN on every cache hit.
        var parents = new int[System.Numerics.BitOperations.RoundUpToPowerOf2(
            (uint)Math.Clamp(directoryCount, 32, 65_536))];
        for (int i = 0; i < count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                if (IsRootFrn(node.ParentFrn))
                {
                    node.DirId = rootDirId;
                }
                else
                {
                    ref int cached = ref parents[(int)node.ParentFrn & (parents.Length - 1)];
                    int parentIndex = cached - 1;
                    if (parentIndex < 0 || nodes[parentIndex].Frn != node.ParentFrn)
                    {
                        parentIndex = frnToIndex.IndexOf(node.ParentFrn);
                        if ((uint)parentIndex < (uint)count) cached = parentIndex + 1;
                    }
                    if (parentIndex >= 0 && parentIndex < count)
                    {
                        node.DirId = nodes[parentIndex].DirId;
                    }
                    else
                    {
                        node.DirId = -1;
                    }
                }
                nodes[i] = node;
            }
        }

        // Store only the first row number for each exact short name.
        var slots = new int[checked(count + count / 2 + 1)];
        var cleanNames = exclusive ? rawNames : new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            string name = ShortName(i);
            uint hash = (uint)name.GetHashCode(StringComparison.Ordinal);
            int slot = (int)(((ulong)hash * (uint)slots.Length) >> 32);
            while (slots[slot] != 0 && !string.Equals(name, cleanNames[slots[slot] - 1], StringComparison.Ordinal))
            {
                if (++slot == slots.Length) slot = 0;
            }
            if (slots[slot] == 0) slots[slot] = i + 1;
            else name = cleanNames[slots[slot] - 1];
            if (exclusive) cleanNames[i] = name;
            else cleanNames.Add(name);
        }

        lock (vol)
        {
            vol.InvalidateDirectories();
            vol.Directories = dirList;
            vol.Names = cleanNames;
            vol.Nodes = nodes;
            if (!exclusive) vol.RebuildFrnIndex();
        }

        return;

        void ResolveDir(int start)
        {
            if (state[start] != 0) return;

            chain.Clear();
            int cur = start;
            string prefix = string.Empty;
            bool orphan = false;

            while (true)
            {
                if (state[cur] == 1)
                {
                    // Already resolved: its own path is the prefix; cur stays off the chain.
                    prefix = dirResolved[cur];
                    break;
                }
                if (state[cur] == 2 || chain.Count > MaxDepth)
                {
                    orphan = true;
                    break;
                }

                FileNode node = nodes[cur];
                if ((node.Flags & NodeFlags.IsVolumeRoot) != 0)
                {
                    prefix = vol.Root;
                    break;
                }

                int parentIndex = IsRootFrn(node.ParentFrn)
                    ? -1
                    : frnToIndex.IndexOf(node.ParentFrn);

                if (parentIndex < 0 || parentIndex >= count)
                {
                    if (IsRootFrn(node.ParentFrn))
                    {
                        // Direct child of the volume root: prefix is the root only, so cur must join to append its name.
                        prefix = vol.Root;
                        chain.Add(cur);
                        break;
                    }

                    orphan = true;
                    break;
                }

                if (state[parentIndex] != 0)
                {
                    if (state[parentIndex] == 1)
                    {
                        // Same as above: cur joins the chain to append its own name.
                        prefix = dirResolved[parentIndex];
                        chain.Add(cur);
                        break;
                    }

                    orphan = true;
                    break;
                }

                chain.Add(cur);
                cur = parentIndex;
            }

            if (orphan || prefix is null)
            {
                for (int k = 0; k < chain.Count; k++)
                {
                    int idx = chain[k];
                    dirResolved[idx] = ShortName(idx);
                    state[idx] = 2;
                }

                if (state[start] == 0)
                {
                    dirResolved[start] = ShortName(start);
                    state[start] = 2;
                }
            }
            else
            {
                for (int k = chain.Count - 1; k >= 0; k--)
                {
                    int idx = chain[k];
                    string name = ShortName(idx) ?? string.Empty;
                    dirResolved[idx] = prefix.Length == 0 ? name : (prefix.EndsWith('\\') ? prefix + name : prefix + "\\" + name);
                    prefix = dirResolved[idx];
                    state[idx] = 1;
                }
            }

            if (state[start] == 0)
            {
                string leaf = ShortName(start) ?? string.Empty;
                dirResolved[start] = orphan || prefix is null
                    ? leaf
                    : (prefix.Length == 0 ? leaf : (prefix.EndsWith('\\') ? prefix + leaf : prefix + "\\" + leaf));
                state[start] = orphan ? (byte)2 : (byte)1;
            }
        }

        string ShortName(int idx)
        {
            string p = idx < rawNames.Count ? rawNames[idx] : string.Empty;
            int slash = p.LastIndexOf('\\');
            return slash >= 0 ? p.Substring(slash + 1) : p;
        }
    }

    /// <summary>
    /// Self-check that Nodes, Names and Directories still line up: each directory's DirId path must end with its own name.
    /// A ratio above the thresholds means the tables were saved from different snapshots and must be rebuilt.
    /// </summary>
    public static bool ValidatePaths(VolumeIndex vol, out double mismatchRatio, out string reason, out bool repairable)
    {
        mismatchRatio = 0;
        reason = string.Empty;
        repairable = true;

        int nodeCount = vol.Nodes.Count;
        int dirCount = vol.Directories.Count;
        if (nodeCount == 0)
        {
            return true;
        }

        if (dirCount == 0 || vol.Names.Count != nodeCount)
        {
            reason = (L10n.IsEnglish ? $"Folder and name counts disagree with the index ({nodeCount:N0} entries, {dirCount:N0} folders, {vol.Names.Count:N0} names)." : $"目录表/短名表长度与节点数不一致（节点 {nodeCount:N0}，目录 {dirCount:N0}，名字 {vol.Names.Count:N0}）");
            mismatchRatio = 1;
            repairable = false;   // The name table itself is untrusted
            return false;
        }

        // Full check over directory nodes only (~1/5 of all nodes; 6M nodes in 0.3 s); sampling misses broken subtrees.
        // nameMismatch catches table-wide misalignment; parentMismatch catches a dropped ancestor level.
        int dirsChecked = 0, nameMismatch = 0, parentMismatch = 0, badDirId = 0;
        for (int i = 0; i < nodeCount; i++)
        {
            var node = vol.Nodes[i];
            if (node.Frn == 0)
            {
                continue;
            }

            if (node.DirId < -1 || node.DirId >= dirCount)
            {
                badDirId++;
                continue;
            }

            if (!node.IsDirectory || node.DirId < 0)
            {
                continue;
            }

            string name = vol.GetName(i);
            if (name.Length == 0)
            {
                continue;
            }

            dirsChecked++;
            string self = vol.Directories[node.DirId];
            if (self.Length <= name.Length || self[self.Length-name.Length-1] != '\\' || !self.EndsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                nameMismatch++;
                continue;
            }

            string expected;
            if (IsRootFrn(node.ParentFrn))
            {
                expected = vol.Root;
            }
            else
            {
                int parentIndex = vol.IndexOfFrn(node.ParentFrn);
                if (parentIndex < 0 || parentIndex >= nodeCount)
                {
                    continue;   // Orphan (parent absent): not a table misalignment
                }

                int parentDirId = vol.Nodes[parentIndex].DirId;
                if (parentDirId < 0 || parentDirId >= dirCount)
                {
                    badDirId++;
                    continue;
                }

                string parentDir = vol.Directories[parentDirId];
                expected = parentDir;
            }

            if (self.Length != expected.Length + (expected.EndsWith('\\') ? 0 : 1) + name.Length ||
                !self.StartsWith(expected,StringComparison.OrdinalIgnoreCase))
            {
                parentMismatch++;
            }
        }

        if (badDirId > 0)
        {
            // Dangling DirId means nodes and directories came from different snapshots; a rebuild is required.
            reason = (L10n.IsEnglish ? $"{badDirId:N0} entries point to missing folders." : $"{badDirId:N0} 个节点引用了不存在的目录项");
            mismatchRatio = 1;
            repairable = false;
            return false;
        }

        if (dirsChecked >= 100)
        {
            double nameRatio = (double)nameMismatch / dirsChecked;
            double parentRatio = (double)parentMismatch / dirsChecked;
            mismatchRatio = Math.Max(nameRatio, parentRatio);

            if (nameRatio > 0.10)
            {
                reason = (L10n.IsEnglish ? $"Folder names disagree with paths: {nameMismatch:N0} of {dirsChecked:N0} checked paths do not end in their own name ({nameRatio:P0})." : $"目录项与名字整体错位：检查 {dirsChecked:N0} 个目录，{nameMismatch:N0} 个路径不是以自己名字结尾（{nameRatio:P0}）");
                return false;
            }

            // 2% threshold: hardlink aliases cause a few legitimate mismatches, while a lost level shows 5-96%.
            if (parentRatio > 0.02)
            {
                reason = (L10n.IsEnglish ? $"Folder paths disagree with parents: {parentMismatch:N0} of {dirsChecked:N0} checked folders do not match ({parentRatio:P0})." : $"目录路径与父目录接不上：检查 {dirsChecked:N0} 个目录，{parentMismatch:N0} 个不一致（{parentRatio:P0}）");
                return false;
            }
        }

        return true;
    }

    /// <summary>Applies a batch of USN records; paths never need a full re-resolve on this path.</summary>
    public bool ApplyUsnBatch(char letter, List<UsnRecord> records)
    {
        var vol = GetVolume(letter);
        if (vol is null || records.Count == 0)
        {
            return false;
        }

        // Hold the gate while mutating: the save thread pairs Nodes[i] with Names[i], so a Compact mid-write misaligns it.
        lock (vol.MutationGate)
        {
        var stats = new List<(int Index,long Frn,string Path)>();
        lock (vol)
        {
            var statQueue = new List<int>(32);
            var dead = new HashSet<int>();
            var deadDirs = new HashSet<long>();
            vol.Revision++;
            if (records.Any(r => (r.Attributes & Win32USN.FILE_ATTRIBUTE_DIRECTORY) != 0))
                vol.InvalidateDirectories();

        foreach (var record in records)
        {
            uint reason = record.Reason;
            string name = record.Name;

            bool created = (reason & Win32USN.USN_REASON_FILE_CREATE) != 0;
            bool deleted = (reason & Win32USN.USN_REASON_FILE_DELETE) != 0;
            bool renameOld = (reason & Win32USN.USN_REASON_RENAME_OLD_NAME) != 0;
            bool renameNew = (reason & Win32USN.USN_REASON_RENAME_NEW_NAME) != 0;
            bool basicChanged = (reason & Win32USN.USN_REASON_BASIC_INFO_CHANGE) != 0;
            bool dataChanged = (reason & (Win32USN.USN_REASON_DATA_OVERWRITE |
                                          Win32USN.USN_REASON_DATA_EXTEND |
                                          Win32USN.USN_REASON_DATA_TRUNCATION |
                                          Win32USN.USN_REASON_NAMED_DATA_OVERWRITE |
                                          Win32USN.USN_REASON_NAMED_DATA_EXTEND |
                                          Win32USN.USN_REASON_NAMED_DATA_TRUNCATION)) != 0;

            if (renameOld && !renameNew)
            {
                // Rename old-name record: the outcome comes with RENAME_NEW_NAME or FILE_DELETE.
                continue;
            }

            if (deleted && !renameOld)
            {
                if (vol.TryGetIndex(record.Frn, out var victim) && victim >= 0 && victim < vol.Nodes.Count)
                {
                    var node = vol.Nodes[victim];
                    node.Frn = 0; // Tombstone instead of removal: avoids cloning a 6.4M-element array
                    vol.Nodes[victim] = node;
                    vol.FrnToIndex.Remove(record.Frn);
                    dead.Add(victim);
                }

                if ((record.Attributes & Win32USN.FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    deadDirs.Add(record.Frn);
                }
                continue;
            }

            bool isDir = (record.Attributes & Win32USN.FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (created || renameNew)
            {
                // A stale FRN mapping can point at a Frn==0 tombstone; treat it as absent and add a new node.
                if (vol.TryGetIndex(record.Frn, out var existing) && existing >= 0 && existing < vol.Nodes.Count
                    && vol.Nodes[existing].Frn != 0)
                {
                    var node = vol.Nodes[existing];
                    node.ParentFrn = record.ParentFrn;
                    ApplyFlags(ref node, record.Attributes);
                    if (record.Timestamp > 0)
                    {
                        node.Modified = record.Timestamp;
                        if (node.Created == 0)
                        {
                            node.Created = record.Timestamp;
                        }
                    }
                    vol.Nodes[existing] = node;
                    if (renameNew)
                    {
                        SetPathFromParent(vol,existing,name,moveDirectory:isDir);
                    }
                }
                else
                {
                    if (vol.Nodes.Count == vol.Nodes.Capacity) vol.Nodes.Capacity += 8192;
                    if (vol.Names.Count == vol.Names.Capacity) vol.Names.Capacity += 8192;
                    AddNode(vol, record, name, isDir);
                    SetPathFromParent(vol, vol.Count - 1, name);
                    statQueue.Add(vol.Count - 1);
                }
            }
            else if (basicChanged || dataChanged)
            {
                if (vol.TryGetIndex(record.Frn, out var idx) && idx < vol.Nodes.Count)
                {
                    var node = vol.Nodes[idx];
                    if (record.Timestamp > 0)
                    {
                        node.Modified = record.Timestamp;
                        if (node.Created == 0)
                        {
                            node.Created = record.Timestamp;
                        }
                    }
                    if (basicChanged) ApplyFlags(ref node, record.Attributes);
                    vol.Nodes[idx] = node;
                    if (dataChanged)
                    {
                        statQueue.Add(idx);
                    }

                    // Hardlink aliases share one FRN and sit next to the main node (appended in MFT order,
                    // Compact never reorders), so the whole run is found by scanning outward; no alias table needed.
                    var allNodes = vol.Nodes;
                    int first = idx;
                    while (first > 0 && allNodes[first - 1].Frn == record.Frn)
                    {
                        first--;
                    }
                    for (int ai = first; ai < allNodes.Count && allNodes[ai].Frn == record.Frn; ai++)
                    {
                        if (ai == idx)
                        {
                            continue;   // Main node already updated
                        }
                        var alias = allNodes[ai];
                        if (record.Timestamp > 0)
                        {
                            alias.Modified = record.Timestamp;
                            if (alias.Created == 0)
                            {
                                alias.Created = record.Timestamp;
                            }
                        }
                        allNodes[ai] = alias;
                        if (dataChanged)
                        {
                            // Alias size comes from Probe too; the same file stats identically by any alias path.
                            statQueue.Add(ai);
                        }
                    }
                }
            }
        }

        if (statQueue.Count > 0 && Probe is not null)
        {
            var paths = vol.Paths;
            int budget = Math.Min(statQueue.Count, 256);
            for (int i = 0; i < budget; i++)
            {
                int idx = statQueue[i];
                if (idx < 0 || idx >= vol.Nodes.Count)
                {
                    continue;
                }
                string path = idx < paths.Count ? paths[idx] : string.Empty;
                if (path.Length == 0)
                {
                    continue;
                }
                if (vol.Nodes[idx].Frn!=0) stats.Add((idx,vol.Nodes[idx].Frn,path));
            }
        }

        if (deadDirs.Count > 0)
        {
            // Cascade-delete subtree nodes of dead directories. The original FRN is captured before zeroing,
            // so 0 never enters deadDirs; parent-before-child chains finish within the same pass.
            var nodes = vol.Nodes;
            var nodesSpan = CollectionsMarshal.AsSpan(nodes);   // No add/remove in the loop; ref writes avoid 48-byte copies
            bool grew = true;
            int guard = 0;
            while (grew && guard++ < 64)
            {
                grew = false;
                for (int i = 0; i < nodesSpan.Length; i++)
                {
                    ref var node = ref nodesSpan[i];
                    if (node.Frn == 0)
                    {
                        continue;
                    }

                    if (deadDirs.Contains(node.ParentFrn))
                    {
                        long originalFrn = node.Frn;   // Capture before zeroing
                        node.Frn = 0;                  // Tombstone, same as the main delete path
                        vol.FrnToIndex.Remove(originalFrn);
                        deadDirs.Add(originalFrn);     // Its own subtree must cascade too
                        dead.Add(i);
                        grew = true;
                    }
                }
            }
        }

        vol.Tombstones += dead.Count;
        if (vol.Tombstones >= TombstoneCompactThreshold)
        {
            vol.Tombstones = 0;
            var deadSet = new HashSet<int>();
            for (int i = 0; i < vol.Nodes.Count; i++)
            {
                if (vol.Nodes[i].Frn == 0)
                {
                    deadSet.Add(i);
                }
            }
            if (deadSet.Count >= TombstoneCompactThreshold)
            {
                Compact(vol, deadSet);
            }
        }
        }

        // Let searches acquire a snapshot while Windows probes the filesystem.
        foreach (var (original,frn,path) in stats)
        {
            if (Probe==null || !Probe.TryStat(path,out var size,out var created,out var modified,out var attrs)) continue;
            lock (vol)
            {
                int idx=original<vol.Count && vol.Nodes[original].Frn==frn ? original : vol.IndexOfFrn(frn);
                if (idx<0 || vol.GetPath(idx)!=path) continue;
                var node=vol.Nodes[idx];
                node.Size=size;
                node.Created=created;
                node.Modified=modified;
                node.Flags |= NodeFlags.SizeKnown;
                ApplyFlags(ref node,attrs);
                vol.Nodes[idx]=node;
            }
        }
        }
        // Paths stay current: SetPathFromParent maintains DirId in O(1), so no re-resolve pass is needed.
        return false;
    }

    /// <summary>
    /// Drops DOS 8.3 alias nodes: when one FRN has both name forms, the 8.3 entries go,
    /// because the first $FILE_NAME attribute is often the short name.
    /// </summary>
    public static int DropShortNameDuplicates(VolumeIndex vol)
    {
        int count = vol.Nodes.Count;
        if (count == 0 || vol.Names.Count != count)
        {
            return 0;
        }

        bool[]? dead = null;
        int dropped = 0;
        long currentFrn = 0;
        bool inGroup = false;
        var group = new List<int>(4);

        foreach (var (frn, index) in vol.FrnToIndex.AliasCandidates)
        {
            if ((uint)index >= (uint)count)
            {
                continue;
            }

            if (!inGroup || frn != currentFrn)
            {
                dropped += FlushGroup();
                group.Clear();
                currentFrn = frn;
                inGroup = true;
            }

            group.Add(index);
        }

        dropped += FlushGroup();

        if (dropped > 0 && dead is not null)
        {
            Compact(vol, dead);
        }

        return dropped;

        int FlushGroup()
        {
            if (group.Count < 2)
            {
                return 0;
            }

            // Group already has a non-8.3 name
            bool hasLongName = false;
            for (int k = 0; k < group.Count; k++)
            {
                if (!LooksLikeShortName(vol.GetName(group[k])))
                {
                    hasLongName = true;
                    break;
                }
            }

            if (!hasLongName)
            {
                return 0;   // All short or all long: a real hardlink, keep
            }

            int removed = 0;
            for (int k = 0; k < group.Count; k++)
            {
                int idx = group[k];
                if (!LooksLikeShortName(vol.GetName(idx)))
                {
                    continue;
                }

                dead ??= new bool[count];
                if (!dead[idx])
                {
                    dead[idx] = true;
                    removed++;
                }
            }

            return removed;
        }
    }

    /// <summary>True for DOS 8.3 names such as <c>EMPTYF~1</c> or <c>573-WB~1.HFF</c>.</summary>
    public static bool LooksLikeShortName(string name)
    {
        if (name.Length == 0 || name.Length > 12)
        {
            return false;
        }

        int dot = name.LastIndexOf('.');
        string basePart = dot > 0 ? name.Substring(0, dot) : name;
        string extPart = dot > 0 ? name.Substring(dot + 1) : string.Empty;
        if (basePart.Length == 0 || basePart.Length > 8 || extPart.Length > 3)
        {
            return false;
        }

        int tilde = basePart.IndexOf('~');
        if (tilde <= 0 || tilde > 7 || tilde + 1 >= basePart.Length)
        {
            return false;
        }

        for (int i = tilde + 1; i < basePart.Length; i++)
        {
            if (!char.IsDigit(basePart[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void Compact(VolumeIndex vol, HashSet<int> dead)
    {
        var nodes = vol.Nodes;
        var names = vol.Names;
        var newNodes = new List<FileNode>(nodes.Count - dead.Count);
        var newNames = new List<string>(nodes.Count - dead.Count);

        for (int i = 0; i < nodes.Count; i++)
        {
            if (dead.Contains(i))
            {
                continue;
            }
            newNodes.Add(nodes[i]);
            newNames.Add(i < names.Count ? names[i] : string.Empty);
        }

        vol.Nodes = newNodes;
        vol.Names = newNames;
        vol.RebuildFrnIndex();
        vol.InvalidateDirectories();
        vol.Revision++;
    }

    /// <summary>Compacts by dead bitmap; O(n), no extra hash set.</summary>
    private static void Compact(VolumeIndex vol, bool[] dead)
    {
        var nodes = vol.Nodes;
        var names = vol.Names;
        int keep = 0;
        for (int i = 0; i < dead.Length && i < nodes.Count; i++)
        {
            if (!dead[i])
            {
                keep++;
            }
        }

        var newNodes = new List<FileNode>(keep);
        var newNames = new List<string>(keep);
        for (int i = 0; i < nodes.Count; i++)
        {
            if (i < dead.Length && dead[i])
            {
                continue;
            }

            newNodes.Add(nodes[i]);
            newNames.Add(i < names.Count ? names[i] : string.Empty);
        }

        vol.Nodes = newNodes;
        vol.Names = newNames;
        vol.RebuildFrnIndex();
        vol.InvalidateDirectories();
        vol.Revision++;
    }

    /// <summary>Removes nodes under the excluded directories, children included.</summary>
    public static int RemoveExcluded(VolumeIndex vol, ICollection<string> excludedDirectories)
    {
        if (vol.Nodes.Count == 0 || excludedDirectories.Count == 0)
        {
            return 0;
        }

        lock (vol.MutationGate)
        {
            return RemoveExcludedCore(vol, excludedDirectories);
        }
    }

    private static int RemoveExcludedCore(VolumeIndex vol, ICollection<string> excludedDirectories)
    {
        var prefixes = excludedDirectories
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('/', '\\').TrimEnd('\\'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (prefixes.Count == 0)
        {
            return 0;
        }

        var dead = new HashSet<int>();
        for (int i = 0; i < vol.Nodes.Count; i++)
        {
            string path = vol.GetPath(i);
            if (path.Length == 0)
            {
                continue;
            }

            foreach (var prefix in prefixes)
            {
                if (path.Length > prefix.Length &&
                    path[prefix.Length] == '\\' &&
                    path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    dead.Add(i);
                    break;
                }
            }
        }

        if (dead.Count == 0)
        {
            return 0;
        }

        Compact(vol, dead);
        return dead.Count;
    }

    private static void AddNode(VolumeIndex vol, UsnRecord record, string name, bool isDir)
    {
        var node = new FileNode
        {
            Frn = record.Frn,
            ParentFrn = record.ParentFrn,
            Created = record.Timestamp,
            Modified = record.Timestamp,
            Size = -1,
            VolumeIndex = (byte)vol.Letter,
            Flags = isDir ? NodeFlags.IsDirectory : NodeFlags.None,
            DirId = -1,
        };
        vol.Nodes.Add(node);
        vol.Names.Add(name);
        vol.FrnToIndex[record.Frn] = vol.Nodes.Count - 1;
    }

    /// <summary>
    /// Writes an attribute mask onto node flags. USN carries the full current mask, so bits must clear too;
    /// otherwise attr: filters only ever gain flags.
    /// </summary>
    private static void ApplyFlags(ref FileNode node, uint attributes)
    {
        var flags = node.Flags;
        var flags2 = node.Flags2;
        NodeFlagMap.Apply(attributes, ref flags, ref flags2);
        node.Flags = flags;
        node.Flags2 = flags2;
    }

    private static void MoveSubtree(VolumeIndex vol, int id, string next)
    {
        string old=vol.Directories[id];
        if (old.Length == 0 || old == next) return;
        var dirs = vol.Directories.ToList();
        dirs[id]=next;
        string prefix = old + "\\";
        for(int i=0;i<dirs.Count;i++)
        {
            if (dirs[i].StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                dirs[i] = next + dirs[i][old.Length..];
        }
        vol.Directories = dirs;
        vol.InvalidateDirectories();
        vol.PackDirectories();
    }

    private static void SetPathFromParent(VolumeIndex vol, int index, string name,bool moveDirectory=false)
    {
        if (index < 0 || index >= vol.Nodes.Count)
        {
            return;
        }

        var node = vol.Nodes[index];

        int parentDirId;
        if (IsRootFrn(node.ParentFrn))
        {
            parentDirId = vol.GetOrAddDirectory(vol.Root);
        }
        else
        {
            int parentIndex = vol.IndexOfFrn(node.ParentFrn);
            if (parentIndex >= 0 && parentIndex < vol.Nodes.Count)
            {
                parentDirId = vol.Nodes[parentIndex].DirId;
            }
            else
            {
                parentDirId = vol.GetOrAddDirectory(vol.Root);
            }
        }

        if (node.IsDirectory)
        {
            string parentPath = (parentDirId >= 0 && parentDirId < vol.Directories.Count)
                ? vol.Directories[parentDirId]
                : vol.Root;
            string dirPath = parentPath.EndsWith('\\') ? parentPath + name : parentPath + "\\" + name;
            if (moveDirectory && (uint)node.DirId<(uint)vol.Directories.Count)
                MoveSubtree(vol,node.DirId,dirPath);
            else node.DirId=vol.GetOrAddDirectory(dirPath);
        }
        else
        {
            node.DirId = parentDirId;
        }

        vol.Nodes[index] = node;
        while (vol.Names.Count <= index) vol.Names.Add(string.Empty);
        vol.Names[index] = name;
    }

    // Local USN constants; keeps the engine free of a name clash with Native.Win32.
    private static class Win32USN
    {
        public const uint USN_REASON_FILE_CREATE = 0x00000100u;
        public const uint USN_REASON_FILE_DELETE = 0x00000200u;
        public const uint USN_REASON_RENAME_OLD_NAME = 0x00001000u;
        public const uint USN_REASON_RENAME_NEW_NAME = 0x00002000u;
        public const uint USN_REASON_BASIC_INFO_CHANGE = 0x00008000u;
        public const uint USN_REASON_DATA_OVERWRITE = 0x00000001u;
        public const uint USN_REASON_DATA_EXTEND = 0x00000002u;
        public const uint USN_REASON_DATA_TRUNCATION = 0x00000004u;
        public const uint USN_REASON_NAMED_DATA_OVERWRITE = 0x00000010u;
        public const uint USN_REASON_NAMED_DATA_EXTEND = 0x00000020u;
        public const uint USN_REASON_NAMED_DATA_TRUNCATION = 0x00000040u;
        // Attribute bits alias Native.Win32 so bits above 0xFFFF (cloud placeholders) stay visible.
        public const uint FILE_ATTRIBUTE_DIRECTORY = Native.Win32.FILE_ATTRIBUTE_DIRECTORY;
        public const uint FILE_ATTRIBUTE_REPARSE_POINT = Native.Win32.FILE_ATTRIBUTE_REPARSE_POINT;
        public const uint FILE_ATTRIBUTE_COMPRESSED = Native.Win32.FILE_ATTRIBUTE_COMPRESSED;
        public const uint FILE_ATTRIBUTE_SYSTEM = Native.Win32.FILE_ATTRIBUTE_SYSTEM;
        public const uint FILE_ATTRIBUTE_HIDDEN = Native.Win32.FILE_ATTRIBUTE_HIDDEN;
    }
}
