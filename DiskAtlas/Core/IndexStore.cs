using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace DiskAtlas.Core;

/// <summary>
/// Compact binary index file: magic, version, per-volume directory/node tables, then a CRC32 trailer.
/// Load verifies the CRC before any volume is trusted.
/// </summary>
public static partial class IndexStore
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("DAINDEX1");
    // Extended records add one attribute byte per node (47 bytes); older snapshots still load with Flags2 left at 0 (= not collected).
    // v3 directory tables may miss whole ancestor levels, so v3 loads force a path re-resolve.
    private const int FormatVersion = 5;

    /// <summary>Current node record size (47 bytes); earlier formats used 46 or 42 bytes.</summary>
    private const int NodeRecordWithAttrs = 47;
    private const int NodeRecordV3 = 46;

    /// <summary>Current index file format version.</summary>
    public static int CurrentFormatVersion => FormatVersion;

    /// <summary>
    /// Serializes saves: startup, incremental and rebuild saves would otherwise interleave on the same .tmp file,
    /// and a half-written temp file swapped in is worse than a failed save.
    /// </summary>
    private static readonly object SaveGate = new();

    public static void Save(IndexEngine index, string path, CancellationToken ct = default)
    {
        lock (SaveGate)
        {
            SaveCore(index, path, ct);
            // Only an atomically published snapshot supersedes its journal.
            TryDelete(path + ".delta");
        }
    }

    private static void SaveCore(IndexEngine index, string path, CancellationToken ct)
    {
        string temp = path + ".tmp";
        var existing = new FileInfo(path);
        DiskAtlas.Infra.IndexDiskSpace.Require(path, existing.Exists ? existing.Length : 0);
        try
        {
            var letters = index.Letters;
            Span<byte> buffer = stackalloc byte[NodeRecordWithAttrs];
            using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);
            var writer = new CrcWriter(stream, bytes => DiskAtlas.Infra.IndexDiskSpace.Require(path, bytes));
            writer.Write(Magic);
            writer.WriteInt32(FormatVersion);
            writer.WriteInt32(letters.Count);

            long saved = 0;
            foreach (var letter in letters)
            {
                var volume = index.GetVolume(letter);
                if (volume is null)
                {
                    writer.WriteChar('\0');
                    continue;
                }

                // Writing pairs Nodes[i] with Names[i], so index mutation must wait; saving runs on a background thread.
                lock (volume.MutationGate)
                {
                    saved += WriteVolume(writer, volume, buffer, ct);
                }
            }

            writer.WriteUInt32(writer.Crc);
            writer.Flush();
            stream.Flush(true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Writes one volume; the caller must already hold <see cref="VolumeIndex.MutationGate"/>.</summary>
    private static long WriteVolume(CrcWriter writer, VolumeIndex volume, Span<byte> buffer, CancellationToken ct)
    {
        writer.WriteChar(volume.Letter);
        writer.WriteString(volume.Root);
        writer.WriteUInt32(volume.Serial);
        writer.WriteString(volume.FileSystem);
        writer.WriteInt64(volume.JournalId);
        writer.WriteInt64(volume.NextUsn);
        writer.WriteInt64(volume.LastFullBuildUtc.Ticks);
        writer.WriteInt64(volume.LastSyncUtc.Ticks);
        // Attribute collection generation (0 = never collected, 5 = full build); the file version cannot tell.
        writer.Write(stackalloc byte[] { volume.AttributeSchema });

        // 1. Directory table
        var dirs = volume.Directories;
        writer.WriteInt32(dirs.Count);
        for (int d = 0; d < dirs.Count; d++)
        {
            writer.WriteString(dirs[d] ?? string.Empty);
        }

        // 2. Node table, 47 bytes per record incl. Flags2
        var nodes = CollectionsMarshal.AsSpan(volume.Nodes);
        writer.WriteInt32(nodes.Length);

        long saved = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref var node = ref nodes[i];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, node.Frn);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[8..], node.ParentFrn);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[16..], node.Created);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[24..], node.Modified);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[32..], node.Size);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[40..], node.DirId);
            buffer[44] = node.VolumeIndex;
            buffer[45] = (byte)node.Flags;
            buffer[46] = (byte)node.Flags2;
            writer.Write(buffer);
            saved++;

            if ((saved & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }
        }

        // 3. Short name table
        for (int i = 0; i < nodes.Length; i++)
        {
            writer.WriteString(volume.GetName(i));
        }

        return saved;
    }

    public static LoadOutcome Load(IndexEngine index, string path)
    {
        var outcome = new LoadOutcome();
        if (!File.Exists(path))
        {
            outcome.Missing = true;
            return outcome;
        }

        var pending = new List<Task<(VolumeIndex Volume, LoadOutcome Check)>>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            var reader = new CrcReader(stream);

            byte[] magic = new byte[Magic.Length];
            reader.ReadExactly(magic, 0, magic.Length);
            if (!magic.AsSpan().SequenceEqual(Magic))
            {
                outcome.Corrupted = true;
                outcome.Error = L10n.T("索引文件魔数不匹配（可能已损坏）", "The index header is invalid; the file may be corrupt.");
                return outcome;
            }

            int version = reader.ReadInt32();
            if (version != 2 && version != 3 && version != 4 && version != FormatVersion)
            {
                outcome.Obsolete = true;
                outcome.Error = (L10n.IsEnglish ? $"Index file version {version} is unsupported (expected {FormatVersion})." : $"索引文件版本 {version} 不受支持（当前版本为 {FormatVersion}）");
                return outcome;
            }
            outcome.Version = version;
            outcome.NeedsUpgrade = version < FormatVersion;
            // Legacy snapshots carry no Flags2 bits; search must treat them as "not collected", never "absent".
            index.LoadedIndexFormatVersion = version;

            int volumeCount = reader.ReadInt32();
            var sharedNames = version >= 3 && volumeCount > 1
                ? new string?[(int)Math.Min(65_536, 1 + stream.Length / 256)] : null;
            Span<byte> schema = stackalloc byte[1];
            for (int v = 0; v < volumeCount; v++)
            {
                char letter = reader.ReadChar();
                if (letter == '\0')
                {
                    continue;
                }

                var volume = new VolumeIndex
                {
                    Letter = letter,
                    Root = reader.ReadString(),
                    Serial = reader.ReadUInt32(),
                    FileSystem = reader.ReadString(),
                    JournalId = reader.ReadInt64(),
                    NextUsn = reader.ReadInt64(),
                };
                volume.LastFullBuildUtc = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                volume.LastSyncUtc = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
                if (version >= 5)
                {
                    // Current volume headers carry one extra byte (attribute schema); older snapshots leave it 0.
                    reader.ReadExactly(schema, 0, 1);
                    volume.AttributeSchema = schema[0];
                }

                if (version >= 3)
                {
                    int dirCount = reader.ReadInt32();
                    if ((uint)dirCount > stream.Length/4) throw new InvalidDataException();
                    volume.Directories = new List<string>(dirCount);
                    for (int d = 0; d < dirCount; d++)
                    {
                        volume.Directories.Add(reader.ReadString());
                    }

                    int nodeCount = reader.ReadInt32();
                    if ((uint)nodeCount > stream.Length/42) throw new InvalidDataException();
                    volume.Nodes = new List<FileNode>(nodeCount);
                    // Current records are 47 bytes (with Flags2); legacy records are 46 bytes.
                    int recordSize = version >= 5 ? NodeRecordWithAttrs : NodeRecordV3;

                    CollectionsMarshal.SetCount(volume.Nodes, nodeCount);
                    reader.ReadNodes(CollectionsMarshal.AsSpan(volume.Nodes), recordSize);

                    var frn = Task.Run(volume.RebuildFrnIndex);
                    volume.Names = reader.ReadNames(nodeCount, sharedNames);

                    pending.Add(Task.Run(async () =>
                    {
                        await frn.ConfigureAwait(false);
                        // Validation and compaction overlap decoding of the next volume.
                        var check = new LoadOutcome();
                        RegisterLoadedVolume(new IndexEngine(),volume,letter,nodeCount,check,version < 4);
                        return (volume,check);
                    }));
                }
                else
                {
                    // v2 stored full paths; convert them into a directory table plus pooled names.
                    int nodeCount = reader.ReadInt32();
                    if ((uint)nodeCount > stream.Length/42) throw new InvalidDataException();
                    volume.Nodes = new List<FileNode>(nodeCount);
                    byte[] nodeBuffer = new byte[42];
                    for (int i = 0; i < nodeCount; i++)
                    {
                        reader.ReadExactly(nodeBuffer, 0, 42);
                        var node = new FileNode
                        {
                            Frn = BinaryPrimitives.ReadInt64LittleEndian(nodeBuffer),
                            ParentFrn = BinaryPrimitives.ReadInt64LittleEndian(nodeBuffer.AsSpan(8)),
                            Created = BinaryPrimitives.ReadInt64LittleEndian(nodeBuffer.AsSpan(16)),
                            Modified = BinaryPrimitives.ReadInt64LittleEndian(nodeBuffer.AsSpan(24)),
                            Size = BinaryPrimitives.ReadInt64LittleEndian(nodeBuffer.AsSpan(32)),
                            VolumeIndex = nodeBuffer[40],
                            Flags = (NodeFlags)nodeBuffer[41],
                            DirId = -1,
                        };
                        volume.Nodes.Add(node);
                    }

                    var dirMap = new Dictionary<string, int>(nodeCount / 8 + 16, StringComparer.OrdinalIgnoreCase);
                    volume.Directories = new List<string>(nodeCount / 8 + 16);
                    volume.Directories.Add(volume.Root);
                    dirMap[volume.Root] = 0;

                    var namePool = new Dictionary<string, string>(65536, StringComparer.Ordinal);
                    volume.Names = new List<string>(nodeCount);

                    for (int i = 0; i < nodeCount; i++)
                    {
                        string fullPath = reader.ReadString();
                        ref var node = ref CollectionsMarshal.AsSpan(volume.Nodes)[i];

                        if (node.IsDirectory)
                        {
                            if (!dirMap.TryGetValue(fullPath, out int dirId))
                            {
                                dirId = volume.Directories.Count;
                                volume.Directories.Add(fullPath);
                                dirMap[fullPath] = dirId;
                            }
                            node.DirId = dirId;
                            string name = VolumeIndex.NameOf(fullPath);
                            if (!namePool.TryGetValue(name, out var pooled))
                            {
                                namePool[name] = name;
                                pooled = name;
                            }
                            volume.Names.Add(pooled);
                        }
                        else
                        {
                            int slash = fullPath.LastIndexOf('\\');
                            string dir = slash >= 0 ? fullPath.Substring(0, slash) : volume.Root;
                            string name = slash >= 0 ? fullPath.Substring(slash + 1) : fullPath;
                            if (!dirMap.TryGetValue(dir, out int dirId))
                            {
                                dirId = volume.Directories.Count;
                                volume.Directories.Add(dir);
                                dirMap[dir] = dirId;
                            }
                            node.DirId = dirId;
                            if (!namePool.TryGetValue(name, out var pooled))
                            {
                                namePool[name] = name;
                                pooled = name;
                            }
                            volume.Names.Add(pooled);
                        }
                    }

                    volume.RebuildFrnIndex();
                    RegisterLoadedVolume(index, volume, letter, nodeCount, outcome, forceRepair: version < FormatVersion);
                }
            }

            uint actual = reader.Crc;
            uint expected = reader.ReadUInt32();
            if (expected != actual || !reader.Finished)
            {
                // Volumes are registered before the CRC is read, so a corrupt file must unregister them;
                // otherwise the rebuild loop treats bad data as valid and writes it back.
                UnregisterLoadedVolumes(index, outcome);
                outcome.Corrupted = true;
                outcome.Error = L10n.T("索引文件 CRC 校验失败（可能被截断或损坏）", "Index checksum failed; the file may be incomplete or corrupt.");
                return outcome;
            }

            foreach (var job in pending)
            {
                var (vol,check)=job.GetAwaiter().GetResult();
                if (check.Volumes.Count != 0) index.ReplaceVolume(vol.Letter,vol);
                outcome.Volumes.AddRange(check.Volumes);
                outcome.BadVolumes.AddRange(check.BadVolumes);
                outcome.Repaired.AddRange(check.Repaired);
                outcome.Corrupted |= check.Corrupted;
                outcome.DuplicatesDropped += check.DuplicatesDropped;
                outcome.NodeCount += check.NodeCount;
                if (check.Error.Length>0) outcome.Error += check.Error;
            }
            outcome.NeedsCheckpoint = !ReplayChanges(index,path);
            outcome.Success = true;
        }
        catch (Exception ex)
        {
            // Same as the CRC branch: truncated or failed reads may already have registered volumes.
            UnregisterLoadedVolumes(index, outcome);
            outcome.Corrupted = true;
            outcome.Error = L10n.T("读取索引失败：", "Could not read the index: ") + ex.Message;
        }
        return outcome;
    }

    /// <summary>Diagnostics/tests only: registers unvalidated volumes; always false in normal runs.</summary>
    internal static bool SkipValidation { get; set; }

    /// <summary>Registers a loaded volume only after validation; mismatched tables force a rebuild instead.</summary>
    private static void RegisterLoadedVolume(
        IndexEngine index, VolumeIndex volume, char letter, int nodeCount, LoadOutcome outcome, bool forceRepair)
    {
        if (SkipValidation)
        {
            index.ReplaceVolume(letter, volume);
            outcome.Volumes.Add(letter);
            outcome.NodeCount += volume.Nodes.Count;
            return;
        }

        // Drop 8.3 duplicates before validation, or they skew the name/directory comparisons.
        int dropped = IndexEngine.DropShortNameDuplicates(volume);
        if (dropped > 0 || forceRepair)
        {
            if (dropped > 0)
            {
                outcome.DuplicatesDropped += dropped;
            }

            outcome.Repaired.Add(letter);

            // Re-resolve after dedup: children may still point at the deleted short-name directory entry.
            IndexEngine.ResolvePaths(volume);
        }

        if (!IndexEngine.ValidatePaths(volume, out double mismatch, out string reason, out bool repairable))
        {
            double before = mismatch;
            if (!repairable)
            {
                // Dangling DirId or length mismatch: re-resolving cannot help, rebuild the volume.
                outcome.Corrupted = true;
                outcome.BadVolumes.Add(letter);
                string broken = (L10n.IsEnglish ? $"{letter}: index data is inconsistent ({reason}); the volume will be rebuilt." : $"{letter}: 索引数据不一致（{reason}），将重建该卷");
                outcome.Error = outcome.Error.Length == 0 ? broken : outcome.Error + "；" + broken;
                return;
            }

            // Rebuild paths from parent FRNs once: a missing ancestor level is cheap to fix in memory.
            IndexEngine.ResolvePaths(volume);
            if (!IndexEngine.ValidatePaths(volume, out mismatch, out string retryReason, out _))
            {
                outcome.Corrupted = true;
                outcome.BadVolumes.Add(letter);
                string bad = (L10n.IsEnglish ? $"{letter}: index data is inconsistent ({retryReason}, {mismatch:P0} mismatch); the volume will be rebuilt." : $"{letter}: 索引数据不一致（{retryReason}，不一致率 {mismatch:P0}），将重建该卷");
                outcome.Error = outcome.Error.Length == 0 ? bad : outcome.Error + "；" + bad;
                return;
            }

            outcome.Repaired.Add(letter);
            outcome.Error = outcome.Error.Length == 0
                ? (L10n.IsEnglish ? $"{letter}: rebuilt the folder table ({before:P0} mismatch; {reason})." : $"{letter}: 目录表已重建（原不一致率 {before:P0}，原因：{reason}）")
                : outcome.Error + (L10n.IsEnglish ? $"; {letter}: rebuilt the folder table ({reason})." : $"；{letter}: 目录表已重建（{reason}）");
        }

        volume.PackDirectories();
        index.ReplaceVolume(letter, volume);
        outcome.Volumes.Add(letter);
        outcome.NodeCount += volume.Nodes.Count;   // Count after dedup
    }

    /// <summary>Withdraws only the volumes registered by this load; pre-existing ones stay.</summary>
    private static void UnregisterLoadedVolumes(IndexEngine index, LoadOutcome outcome)
    {
        foreach (char letter in outcome.Volumes)
        {
            index.RemoveVolume(letter);
        }

        outcome.Volumes.Clear();
        outcome.NodeCount = 0;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public sealed class LoadOutcome
    {
        public bool Success { get; set; }
        public bool Missing { get; set; }
        public bool Corrupted { get; set; }
        public bool Obsolete { get; set; }
        public string Error { get; set; } = string.Empty;
        public List<char> Volumes { get; } = new();

        /// <summary>Volumes whose directory table was rebuilt in memory; they need saving.</summary>
        public List<char> Repaired { get; } = new();

        /// <summary>8.3 duplicates dropped at load; needs saving.</summary>
        public int DuplicatesDropped { get; set; }

        /// <summary>Volumes that failed validation and must be rebuilt this run.</summary>
        public List<char> BadVolumes { get; } = new();

        public long NodeCount { get; set; }
        public int Version { get; set; }
        public bool NeedsUpgrade { get; set; }
        public bool NeedsCheckpoint { get; set; }
    }

    private sealed class CrcWriter
    {
        private readonly Stream _stream;
        private uint _crc = 0xFFFFFFFFu;
        private readonly byte[] _buffer = new byte[1 << 20];
        private int _used;
        private long _nextSpaceProbe;
        private readonly Action<long> _checkSpace;

        private void WriteChecked(ReadOnlySpan<byte> data)
        {
            if (_stream.Position >= _nextSpaceProbe || data.Length > 4 * 1024 * 1024)
            {
                _checkSpace(Math.Max(data.Length, 4 * 1024 * 1024));
                _nextSpaceProbe = _stream.Position + 4 * 1024 * 1024;
            }
            _stream.Write(data);
        }

        private void Drain()
        {
            var data = _buffer.AsSpan(0,_used);
            _crc = UpdateCrc(_crc,data);
            WriteChecked(data);
            _used=0;
        }


        public CrcWriter(Stream stream, Action<long> checkSpace)
        {
            _stream = stream;
            _checkSpace = checkSpace;
        }

        public uint Crc => ~UpdateCrc(_crc,_buffer.AsSpan(0,_used));

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.Length>_buffer.Length-_used) Drain();
            if (data.Length>_buffer.Length)
            {
                _crc=UpdateCrc(_crc,data);
                WriteChecked(data);
                return;
            }
            data.CopyTo(_buffer.AsSpan(_used));
            _used+=data.Length;
        }

        public void WriteInt32(int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            Write(buffer);
        }

        public void WriteUInt32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            Write(buffer);
        }

        public void WriteInt64(long value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            Write(buffer);
        }

        public void WriteChar(char value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
            Write(buffer);
        }

        public void WriteString(string value)
        {
            // UTF-8 needs at most three bytes per UTF-16 code unit.
            int available = _buffer.Length - _used;
            if (available >= 4 && value.Length <= (available - 4) / 3)
            {
                var target = _buffer.AsSpan(_used);
                int written = Encoding.UTF8.GetBytes(value, target[4..]);
                BinaryPrimitives.WriteInt32LittleEndian(target, written);
                _used += 4 + written;
                return;
            }
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt32(byteCount);
            if (byteCount == 0)
            {
                return;
            }

            if (byteCount > _buffer.Length) { Write(Encoding.UTF8.GetBytes(value)); return; }
            if (byteCount > _buffer.Length-_used) Drain();
            _used += Encoding.UTF8.GetBytes(value,_buffer.AsSpan(_used));
        }

        public void Flush() { Drain(); _stream.Flush(); }
    }

    // Preserve the standard IEEE CRC while processing eight bytes per iteration.
    private static readonly uint[] Slices = MakeSlices();
    private static uint[] MakeSlices()
    {
        var table = new uint[2048];
        for (uint i=0; i<256;i++)
        {
            uint n=i;
            for(int slice=0;slice<8;slice++)
            {
                for(int bit=0;bit<8;bit++) n=(n&1)==0 ? n>>1 : (n>>1)^0xedb88320u;
                table[256*slice+i]=n;
            }
        }
        return table;
    }

    internal static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        if (!Pclmulqdq.IsSupported || !Sse2.IsSupported || data.Length < 256)
            return UpdateScalar(crc, data);

        // IEEE reflected polynomial: shift a unit seed by 64/56 or 16/8 bytes.
        var stride = Vector128.Create(0x8f352d95UL, 0x1d9513d7UL);
        var step = Vector128.Create(0xae689191UL, 0xccaa009eUL);
        var blocks = MemoryMarshal.Cast<byte, Vector128<ulong>>(data);
        var a = blocks[0] ^ Vector128.CreateScalar((ulong)crc);
        var b = blocks[1];
        var c = blocks[2];
        var d = blocks[3];
        int i = 4;
        for (; i <= blocks.Length - 4; i += 4)
        {
            a = Fold(a, stride) ^ blocks[i];
            b = Fold(b, stride) ^ blocks[i + 1];
            c = Fold(c, stride) ^ blocks[i + 2];
            d = Fold(d, stride) ^ blocks[i + 3];
        }
        a = Fold(a, step) ^ b;
        a = Fold(a, step) ^ c;
        a = Fold(a, step) ^ d;
        for (; i < blocks.Length; i++)
            a = Fold(a, step) ^ blocks[i];

        Span<byte> tail = stackalloc byte[16];
        MemoryMarshal.Write(tail, in a);
        return UpdateScalar(UpdateScalar(0, tail), data[(i * 16)..]);

        static Vector128<ulong> Fold(Vector128<ulong> value, Vector128<ulong> factors) =>
            Pclmulqdq.CarrylessMultiply(value, factors, 0x00) ^
            Pclmulqdq.CarrylessMultiply(value, factors, 0x11);
    }

    private static uint UpdateScalar(uint crc, ReadOnlySpan<byte> data)
    {
        var t=Slices;
        int i=0;
        for(;i<=data.Length-8;i+=8)
        {
            uint x=crc^BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            crc=t[1792+(byte)x]^t[1536+(byte)(x>>8)]^t[1280+(byte)(x>>16)]^t[1024+(x>>24)]^
                t[768+data[i+4]]^t[512+data[i+5]]^t[256+data[i+6]]^t[data[i+7]];
        }
        for(;i<data.Length;i++) crc=t[(byte)(crc^data[i])]^(crc>>8);
        return crc;
    }

    private sealed class CrcReader(Stream stream)
    {
        private readonly byte[] _block = new byte[1<<20];
        private uint _crc = uint.MaxValue;
        private int _start,_end;
        private long _remaining = stream.Length-4;
        public uint Crc => ~_crc;

        public bool Finished => _start==_end && stream.Position==stream.Length;
        public ReadOnlySpan<byte> Take(int size)
        {
            if (size<0 || size>_block.Length) throw new InvalidDataException();
            if (_end-_start<size)
            {
                _block.AsSpan(_start,_end-_start).CopyTo(_block);
                _end-=_start;
                _start=0;
                while (_end<size)
                {
                    int read=stream.Read(_block.AsSpan(_end));
                    if (read==0) throw new EndOfStreamException();
                    int body=(int)Math.Min(read,Math.Max(0,_remaining));
                    _crc=UpdateCrc(_crc,_block.AsSpan(_end,body));
                    _remaining-=body;
                    _end+=read;
                }
            }
            var span=_block.AsSpan(_start,size);
            _start+=size;
            return span;
        }

        public void ReadExactly(Span<byte> buffer,int offset,int count) =>
            Take(count).CopyTo(buffer[offset..]);

        public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public char ReadChar() => (char)BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public string ReadString() => Encoding.UTF8.GetString(Take(ReadInt32()));

        public void ReadNodes(Span<FileNode> nodes, int size)
        {
            while (!nodes.IsEmpty)
            {
                int count = Math.Min(4096, nodes.Length);
                var batch = Take(count * size);
                foreach (ref var node in nodes[..count])
                {
                    var record = batch[..size];
                    node.Frn = BinaryPrimitives.ReadInt64LittleEndian(record);
                    node.ParentFrn = BinaryPrimitives.ReadInt64LittleEndian(record[8..]);
                    node.Created = BinaryPrimitives.ReadInt64LittleEndian(record[16..]);
                    node.Modified = BinaryPrimitives.ReadInt64LittleEndian(record[24..]);
                    node.Size = BinaryPrimitives.ReadInt64LittleEndian(record[32..]);
                    node.DirId = BinaryPrimitives.ReadInt32LittleEndian(record[40..]);
                    node.VolumeIndex = record[44];
                    node.Flags = (NodeFlags)record[45];
                    node.Flags2 = size == NodeRecordWithAttrs ? (NodeFlags2)record[46] : NodeFlags2.None;
                    batch = batch[size..];
                }
                nodes = nodes[count..];
            }
        }

        public List<string> ReadNames(int count, string?[]? shared)
        {
            // Slots reference the names already decoded. Compare text, not hashes, before sharing.
            var names = new List<string>(count);
            var slots = new int[checked(count + count / 2 + 1)];
            Span<char> buffer = stackalloc char[256];
            for (int i = 0; i < count; i++)
            {
                var utf8 = Take(ReadInt32());
                string? large = utf8.Length > buffer.Length ? Encoding.UTF8.GetString(utf8) : null;
                ReadOnlySpan<char> text = large is null
                    ? buffer[..Encoding.UTF8.GetChars(utf8, buffer)] : large.AsSpan();
                uint hash = (uint)string.GetHashCode(text, StringComparison.Ordinal);
                int slot = (int)(((ulong)hash * (uint)slots.Length) >> 32);
                while (slots[slot] != 0 && !text.SequenceEqual(names[slots[slot] - 1]))
                {
                    if (++slot == slots.Length) slot = 0;
                }
                if (slots[slot] != 0)
                {
                    names.Add(names[slots[slot] - 1]);
                    continue;
                }

                // Keep only a bounded set of candidates across volumes, never across loads.
                if (shared is not null)
                {
                    ref string? cached = ref shared[hash % (uint)shared.Length];
                    if (cached is null || !text.SequenceEqual(cached)) cached = large ?? new string(text);
                    names.Add(cached);
                }
                else names.Add(large ?? new string(text));
                slots[slot] = names.Count;
            }
            return names;
        }
    }
}
