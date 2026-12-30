using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using UglyToad.PdfPig;

namespace DiskAtlas.Core.Content;

/// <summary>Extended document/OCR/archive extraction for the content index (all common formats).</summary>
public static partial class ContentFormats
{
    public const int MaxChars = ContentExtractor.MaxChars;
    private const long MaxOfficeBytes = 64L * 1024 * 1024;
    private const long MaxPdfBytes = 128L * 1024 * 1024;
    internal const long LargeImageScaleThreshold = 24L * 1024 * 1024;
    internal const long MaxImageBytes = 256L * 1024 * 1024;

    public static readonly HashSet<string> OfficeExts = new(OfficeText.Extensions, StringComparer.OrdinalIgnoreCase)
    {
        "odt", "ods", "odp", "dotm", "xltm", "ppsx", "potm",
    };

    public static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    { "png", "jpg", "jpeg", "bmp", "tif", "tiff", "webp", "gif" };

    public static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    { "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "tbz2", "xz", "txz", "iso", "jar", "war", "ear", "apk", "img" };

    public static readonly HashSet<string> PlainExts = new(QueryParser.ContentTextExtensions, StringComparer.OrdinalIgnoreCase)
    {
        "list", "gradle", "mjs", "cjs", "gitignore",
        "css", "scss", "less", "sass", "styl", "vue", "svelte", "tsx", "jsx", "vue", "tex", "bib", "rst", "adoc",
        "org", "json", "jsonl", "toml", "yaml", "yml", "ini", "cfg", "conf", "properties", "env", "log", "csv", "tsv",
        "c", "h", "cc", "cpp", "cxx", "hpp", "hh", "ipp", "cu", "cuh", "java", "kt", "kts", "scala", "groovy", "cs",
        "fs", "vb", "py", "pyw", "rb", "go", "rs", "swift", "dart", "lua", "pl", "pm", "r", "jl", "v", "sv", "svh",
        "vhd", "vhdl", "asm", "s", "f", "f90", "for", "pas", "d", "hs", "ml", "clj", "cljs", "erl", "ex", "exs", "elm",
        "nim", "zig", "cr", "sol", "proto", "graphql", "gql", "m", "mm", "php", "asp", "aspx", "jsp", "sh", "bash",
        "zsh", "bat", "cmd", "ps1", "psd1", "psm1", "xaml", "csproj", "vcxproj", "sln", "pro", "ui", "qrc", "qss",
        "cmake", "mk", "make", "dockerfile", "diff", "patch", "rst", "srt", "ass", "ssa", "vtt", "lrc", "reg", "inf",
    };

    public static readonly string[] SupportedExtensions = BuildExtensionList();

    public static readonly HashSet<string> DefaultIndexExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "doc", "ppt", "xls", "docx", "pptx", "xlsx", "pdf", "md", "tex", "one", "pps", "mmap",
        "wps", "et", "dps", "rtf", "odt", "ods", "odp",
    };

    private static string[] BuildExtensionList()
    {
        PlainExts.ExceptWith(OfficeExts);
        PlainExts.ExceptWith(new[] { "html", "htm", "xml" });
        var set = new HashSet<string>(PlainExts, StringComparer.OrdinalIgnoreCase);
        foreach (var e in OfficeExts) set.Add(e);
        foreach (var e in ImageExts) set.Add(e);
        foreach (var e in ArchiveExts) set.Add(e);
        foreach (var e in new[]
                 {
                     "pdf", "doc", "dot", "xls", "xla", "xlsb", "ppt", "pps", "pot", "rtf", "html", "htm", "xhtml",
                     "xht", "mht", "mhtml", "eml", "epub", "fb2", "mobi", "azw", "azw3", "prc", "xmind", "mmap", "wps",
                     "et", "dps", "msg", "ofd", "one", "chm", "caj", "dwg", "hwp", "pages", "numbers", "keynote",
                     "skp", "psd", "ai", "ceb", "cebx", "hwpx", "xd", "dxf", "wpt", "dpt", "ett",
                     "xml", "plist", "fodt", "fods", "fodp", "xbel", "opml", "rss", "atom", "svg",
                 })
            set.Add(e);
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string? Extract(string path, string ext, bool ocr = true)
    {
        try
        {
            ext = ext.TrimStart('.').ToLowerInvariant();
            if (PlainExts.Contains(ext)) return ContentExtractor.ReadPlain(path, _indexToken.Value);
            if (OfficeExts.Contains(ext))
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length > MaxOfficeBytes) return null;
                if (ext is "odt" or "ods" or "odp") return Truncate(OfficeText.TryExtract(path), MaxChars);
                return DocumentParts.Extract(path, ext);
            }
            if (ImageExts.Contains(ext))
            {
                if (!ocr) return null;
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxImageBytes) return null;
                return Truncate(WinOcr.OcrFile(path), MaxChars);
            }
            if (ArchiveExts.Contains(ext)) return Truncate(ExtractArchive(path, ocr), MaxChars);
            ext = ext switch { "wpt" => "wps", "ett" => "et", "dpt" => "dps", _ => ext };
            switch (ext)
            {
                case "pdf": return Truncate(ExtractPdf(path), MaxChars);
                case "doc": case "dot": case "wps":
                {
                    if (ext == "wps")
                    {
                        var zipTry = TryZipXml(path);
                        if (!string.IsNullOrWhiteSpace(zipTry)) return Truncate(zipTry, MaxChars);
                    }
                    return Truncate(ContentLegacy.ExtractDoc(path), MaxChars);
                }
                case "xls": case "xla": case "et":
                    if (ext == "et")
                    {
                        var zipTry = TryZipXml(path);
                        if (!string.IsNullOrWhiteSpace(zipTry)) return Truncate(zipTry, MaxChars);
                    }
                    return Truncate(ContentLegacy.ExtractXls(path), MaxChars);
                case "ppt": case "pps": case "pot": case "dps":
                    if (ext == "dps")
                    {
                        var zipTry = TryZipXml(path);
                        if (!string.IsNullOrWhiteSpace(zipTry)) return Truncate(zipTry, MaxChars);
                    }
                    return Truncate(ContentLegacy.ExtractPpt(path), MaxChars);
                case "rtf": return ReadRtf(path);
                case "html": case "htm": case "xhtml": case "xht": case "mht": case "mhtml":
                    return Truncate(StripHtml(ReadTextHead(path, 4 * 1024 * 1024)), MaxChars);
                case "xml": case "plist": case "fodt": case "fods": case "fodp":
                case "xbel": case "opml": case "rss": case "atom": case "svg":
                    return DocumentParts.XmlText(path);
                case "ofd": return Truncate(ExtractZipTexts(path, _ => true), MaxChars);
                case "eml": return Truncate(ExtractEml(ReadTextHead(path, 8 * 1024 * 1024)), MaxChars);
                case "epub": return Truncate(ExtractZipTexts(path, e => e.EndsWith(".xhtml") || e.EndsWith(".html") || e.EndsWith(".htm")), MaxChars);
                case "xmind": case "mmap":
                case "fb2":
                    return Truncate(ext == "fb2" ? StripHtml(ReadTextHead(path, 8 * 1024 * 1024)) : ExtractZipTexts(path, _ => true), MaxChars);
                case "mobi": case "azw": case "azw3": case "prc":
                    return Truncate(ContentLegacy.ExtractMobile(path), MaxChars);
                case "msg": return Truncate(ContentLegacy.ExtractMsg(path), MaxChars);
                default:
                    return BestEffortStrings(path);
            }
        }
        catch(OperationCanceledException){throw;}
        catch(IndexMemoryPressureException){throw;}
        catch
        {
            return null;
        }
    }

    public static string? ExtractBytes(byte[] data, string ext, bool ocr = true)
    {
        try
        {
            ext = ext.TrimStart('.').ToLowerInvariant();
            if (PlainExts.Contains(ext)) return DecodeText(data);
            if (ext is "html" or "htm" or "xhtml" or "xml") return StripHtml(DecodeText(data));
            string tmp = Path.Combine(Path.GetTempPath(), "da_content_" + Guid.NewGuid().ToString("N") + "." + ext);
            try
            {
                File.WriteAllBytes(tmp, data);
                return Extract(tmp, ext, ocr);
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }
        catch(OperationCanceledException){throw;}
        catch(IndexMemoryPressureException){throw;}
        catch { return null; }
    }

    private static readonly System.Buffers.SearchValues<char> Controls = System.Buffers.SearchValues.Create(
        "\0\u0001\u0002\u0003\u0004\u0005\u0006\a\b\v\r\u000e\u000f\u0010\u0011\u0012\u0013" +
        "\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f\u007f");

    internal static string Clean(string text)
    {
        if (text.AsSpan().ContainsAny(Controls) || text.Contains("\n\n\n", StringComparison.Ordinal))
        {
            var sb = new StringBuilder(Math.Min(text.Length, MaxChars));
            int lines = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    c = '\n';
                }
                if (c < ' ' && c is not ('\n' or '\t' or '\f') || c == '\u007f') continue;
                lines = c == '\n' ? lines + 1 : 0;
                if (lines <= 2) sb.Append(c);
            }
            text = sb.ToString();
        }
        text = text.Trim();
        if (text.Length <= MaxChars) return text;
        return text[..(char.IsHighSurrogate(text[MaxChars - 1]) ? MaxChars - 1 : MaxChars)];
    }

    private static string? Truncate(string? text, int max) =>
        text is null ? null : Clean(text);

    // ---------------------------------------------------------------- plain text
    private static string ReadTextHead(string path, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            int want = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[want];
            int got = 0;
            while (got < want)
            {
                int n = fs.Read(buf, got, want - got);
                if (n <= 0) break;
                got += n;
            }
            if (got < want) Array.Resize(ref buf, got);
            return DecodeText(buf);
        }
        catch { return string.Empty; }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string DecodeText(byte[] buf) => DecodeText(buf.AsSpan());

    internal static string DecodeText(ReadOnlySpan<byte> buf)
    {
        if (buf.Length == 0) return string.Empty;
        try
        {
            if (buf.Length >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) return Encoding.UTF8.GetString(buf[3..]);
            if (buf.Length >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) return Encoding.Unicode.GetString(buf.Slice(2, (buf.Length - 2) & ~1));
            if (buf.Length >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(buf.Slice(2, (buf.Length - 2) & ~1));
            var sample = buf[..Math.Min(buf.Length, 4096)];
            if (sample.Length >= 4 && sample.Contains((byte)0))
            {
                int even = 0, odd = 0;
                for (int i = 0; i < sample.Length; i++)
                    if (sample[i] == 0) { if (i % 2 == 0) even++; else odd++; }
                if (odd > sample.Length / 8 && even < sample.Length / 16) return Encoding.Unicode.GetString(buf);
                if (even > sample.Length / 8 && odd < sample.Length / 16) return Encoding.BigEndianUnicode.GetString(buf);
            }
            try { return StrictUtf8.GetString(buf); }
            catch
            {
                try
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    string gb = Encoding.GetEncoding(54936).GetString(buf);
                    if (gb.AsSpan(0, Math.Min(gb.Length, 2000)).IndexOfAnyInRange('\u4e00', '\u9fff') >= 0) return gb;
                    return Encoding.GetEncoding(1252).GetString(buf);
                }
                catch { return Encoding.UTF8.GetString(buf); }
            }
        }
        catch { return string.Empty; }
    }

    // --------------------------------------------------------------------- PDF
    private static string? ExtractPdf(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxPdfBytes) return null;
        try
        {
            using var doc = PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            var sb = new StringBuilder();
            int pages = 0;
            foreach (var page in doc.GetPages())
            {
                if (++pages > 600 || sb.Length >= MaxChars) break;
                try { sb.AppendLine(page.Text); } catch { }
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch { return null; }
    }

    private static readonly AsyncLocal<CancellationToken> _indexToken=new();
    private static readonly AsyncLocal<Action<string>?> _indexStatus=new();
    internal static string? ExtractForIndex(string path,string ext,bool ocr,CancellationToken token, Action<string>? status=null)
    {
        var prior=_indexToken.Value;
        var oldStatus=_indexStatus.Value;
        _indexToken.Value=token;
        _indexStatus.Value=status;
        try{return Extract(path,ext,ocr);}
        finally{_indexToken.Value=prior;_indexStatus.Value=oldStatus;}
    }

    // Per-pass, exact compressed image bytes. Keep neither the source path nor failures.
    internal sealed class RasterMemo
    {
        private readonly Dictionary<(string Ext,int Length,int Hash),(byte[] Data,string Text)> entries=[];
        private int bytes;
        internal string? Extract(string path,string ext,long size,CancellationToken token)
        {
            if(size is <34 or >262144 || !ImageExts.Contains(ext))return ExtractQueuedDocument(path,ext,token);
            FileStream input;
            try{input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);}
            catch(IOException){return ExtractQueuedDocument(path,ext,token);}
            using(input){
                if(input.Length!=size)return null;
                byte[] data=new byte[size];input.ReadExactly(data);
                var hash=new HashCode();hash.AddBytes(data);
                var key=(ext,data.Length,hash.ToHashCode());
                lock(entries)if(entries.TryGetValue(key,out var hit)&&hit.Data.AsSpan().SequenceEqual(data))return hit.Text;
                var text=ExtractQueuedDocument(path,ext,token);
                if(text is {Length:>0 and <=32768} && QueuedDiagnostics.Value?.Issue==QueuedOcrIssue.None){
                    lock(entries){
                        int cost=data.Length+text.Length*2;
                        if(entries.Count>=1024||bytes+cost>Math.Clamp(IndexMemoryPressure.Read().Free/384,512*1024,16*1024*1024)){entries.Clear();bytes=0;}
                        if(entries.TryAdd(key,(data,text)))bytes+=cost;
                    }
                }
                return text;
            }
        }
    }
    private static bool HasKnownRasterHeader(ReadOnlySpan<byte> head, long size)
    {
        int n = head.Length;
        if (n < 2) return false;
        // PNG: 8-byte signature + at least 25 bytes for mandatory IHDR chunk.
        if (n >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return size >= 33;
        // JPEG: SOI + marker prefix
        if (n >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return size >= 16;
        // GIF87a / GIF89a
        if (n >= 6 && (head[..6].SequenceEqual("GIF87a"u8) || head[..6].SequenceEqual("GIF89a"u8)))
            return size >= 14;
        // BMP
        if (head[0] == (byte)'B' && head[1] == (byte)'M')
            return size >= 26;
        // TIFF / BigTIFF / DNG
        if (n >= 4 && ((head[0] == (byte)'I' && head[1] == (byte)'I' && (head[2] == 42 || head[2] == 43) && head[3] == 0) ||
                       (head[0] == (byte)'M' && head[1] == (byte)'M' && head[2] == 0 && (head[3] == 42 || head[3] == 43))))
            return size >= 16;
        // WebP: RIFF....WEBP
        if (n >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
            return size >= 16;
        // ICO / CUR
        if (n >= 4 && head[0] == 0 && head[1] == 0 && (head[2] == 1 || head[2] == 2) && head[3] == 0)
            return size >= 22;
        // JPEG XR / WDP / HD Photo
        if (n >= 3 && head[0] == 0x49 && head[1] == 0x49 && head[2] == 0xBC)
            return size >= 16;
        // ISO BMFF (HEIF/HEIC/AVIF) / JPEG 2000 / DDS
        if (n >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8)) return true;
        if (n >= 8 && head[..8].SequenceEqual(new byte[] { 0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20 })) return true;
        if (n >= 4 && head[..4].SequenceEqual(new byte[] { 0xFF, 0x4F, 0xFF, 0x51 })) return true;
        if (n >= 4 && head[..4].SequenceEqual("DDS "u8)) return true;
        return false;
    }

    private static QueuedOcrIssue ClassifyRasterHeader(string path, long size)
    {
        if (size <= 0) return QueuedOcrIssue.Invalid;
        if (size > MaxImageBytes) return QueuedOcrIssue.SizeLimit;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256);
        if (Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal))
        {
            if (IsAppleDoubleMetadata(stream)) return QueuedOcrIssue.Metadata;
            stream.Position = 0;
        }
        Span<byte> buf = stackalloc byte[256];
        int read = stream.ReadAtLeast(buf, (int)Math.Min(buf.Length, size), false);
        var head = buf[..read];
        if (HasKnownRasterHeader(head, size)) return QueuedOcrIssue.None;
        // Non-image system/tool metadata files that reuse image extensions:
        // 1) Windows WinSxS MSDelta binary patches ("PA30"/"PA19" at offset 0 or after 4-byte prefix).
        if ((read >= 4 && (head[..4].SequenceEqual("PA30"u8) || head[..4].SequenceEqual("PA19"u8))) ||
            (read >= 8 && (head.Slice(4, 4).SequenceEqual("PA30"u8) || head.Slice(4, 4).SequenceEqual("PA19"u8))))
            return QueuedOcrIssue.Metadata;
        // 2) Git LFS pointer text files.
        if (read >= 39 && head[..39].SequenceEqual("version https://git-lfs.github.com/spec"u8))
            return QueuedOcrIssue.Metadata;
        // 3) Backup metadata path pointers (e.g. .modify_backup_meta\*.png storing only a path string).
        if (size <= 1024 && path.Contains("\\.modify_backup_meta\\", StringComparison.OrdinalIgnoreCase))
            return QueuedOcrIssue.Metadata;
        return QueuedOcrIssue.Invalid;
    }

    internal static QueuedOcrResult ExtractQueuedForIndex(string path, string ext, CancellationToken token, Action<string> status,RasterMemo? memo=null)
    {
        var previousStatus = _indexStatus.Value;
        var previousDiagnostics = QueuedDiagnostics.Value;
        var diagnostics = new OcrDiagnostics();
        _indexStatus.Value = status;
        QueuedDiagnostics.Value = diagnostics;
        try
        {
            token.ThrowIfCancellationRequested();
            IndexDiskSpace.CheckPauseSignal();
            var source = OcrSource(path);
            var size = source.Length;
            DateTime modified = source.LastWriteTimeUtc;
            if (ImageExts.Contains(ext))
            {
                var headerIssue = ClassifyRasterHeader(path, size);
                if (headerIssue != QueuedOcrIssue.None) diagnostics.Record(headerIssue);
            }
            string? text = diagnostics.Issue is QueuedOcrIssue.Metadata or QueuedOcrIssue.Invalid or QueuedOcrIssue.SizeLimit
                ? null : memo==null?ExtractQueuedDocument(path, ext, token):memo.Extract(path,ext,size,token);
            token.ThrowIfCancellationRequested();
            IndexDiskSpace.CheckPauseSignal();
            source.Refresh();
            if (!source.Exists || source.Length != size || source.LastWriteTimeUtc != modified)
                return new(null, QueuedOcrIssue.Retry);
            if (text is null && diagnostics.Issue == QueuedOcrIssue.None) diagnostics.Record(QueuedOcrIssue.Retry);
            return new(text, diagnostics.Issue, size, modified.Ticks);
        }
        catch (Exception ex) when (IsRetryableSource(ex)) { return new(null, QueuedOcrIssue.Retry); }
        finally { _indexStatus.Value = previousStatus; QueuedDiagnostics.Value = previousDiagnostics; }
    }

    internal static void ReleaseIdleOcr()=>WinOcr.ReleaseIdle();

    // ------------------------------------------------------------------ OCR
    private static class WinOcr
    {
        private static string? _script, _compiledScript;
        private static int _compiledRejected, _compiledReported;

        internal static string CompiledWorkerCommand()
        {
            lock (Gate)
            {
                if (_compiledScript != null) return _compiledScript;
                using var input=typeof(ContentFormats).Assembly.GetManifestResourceStream("DiskAtlas.Resources.NativeOcr.exe");
                // Windows counts the whole command line against its 32767 UTF-16 limit.
                if(input==null||input.Length<1024)return _compiledScript="";
                using var packed=new MemoryStream();
                using(var gzip=new GZipStream(packed,CompressionLevel.Fastest,true))input.CopyTo(gzip);
                string command="$b=[Convert]::FromBase64String('"+Convert.ToBase64String(packed.ToArray())+
                    "');$z=[IO.Compression.GZipStream]::new([IO.MemoryStream]::new($b),[IO.Compression.CompressionMode]::Decompress);"+
                    "$m=[IO.MemoryStream]::new();$z.CopyTo($m);$z.Dispose();$a=[Reflection.Assembly]::Load($m.ToArray());exit [int]$a.EntryPoint.Invoke($null,$null)";
                return _compiledScript=command.Length+Environment.SystemDirectory.Length+128<32767?command:"";
            }
        }
        private static readonly object Gate = new();
        private static readonly System.Collections.Concurrent.ConcurrentBag<OcrWorker> Pool = new();
        private static volatile bool _engineMissing;
        private static readonly object Slots = new();
        private static int _active, _waiting;

        private static void EnterSlot(CancellationToken token)
        {
            lock (Slots)
            {
                _waiting++;
                try
                {
                    int admitted;
                    while (_active >= (admitted=RebuildFlow.Current.Ocr))
                    {
                        token.ThrowIfCancellationRequested();
                        IndexDiskSpace.CheckPauseSignal();
                        Monitor.Wait(Slots, 150);
                    }
                    token.ThrowIfCancellationRequested();
                    _active++;
                    OcrBorrowEvidence.Admit(_active,admitted,false,true);
                }
                finally { _waiting--; }
            }
        }

        private static bool TryBorrowPageSlot(CancellationToken token)
        {
            // Never wait here. A document already waiting has priority.
            lock (Slots)
            {
                token.ThrowIfCancellationRequested();
                int admitted=RebuildFlow.Current.Ocr;
                if (_waiting!=0 || _active!=1 || admitted<2 || Environment.ProcessorCount<8)
                {
                    OcrBorrowEvidence.Denied(_waiting>0);
                    return false;
                }
                _active++;
                OcrBorrowEvidence.Admit(_active,admitted,true,_waiting==0);
                return true;
            }
        }

        private static void LeaveSlot()
        {
            lock (Slots) { _active--; Monitor.PulseAll(Slots); }
        }
        private static readonly System.Threading.Timer IdleTimer=new(_=>
        {
            if(Environment.TickCount64-Interlocked.Read(ref _lastUse)>30_000)ReleaseIdle();
            else{
                int keep=IndexMemoryPressure.Read().Free<640*RebuildFlow.MiB?0:RebuildFlow.Current.Ocr;
                while(Pool.Count>keep&&Pool.TryTake(out var idle))idle.Dispose();
            }
        },null,15_000,15_000);
        private static long _lastUse=Environment.TickCount64;
        public static void ReleaseIdle()
        {
            while(Pool.TryTake(out var worker))worker.Dispose();
        }

        private static string WorkerCommand()
        {
            lock (Gate)
            {
                if (_script != null) return _script;
                using var stream=typeof(ContentFormats).Assembly.GetManifestResourceStream("DiskAtlas.Resources.win_ocr.ps1");
                if(stream==null)return string.Empty;
                using var reader=new StreamReader(stream,Encoding.UTF8,true);
                return _script="& {\n"+reader.ReadToEnd()+"\n} -Worker";
            }
        }

        public static string? OcrFile(string imagePath, CancellationToken token = default)
        {
            string kind = Path.GetExtension(imagePath).ToLowerInvariant() is ".tif" or ".tiff" ? "tiff" : "image";
            var pages = ReadPages(imagePath, kind, null, token);
            return pages is null ? null : ImagePageText(pages);
        }

        public static List<OcrPage>? ReadPages(string path,string kind,int[]? pages,CancellationToken token)
        {
            if(!token.CanBeCanceled)token=_indexToken.Value;
            token.ThrowIfCancellationRequested();
            if (_engineMissing) { RecordOcr(QueuedOcrIssue.Engine); return null; }
            string script=WorkerCommand();
            if (script.Length==0) { RecordOcr(QueuedOcrIssue.Engine); return null; }
            return IndexMemoryPressure.RunOcrWithPressureRetry(Recognize,WaitBeforeAttempt,_indexStatus.Value!=null,token);

            List<OcrPage>? Recognize()
            {
                EnterSlot(token);
                try
                {
                    if (_engineMissing) { RecordOcr(QueuedOcrIssue.Engine); return null; }
                    OcrWorker? worker=null;
                    while(Pool.TryTake(out worker)&&!worker.Alive){worker.Dispose();worker=null;}
                    worker??=OcrWorker.Start(script,token);
                    if (worker==null)
                    {
                        RecordOcr(_engineMissing ? QueuedOcrIssue.Engine : QueuedOcrIssue.Worker);
                        return null;
                    }
                    try{return worker.Recognize(path,kind,pages,token);}
                    finally
                    {
                        Interlocked.Exchange(ref _lastUse,Environment.TickCount64);
                        if(worker.CanReuse())Pool.Add(worker);else worker.Dispose();
                    }
                }
                finally{LeaveSlot();}
            }

            void WaitBeforeAttempt(int retries)
            {
                if(retries>0)
                {
                    int delay=Math.Min(45_000,1000<<Math.Min(6,retries));
                    _indexStatus.Value?.Invoke(L10n.T("内存紧张，当前 OCR 文件保留待重试。","Low memory. This OCR file is pending retry."));
                    if(token.WaitHandle.WaitOne(delay))token.ThrowIfCancellationRequested();
                    IndexDiskSpace.CheckPauseSignal();
                }
                if(retries>0)ReleaseIdle();
                RebuildFlow.Current.Pace(token);
            }
        }

        private static void ReleasePageSlot()
        {
            OcrBorrowEvidence.Returned();
            LeaveSlot();
        }

        private sealed class OcrWorker : IDisposable
        {
            private readonly Process _p;
            private readonly StreamWriter _in;
            private readonly StreamReader _out;
            private bool _dead;
            private int _requests,_lowSamples;
            private long _lastMemoryCheck;
            public bool CanReuse()
            {
                if(!Alive)return false;
                try{_p.Refresh();return _p.PrivateMemorySize64<Math.Clamp(IndexMemoryPressure.Read().Free/6,48*RebuildFlow.MiB,240*RebuildFlow.MiB)&&_requests<128&&Pool.Count<RebuildFlow.Current.Ocr;}
                catch{return false;}
            }

            public bool Alive => !_dead && !_p.HasExited;

            private readonly bool _compiled;
            private OcrWorker(Process p, bool compiled)
            {
                _p = p;
                _compiled = compiled;
                _in = p.StandardInput;
                _out = p.StandardOutput;
                _in.AutoFlush = true;
            }

            private static OcrWorker? StartStandalone(CancellationToken token)
            {
                string path=Path.Combine(AppContext.BaseDirectory,"DiskAtlas.OcrWorker.exe");
                try
                {
                    if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint)!=0 || File.Exists(path+".config")) return null;
                    using var expected=typeof(ContentFormats).Assembly.GetManifestResourceStream("DiskAtlas.Resources.NativeOcr.exe");
                    if (expected is null) return null;
                    // Keep the verified file locked against writes and replacement through process startup.
                    using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(file.Length!=expected.Length || !System.Security.Cryptography.SHA256.HashData(file).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(expected)))return null;
                    token.ThrowIfCancellationRequested();
                    return TryStart(null,token,false,path);
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return null; }
            }

            public static OcrWorker? Start(string script, CancellationToken token)
            {
                if (Volatile.Read(ref _compiledRejected)==0)
                {
                    var worker=StartStandalone(token);
                    if(worker is null && CompiledWorkerCommand() is { Length: >0 } command)
                    {
                        Log.Current.Info("OCR helper: standalone worker unavailable; using embedded Windows worker.");
                        worker=TryStart(command,token,false);
                    }
                    if (worker != null)
                    {
                        if (Interlocked.Exchange(ref _compiledReported,1)==0)
                            Log.Current.Info("OCR helper: compiled WinRT worker active.");
                        return worker;
                    }
                    if (Interlocked.Exchange(ref _compiledRejected,1)==0)
                        Log.Current.Info("OCR helper: falling back to the original Windows worker.");
                }
                return TryStart(script, token, true);
            }

            private static OcrWorker? TryStart(string? script, CancellationToken token, bool markEngineMissing, string? executable=null)
            {
                Process? p = null;
                try
                {
                    var psi = new ProcessStartInfo(executable ?? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
                    {
                        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                        RedirectStandardError = true, CreateNoWindow = true,
                        StandardOutputEncoding = new UTF8Encoding(false), StandardInputEncoding = new UTF8Encoding(false),
                    };
                    if (script is not null)
                    {
                        psi.ArgumentList.Add("-NoProfile");psi.ArgumentList.Add("-NonInteractive");
                        psi.ArgumentList.Add("-Command");psi.ArgumentList.Add(script);
                    }
                    else psi.WorkingDirectory=AppContext.BaseDirectory;
                    p = Process.Start(psi);
                    if (p is null) return null;
                    try{p.PriorityClass=ProcessPriorityClass.BelowNormal;}
                    catch(Exception ex)when(ex is InvalidOperationException or System.ComponentModel.Win32Exception){}
                    var err = p.StandardError;
                    _ = Task.Run(() => { try { while (err.ReadLine() is { } metric)
                        OcrBorrowEvidence.Child(metric); } catch { } });
                    string? line = ReadLineTimeout(p.StandardOutput, 25_000, token);
                    if (line == "@@READY@@") return new OcrWorker(p,!markEngineMissing);
                    if (markEngineMissing && line is not null && line.Contains("NO_OCR_ENGINE")) _engineMissing = true;
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    p.Dispose();
                    return null;
                }
                catch (OperationCanceledException)
                {
                    try { if (p is { HasExited: false }) p.Kill(); } catch { }
                    p?.Dispose();
                    throw;
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    try { if (p is { HasExited: false }) p.Kill(); } catch { }
                    p?.Dispose();
                    return null;
                }
            }

            public List<OcrPage>? Recognize(string path, string kind, int[]? pages, CancellationToken token)
            {
                if (!Alive) { _dead = true; RecordOcr(QueuedOcrIssue.Worker); return null; }
                // Legacy PowerShell OCR has no pinned stream bridge. Never redirect a
                // verified volume-GUID request to a mutable DOS drive as fallback.
                if(!_compiled && path.StartsWith(@"\\?\Volume{",StringComparison.OrdinalIgnoreCase))
                { RecordOcr(QueuedOcrIssue.Worker); return null; }
                _requests++;
                bool offered = _compiled && (kind is "pdf" or "tiff");
                OcrBorrowEvidence.Worker(_compiled);
                using var lease = new OcrPageLease(offered, MaxOcrPdfPages*2,
                    () => TryBorrowPageSlot(token), ReleasePageSlot);
                try
                {
                    bool prefetch = _compiled && kind == "pdf" && Environment.ProcessorCount >= 4 &&
                        IndexMemoryPressure.Read().Free >= 1_536L * 1024 * 1024;
                    _in.WriteLine(JsonSerializer.Serialize(new { Path = path, Kind = kind, Pages = pages, PairLanguages = offered, Prefetch = prefetch }));
                    var result = new List<OcrPage>();
                    int lastPage = 0;
                    var watch = Stopwatch.StartNew();
                    string? line;
                    while ((line = ReadResponse(token)) is not null)
                    {
                        if (watch.Elapsed > TimeSpan.FromMinutes(10))
                        { Kill(); RecordOcr(QueuedOcrIssue.Worker); return null; }
                        OcrPageLeaseAction leaseAction=lease.Receive(line,out string? reply);
                        if (leaseAction==OcrPageLeaseAction.Handled)
                        {
                            if (reply!=null) _in.WriteLine(reply);
                            continue;
                        }
                        if (leaseAction==OcrPageLeaseAction.Invalid || lease.Held)
                        { Kill(); RecordOcr(QueuedOcrIssue.Worker); return null; }
                        if (line == "@@END@@") return result;
                        if (line == "@@ERR@@") { RecordOcr(QueuedOcrIssue.Retry); return null; }
                        if (line == "@@INVALID@@") { RecordOcr(QueuedOcrIssue.Invalid); return result; }
                        if (line == "@@RESOURCE@@")
                            throw new IOException("Windows OCR could not finish because a storage or memory operation failed.");
                        if (result.Count >= MaxOcrPdfPages || watch.Elapsed > TimeSpan.FromMinutes(10))
                        { Kill(); RecordOcr(QueuedOcrIssue.Worker); return null; }
                        var output = JsonSerializer.Deserialize<OcrPage>(line);
                        if (output is null || output.Number <= lastPage || output.Text is null)
                        { Kill(); RecordOcr(QueuedOcrIssue.Worker); return null; }
                        lastPage = output.Number;
                        // Keep line breaks for preview/find, while normalizing OCR's CJK word spacers.
                        var text = Regex.Replace(output.Text, @"(?<=[\u4e00-\u9fff])[ \t]+(?=[\u4e00-\u9fff])", "");
                        result.Add(output with { Text = Clean(text) });
                    }
                    Kill();
                    RecordOcr(QueuedOcrIssue.Worker);
                    return null;
                }
                catch (OperationCanceledException)
                {
                    Kill();
                    throw;
                }
                catch (IndexMemoryPressureException) { Kill(); throw; }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException ||
                    ex is IOException && (uint)(ex.HResult & 0xffff) is 109 or 232 or 233)
                {
                    Kill();
                    RecordOcr(QueuedOcrIssue.Worker);
                    return null;
                }
            }

            private string? ReadResponse(CancellationToken token)
            {
                var pending=_out.ReadLineAsync();
                long started=Environment.TickCount64;
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    IndexDiskSpace.CheckPauseSignal();
                    long now=Environment.TickCount64;
                    if(now-_lastMemoryCheck>=250)
                    {
                        _lastMemoryCheck=now;
                        _p.Refresh();
                        if(_p.HasExited)return pending.WaitAsync(token).GetAwaiter().GetResult();
                        _lowSamples=_p.PrivateMemorySize64>512*RebuildFlow.MiB && IndexMemoryPressure.Read().Free<192*RebuildFlow.MiB?_lowSamples+1:0;
                        if(_lowSamples>=3)throw new IndexMemoryPressureException();
                    }
                    if(now-started>120_000)return null;
                    try{return pending.WaitAsync(TimeSpan.FromMilliseconds(250),token).GetAwaiter().GetResult();}
                    catch(TimeoutException){}
                }
            }

            private static string? ReadLineTimeout(StreamReader reader, int ms, CancellationToken token)
            {
                try { return reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(ms), token).GetAwaiter().GetResult(); }
                catch (TimeoutException) { return null; }
            }

            private void Kill()
            {
                _dead = true;
                try { if (!_p.HasExited) _p.Kill(entireProcessTree:true); } catch { }
            }

            public void Dispose()
            {
                _dead = true;
                try { _in.Dispose(); } catch { }
                try { if (!_p.HasExited) _p.Kill(entireProcessTree:true); } catch { }
                try { _p.Dispose(); } catch { }
            }
        }
    }

    // ------------------------------------------------------------- archives
    private static string? ExtractArchive(string path, bool ocr)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length <= 0) return null;
        try
        {
            using var archive = SharpCompress.Archives.ArchiveFactory.OpenArchive(path);
            var sb = new StringBuilder();
            int count = 0;
            foreach (var entry in archive.Entries)
            {
                _indexToken.Value.ThrowIfCancellationRequested();
                if (count >= 400 || sb.Length >= MaxChars) break;
                if (entry.IsDirectory) continue;
                string name = entry.Key ?? string.Empty;
                string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                bool single = Path.GetExtension(path).ToLowerInvariant() is ".gz" or ".bz2" or ".xz";
                if (single && ext.Length == 0) ext = Path.GetExtension(Path.GetFileNameWithoutExtension(path)).TrimStart('.').ToLowerInvariant();
                bool supported = SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
                if ((!single && !supported) || ArchiveExts.Contains(ext)) continue;
                try
                {
                    using var stream = entry.OpenEntryStream();
                    using var ms = new MemoryStream();
                    var buf = new byte[64 * 1024];
                    long total = 0;
                    // caps: 16MB per entry inside archives
                    while (total < 16 * 1024 * 1024)
                    {
                        int n = stream.Read(buf, 0, Math.Min(buf.Length, (int)(16 * 1024 * 1024 - total)));
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        total += n;
                    }
                    if (ms.Length == 0) continue;
                    if (single && !supported) return DecodeText(ms.ToArray());
                    string? text = ExtractBytes(ms.ToArray(), ext, ocr && ms.Length <= MaxImageBytes);
                    if (single) return text;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.Append("\n===== ").Append(name).Append(" =====\n").Append(text).Append('\n');
                        count++;
                    }
                }
                catch(OperationCanceledException){throw;}
                catch(IndexMemoryPressureException){throw;}
                catch { }
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
        catch(OperationCanceledException){throw;}
        catch(IndexMemoryPressureException){throw;}
        catch { return null; }
    }

    private static string ExtractZipTexts(string path, Func<string, bool> want)
    {
        var sb = new StringBuilder();
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries)
            {
                if (sb.Length >= MaxChars) break;
                string lname = e.FullName.ToLowerInvariant();
                if (!lname.EndsWith(".xhtml") && !lname.EndsWith(".html") && !lname.EndsWith(".htm") &&
                    !lname.EndsWith(".xml") && !lname.EndsWith(".json") && !lname.EndsWith(".txt")) continue;
                if (!want(lname)) continue;
                if (e.Length <= 0 || e.Length > 8 * 1024 * 1024) continue;
                try
                {
                    using var s = e.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    string txt = DecodeText(ms.ToArray());
                    if (lname.EndsWith(".xml") || lname.EndsWith(".xhtml") || lname.EndsWith(".html") || lname.EndsWith(".htm"))
                        txt = StripHtml(txt);
                    if (txt.Trim().Length > 0) sb.AppendLine(txt.Trim());
                }
                catch { }
            }
        }
        catch { }
        return sb.ToString();
    }

    private static string? TryZipXml(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 4) return null;
            Span<byte> head = stackalloc byte[2];
            fs.Read(head);
            if (head[0] != 'P' || head[1] != 'K') return null;
            fs.Position = 0;
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var sb = new StringBuilder();
            foreach (var e in zip.Entries)
            {
                if (sb.Length >= MaxChars) break;
                string n = e.FullName.ToLowerInvariant();
                if (!n.EndsWith(".xml")) continue;
                if (e.Length <= 0 || e.Length > 8 * 1024 * 1024) continue;
                try
                {
                    using var s = e.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    string txt = StripHtml(DecodeText(ms.ToArray()));
                    if (txt.Trim().Length > 0) sb.AppendLine(txt.Trim());
                }
                catch { }
            }
            return sb.ToString();
        }
        catch { return null; }
    }

    // ------------------------------------------------------------- markup/utils
    public static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var timeout = TimeSpan.FromSeconds(2);
        string s = Regex.Replace(html, @"(?is)<(script|style|noscript)\b[^>]*>.*?</\1\s*>", "", RegexOptions.None, timeout);
        s = Regex.Replace(s, @"(?s)<!--.*?-->", "", RegexOptions.None, timeout);
        s = Regex.Replace(s, @"(?s)<[^>]+>", "", RegexOptions.None, timeout);
        return Clean(System.Net.WebUtility.HtmlDecode(s));
    }

    private static string ExtractEml(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        // keep headers + body; strip html tags if the mail is html
        var sb = new StringBuilder();
        foreach (var block in Regex.Split(raw, @"(?im)^--[^\r\n]{6,}$"))
        {
            string part = block;
            int idx = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx < 0) idx = part.IndexOf("\n\n", StringComparison.Ordinal);
            string body = idx >= 0 ? part.Substring(idx).Trim() : part.Trim();
            if (Regex.IsMatch(body, @"(?i)<html|<body|<div|<p>")) body = StripHtml(body);
            body = Regex.Replace(body, @"(?im)^(content-type|content-transfer-encoding|content-disposition|mime-version|boundary|charset)=?.*$", " ");
            if (body.Trim().Length > 0) sb.AppendLine(body.Trim());
        }
        return sb.ToString();
    }

    private static string ReadRtf(string path)
    {
        using var text=new StreamReader(path,Encoding.Latin1,true,32*1024);
        return ReadRtf(text,_indexToken.Value);
    }

    internal static string ReadRtf(TextReader text,CancellationToken token)
    {
        var cleaner=new BoundedPlain.Prefix(MaxChars);
        var buf=new char[4096];
        var scratch=new char[4096];
        int used=0,at=0,end=0;
        int Peek()
        {
            if(at<end)return scratch[at];
            token.ThrowIfCancellationRequested();
            if(token.CanBeCanceled)IndexDiskSpace.CheckPauseSignal();
            end=text.Read(scratch,0,scratch.Length);at=0;
            return end>0?scratch[0]:-1;
        }
        int Next(){int x=Peek();if(x>=0)at++;return x;}
        void Emit(char c){buf[used++]=c;if(used==buf.Length){cleaner.Feed(buf);used=0;}}
        var stack=new Stack<bool>();
        bool skip=false;
        int uc=1,uSkip=0;
        Span<char> word=stackalloc char[16];
        Span<char> pair=stackalloc char[2];
        while(Next() is int ch && ch>=0)
        {
            char c=(char)ch;
            if(c=='{'){stack.Push(skip);skip=false;continue;}
            if(c=='}'){skip=stack.Count>0&&stack.Pop();continue;}
            if(c=='\r'||c=='\n')continue;
            if(c!='\\'){if(uSkip>0)uSkip--;else if(!skip)Emit(c);continue;}
            int n=Peek();if(n<0)break;
            char k=(char)n;
            if(char.IsLetter(k))
            {
                int len=0;bool longName=false;
                while((n=Peek())>=0 && char.IsLetter((char)n)){Next();if(len<word.Length)word[len++]=(char)n;else longName=true;}
                bool negative=Peek()=='-';if(negative)Next();
                bool any=false,invalid=false;long magnitude=0;
                while((n=Peek())>=0 && char.IsDigit((char)n))
                {
                    Next();any=true;
                    if(n<'0'||n>'9'||magnitude>2147483648L){invalid=true;continue;}
                    magnitude=magnitude*10+n-'0';
                }
                bool hasParam=any&&!invalid&&magnitude<=(negative?2147483648L:int.MaxValue);
                int param=hasParam?(int)(negative?-magnitude:magnitude):0;
                if(Peek()==' ')Next();
                if(longName)continue;
                var w=word[..len];
                if(w is "fonttbl" or "colortbl" or "stylesheet" or "info" or "pict" or "object" or "listtable" or "fldinst" or "generator")
                {skip=true;continue;}
                if(skip)continue;
                if(w is "par" or "line" or "sect")Emit('\n');
                else if(w is "tab")Emit('\t');
                else if(w is "uc" && hasParam)uc=param;
                else if(w is "u" && hasParam){if(param>=0)Emit((char)param);else if(param>=-32768)Emit((char)(param+65536));uSkip=uc;}
                continue;
            }
            Next();
            if(k is '{' or '}' or '\\'){if(!skip&&uSkip==0)Emit(k);else if(uSkip>0)uSkip--;}
            else if(k=='*')skip=true;
            else if(k=='\'')
            {
                int a=Next(),b=Next();
                if(b>=0)
                {
                    pair[0]=(char)a;pair[1]=(char)b;
                    if(byte.TryParse(pair,System.Globalization.NumberStyles.HexNumber,null,out byte val))
                    {if(!skip&&uSkip==0)Emit((char)val);else if(uSkip>0)uSkip--;}
                }
            }
            else if(k is '\r' or '\n'){if(!skip)Emit('\n');}
        }
        cleaner.Feed(buf.AsSpan(0,used));
        return cleaner.Finish(static (b,n)=>b.ToString(0,n));
    }

    private static string BestEffortStrings(string path)
    {
        try
        {
            using var source=File.OpenRead(path);
            return BinaryTextRuns.Read(source,Math.Min(source.Length,32L*1024*1024),MaxChars,_indexToken.Value);
        }
        catch(OperationCanceledException){throw;}
        catch(IndexMemoryPressureException){throw;}
        catch{return string.Empty;}
    }
}
