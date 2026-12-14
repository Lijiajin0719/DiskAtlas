namespace DiskAtlas.Core;

/// <summary>Directory IDs stay stable. Store shared ancestors once and create a path only on demand.</summary>
public sealed class DirectoryTable : IReadOnlyList<string>
{
    private readonly List<string> _parts;
    private int[]? _parents;
    private int[]? _slots;
    private int[]? _ancestors;
    private int _indexed;
    internal int Ancestor(int id)
    {
        if (_ancestors!=null && (uint)id < (uint)_ancestors.Length) return _ancestors[id];
        string path=this[id];
        int slash=path.LastIndexOf('\\');
        return slash<=2 ? -1 : FindPath(path.AsSpan(0,slash));
    }

    // Open addressing stores only IDs; validate collisions against the actual path.
    internal int FindPath(ReadOnlySpan<char> path)
    {
        if (_slots==null || _slots.Length < Count*2)
        {
            _slots=new int[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(16,Count*2))];
            _indexed=0;
        }
        int mask=_slots.Length-1;
        while (_indexed<Count)
        {
            int h=StringComparer.OrdinalIgnoreCase.GetHashCode(this[_indexed]) & mask;
            while (_slots[h]!=0) h=(h+1)&mask;
            _slots[h]=++_indexed;
        }
        int pos=string.GetHashCode(path,StringComparison.OrdinalIgnoreCase)&mask;
        while (_slots[pos]!=0)
        {
            int id=_slots[pos]-1;
            if(path.Equals(this[id],StringComparison.OrdinalIgnoreCase)) return id;
            pos=(pos+1)&mask;
        }
        return -1;
    }
    private int[]? _lengths;
    public DirectoryTable() : this(new List<string>()) { }
    private DirectoryTable(List<string> paths) => _parts = paths;
    public static implicit operator DirectoryTable(List<string> paths) => new(paths);
    public int Count => _parts.Count;
    public int Capacity => _parts.Capacity;
    public void Add(string path) => _parts.Add(path);
    public void Clear() { _slots=null; _ancestors=null; _parts.Clear(); _parents = null; _lengths = null; }
    public int Parent(int id) => _parents != null && (uint)id < (uint)_parents.Length ? _parents[id] : -1;
    internal bool Packed => _parents != null;
    public string this[int id]
    {
        get => Parent(id) < 0 ? _parts[id] : Compose(id, null);
        set { Expand(); _slots=null; _ancestors=null; _parts[id] = value; }
    }

    internal string Compose(int id, string? name)
    {
        if (Parent(id) < 0)
        {
            string prefix = _parts[id];
            if (name == null) return prefix;
            return prefix.Length == 0 || prefix.EndsWith('\\') ? prefix + name : prefix + "\\" + name;
        }
        int length = _lengths![id] + (name == null ? 0 : 1 + name.Length);
        return string.Create(length, (table:this,id,name), static (dest,state) =>
        {
            if (state.name != null)
            {
                state.name.AsSpan().CopyTo(dest[^state.name.Length..]);
                dest = dest[..^state.name.Length];
                dest[^1] = '\\';
                dest = dest[..^1];
            }
            int p = state.id;
            while (p >= 0)
            {
                string part = state.table._parts[p];
                part.AsSpan().CopyTo(dest[^part.Length..]);
                dest = dest[..^part.Length];
                p = state.table.Parent(p);
                if (p >= 0 && dest.Length > state.table._lengths![p])
                {
                    dest[^1] = '\\';
                    dest = dest[..^1];
                }
            }
        });
    }

    // Match a single component without allocating a full directory path.
    internal bool ContainsPart(int id, string term)
    {
        for (; id >= 0; id = Parent(id))
            if (_parts[id].Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal void Pack(VolumeIndex volume)
    {
        if (Packed || Count < 1024) return;
        var parents = new int[Count];
        var lengths = new int[Count];
        Array.Fill(parents, -1);
        var ancestors = new int[Count];
        var fragments = new string[Count];
        for (int i=0;i<volume.Count;i++)
        {
            var node = volume.Nodes[i];
            if(node.IsDirectory && (uint)node.DirId<(uint)Count) fragments[node.DirId]=volume.GetName(i);
        }
        for (int i=0;i<Count;i++)
        {
            string path=_parts[i];
            lengths[i]=path.Length;
            int slash=path.LastIndexOf('\\');
            int parent=slash<=2 ? -1 : FindPath(path.AsSpan(0,slash));
            ancestors[i]=parent;
            if (parent<0 || !path.StartsWith(_parts[parent],StringComparison.Ordinal)) continue;
            parents[i]=parent;
            if (fragments[i]==null || !path.AsSpan(slash+1).SequenceEqual(fragments[i]))
                fragments[i]=path[(slash+1)..];
        }
        for (int i=0;i<Count;i++) if (parents[i]>=0) _parts[i]=fragments[i];
        _ancestors=ancestors;
        _parents=parents;
        _lengths=lengths;
    }

    private void Expand()
    {
        if (!Packed) return;
        var full = this.ToArray();
        _parents = null;
        _lengths = null;
        for (int i=0;i<full.Length;i++) _parts[i]=full[i];
    }
    public IEnumerator<string> GetEnumerator()
    {
        for (int i=0;i<Count;i++) yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
