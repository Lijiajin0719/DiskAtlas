using System.Collections;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace DiskAtlas.Core.AgentStorage;

internal sealed class AgentSnapshot
{
    private const int PageSize = 128;
    private readonly AgentFile[]? _small;
    private readonly byte[][]? _pages;
    private readonly string[] _roots;
    internal int Count { get; }
    internal int Skipped { get; }
    internal bool Limited { get; }
    internal long Bytes { get; }
    internal long Cache { get; }
    internal long Held { get; }
    internal int Chats { get; }
    internal int PackedBytes { get; }

    private AgentSnapshot(AgentInventory source, AgentFile[] rows, CancellationToken token)
    {
        Count = rows.Length;
        Skipped = source.Skipped;
        Limited = source.Limited;
        _roots = rows.Select(f => f.Root).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var file in rows)
        {
            if (file.Held) { Held += file.Size; continue; }
            Bytes += file.Size;
            if (file.Kind == AgentKind.Cache) Cache += file.Size;
            if (file.Kind == AgentKind.Chat) Chats++;
        }

        if (rows.Length <= 1024) { _small = rows; return; }

        // A grid hit decodes only the requested page, not the entire inventory.
        _pages = new byte[(Count + PageSize - 1) / PageSize][];
        using var buffer = new MemoryStream();
        for (int page = 0; page < _pages.Length; page++)
        {
            token.ThrowIfCancellationRequested();
            buffer.SetLength(0);
            int start = page * PageSize;
            int end = Math.Min(start + PageSize, Count);
            using (var stream = new DeflateStream(buffer, CompressionLevel.Fastest, true))
            using (var writer = new BinaryWriter(stream))
            {
                for (int i = start; i < end; i++)
                {
                    var file = rows[i];
                    writer.Write(Array.IndexOf(_roots, file.Root));
                    writer.Write(file.Relative.Length);
                    writer.Write(MemoryMarshal.AsBytes(file.Relative.AsSpan()));
                    writer.Write(file.Size);
                    writer.Write(file.Updated.Ticks);
                    writer.Write(file.Created.Ticks);
                    writer.Write((byte)file.Kind);
                    writer.Write(file.Held);
                }
            }
            _pages[page] = buffer.ToArray();
            PackedBytes += _pages[page].Length;
        }
    }

    internal static (AgentSnapshot Snapshot, AgentFile[] Rows) Create(AgentInventory source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rows = source.Files.OrderByDescending(file => file.Size).ToArray();
        token.ThrowIfCancellationRequested();
        return (new(source, rows, token), rows);
    }

    internal IReadOnlyList<AgentFile> View(string id, string? vault) =>
        _small is not null ? _small : new Pages(this, id, vault);

    internal AgentFile[] Read(string id, string? vault, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_small != null) return _small;
        var view = View(id, vault);
        var result = new AgentFile[Count];
        for (int i = 0; i < Count; i++)
        {
            if (i % PageSize == 0) token.ThrowIfCancellationRequested();
            result[i] = view[i];
        }
        return result;
    }

    private sealed class Pages(AgentSnapshot owner, string id, string? vault) : IReadOnlyList<AgentFile>
    {
        private sealed record Page(int Number, AgentFile[] Rows);
        private readonly Page?[] _active = new Page?[2];
        public int Count => owner.Count;

        public AgentFile this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                int block = index / PageSize;
                ref var slot = ref _active[block % _active.Length];
                var page = Volatile.Read(ref slot);
                if (page?.Number != block)
                {
                    page = new(block, owner.Decode(block, id, vault));
                    Volatile.Write(ref slot, page);
                }
                return page.Rows[index % PageSize];
            }
        }

        public IEnumerator<AgentFile> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private AgentFile[] Decode(int page, string id, string? vault)
    {
        using var stream = new DeflateStream(new MemoryStream(_pages![page]), CompressionMode.Decompress);
        using var reader = new BinaryReader(stream);
        var rows = new AgentFile[Math.Min(PageSize, Count - page * PageSize)];
        var holds = new string?[_roots.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            int index = reader.ReadInt32();
            string root = _roots[index];
            string relative = string.Create(reader.ReadInt32(), stream,
                static (text, input) => input.ReadExactly(MemoryMarshal.AsBytes(text)));
            long size = reader.ReadInt64();
            var updated = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            var created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            var kind = (AgentKind)reader.ReadByte();
            bool held = reader.ReadBoolean();
            string path = held
                ? Path.Combine(holds[index] ??= AgentInventory.Vault(id, root, vault!), relative + AgentInventory.HoldSuffix)
                : Path.Combine(root, relative);
            rows[i] = new(root, relative, path, size, updated, created, kind, held);
        }
        return rows;
    }
}
