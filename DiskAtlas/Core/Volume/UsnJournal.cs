using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using DiskAtlas.Native;
using System.Runtime.InteropServices;

namespace DiskAtlas.Core.Volume;

/// <summary>One USN record from FSCTL_ENUM_USN_DATA or FSCTL_READ_USN_JOURNAL.</summary>
public readonly struct UsnRecord
{
    public readonly long Frn;
    public readonly long ParentFrn;
    public readonly long Usn;
    public readonly long Timestamp;
    public readonly uint Reason;

    /// <summary>FileAttributes at offset +52; a 32-bit read is required or high bits (cloud/EFS) are lost.</summary>
    public readonly uint Attributes;
    public readonly string Name;
    public readonly int RecordLength;

    public UsnRecord(long frn, long parentFrn, long usn, long timestamp, uint reason, uint attributes, string name, int recordLength)
    {
        Frn = frn;
        ParentFrn = parentFrn;
        Usn = usn;
        Timestamp = timestamp;
        Reason = reason;
        Attributes = attributes;
        Name = name;
        RecordLength = recordLength;
    }

    public bool IsDirectory => (Attributes & Native.Win32.FILE_ATTRIBUTE_DIRECTORY) != 0;
}

/// <summary>NTFS USN journal access; the volume handle needs administrator rights.</summary>
public sealed class UsnJournal : IDisposable
{
    private readonly SafeFileHandle? _handle;

    private UsnJournal(SafeFileHandle? handle)
    {
        _handle = handle;
    }

    public bool IsOpen => _handle is not null && !_handle.IsInvalid;

    public SafeFileHandle? Handle => _handle;

    public uint LastError { get; private set; }

    public string LastErrorMessage { get; private set; } = string.Empty;

    public static UsnJournal TryOpen(string root, bool writeAccess)
    {
        uint extra = writeAccess ? Native.Win32.GENERIC_WRITE : 0u;
        var handle = Native.Win32.OpenVolumeHandle(root, extra, out var error);
        var journal = new UsnJournal(handle);
        if (handle is null)
        {
            journal.LastError = error;
            journal.LastErrorMessage = Native.Win32.Message(error);
        }
        return journal;
    }

    public bool Query(out UsnJournalData data, out uint error)
    {
        data = default;
        error = 0;
        if (!IsOpen)
        {
            error = uint.MaxValue;
            return false;
        }

        // USN_JOURNAL_DATA_V0 is 72 bytes; a 64-byte buffer can make the driver return 1784.
        var output = new byte[88];
        if (!IoControl(Native.Win32.FSCTL_QUERY_USN_JOURNAL, ReadOnlySpan<byte>.Empty, output, out var returned))
        {
            error = Native.Win32.LastError;
            return false;
        }
        if (returned < 48)
        {
            error = Native.Win32.ERROR_INVALID_PARAMETER;
            return false;
        }
        var span = output.AsSpan();
        data = new UsnJournalData
        {
            UsnJournalId = BinaryPrimitives.ReadUInt64LittleEndian(span[..8]),
            FirstUsn = BinaryPrimitives.ReadInt64LittleEndian(span[8..16]),
            NextUsn = BinaryPrimitives.ReadInt64LittleEndian(span[16..24]),
            LowestValidUsn = BinaryPrimitives.ReadInt64LittleEndian(span[24..32]),
            MaxUsn = BinaryPrimitives.ReadUInt64LittleEndian(span[32..40]),
            MaximumByteCount = BinaryPrimitives.ReadUInt64LittleEndian(span[40..48]),
        };
        if (returned >= 56) data.DeltaEntryCount = BinaryPrimitives.ReadUInt64LittleEndian(span[48..56]);
        if (returned >= 64) data.DeltaVolumeSize = BinaryPrimitives.ReadUInt64LittleEndian(span[56..64]);
        if (returned >= 68) data.JournalState = BinaryPrimitives.ReadUInt32LittleEndian(span[64..68]);
        return true;
    }

    public bool Create(long maximumSize, long allocationDelta, out uint error)
    {
        error = 0;
        if (!IsOpen)
        {
            error = uint.MaxValue;
            return false;
        }

        Span<byte> input = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(input, maximumSize);
        BinaryPrimitives.WriteInt64LittleEndian(input[8..], allocationDelta);
        if (!IoControl(Native.Win32.FSCTL_CREATE_USN_JOURNAL, input, Array.Empty<byte>(), out _))
        {
            error = Native.Win32.LastError;
            return false;
        }
        return true;
    }

    /// <summary>READ_USN_JOURNAL_DATA_V0 input (40 bytes): StartUsn@0, ReasonMask@8, ReturnOnlyOnClose@12, Timeout@16, BytesToWaitFor@24, UsnJournalID@32; not the USN_JOURNAL_DATA_V0 order (87/1784 on mix-up).</summary>
    public List<UsnRecord> ReadIncremental(long journalId, long startUsn, byte[] buffer, out long nextUsn)
    {
        nextUsn = startUsn;
        var result = new List<UsnRecord>();
        LastError = 0;
        LastErrorMessage = string.Empty;
        if (!IsOpen)
        {
            return result;
        }

        const int readDataSize = 40;
        Span<byte> input = stackalloc byte[readDataSize];
        WriteReadJournalInput(input, journalId, startUsn);

        if (!IoControl(Native.Win32.FSCTL_READ_USN_JOURNAL, input, buffer, out var returned))
        {
            LastError = Native.Win32.LastError;
            LastErrorMessage = Native.Win32.Message(LastError);
            return result;
        }

        if (returned >= 8)
        {
            nextUsn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0, 8));
            if (returned > 8)
            {
                ParseRecords(buffer.AsSpan(8, returned - 8), result);
            }
        }

        return result;
    }

    public List<UsnRecord> ReadIncremental(long journalId, long startUsn, byte[] buffer) => ReadIncremental(journalId, startUsn, buffer, out _);

    public const int ReadJournalInputSize = 40;

    // Documented field offsets, shared by the implementation and tests.
    internal const int OffStartUsn = 0;
    internal const int OffReasonMask = 8;
    internal const int OffReturnOnlyOnClose = 12;
    internal const int OffTimeout = 16;
    internal const int OffBytesToWaitFor = 24;
    internal const int OffUsnJournalId = 32;

    /// <summary>Fills the 40-byte input; a wrong layout only surfaces as a silent error 87.</summary>
    internal static void WriteReadJournalInput(Span<byte> input, long journalId, long startUsn)
    {
        if (input.Length < ReadJournalInputSize)
        {
            throw new ArgumentException(
                (L10n.IsEnglish ? $"FSCTL_READ_USN_JOURNAL needs at least {ReadJournalInputSize} input bytes; received {input.Length} (Windows returns 1784/87 for short input)." : $"FSCTL_READ_USN_JOURNAL 入参至少需要 {ReadJournalInputSize} 字节，实际 {input.Length} 字节（不足会返回 1784/87）"),
                nameof(input));
        }

        input[..ReadJournalInputSize].Clear();                                       // must be zeroed entirely; reserved bits cannot hold random values
        BinaryPrimitives.WriteInt64LittleEndian(input[OffStartUsn..], startUsn);      // StartUsn
        BinaryPrimitives.WriteUInt32LittleEndian(input[OffReasonMask..], 0xFFFFFFFFu); // ReasonMask: all reasons
        BinaryPrimitives.WriteUInt32LittleEndian(input[OffReturnOnlyOnClose..], 0u);   // ReturnOnlyOnClose
        BinaryPrimitives.WriteInt64LittleEndian(input[OffTimeout..], 0L);              // Timeout: no wait
        BinaryPrimitives.WriteInt64LittleEndian(input[OffBytesToWaitFor..], 0L);       // BytesToWaitFor: no wait
        BinaryPrimitives.WriteInt64LittleEndian(input[OffUsnJournalId..], journalId);  // UsnJournalID: last field
    }

    /// <summary>Full MFT enumeration via FSCTL_ENUM_USN_DATA; outputs the next FRN to resume from.</summary>
    public List<UsnRecord> EnumerateMft(long startFrn, long highUsn, byte[] buffer, out long nextFrn)
    {
        nextFrn = 0;
        var result = new List<UsnRecord>();
        if (!IsOpen)
        {
            return result;
        }

        Span<byte> input = stackalloc byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(input, startFrn);
        BinaryPrimitives.WriteInt64LittleEndian(input[8..], 0L);
        BinaryPrimitives.WriteInt64LittleEndian(input[16..], highUsn);

        if (!IoControl(Native.Win32.FSCTL_ENUM_USN_DATA, input, buffer, out var returned))
        {
            LastError = Native.Win32.LastError;
            LastErrorMessage = Native.Win32.Message(LastError);
            return result;
        }

        if (returned >= 8)
        {
            nextFrn = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(0, 8));
            if (returned > 8)
            {
                ParseRecords(buffer.AsSpan(8, returned - 8), result);
            }
        }

        return result;
    }

    public List<UsnRecord> EnumerateMft(long startFrn, long highUsn, byte[] buffer) => EnumerateMft(startFrn, highUsn, buffer, out _);

    public static void ParseRecords(ReadOnlySpan<byte> span, List<UsnRecord> outRecords)
    {
        int offset = 0;
        while (offset + 60 <= span.Length)
        {
            int recordLength = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
            if (recordLength < 60 || offset + recordLength > span.Length)
            {
                break;
            }

            long frn = BinaryPrimitives.ReadInt64LittleEndian(span[(offset + 8)..]);
            long parentFrn = BinaryPrimitives.ReadInt64LittleEndian(span[(offset + 16)..]);
            long usn = BinaryPrimitives.ReadInt64LittleEndian(span[(offset + 24)..]);
            long timestamp = BinaryPrimitives.ReadInt64LittleEndian(span[(offset + 32)..]);
            uint reason = BinaryPrimitives.ReadUInt32LittleEndian(span[(offset + 40)..]);
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(span[(offset + 52)..]);
            // FileNameLength/FileNameOffset are 16-bit fields at 0x38/0x3A; 32-bit reads overrun the last record.
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[(offset + 56)..]);
            int nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[(offset + 58)..]);

            // nameOffset is relative to this record, not the buffer: check nameOffset + nameLength <= recordLength.
            if (nameOffset > 0 && nameLength > 0 && nameOffset + nameLength <= recordLength)
            {
                string name = System.Text.Encoding.Unicode.GetString(
                    span.Slice(offset + nameOffset, nameLength));
                outRecords.Add(new UsnRecord(frn, parentFrn, usn, timestamp, reason, attributes, name, recordLength));
            }

            offset += recordLength;
        }
    }

    private bool IoControl(uint controlCode, ReadOnlySpan<byte> input, byte[] output, out int bytesReturned)
    {
        bytesReturned = 0;
        if (!IsOpen)
        {
            return false;
        }

        var inHandle = GCHandle.Alloc(input.Length == 0 ? Array.Empty<byte>() : input.ToArray(), GCHandleType.Pinned);
        var outHandle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            bool ok = Native.Win32.DeviceIoControl(
                _handle!,
                controlCode,
                inHandle.AddrOfPinnedObject(),
                (uint)input.Length,
                outHandle.AddrOfPinnedObject(),
                (uint)output.Length,
                out var returned,
                IntPtr.Zero);
            bytesReturned = (int)returned;
            return ok;
        }
        finally
        {
            inHandle.Free();
            outHandle.Free();
        }
    }

    public void Dispose()
    {
        _handle?.Dispose();
    }
}
