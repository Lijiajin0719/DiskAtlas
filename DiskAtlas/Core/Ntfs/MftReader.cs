using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace DiskAtlas.Core.Ntfs;

/// <summary>Volume geometry from the boot sector plus $MFT's own $DATA mapping pairs.</summary>
public sealed class NtfsGeometry
{
    public long BytesPerSector { get; init; }
    public long ClusterSize { get; init; }
    public long MftStartByte { get; init; }
    public int MftRecordSize { get; init; }
    public long MftRecordCount { get; set; }
}

public struct MftRecord
{
    public long Frn;
    public long ParentFrn;
    public bool InUse;
    public bool IsDirectory;
    public long Created;
    public long Modified;
    public long Accessed;
    public long? DataSize;
    public string? PrimaryName;
    public string[]? AliasNames;
    /// <summary>FileAttributes from $STANDARD_INFORMATION; a full 32-bit DWORD on disk.</summary>
    public uint DosAttributes;
    public bool NeedsFullStat;

    public void Reset()
    {
        Frn = 0;
        ParentFrn = 0;
        InUse = false;
        IsDirectory = false;
        Created = 0;
        Modified = 0;
        Accessed = 0;
        DataSize = null;
        PrimaryName = null;
        AliasNames = null;
        DosAttributes = 0;
        NeedsFullStat = false;
    }
}

public delegate void MftRecordVisitor(ref MftRecord record);

/// <summary>One contiguous run of $MFT data; Lcn &lt; 0 marks a sparse gap.</summary>
internal readonly struct MftRun
{
    public readonly long Lcn;
    public readonly long Clusters;

    public MftRun(long lcn, long clusters)
    {
        Lcn = lcn;
        Clusters = clusters;
    }
}

/// <summary>
/// Raw $MFT reader. $MFT's own $DATA is often fragmented, so runs from its mapping pairs
/// are resolved to physical offsets instead of reading linearly from the boot-sector LCN.
/// </summary>
public sealed class NtfsReader
{
    public const int MaxRecords = 8_000_000;
    public const int RecordHeaderSize = 60;
    private const uint MagicFile = 0x454C4946u; // "FILE"
    private const int SectorSize = 512;

    private readonly SafeFileHandle _handle;
    private readonly NtfsGeometry _geo;
    private readonly MftRun[] _runs;
    private readonly long[] _runRecordCount;

    private NtfsReader(SafeFileHandle handle, NtfsGeometry geo, MftRun[] runs)
    {
        _handle = handle;
        _geo = geo;
        _runs = runs;

        long recordsPerCluster = Math.Max(1, geo.ClusterSize / geo.MftRecordSize);
        _runRecordCount = new long[runs.Length];
        for (int i = 0; i < runs.Length; i++)
        {
            _runRecordCount[i] = runs[i].Clusters * recordsPerCluster;
        }
    }

    public NtfsGeometry Geometry => _geo;

    public long RecordCount => _geo.MftRecordCount;

    public int RunCount => _runs.Length;

    /// <summary>Opens the volume and resolves the $MFT layout; null on failure.</summary>
    public static NtfsReader? TryCreate(SafeFileHandle handle)
    {
        if (handle is null || handle.IsInvalid)
        {
            return null;
        }

        var geo = ReadGeometry(handle);
        if (geo is null)
        {
            return null;
        }

        // Sanity-check the record size; guards against misread boot-sector fields.
        geo = ResolveRecordSize(handle, geo);

        var runs = ProbeRuns(handle, geo);
        if (runs is null || runs.Length == 0)
        {
            return null;
        }

        long mftLength = ProbeMftLength(handle, geo);
        if (mftLength <= 0)
        {
            mftLength = runs.Sum(r => r.Clusters) * geo.ClusterSize;
        }

        long recordCount = mftLength / geo.MftRecordSize;
        if (recordCount <= 0)
        {
            recordCount = runs.Sum(r => r.Clusters) * (geo.ClusterSize / geo.MftRecordSize);
        }

        geo.MftRecordCount = Math.Max(0, recordCount);

        return new NtfsReader(handle, geo, runs);
    }

    public static NtfsGeometry? ReadGeometry(SafeFileHandle handle)
    {
        var sector = new byte[512];
        if (!ReadAt(handle, 0, sector, out var read) || read < 512)
        {
            return null;
        }

        var span = sector.AsSpan();
        ushort bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0B..]);
        sbyte sectorsPerCluster = (sbyte)span[0x0D];
        if (bytesPerSector == 0 || sectorsPerCluster == 0)
        {
            return null;
        }

        long clusterSize = bytesPerSector * sectorsPerCluster;
        long mftLcn = BinaryPrimitives.ReadInt64LittleEndian(span[0x30..]);
        // clusters-per-record lives at 0x40; 0x38 is the $MFTMirr LCN low byte, and reading it
        // yields a doubled record size that covers only 1/8 of the MFT and breaks path resolution.
        sbyte clustersPerRecord = (sbyte)span[0x40];
        int recordSize = clustersPerRecord >= 0
            ? clustersPerRecord * (int)clusterSize
            : 1 << (-clustersPerRecord);

        if (mftLcn <= 0 || recordSize < 256 || recordSize > 16384)
        {
            return null;
        }

        return new NtfsGeometry
        {
            BytesPerSector = bytesPerSector,
            ClusterSize = clusterSize,
            MftStartByte = mftLcn * clusterSize,
            MftRecordSize = recordSize,
            MftRecordCount = 0,
        };
    }

    /// <summary>
    /// Validates the record size against "FILE" signatures: a smaller candidate carrying one means
    /// the boot value was too large; no signature at the boot value means scan upward.
    /// </summary>
    private static NtfsGeometry ResolveRecordSize(SafeFileHandle handle, NtfsGeometry geo)
    {
        int[] candidates = { 256, 512, 1024, 2048, 4096, 8192, 16384 };
        int resolved = 0;

        // 1) Boot value too large: take the smallest candidate carrying a signature.
        foreach (var candidate in candidates)
        {
            if (candidate > geo.MftRecordSize)
            {
                break;
            }

            if (HasFileSignatureAt(handle, geo.MftStartByte + candidate))
            {
                resolved = candidate;
                break;
            }
        }

        // 2) No signature at the boot value: scan upward.
        if (resolved == 0)
        {
            foreach (var candidate in candidates)
            {
                if (candidate < geo.MftRecordSize)
                {
                    continue;
                }

                if (HasFileSignatureAt(handle, geo.MftStartByte + candidate))
                {
                    resolved = candidate;
                    break;
                }
            }
        }

        if (resolved == 0 || resolved == geo.MftRecordSize)
        {
            return geo;
        }

        return new NtfsGeometry
        {
            BytesPerSector = geo.BytesPerSector,
            ClusterSize = geo.ClusterSize,
            MftStartByte = geo.MftStartByte,
            MftRecordSize = resolved,
            MftRecordCount = 0,
        };
    }

    private static bool HasFileSignatureAt(SafeFileHandle handle, long offset)
    {
        var probe = new byte[4];
        return ReadAt(handle, offset, probe, out var read) && read >= 4 &&
               BinaryPrimitives.ReadUInt32LittleEndian(probe) == MagicFile;
    }

    /// <summary>Parses run lists from record 0; a resident $DATA (tiny volumes) falls back to a single run.</summary>
    private static MftRun[]? ProbeRuns(SafeFileHandle handle, NtfsGeometry geo)
    {
        int recordSize = geo.MftRecordSize;
        var buffer = new byte[Math.Max(recordSize, 4096)];
        if (!ReadAt(handle, geo.MftStartByte, buffer, out var read) || read < recordSize)
        {
            return null;
        }

        var span = buffer.AsSpan(0, recordSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(span) != MagicFile)
        {
            return null;
        }

        ApplyFixup(span, buffer, recordSize);

        ushort firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(span[0x14..]);
        int position = firstAttr;
        while (position + 16 <= recordSize)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(position, 4));
            if (type == 0xFFFFFFFF)
            {
                break;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(position + 4, 4));
            if (length < 24 || position + length > recordSize)
            {
                break;
            }

            if (type == 0x80)
            {
                byte nonResident = span[position + 8];
                if (nonResident == 0)
                {
                    long clusters = Math.Max(1, recordSize / geo.ClusterSize);
                    return new[] { new MftRun(geo.MftStartByte / geo.ClusterSize, clusters) };
                }

                int pairsOffset = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(position + 0x20, 2));
                int start = position + pairsOffset;
                int end = position + length;
                if (start < position + 0x40 || start >= end)
                {
                    return null;
                }

                return ParseRunList(span.Slice(start, end - start));
            }

            position += length;
        }

        return null;
    }

    internal static MftRun[]? ParseRunList(ReadOnlySpan<byte> pairs)
    {
        var runs = new List<MftRun>(16);
        int pos = 0;
        long lcn = 0;

        while (pos < pairs.Length)
        {
            byte header = pairs[pos++];
            if (header == 0)
            {
                break;
            }

            int lengthSize = header & 0x0F;
            int offsetSize = (header >> 4) & 0x0F;
            if (lengthSize == 0 || lengthSize > 8 || offsetSize > 8)
            {
                break;
            }

            if (pos + lengthSize + offsetSize > pairs.Length)
            {
                break;
            }

            long length = 0;
            for (int i = 0; i < lengthSize; i++)
            {
                length |= (long)pairs[pos + i] << (8 * i);
            }
            pos += lengthSize;

            if (offsetSize == 0)
            {
                runs.Add(new MftRun(-1, length));
                continue;
            }

            long delta = 0;
            for (int i = 0; i < offsetSize; i++)
            {
                delta |= (long)pairs[pos + i] << (8 * i);
            }
            pos += offsetSize;

            int bits = offsetSize * 8;
            long sign = 1L << (bits - 1);
            if ((delta & sign) != 0)
            {
                delta -= 1L << bits;
            }

            lcn += delta;
            if (length > 0)
            {
                runs.Add(new MftRun(lcn, length));
            }
        }

        return runs.Count == 0 ? null : runs.ToArray();
    }

    /// <summary>Reads record 0 and returns $MFT's own byte length, used for the record count.</summary>
    public static long ProbeMftLength(SafeFileHandle handle, NtfsGeometry geo)
    {
        var buffer = new byte[geo.MftRecordSize + 8];
        if (!ReadAt(handle, geo.MftStartByte, buffer, out var read) || read < geo.MftRecordSize)
        {
            return 0;
        }

        var span = buffer.AsSpan(0, geo.MftRecordSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(span) != MagicFile)
        {
            return 0;
        }

        ApplyFixup(span, buffer, geo.MftRecordSize);

        ushort firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(span[0x14..]);
        int position = firstAttr;
        while (position + 16 <= geo.MftRecordSize)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(position, 4));
            if (type == 0xFFFFFFFF)
            {
                break;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(position + 4, 4));
            if (length < 24 || position + length > geo.MftRecordSize)
            {
                break;
            }

            if (type == 0x80)
            {
                if (span[position + 8] != 0)
                {
                    return position + 0x38 <= geo.MftRecordSize
                        ? BinaryPrimitives.ReadInt64LittleEndian(span.Slice(position + 0x30, 8))
                        : 0;
                }

                return BinaryPrimitives.ReadInt32LittleEndian(span.Slice(position + 16, 4));
            }

            position += length;
        }

        return 0;
    }

    /// <summary>Enumerates all $MFT records through the visitor; returns the number read.</summary>
    public long ReadRecords(
        MftRecordVisitor visitor,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<ScanWork>? work = null)
    {
        int recordSize = _geo.MftRecordSize;
        long total = _geo.MftRecordCount;
        long records = 0;
        if (total > MaxRecords) throw new IOException(L10n.T("MFT 超过直读容量，需要 USN 枚举。", "The MFT is too large for a direct read. Use USN enumeration."));
        if (_geo.ClusterSize < recordSize)
            return ReadSpanningRecords(visitor, progress, ct, work);
        int batch = Math.Clamp((2*1024*1024)/recordSize,1,8192);
        var buffers = new[] { new byte[batch*recordSize], new byte[batch*recordSize] };
        int slot=0;
        var scratch = new byte[recordSize];
        double lastReport=-1;
        Task parse=Task.CompletedTask;
        try
        {
            for (int runIndex=0; runIndex<_runs.Length && records<total; runIndex++)
            {
                var run=_runs[runIndex];
                if (run.Lcn<0 || run.Clusters<=0)
                {
                    records+=_runRecordCount[runIndex];
                    continue;
                }
                long count=_runRecordCount[runIndex];
                for(long offset=0;offset<count && records<total;)
                {
                    ct.ThrowIfCancellationRequested();
                    int take=(int)Math.Min(batch,Math.Min(total-records,count-offset));
                    long address=run.Lcn*_geo.ClusterSize+offset*recordSize;
                    var buffer=buffers[slot];
                    // Only one outstanding read per physical drive. The parser owns the other buffer.
                    if (!ReadAt(_handle,address,buffer,out uint read) || read < take*recordSize)
                        throw new IOException(L10n.T("MFT 读取不完整", "Incomplete MFT read."));
                    parse.GetAwaiter().GetResult();
                    long first=records;
                    parse=Task.Run(() =>
                    {
                        MftRecord record=default;
                        for(int i=0;i<take;i++)
                        {
                            if (TryParseRecord(buffer.AsSpan(i*recordSize,recordSize),first+i,ref record,scratch))
                                visitor(ref record);
                        }
                    },ct);
                    slot ^= 1;
                    records+=take;
                    offset+=take;
                    double pct=records*100d/total;
                    if(pct-lastReport>=0.5) { progress?.Report(pct); work?.Report(new ScanWork(records, total)); lastReport=pct; }
                }
            }
        }
        finally { parse.GetAwaiter().GetResult(); }
        ct.ThrowIfCancellationRequested();
        if(records<total) throw new IOException(L10n.T("MFT 片段不完整", "Incomplete MFT fragment."));
        progress?.Report(100);
        work?.Report(new ScanWork(total, total));
        return records;
    }

    // Small-cluster NTFS volumes can place the two halves of one FILE record
    // in different physical runs. Never round a partial record up to a cluster
    // or read beyond the current extent. The common aligned path stays pipelined.
    private long ReadSpanningRecords(MftRecordVisitor visitor, IProgress<double>? progress, CancellationToken ct, IProgress<ScanWork>? work = null)
    {
        ct.ThrowIfCancellationRequested();
        int size = _geo.MftRecordSize;
        long remaining = checked(_geo.MftRecordCount * size);
        var block = new byte[2 * 1024 * 1024];
        var record = new byte[size];
        var scratch = new byte[size];
        int filled = 0;
        long scanned = 0;
        double lastReport = -1;
        MftRecord parsed = default;

        foreach (var run in _runs)
        {
            if (remaining == 0) break;
            if (run.Clusters <= 0) throw new IOException(L10n.T("MFT 片段长度无效", "Invalid MFT fragment length."));
            long length = Math.Min(remaining, checked(run.Clusters * _geo.ClusterSize));
            for (long offset = 0; offset < length;)
            {
                ct.ThrowIfCancellationRequested();
                int take = (int)Math.Min(block.Length, length - offset);
                if (run.Lcn < 0)
                    Array.Clear(block, 0, take);
                else
                {
                    long address = checked(run.Lcn * _geo.ClusterSize + offset);
                    if (!Native.Win32.SetFilePointerEx(_handle, address, out _, 0) ||
                        !Native.Win32.ReadFile(_handle, block, (uint)take, out uint read, IntPtr.Zero) || read != take)
                        throw new IOException(L10n.T("MFT 读取不完整", "Incomplete MFT read."));
                }

                for (int pos = 0; pos < take;)
                {
                    int bytes = Math.Min(size - filled, take - pos);
                    block.AsSpan(pos, bytes).CopyTo(record.AsSpan(filled));
                    pos += bytes;
                    filled += bytes;
                    if (filled != size) continue;
                    ct.ThrowIfCancellationRequested();
                    if (TryParseRecord(record, scanned, ref parsed, scratch))
                        visitor(ref parsed);
                    scanned++;
                    filled = 0;
                }
                offset += take;
                remaining -= take;
                double pct = scanned * 100d / _geo.MftRecordCount;
                if (pct < 100 && pct - lastReport >= 0.5) { progress?.Report(pct); work?.Report(new ScanWork(scanned, _geo.MftRecordCount)); lastReport = pct; }
            }
        }
        ct.ThrowIfCancellationRequested();
        if (remaining != 0 || filled != 0) throw new IOException(L10n.T("MFT 片段不完整", "Incomplete MFT fragment."));
        progress?.Report(100);
        work?.Report(new ScanWork(_geo.MftRecordCount, _geo.MftRecordCount));
        return scanned;
    }


    /// <summary>Public wrapper over the record parser.</summary>
    public static bool TryReadRecord(ReadOnlySpan<byte> record, long index, ref MftRecord dest, byte[] scratch)
    {
        return TryParseRecord(record, index, ref dest, scratch);
    }

    private static bool TryParseRecord(ReadOnlySpan<byte> record, long index, ref MftRecord dest, byte[]? scratch = null)
    {
        dest.Reset();
        if (record.Length < RecordHeaderSize)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(record) != MagicFile)
        {
            return false;
        }

        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[0x04..]);
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[0x06..]);
        ushort sequence = BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]);
        ushort firstAttr = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(record[0x16..]);
        long baseRecord = BinaryPrimitives.ReadInt64LittleEndian(record[0x20..]);

        bool inUse = (flags & 0x0001) != 0;
        bool isDirectory = (flags & 0x0002) != 0;

        if (!inUse)
        {
            return false;
        }

        // Records 0-10 are NTFS metadata, root (5) included; none become nodes.
        if (index <= 10)
        {
            return false;
        }

        if (baseRecord != 0)
        {
            // Extension record: its attributes are listed by the base record, which already has the name.
            return false;
        }

        uint recordNumber = record.Length >= 0x30
            ? BinaryPrimitives.ReadUInt32LittleEndian(record[0x2C..])
            : 0;
        if (recordNumber == 0 || recordNumber >= 0xFFFFFF00u)
        {
            recordNumber = (uint)index;
        }

        // FileReferenceNumber = sequence (high 16) | record number (low 48), matching the USN FRN.
        dest.Frn = ((long)sequence << 48) | (recordNumber & 0x0000FFFFFFFFFFFFL);
        dest.InUse = true;
        dest.IsDirectory = isDirectory;

        byte[] work;
        if (scratch is not null && scratch.Length >= record.Length)
        {
            work = scratch;
        }
        else
        {
            work = new byte[record.Length];
        }

        record.CopyTo(work.AsSpan(0, record.Length));
        Span<byte> buf = work.AsSpan(0, record.Length);

        ApplyFixupInPlace(buf, usaOffset, usaCount);

        List<string>? aliases = null;
        bool hasData = false;
        long fileNameCreated = 0;
        long fileNameModified = 0;

        // The first $FILE_NAME attribute is often the 8.3 short name, so long names (namespace 0/1/3) win
        // and the short name is only a fallback.
        string? dosName = null;
        long dosParent = 0;

        int position = firstAttr;
        int limit = buf.Length;

        while (position + 8 <= limit)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(position, 4));
            if (type == 0xFFFFFFFF)
            {
                break;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(position + 4, 4));
            if (length < 24 || position + length > limit)
            {
                break;
            }

            byte nonResident = buf[position + 8];
            int valueOffsetField = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(position + 20, 2));
            int valueLengthField = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(position + 16, 4));

            if (type == 0x10 && nonResident == 0)
            {
                int valueStart = position + valueOffsetField;
                // FileAttributes at +32 is a DWORD; the bounds check reads 4 bytes so high bits survive.
                if (valueStart + 36 <= position + length)
                {
                    dest.Created = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart, 8));
                    dest.Modified = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart + 8, 8));
                    dest.Accessed = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart + 24, 8));
                    dest.DosAttributes = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(valueStart + 32, 4));
                }
            }
            else if (type == 0x30 && nonResident == 0)
            {
                int valueStart = position + valueOffsetField;
                int valueEnd = valueStart + valueLengthField;
                if (valueEnd > position + length)
                {
                    valueEnd = position + length;
                }

                if (valueStart + 66 <= valueEnd)
                {
                    long parent = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart, 8));
                    fileNameCreated = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart + 8, 8));
                    fileNameModified = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(valueStart + 16, 8));
                    int nameLen = buf[valueStart + 64];
                    byte nameSpace = buf[valueStart + 65];

                    if (nameLen > 0 && valueStart + 66 + nameLen * 2 <= valueEnd)
                    {
                        string name = System.Text.Encoding.Unicode.GetString(
                            buf.Slice(valueStart + 66, nameLen * 2));

                        if (!string.IsNullOrEmpty(name))
                        {
                            if (nameSpace == 2)
                            {
                                // DOS short name: fallback only, never the primary name
                                if (dosName is null)
                                {
                                    dosName = name;
                                    dosParent = parent;
                                }
                            }
                            else if (dest.PrimaryName is null)
                            {
                                dest.PrimaryName = name;
                                dest.ParentFrn = parent;
                            }
                            else if (!string.Equals(name, dest.PrimaryName, StringComparison.Ordinal))
                            {
                                aliases ??= new List<string>(2);
                                aliases.Add(name);
                            }
                        }
                    }
                }
            }
            else if (type == 0x80)
            {
                if (nonResident != 0)
                {
                    if (position + 0x38 <= limit)
                    {
                        dest.DataSize = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(position + 0x30, 8));
                    }
                }
                else
                {
                    dest.DataSize = valueLengthField;
                }
                hasData = true;
            }
            else if (type == 0x20 || type == 0x40)
            {
                dest.NeedsFullStat = true;
            }

            position += length;
        }

        if (string.IsNullOrEmpty(dest.PrimaryName))
        {
            // Only a DOS short name exists: use it so the file is still indexed.
            if (dosName is null)
            {
                return false;
            }

            dest.PrimaryName = dosName;
            dest.ParentFrn = dosParent;
        }

        if (dest.Created == 0)
        {
            dest.Created = fileNameCreated;
        }
        if (dest.Modified == 0)
        {
            dest.Modified = fileNameModified;
        }
        if (!hasData)
        {
            dest.DataSize = null;
        }
        if (aliases is { Count: > 0 })
        {
            dest.AliasNames = aliases.ToArray();
        }

        return true;
    }

    /// <summary>Applies the NTFS update sequence array, restoring each sector's last two bytes.</summary>
    private static void ApplyFixupInPlace(Span<byte> buf, ushort usaOffset, ushort usaCount)
    {
        // The USA usually sits at 0x30, below the 60-byte header; 42 is the lowest valid offset.
        if (usaCount <= 1 || usaOffset < 42)
        {
            return;
        }

        if (usaOffset + usaCount * 2 > buf.Length)
        {
            return;
        }

        for (int i = 1; i < usaCount; i++)
        {
            int sectorEnd = i * SectorSize - 2;
            if (sectorEnd < 0 || sectorEnd + 2 > buf.Length)
            {
                break;
            }

            ushort fixup = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(usaOffset + i * 2, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(sectorEnd), fixup);
        }
    }

    private static void ApplyFixup(ReadOnlySpan<byte> src, byte[] buffer, int length)
    {
        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(src[0x04..]);
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(src[0x06..]);
        ApplyFixupInPlace(buffer.AsSpan(0, length), usaOffset, usaCount);
    }

    private static bool ReadAt(SafeFileHandle handle, long position, byte[] buffer, out uint read)
    {
        read = 0;
        if (!Native.Win32.SetFilePointerEx(handle, position, out _, 0))
        {
            return false;
        }
        return Native.Win32.ReadFile(handle, buffer, (uint)buffer.Length, out read, IntPtr.Zero);
    }
}
