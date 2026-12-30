using System.Buffers.Binary;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

// Issue values are persisted in the local OCR ledger.
internal enum QueuedOcrIssue { None = 0, Invalid = 1, Metadata = 2, SizeLimit = 3, Retry = 4, Worker = 5, Engine = 6 }

internal readonly record struct QueuedOcrResult(string? Text, QueuedOcrIssue Issue, long SourceLength = -1, long SourceTicks = 0);

internal sealed class OcrEngineUnavailableException() : Exception(L10n.T(
    "Windows OCR 引擎不可用，未完成的识别任务已保留。", "Windows OCR is unavailable. Unfinished work is preserved."));

internal sealed class OcrScratchFailureException(Exception cause)
    : IOException("An OCR scratch write failed; unfinished tasks have been preserved.", cause);

internal sealed class OcrWorkerUnavailableException() : Exception(L10n.T(
    "Windows OCR 连续无响应，未完成的识别任务已保留。", "Windows OCR repeatedly failed to respond. Unfinished work is preserved."));

public static partial class ContentFormats
{
    private sealed class OcrDiagnostics
    {
        internal QueuedOcrIssue Issue;
        internal void Record(QueuedOcrIssue issue) { if (issue > Issue) Issue = issue; }
    }

    private static readonly AsyncLocal<OcrDiagnostics?> QueuedDiagnostics = new();
    private static void RecordOcr(QueuedOcrIssue issue) => QueuedDiagnostics.Value?.Record(issue);

    // Operational failures such as disk full, quota, or an unreadable device are not bad files.
    private static bool IsRetryableSource(Exception ex) =>
        ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException ||
        ex is IOException and not IndexMemoryPressureException and not OcrScratchFailureException &&
        (uint)(ex.HResult & 0xffff) is 5 or 21 or 32 or 33 or 53 or 55 or 59 or 64 or 67 or 121 or 995 or 1167 or 1231 or 1232;

    private static FileInfo OcrSource(string path)
    {
        var info = new FileInfo(path);
        var attributes = File.GetAttributes(path);
        // Refuse stale placeholders without triggering their provider.
        const FileAttributes recallOnOpen = (FileAttributes)0x00040000;
        const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;
        if ((attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint | recallOnOpen | recallOnDataAccess)) != 0)
            throw new UnauthorizedAccessException("OCR source is offline or a reparse point.");
        return info;
    }

    internal static QueuedOcrResult RecheckOcrSource(string path, QueuedOcrResult result)
    {
        if (result.SourceTicks == 0) return result;
        try
        {
            var info = OcrSource(path);
            if (info.Length == result.SourceLength && info.LastWriteTimeUtc.Ticks == result.SourceTicks) return result;
        }
        catch (Exception ex) when (IsRetryableSource(ex)) { }
        return new(null, QueuedOcrIssue.Retry);
    }

    internal static bool IsAppleDoubleMetadata(Stream input)
    {
        Span<byte> h = stackalloc byte[26];
        long length = input.Length;
        if (input.ReadAtLeast(h, h.Length, false) != h.Length ||
            BinaryPrimitives.ReadUInt32BigEndian(h) != 0x00051607 ||
            BinaryPrimitives.ReadUInt32BigEndian(h[4..]) != 0x00020000)
            return false;
        int entries = BinaryPrimitives.ReadUInt16BigEndian(h[24..]);
        long endOfTable = h.Length + 12L * entries;
        if (entries is < 1 or > 32 || endOfTable > length) return false;
        Span<byte> entry = stackalloc byte[12];
        Span<uint> identifiers = stackalloc uint[32];
        bool hasMetadata = false;
        for (int i = 0; i < entries; i++)
        {
            if (input.ReadAtLeast(entry, entry.Length, false) != entry.Length) return false;
            uint id = BinaryPrimitives.ReadUInt32BigEndian(entry);
            long offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            long count = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (id < 2 || identifiers[..i].Contains(id) || offset < endOfTable || offset + count > length) return false;
            identifiers[i] = id;
            hasMetadata |= id is 2 or 9;
        }
        return hasMetadata;
    }
}
