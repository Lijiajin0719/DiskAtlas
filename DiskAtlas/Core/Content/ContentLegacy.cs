using System.Text;

namespace DiskAtlas.Core.Content;

/// <summary>Minimal OLE compound file reader + legacy Office (.doc/.xls/.ppt) / MSG text extraction.</summary>
internal sealed class OleFile
{
    private readonly byte[] _data;
    private int _sectorSize, _miniSectorSize;
    private uint[] _fat = Array.Empty<uint>();
    private uint[] _miniFat = Array.Empty<uint>();
    private byte[] _miniStream = Array.Empty<byte>();
    private uint _miniCutoff;
    public readonly Dictionary<string, (uint Start, long Size)> Streams = new(StringComparer.Ordinal);

    private OleFile(byte[] data) { _data = data; }

    public static OleFile? TryOpen(string path)
    {
        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length < 512 || data[0] != 0xD0 || data[1] != 0xCF || data[2] != 0x11 || data[3] != 0xE0) return null;
            var ole = new OleFile(data);
            if (!ole.Init()) return null;
            return ole;
        }
        catch { return null; }
    }

    private ushort U16(int off) => (ushort)(_data[off] | (_data[off + 1] << 8));
    private uint U32(int off) => (uint)(_data[off] | (_data[off + 1] << 8) | (_data[off + 2] << 16) | (_data[off + 3] << 24));

    private bool Init()
    {
        _sectorSize = 1 << U16(30);
        _miniSectorSize = 1 << U16(32);
        if (_sectorSize < 128 || _sectorSize > 65536) return false;
        uint numFat = U32(44);
        uint firstDir = U32(48);
        _miniCutoff = U32(56);
        uint firstMiniFat = U32(60);
        uint numMiniFat = U32(64);
        uint firstDifat = U32(68);
        uint numDifat = U32(72);

        var difat = new List<uint>();
        for (int i = 0; i < 109; i++) difat.Add(U32(76 + i * 4));
        uint sid = firstDifat; int guard = 0; int per = _sectorSize / 4 - 1;
        while (sid <= 0xFFFFFFF0u && guard++ < 10000 && guard <= numDifat + 1)
        {
            var sec = Sector(sid);
            if (sec.Length < _sectorSize) break;
            for (int i = 0; i < per; i++) difat.Add(BitConverter.ToUInt32(sec, i * 4));
            sid = BitConverter.ToUInt32(sec, per * 4);
            if (difat.Count > 400000) break;
        }
        var fat = new List<uint>();
        int ep = _sectorSize / 4;
        foreach (uint fsid in difat)
        {
            if (fsid > 0xFFFFFFF0u) continue;
            var sec = Sector(fsid);
            if (sec.Length < _sectorSize) continue;
            for (int i = 0; i < ep; i++) fat.Add(BitConverter.ToUInt32(sec, i * 4));
            if (fat.Count >= numFat * ep) break;
        }
        _fat = fat.ToArray();

        var dir = ReadChain(firstDir, null, _fat);
        if (dir.Length < 128) return false;
        for (int off = 0; off + 127 < dir.Length; off += 128)
        {
            int nameLen = BitConverter.ToUInt16(dir, off + 64);
            if (nameLen < 2 || nameLen > 64) continue;
            string name = Encoding.Unicode.GetString(dir, off, nameLen - 2);
            byte type = dir[off + 66];
            uint start = BitConverter.ToUInt32(dir, off + 116);
            long size = BitConverter.ToInt64(dir, off + 120);
            if (type == 5) _miniStream = ReadChain(start, (int)Math.Min(size, 512L * 1024 * 1024), _fat);
            else if (type == 2 && name.Length > 0) Streams[name] = (start, size & 0xFFFFFFFFL);
        }
        if (firstMiniFat <= 0xFFFFFFF0u)
        {
            var mf = ReadChain(firstMiniFat, numMiniFat > 0 ? (int)Math.Min(numMiniFat * _sectorSize, 64L * 1024 * 1024) : null, _fat);
            int cnt = mf.Length / 4;
            _miniFat = new uint[cnt];
            for (int i = 0; i < cnt; i++) _miniFat[i] = BitConverter.ToUInt32(mf, i * 4);
        }
        return true;
    }

    private byte[] Sector(uint sid)
    {
        long off = (long)(sid + 1) * _sectorSize;
        if (off < 0 || off >= _data.Length) return Array.Empty<byte>();
        int len = (int)Math.Min(_sectorSize, _data.Length - off);
        var buf = new byte[len];
        Buffer.BlockCopy(_data, (int)off, buf, 0, len);
        return buf;
    }

    private byte[] ReadChain(uint start, int? size, uint[] table)
    {
        var ms = new MemoryStream();
        uint sid = start; var seen = new HashSet<uint>(); int steps = 0;
        while (sid <= 0xFFFFFFF0u && sid < table.Length && seen.Add(sid) && steps++ < 4_000_000)
        {
            var sec = Sector(sid);
            if (sec.Length == 0) break;
            ms.Write(sec, 0, sec.Length);
            if (size.HasValue && ms.Length >= size.Value) break;
            sid = table[sid];
        }
        var arr = ms.ToArray();
        if (size.HasValue && arr.Length > size.Value) Array.Resize(ref arr, size.Value);
        return arr;
    }

    private byte[] ReadMini(uint start, long size)
    {
        var ms = new MemoryStream();
        uint sid = start; var seen = new HashSet<uint>(); int steps = 0;
        while (sid <= 0xFFFFFFF0u && sid < _miniFat.Length && seen.Add(sid) && steps++ < 2_000_000)
        {
            int off = (int)sid * _miniSectorSize;
            if (off + _miniSectorSize > _miniStream.Length) break;
            ms.Write(_miniStream, off, _miniSectorSize);
            if (ms.Length >= size) break;
            sid = _miniFat[sid];
        }
        var arr = ms.ToArray();
        if (arr.Length > size) Array.Resize(ref arr, (int)size);
        return arr;
    }

    public byte[]? Read(string name)
    {
        if (!Streams.TryGetValue(name, out var e)) return null;
        if (e.Size <= 0) return Array.Empty<byte>();
        if (e.Size < _miniCutoff && _miniFat.Length > 0) return ReadMini(e.Start, e.Size);
        return ReadChain(e.Start, (int)Math.Min(e.Size, 256L * 1024 * 1024), _fat);
    }
}

internal static class ContentLegacy
{
    private static string CleanControl(string s)
    {
        s = s.Replace('\r', '\n').Replace('\x07', '\t').Replace('\x0b', '\n').Replace('\x0c', '\n');
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) if (c >= 32 || c == '\n' || c == '\t') sb.Append(c);
        return sb.ToString();
    }

    public static string? ExtractDoc(string path)
    {
        var ole = OleFile.TryOpen(path);
        if (ole is null) return null;
        var wd = ole.Read("WordDocument");
        if (wd is null || wd.Length < 0x200) return null;
        ushort flags = BitConverter.ToUInt16(wd, 0x0A);
        bool which = ((flags >> 9) & 1) != 0;
        var table = ole.Read(which ? "1Table" : "0Table") ?? ole.Read(which ? "0Table" : "1Table");
        string text = string.Empty;
        if (table is not null && wd.Length >= 0x1AA)
        {
            uint fcClx = BitConverter.ToUInt32(wd, 0x01A2);
            uint lcbClx = BitConverter.ToUInt32(wd, 0x01A6);
            if (lcbClx > 0 && fcClx + lcbClx <= table.Length)
            {
                int pos = (int)fcClx, end = (int)(fcClx + lcbClx);
                while (pos < end && table[pos] == 1)
                {
                    if (pos + 3 > end) break;
                    int cb = BitConverter.ToUInt16(table, pos + 1);
                    pos += 3 + cb;
                }
                if (pos + 5 <= end && table[pos] == 2)
                {
                    uint lcb = BitConverter.ToUInt32(table, pos + 1);
                    int pcdtOff = pos + 5;
                    int pcdtLen = (int)Math.Min(lcb, (uint)(end - pcdtOff));
                    int n = (pcdtLen - 4) / 12;
                    if (n > 0 && 4 * (n + 1) + 8 * n <= pcdtLen)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < n; i++)
                        {
                            uint cp0 = BitConverter.ToUInt32(table, pcdtOff + 4 * i);
                            uint cp1 = BitConverter.ToUInt32(table, pcdtOff + 4 * (i + 1));
                            uint fc = BitConverter.ToUInt32(table, pcdtOff + 4 * (n + 1) + 8 * i + 2);
                            bool comp = (fc & 0x40000000u) != 0;
                            fc &= 0x3FFFFFFFu;
                            int len = (int)Math.Min(cp1 - cp0, 50_000_000);
                            if (comp)
                            {
                                int off = (int)(fc / 2);
                                if (off >= 0 && off + len <= wd.Length) sb.Append(Encoding.Latin1.GetString(wd, off, len));
                            }
                            else
                            {
                                int off = (int)fc;
                                if (off >= 0 && off + 2 * len <= wd.Length) sb.Append(Encoding.Unicode.GetString(wd, off, 2 * len));
                            }
                            if (sb.Length > 8_000_000) break;
                        }
                        text = sb.ToString();
                    }
                }
            }
        }
        if (text.Length == 0)
        {
            uint fcMin = BitConverter.ToUInt32(wd, 0x18), fcMac = BitConverter.ToUInt32(wd, 0x1C);
            if (fcMin < fcMac && fcMac <= wd.Length) text = Encoding.Latin1.GetString(wd, (int)fcMin, (int)(fcMac - fcMin));
        }
        return CleanControl(text);
    }

    public static string? ExtractXls(string path)
    {
        var ole = OleFile.TryOpen(path);
        var wb = ole?.Read("Workbook") ?? ole?.Read("Book");
        if (wb is null) return null;
        var outText = new StringBuilder();
        var sst = new List<string>();
        var sstBuf = new MemoryStream();
        bool inSst = false;
        int pos = 0, n = wb.Length;
        int lastRow = -1;
        var cells = new List<string>();
        while (pos + 4 <= n)
        {
            ushort type = BitConverter.ToUInt16(wb, pos);
            ushort len = BitConverter.ToUInt16(wb, pos + 2);
            int dataOff = pos + 4;
            if (dataOff + len > n) break;
            pos = dataOff + len;
            if (type == 0x003C && inSst) { sstBuf.Write(wb, dataOff, len); continue; }
            if (inSst)
            {
                inSst = false;
                sst = ParseSst(sstBuf.ToArray());
                sstBuf.SetLength(0);
            }
            if (type == 0x0085 && len >= 8)
            {
                int cch = wb[dataOff + 6]; byte fl = wb[dataOff + 7];
                if ((fl & 1) != 0) { int l2 = Math.Min(cch * 2, len - 8); outText.AppendLine(Encoding.Unicode.GetString(wb, dataOff + 8, l2)); }
                else { int l2 = Math.Min(cch, len - 8); outText.AppendLine(Encoding.Latin1.GetString(wb, dataOff + 8, l2)); }
            }
            else if (type == 0x00FC)
            {
                inSst = true; sstBuf.SetLength(0); sstBuf.Write(wb, dataOff, len);
            }
            else if (type == 0x00FD && len >= 10)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                uint isst = BitConverter.ToUInt32(wb, dataOff + 6);
                if (isst < sst.Count) AddCell(ref lastRow, row, sst[(int)isst], cells, outText);
            }
            else if (type == 0x0204 && len >= 8)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                int cch = BitConverter.ToUInt16(wb, dataOff + 6);
                int co = dataOff + 8;
                if (co + cch * 2 <= dataOff + len) AddCell(ref lastRow, row, Encoding.Unicode.GetString(wb, co, cch * 2), cells, outText);
                else if (co + cch <= dataOff + len) AddCell(ref lastRow, row, Encoding.Latin1.GetString(wb, co, cch), cells, outText);
            }
            else if (type == 0x0203 && len >= 14)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                AddCell(ref lastRow, row, BitConverter.ToDouble(wb, dataOff + 6).ToString("0.######"), cells, outText);
            }
            else if (type == 0x027E && len >= 10)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                AddCell(ref lastRow, row, Rk(BitConverter.ToUInt32(wb, dataOff + 6)).ToString("0.######"), cells, outText);
            }
            else if (type == 0x00BD && len >= 6)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                int cnt = (len - 6) / 6;
                for (int i = 0; i < cnt && 4 + 6 * i + 6 <= len; i++)
                    AddCell(ref lastRow, row, Rk(BitConverter.ToUInt32(wb, dataOff + 4 + 6 * i + 2)).ToString("0.######"), cells, outText);
            }
            else if (type == 0x0006 && len >= 14)
            {
                int row = BitConverter.ToUInt16(wb, dataOff);
                if (!(wb[dataOff + 12] == 0xFF && wb[dataOff + 13] == 0xFF))
                    AddCell(ref lastRow, row, BitConverter.ToDouble(wb, dataOff + 6).ToString("0.######"), cells, outText);
            }
            if (outText.Length > 8_000_000) break;
        }
        if (inSst) sst = ParseSst(sstBuf.ToArray());
        FlushCells(cells, outText);
        return outText.ToString();
    }

    private static void AddCell(ref int lastRow, int row, string val, List<string> cells, StringBuilder outText)
    {
        if (string.IsNullOrEmpty(val)) return;
        if (row != lastRow) { FlushCells(cells, outText); lastRow = row; }
        cells.Add(val);
    }

    private static void FlushCells(List<string> cells, StringBuilder outText)
    {
        if (cells.Count == 0) return;
        outText.AppendLine(string.Join("\t", cells));
        cells.Clear();
    }

    private static double Rk(uint rk)
    {
        double v;
        if ((rk & 2) != 0) v = (int)rk >> 2;
        else v = BitConverter.Int64BitsToDouble((long)(rk & 0xFFFFFFFCu) << 32);
        if ((rk & 1) != 0) v /= 100.0;
        return v;
    }

    private static List<string> ParseSst(byte[] buf)
    {
        var list = new List<string>();
        if (buf.Length < 8) return list;
        uint unique = BitConverter.ToUInt32(buf, 4);
        int off = 8;
        for (uint i = 0; i < unique && off + 3 <= buf.Length; i++)
        {
            int cch = BitConverter.ToUInt16(buf, off);
            byte grbit = buf[off + 2];
            off += 3;
            int runs = 0, ext = 0;
            if ((grbit & 8) != 0 && off + 2 <= buf.Length) { runs = BitConverter.ToUInt16(buf, off); off += 2; }
            if ((grbit & 4) != 0 && off + 4 <= buf.Length) { ext = (int)Math.Min(BitConverter.ToUInt32(buf, off), 1_000_000u); off += 4; }
            try
            {
                if ((grbit & 1) != 0)
                {
                    int b = Math.Min(cch * 2, buf.Length - off);
                    list.Add(Encoding.Unicode.GetString(buf, off, b));
                    off += cch * 2;
                }
                else
                {
                    int b = Math.Min(cch, buf.Length - off);
                    list.Add(Encoding.Latin1.GetString(buf, off, b));
                    off += cch;
                }
            }
            catch { break; }
            off += runs * 4 + ext;
        }
        return list;
    }

    public static string? ExtractPpt(string path)
    {
        var ole = OleFile.TryOpen(path);
        if (ole is null) return null;
        var stream = ole.Read("PowerPoint Document");
        if (stream is null) return null;
        var outText = new StringBuilder();
        string? previous = null;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var western = Encoding.GetEncoding(1252);
        int h = 0, n = stream.Length;
        while (h <= n - 8 && outText.Length < ContentFormats.MaxChars)
        {
            ushort type = BitConverter.ToUInt16(stream, h + 2);
            if (type is 0x0FA0 or 0x0FA8)
            {
                uint length = BitConverter.ToUInt32(stream, h + 4);
                if (length is > 0 and <= 200000 && length <= n - h - 8)
                {
                    var encoding = type == 0x0FA0 ? Encoding.Unicode : western;
                    string text = encoding.GetString(stream, h + 8, (int)length);
                    int printable = 0;
                    foreach (char c in text)
                        if (!char.IsControl(c) || c is '\r' or '\n' or '\t') printable++;
                    if (!string.IsNullOrWhiteSpace(text) && printable >= text.Length * 0.9)
                    {
                        if (text != previous) outText.AppendLine(text);
                        previous = text;
                        h += 8 + (int)length;
                        continue;
                    }
                }
            }
            h++;
        }
        return outText.ToString();
    }

    public static string? ExtractMsg(string path)
    {
        var ole = OleFile.TryOpen(path);
        if (ole is null) return null;
        var parts = new List<string>();
        foreach (var name in ole.Streams.Keys.OrderBy(k => k))
        {
            if (!name.StartsWith("__substg1.0_", StringComparison.OrdinalIgnoreCase)) continue;
            string suffix = name.Length >= 4 ? name.Substring(name.Length - 4) : "";
            if (suffix != "001F" && suffix != "001E") continue;
            var data = ole.Read(name);
            if (data is null || data.Length == 0) continue;
            string txt = suffix == "001F" ? Encoding.Unicode.GetString(data, 0, data.Length & ~1) : Encoding.UTF8.GetString(data);
            txt = txt.Trim('\0');
            if (txt.Length == 0) continue;
            if (txt.Contains("<html", StringComparison.OrdinalIgnoreCase) || txt.Contains("<body", StringComparison.OrdinalIgnoreCase))
                txt = System.Text.RegularExpressions.Regex.Replace(txt, "<[^>]+>", "\n");
            parts.Add(txt);
        }
        return string.Join("\n", parts);
    }

    public static string ExtractMobile(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 80) return string.Empty;
        int numRecords = (data[76] << 8) | data[77];
        if (numRecords < 2 || 78 + 8 * (numRecords + 1) > data.Length) return string.Empty;
        var offsets = new int[numRecords + 1];
        for (int i = 0; i < numRecords; i++)
            offsets[i] = (data[78 + 8 * i] << 24) | (data[79 + 8 * i] << 16) | (data[80 + 8 * i] << 8) | data[81 + 8 * i];
        offsets[numRecords] = data.Length;
        var rec0 = data.AsSpan(offsets[0], Math.Min(offsets[1] - offsets[0], 4096));
        int compression = (rec0[0] << 8) | rec0[1];
        int textLen = (rec0[4] << 24) | (rec0[5] << 16) | (rec0[6] << 8) | rec0[7];
        int recCount = (rec0[8] << 8) | rec0[9];
        if (compression == 17480) return string.Empty;
        var acc = new List<byte>(Math.Min(textLen > 0 ? textLen : 65536, 16_000_000));
        for (int i = 1; i <= recCount && i < numRecords && acc.Count < 16_000_000; i++)
        {
            int s = offsets[i], e = Math.Min(offsets[i + 1], data.Length);
            if (s >= e) continue;
            if (compression == 2) PalmDocDecompress(data, s, e - s, acc);
            else for (int k = s; k < e && acc.Count < 16_000_000; k++) acc.Add(data[k]);
        }
        if (textLen > 0 && textLen < acc.Count) acc.RemoveRange(textLen, acc.Count - textLen);
        var raw = acc.ToArray();
        string text = Encoding.UTF8.GetString(raw);
        return System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", " ");
    }

    private static void PalmDocDecompress(byte[] data, int start, int len, List<byte> output)
    {
        int i = start, end = start + len;
        while (i < end)
        {
            byte c = data[i++];
            if (c == 0 || (c >= 0x09 && c <= 0x7F)) output.Add(c);
            else if (c >= 0x01 && c <= 0x08)
            {
                int n = Math.Min(c, end - i);
                for (int k = 0; k < n; k++) output.Add(data[i + k]);
                i += n;
            }
            else if (c >= 0xC0) { output.Add(0x20); output.Add((byte)(c ^ 0x80)); }
            else if (c >= 0x80 && c <= 0xBF)
            {
                if (i >= end) break;
                int pair = (c << 8) | data[i++];
                int dist = (pair >> 3) & 0x7FF, ln = (pair & 7) + 3;
                if (dist > 0 && dist <= output.Count)
                {
                    int basePos = output.Count - dist;
                    for (int k = 0; k < ln; k++) output.Add(output[basePos + k]);
                }
            }
        }
    }

}
