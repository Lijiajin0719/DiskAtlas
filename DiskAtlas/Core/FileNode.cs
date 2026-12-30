using System.Collections;
using System.Runtime.InteropServices;

namespace DiskAtlas.Core;

[Flags]
public enum NodeFlags : byte
{
    None = 0,
    IsDirectory = 1,
    IsVolumeRoot = 2,
    IsSymlink = 4,
    IsCompressed = 8,
    SizeKnown = 16,
    IsOffline = 32,
    IsSystem = 64,
    IsHidden = 128,
}

/// <summary>Second flag byte; rides in alignment padding so FileNode stays 48 bytes.</summary>
[Flags]
public enum NodeFlags2 : byte
{
    None = 0,

    Encrypted = 1,

    Sparse = 2,

    /// <summary>Data not fully local (RECALL_ON_OPEN / RECALL_ON_DATA_ACCESS).</summary>
    CloudPlaceholder = 4,

    NotContentIndexed = 8,
}

/// <summary>Compact 48-byte node; DirId lives in the native alignment padding.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct FileNode
{
    public long Frn;
    public long ParentFrn;
    public long Created;
    public long Modified;
    public long Size;
    public int DirId;
    public byte VolumeIndex;
    public NodeFlags Flags;
    public NodeFlags2 Flags2;

    public static readonly FileNode Empty;

    public bool IsDirectory => (Flags & NodeFlags.IsDirectory) != 0;
    public bool SizeIsKnown => (Flags & NodeFlags.SizeKnown) != 0;

    /// <summary>FILE_ATTRIBUTE_OFFLINE (remote storage), distinct from sparse files.</summary>
    public bool IsOffline => (Flags & NodeFlags.IsOffline) != 0;
    public bool IsEncrypted => (Flags2 & NodeFlags2.Encrypted) != 0;
    public bool IsSparse => (Flags2 & NodeFlags2.Sparse) != 0;
    public bool IsCloudPlaceholder => (Flags2 & NodeFlags2.CloudPlaceholder) != 0;
    public bool IsNotContentIndexed => (Flags2 & NodeFlags2.NotContentIndexed) != 0;

    public DateTime CreatedUtc => Created == 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(Created);
    public DateTime ModifiedUtc => Modified == 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(Modified);
}

/// <summary>Maps Win32 attributes to node flags; sparse (0x200) and offline (0x1000) stay distinct.</summary>
public static class NodeFlagMap
{
    /// <summary>Sets and clears bits: callers pass the full current mask, so stale bits must drop.</summary>
    public static void Apply(uint attributes, ref NodeFlags flags, ref NodeFlags2 flags2)
    {
        Set(ref flags, NodeFlags.IsDirectory, (attributes & Native.Win32.FILE_ATTRIBUTE_DIRECTORY) != 0);
        Set(ref flags, NodeFlags.IsSymlink, (attributes & Native.Win32.FILE_ATTRIBUTE_REPARSE_POINT) != 0);
        Set(ref flags, NodeFlags.IsCompressed, (attributes & Native.Win32.FILE_ATTRIBUTE_COMPRESSED) != 0);
        Set(ref flags, NodeFlags.IsSystem, (attributes & Native.Win32.FILE_ATTRIBUTE_SYSTEM) != 0);
        Set(ref flags, NodeFlags.IsHidden, (attributes & Native.Win32.FILE_ATTRIBUTE_HIDDEN) != 0);
        Set(ref flags, NodeFlags.IsOffline, (attributes & Native.Win32.FILE_ATTRIBUTE_OFFLINE) != 0);

        Set(ref flags2, NodeFlags2.Sparse, (attributes & Native.Win32.FILE_ATTRIBUTE_SPARSE_FILE) != 0);
        Set(ref flags2, NodeFlags2.Encrypted, (attributes & Native.Win32.FILE_ATTRIBUTE_ENCRYPTED) != 0);
        Set(ref flags2, NodeFlags2.NotContentIndexed,
            (attributes & Native.Win32.FILE_ATTRIBUTE_NOT_CONTENT_INDEXED) != 0);
        Set(ref flags2, NodeFlags2.CloudPlaceholder,
            (attributes & Native.Win32.CLOUD_PLACEHOLDER_MASK) != 0);
    }

    private static void Set(ref NodeFlags flags, NodeFlags bit, bool on) =>
        flags = on ? flags | bit : flags & ~bit;

    private static void Set(ref NodeFlags2 flags, NodeFlags2 bit, bool on) =>
        flags = on ? flags | bit : flags & ~bit;
}

/// <summary>
/// Sorted parallel arrays (12 bytes/entry) instead of Dictionary&lt;long, int&gt; for millions of FRNs;
/// entries added after <see cref="Build"/> spill into an overflow dictionary until the next rebuild.
/// </summary>
public sealed class CompactFrnIndex
{
    private long[] _keys = Array.Empty<long>();
    private int[] _values = Array.Empty<int>();
    private Dictionary<long, int>? _overflow;

    public int Count => _keys.Length + (_overflow?.Count ?? 0);

    public int this[long frn]
    {
        get => IndexOf(frn);
        set => Set(frn, value);
    }

    public void Build(List<FileNode> nodes)
    {
        int count = nodes.Count;
        if (count == 0)
        {
            _keys = Array.Empty<long>();
            _values = Array.Empty<int>();
            _overflow = null;
            return;
        }

        var keys = new long[count];
        var values = new int[count];
        var rows = CollectionsMarshal.AsSpan(nodes);
        bool sorted = true;
        long previous = long.MinValue;
        for (int i = 0; i < count; i++)
        {
            long frn = rows[i].Frn;
            sorted &= frn > previous;
            previous = keys[i] = frn;
            values[i] = i;
        }

        if (!sorted && !TryOrderMft(rows, keys, values))
            Array.Sort(keys, values);
        _keys = keys;
        _values = values;
        _overflow = null;
    }

    // MFT records arrive in record-number order. Bucket by signed sequence only
    // when low bits strictly increase; aliases and journal edits keep the original sort.
    private static bool TryOrderMft(ReadOnlySpan<FileNode> rows, long[] keys, int[] values)
    {
        const long recordMask = 0x0000FFFFFFFFFFFFL;
        if (keys.Length < 65_536) return false;
        long previous = -1;
        int first = short.MaxValue, last = short.MinValue;
        foreach (long key in keys)
        {
            long record = key & recordMask;
            if (record <= previous) return false;
            previous = record;
            int sequence = (int)(key >> 48);
            first = Math.Min(first, sequence);
            last = Math.Max(last, sequence);
        }

        var offsets = new int[last - first + 1];
        foreach (long key in keys) offsets[(int)(key >> 48) - first]++;
        int next = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            int count = offsets[i];
            offsets[i] = next;
            next += count;
        }
        for (int i = 0; i < rows.Length; i++)
        {
            long key = rows[i].Frn;
            int position = offsets[(int)(key >> 48) - first]++;
            keys[position] = key;
            values[position] = i;
        }
        return true;
    }

    public int IndexOf(long frn)
    {
        if (_overflow is not null && _overflow.TryGetValue(frn, out int overIdx))
        {
            return overIdx;
        }
        if (_keys.Length > 0)
        {
            int pos = Array.BinarySearch(_keys, frn);
            if (pos >= 0)
            {
                return _values[pos];
            }
        }
        return -1;
    }

    public bool TryGetValue(long frn, out int index)
    {
        index = IndexOf(frn);
        return index >= 0;
    }

    public bool ContainsKey(long frn) => IndexOf(frn) >= 0;

    public bool TryAdd(long frn, int index)
    {
        if (ContainsKey(frn))
        {
            return false;
        }
        Set(frn, index);
        return true;
    }

    public void Set(long frn, int index)
    {
        _overflow ??= new Dictionary<long, int>();
        _overflow[frn] = index;
    }

    public bool Remove(long frn)
    {
        if (_overflow is not null && _overflow.Remove(frn))
        {
            return true;
        }
        int idx = IndexOf(frn);
        if (idx >= 0)
        {
            _overflow ??= new Dictionary<long, int>();
            _overflow[frn] = -1;
            return true;
        }
        return false;
    }

    /// <summary>Enumerates FRN to index in FRN order, so duplicate names of one file are adjacent. Not a hot path.</summary>
    public IEnumerable<(long Frn, int Index)> SortedEntries
    {
        get
        {
            for (int i = 0; i < _keys.Length; i++)
            {
                long k = _keys[i];
                if (_overflow is not null && _overflow.TryGetValue(k, out int v) && v < 0)
                {
                    continue;
                }

                yield return (k, _values[i]);
            }

            if (_overflow is not null)
            {
                foreach (var kvp in _overflow)
                {
                    if (kvp.Value >= 0 && Array.BinarySearch(_keys, kvp.Key) < 0)
                    {
                        yield return (kvp.Key, kvp.Value);
                    }
                }
            }
        }
    }

    internal IEnumerable<(long Frn, int Index)> AliasCandidates =>
        _overflow is null ? RepeatedEntries() : SortedEntries;

    private IEnumerable<(long Frn, int Index)> RepeatedEntries()
    {
        var keys = _keys;
        var values = _values;
        for (int i = 1; i < keys.Length; i++)
        {
            if (keys[i] != keys[i - 1]) continue;
            long key = keys[i];
            yield return (key, values[i - 1]);
            do
            {
                yield return (key, values[i++]);
            } while (i < keys.Length && keys[i] == key);
        }
    }

    public IEnumerable<long> Keys
    {
        get
        {
            for (int i = 0; i < _keys.Length; i++)
            {
                long k = _keys[i];
                if (_overflow is not null && _overflow.TryGetValue(k, out int v) && v < 0)
                {
                    continue;
                }
                yield return k;
            }
            if (_overflow is not null)
            {
                foreach (var kvp in _overflow)
                {
                    if (kvp.Value >= 0 && Array.BinarySearch(_keys, kvp.Key) < 0)
                    {
                        yield return kvp.Key;
                    }
                }
            }
        }
    }

    public void Clear()
    {
        _keys = Array.Empty<long>();
        _values = Array.Empty<int>();
        _overflow = null;
    }
}

/// <summary>One volume's index: a directory table plus pooled short names instead of per-file full paths.</summary>
public sealed class VolumeIndex
{
    public char Letter = 'C';
    public string Root = @"C:\";
    public List<FileNode> Nodes = new();

    /// <summary>
    /// Guards index mutation against <see cref="IndexStore.Save"/>, which pairs Nodes[i] with Names[i] by index.
    /// Lock order: MutationGate, then lock(vol).
    /// </summary>
    public readonly object MutationGate = new();


    /// <summary>Directory full paths, shared by every file inside them.</summary>
    public DirectoryTable Directories = new();
    internal int Tombstones;
    internal void InvalidateDirectories() { _dirLookup = null; _dirMaskRevision = -1; }
    internal void PackDirectories() { Directories.Pack(this); _dirLookup = null; }

    /// <summary>Short names, parallel to <see cref="Nodes"/>.</summary>
    public List<string> Names = new();

    public CompactFrnIndex FrnToIndex = new();

    private static long _nextGeneration;
    internal readonly long Generation = Interlocked.Increment(ref _nextGeneration);
    public int Revision;
    public long NextUsn;
    public long JournalId;
    public DateTime LastSyncUtc;
    public DateTime LastFullBuildUtc;
    public uint Serial;
    public string FileSystem = "NTFS";

    /// <summary>
    /// Attribute collection generation: 0 = never collected Flags2, 5 = a full rebuild did.
    /// A migrated legacy index still has all-zero Flags2, so the file format version alone cannot tell.
    /// </summary>
    public byte AttributeSchema;

    private CompactPathList? _pathsView;
    private Dictionary<string, int>? _dirLookup;

    public CompactPathList Paths => _pathsView ??= new CompactPathList(this);

    public int Count => Nodes.Count;

    public bool TryGetIndex(long frn, out int index) => FrnToIndex.TryGetValue(frn, out index);

    public int IndexOfFrn(long frn) => FrnToIndex.IndexOf(frn);

    public void RebuildFrnIndex()
    {
        FrnToIndex.Build(Nodes);
    }

    public string GetName(int index)
    {
        return (uint)index < (uint)Names.Count ? (Names[index] ?? string.Empty) : string.Empty;
    }

    public string GetDirectory(int index)
    {
        if ((uint)index >= (uint)Nodes.Count) return Root;
        int dirId = Nodes[index].DirId;
        if ((uint)dirId < (uint)Directories.Count)
        {
            return Directories[dirId];
        }
        return Root;
    }

    public string GetPath(int index)
    {
        if ((uint)index >= (uint)Nodes.Count)
        {
            return (uint)index < (uint)Names.Count ? (Names[index] ?? string.Empty) : string.Empty;
        }

        var node = Nodes[index];
        string name = (uint)index < (uint)Names.Count ? (Names[index] ?? string.Empty) : string.Empty;

        if (node.DirId < 0)
        {
            return name;
        }

        if (node.IsDirectory && (uint)node.DirId < (uint)Directories.Count)
        {
            return Directories[node.DirId];
        }

        if ((uint)node.DirId < (uint)Directories.Count) return Directories.Compose(node.DirId,name);
        string dir = Root;
        if (string.IsNullOrEmpty(dir))
        {
            return name;
        }
        if (dir.EndsWith('\\'))
        {
            return dir + name;
        }
        return dir + "\\" + name;
    }

    public int GetOrAddDirectory(string dir)
    {
        if (FilenameIndexMaintenance.TryGetDirectory(this, dir, out int changed)) return changed;
        if (string.IsNullOrEmpty(dir))
        {
            dir = Root;
        }

        if (Directories.Count>0 && string.Equals(dir,Directories[0],StringComparison.OrdinalIgnoreCase)) return 0;
        if (Directories.Packed)
        {
            int found = Directories.FindPath(dir);
            if (found>=0) return found;
            Directories.Add(dir);
            return Directories.Count-1;
        }
        _dirLookup ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (_dirLookup.Count != Directories.Count)
        {
            _dirLookup.Clear();
            for (int i = 0; i < Directories.Count; i++)
            {
                _dirLookup[Directories[i]] = i;
            }
        }

        if (_dirLookup.TryGetValue(dir, out int id))
        {
            return id;
        }

        id = Directories.Count;
        Directories.Add(dir);
        _dirLookup[dir] = id;
        return id;
    }

    private int _dirMaskRevision = -1;
    private byte[] _dirMask = Array.Empty<byte>();

    /// <summary>
    /// Per-directory bits (1 = hidden, 2 = system), accumulated from ancestors.
    /// NTFS marks only the directory itself, so hiding it must also filter its contents.
    /// </summary>
    public byte[] DirVisibilityMask
    {
        get
        {
            lock (this)
            {
                if (_dirMaskRevision >= 0 && _dirMask.Length == Directories.Count)
                {
                    return _dirMask;
                }

                _dirMask = BuildDirVisibilityMask();
                _dirMaskRevision = Revision;
                return _dirMask;
            }
        }
    }

    private byte[] BuildDirVisibilityMask()
    {
        var nodes = Nodes;
        var directories = Directories;
        int dirCount = directories.Count;

        var mask = new byte[dirCount];
        for (int i=0;i<nodes.Count;i++)
        {
            var node=nodes[i];
            int id=node.DirId;
            if(!node.IsDirectory || (uint)id >= (uint)dirCount) continue;
            if((node.Flags & NodeFlags.IsHidden)!=0) mask[id]|=1;
            if((node.Flags & NodeFlags.IsSystem)!=0) mask[id]|=2;
        }
        int root=directories.FindPath(Root);
        byte rootBits = root>=0 ? mask[root] : (byte)0;
        var done = new bool[dirCount];
        var chain = new List<int>(32);

        // Walk up to the root or a resolved ancestor, then backfill; O(directories), no repeated chains.
        for (int d = 0; d < dirCount; d++)
        {
            if (done[d])
            {
                continue;
            }

            chain.Clear();
            int current = d;
            byte acc;
            while (true)
            {
                if (done[current])
                {
                    acc = mask[current];
                    break;
                }

                chain.Add(current);
                int parentId = directories.Ancestor(current);
                if ((uint)parentId >= (uint)dirCount)
                {
                    acc = rootBits;
                    break;
                }
                current = parentId;
            }

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                int id = chain[i];
                acc |= mask[id];
                mask[id] = acc;
                done[id] = true;
            }
        }

        if (Directories.Packed) _dirLookup = null;
        return mask;
    }

    public void SetPath(int index, string fullPath)
    {
        while (Names.Count <= index)
        {
            Names.Add(string.Empty);
        }

        if (string.IsNullOrEmpty(fullPath))
        {
            Names[index] = string.Empty;
            return;
        }

        int slash = fullPath.LastIndexOf('\\');
        string dir = slash >= 0 ? fullPath.Substring(0, slash) : Root;
        string name = slash >= 0 ? fullPath.Substring(slash + 1) : fullPath;
        int dirId = GetOrAddDirectory(dir);

        Names[index] = name;
        if (index < Nodes.Count)
        {
            var node = Nodes[index];
            node.DirId = dirId;
            Nodes[index] = node;
        }
    }

    public void AddRawPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            Names.Add(string.Empty);
            return;
        }

        int slash = path.LastIndexOf('\\');
        if (slash >= 0)
        {
            string dir = path.Substring(0, slash);
            string name = path.Substring(slash + 1);
            int dirId = GetOrAddDirectory(dir);
            Names.Add(name);
            int idx = Names.Count - 1;
            if (idx < Nodes.Count)
            {
                var node = Nodes[idx];
                node.DirId = dirId;
                Nodes[idx] = node;
            }
        }
        else
        {
            Names.Add(path);
        }
    }

    public void Swap(List<FileNode> nodes, List<string> names, List<string> directories)
    {
        Nodes = nodes;
        Names = names;
        Directories = directories;
        InvalidateDirectories();
        RebuildFrnIndex();
        Revision++;
    }

    public void Swap(List<FileNode> nodes, List<string> paths)
    {
        Nodes = nodes;
        Names = new List<string>(paths.Count);
        Directories = new List<string> { Root };
        _dirLookup = null;
        for (int i = 0; i < paths.Count; i++)
        {
            AddRawPath(paths[i]);
        }
        RebuildFrnIndex();
        Revision++;
    }

    public static string NameOf(string path)
    {
        int index = path.LastIndexOf('\\');
        return index >= 0 ? path.Substring(index + 1) : path;
    }

    /// <summary>Extension without the dot, lowercased.</summary>
    public static string ExtensionOf(string path)
    {
        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        if (dot <= slash || dot < 0 || dot == path.Length - 1)
        {
            return string.Empty;
        }
        return path.Substring(dot + 1).ToLowerInvariant();
    }
}

/// <summary>IList view exposing <see cref="VolumeIndex"/> paths by index.</summary>
public sealed class CompactPathList : IList<string>, IReadOnlyList<string>
{
    private readonly VolumeIndex _vol;

    public CompactPathList(VolumeIndex vol) => _vol = vol;

    public int Count => Math.Max(_vol.Nodes.Count, _vol.Names.Count);

    public bool IsReadOnly => false;

    public string this[int index]
    {
        get => _vol.GetPath(index);
        set => _vol.SetPath(index, value);
    }

    public void Add(string item) => _vol.AddRawPath(item);

    public void Clear()
    {
        // All three tables must clear together; leftover nodes under empty names yield ghost rows.
        _vol.Nodes.Clear();
        _vol.Names.Clear();
        _vol.Directories.Clear();
        _vol.Directories.Add(_vol.Root);
        _vol.RebuildFrnIndex();
        _vol.Revision++;
    }

    public bool Contains(string item) => IndexOf(item) >= 0;

    public void CopyTo(string[] array, int arrayIndex)
    {
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            array[arrayIndex + i] = this[i];
        }
    }

    public IEnumerator<string> GetEnumerator()
    {
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int IndexOf(string item)
    {
        if (item is null)
        {
            return -1;
        }

        int count = Count;
        for (int i = 0; i < count; i++)
        {
            if (string.Equals(_vol.GetPath(i), item, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Rejected: insertion would desynchronize Nodes/Names and their FRN indexes.</summary>
    public void Insert(int index, string item) =>
        throw new NotSupportedException("索引路径表不支持任意位置插入；请使用 Add。");

    public bool Remove(string item)
    {
        int index = IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        RemoveAt(index);
        return true;
    }

    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (index < _vol.Nodes.Count)
        {
            _vol.Nodes.RemoveAt(index);
        }
        if (index < _vol.Names.Count)
        {
            _vol.Names.RemoveAt(index);
        }

        _vol.RebuildFrnIndex();
        _vol.Revision++;
    }
}
