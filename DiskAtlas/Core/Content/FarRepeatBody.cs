using System.Buffers;
using System.IO.Compression;
using System.Text;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Content;

internal struct FarRepeatBody
{
    private const int MiB = 1 << 20;
    private const int FirstProbe = 192 * 1024;
    private static int _busy;
    private readonly string? _text;
    private readonly StringBuilder? _builder;
    private readonly int _length, _bytes;
    private bool _probed;
    internal int Witness;

    internal FarRepeatBody(string? text, StringBuilder? builder, int length, int bytes)
    {
        _text = text; _builder = builder; _length = length; _bytes = bytes;
        Witness = bytes is >= 4 * MiB and <= 8 * MiB && length >= MiB ? FirstProbe : int.MaxValue;
    }

    internal byte[]? Check(int emitted, int consumed)
    {
        if (consumed > _length / 2) { Witness = int.MaxValue; return null; }
        if (!_probed)
        {
            _probed = true;
            Witness = int.MaxValue;
            if (Volatile.Read(ref _busy) != 0 || IndexMemoryPressure.Read().Free < 2_700L * MiB) return null;
            int period = GuessPeriod();
            if (period == 0) return null;
            Witness = Math.Clamp((int)((long)_bytes * period / _length) + 128 * 1024,
                FirstProbe, _bytes * 3 / 8);
            if (emitted < Witness) return null;
        }
        Witness = int.MaxValue;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return null;
        try
        {
            // Fit within bytes the old writer has already emitted; a miss keeps its original stream.
            return TryPack(Math.Min(3 * MiB, emitted - emitted / 16));
        }
        catch (OutOfMemoryException) { return null; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private readonly void Copy(int index, Span<char> dst)
    {
        if (_text != null) _text.AsSpan(index, dst.Length).CopyTo(dst);
        else _builder!.CopyTo(index, dst, dst.Length);
    }

    private readonly int Find(ReadOnlySpan<char> needle, int start, int end)
    {
        if (_text != null)
        {
            int hit = _text.AsSpan(start, end - start).IndexOf(needle);
            return hit < 0 ? -1 : start + hit;
        }
        Span<char> edge = stackalloc char[96];
        int pos = 0, carry = 0;
        foreach (var chunk in _builder!.GetChunks())
        {
            int lower = Math.Max(start, pos), upper = Math.Min(end, pos + chunk.Length);
            if (upper > lower)
            {
                var part = chunk.Span[(lower - pos)..(upper - pos)];
                int head = Math.Min(needle.Length - 1, part.Length);
                part[..head].CopyTo(edge[carry..]);
                int hit = edge[..(carry + head)].IndexOf(needle);
                if (hit >= 0) return lower - carry + hit;
                hit = part.IndexOf(needle);
                if (hit >= 0) return lower + hit;
                int next = Math.Min(needle.Length - 1, carry + part.Length);
                if (part.Length >= next) part[^next..].CopyTo(edge);
                else edge.Slice(carry + head - next, next).CopyTo(edge);
                carry = next;
            }
            pos += chunk.Length;
            if (pos >= end) break;
        }
        return -1;
    }

    private readonly int GuessPeriod()
    {
        const int anchor = 16384;
        int start = anchor + 512 * 1024, end = anchor + _length / 3;
        if (start >= end) return 0;
        Span<char> probe = stackalloc char[48];
        Copy(anchor, probe);
        ulong distinct = 0;
        foreach (char c in probe) distinct |= 1UL << (c & 63);
        if (System.Numerics.BitOperations.PopCount(distinct) < 12 ||
            Find(probe, anchor + probe.Length, anchor + 64 * 1024) >= 0) return 0;
        int found = Find(probe, start, end);
        if (found < 0) return 0;
        int period = found - anchor;
        Span<char> pattern = stackalloc char[1024], vicinity = stackalloc char[1408];
        int misses = 0;
        for (int i = 1; i <= 9; i++)
        {
            int at = (int)((long)(_length - period - 4096) * i / 10);
            Copy(at, pattern); Copy(at + period - 192, vicinity);
            if (vicinity.IndexOf(pattern) < 0 && ++misses > 2) return 0;
        }
        return period;
    }

    private readonly byte[]? TryPack(int limit)
    {
        var output = new byte[limit];
        byte[] raw = ArrayPool<byte>.Shared.Rent(32768);
        using var pack = new BrotliEncoder(2, 22);
        var utf = Encoding.UTF8.GetEncoder();
        int left = _length, total = 0, inputBytes = 0;
        var iter = _builder?.GetChunks() ?? default;
        try
        {
            while (left != 0)
            {
                ReadOnlySpan<char> chars;
                if (_text != null) chars = _text.AsSpan();
                else
                {
                    if (!iter.MoveNext()) return null;
                    var part = iter.Current.Span;
                    chars = part[..Math.Min(part.Length, left)];
                }
                left -= chars.Length;
                bool complete;
                do
                {
                    utf.Convert(chars, raw.AsSpan(0, 32768), left == 0, out int usedChars, out int n, out complete);
                    if ((inputBytes += n) > 8 * MiB) return null;
                    chars = chars[usedChars..];
                    bool last = left == 0 && complete;
                    var input = raw.AsSpan(0, n);
                    do
                    {
                        if (total == limit) return null;
                        var status = pack.Compress(input, output.AsSpan(total), out int used, out int made, last);
                        if (status is OperationStatus.InvalidData or OperationStatus.DestinationTooSmall ||
                            (used == 0 && made == 0 && !input.IsEmpty)) return null;
                        input = input[used..]; total += made;
                        if (last && status == OperationStatus.Done)
                            return total == output.Length ? output : output.AsSpan(0, total).ToArray();
                    } while (!input.IsEmpty);
                } while (!complete);
            }
            return null;
        }
        finally { ArrayPool<byte>.Shared.Return(raw, true); }
    }
}
