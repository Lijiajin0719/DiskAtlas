using System.Text;
using DiskAtlas.Infra;
using UglyToad.PdfPig;

namespace DiskAtlas.Core.Content;

public static partial class ContentFormats
{
    private const int MaxNativePdfPages = 600;
    private const int MaxOcrPdfPages = 96;
    private const int PdfOcrRevision = 1;
    private const int RasterOcrRevision = 1;
    private const int ArchiveOcrRevision = 1;

    private sealed record PdfIndexPage(int Number, string Text, bool Scan);
    private sealed record PdfIndexPlan(List<PdfIndexPage> Pages, bool RendererFallback);
    private sealed record OcrPage(int Number, string Text);

    internal static int OcrRevisionFor(ReadOnlySpan<char> ext, bool enabled)
    {
        if (!enabled) return 0;
        if (ext.Equals("pdf", StringComparison.OrdinalIgnoreCase)) return PdfOcrRevision;
        if (OcrOfficeContainer(ext)) return EmbeddedOfficeRevision;
        foreach (string image in ImageExts)
            if (ext.Equals(image, StringComparison.OrdinalIgnoreCase)) return RasterOcrRevision;
        // Archive raster text depends on OCR even though it is embedded in the inline body.
        foreach (string archive in ArchiveExts)
            if (ext.Equals(archive, StringComparison.OrdinalIgnoreCase)) return ArchiveOcrRevision;
        return 0;
    }

    // Run the inexpensive PDF text layer pass before placing any raster work on the OCR queue.
    internal static string? ExtractPdfForIndex(string path, bool prepareOcr, CancellationToken token, out bool queue)
    {
        queue = false;
        if (!prepareOcr) return Truncate(ExtractPdf(path), MaxChars);
        var plan = ReadPdfIndexPlan(path, token);
        if (plan is null) return null;
        queue = plan.RendererFallback || plan.Pages.Any(x => x.Scan);
        return MergePdfIndexPages(plan.Pages, [], headings: false);
    }

    internal static string? ExtractQueuedDocument(string path, string ext, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ext == "pdf")
        {
            var plan = ReadPdfIndexPlan(path, token);
            if (plan is null)
            {
                long size = new FileInfo(path).Length;
                RecordOcr(size == 0 ? QueuedOcrIssue.Invalid :
                    size > MaxPdfBytes ? QueuedOcrIssue.SizeLimit : QueuedOcrIssue.Retry);
                return null;
            }
            // If PdfPig could not parse the directory, try the Windows renderer independently.
            int[] pages = plan.RendererFallback
                ? []
                : plan.Pages.Where(x => x.Scan).Select(x => x.Number).Take(MaxOcrPdfPages).ToArray();
            if (!plan.RendererFallback && pages.Length == 0)
                return MergePdfIndexPages(plan.Pages, [], headings: false);
            var recognition = WinOcr.ReadPages(path, "pdf", pages, token);
            return recognition is null ? null : MergePdfIndexPages(plan.Pages, recognition, headings: true);
        }

        if (OcrOfficeContainer(ext)) return ExtractOfficeMedia(path, ext, token);
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if (info.Length == 0) { RecordOcr(QueuedOcrIssue.Invalid); return null; }
        if (info.Length > MaxImageBytes) { RecordOcr(QueuedOcrIssue.SizeLimit); return null; }
        return Truncate(WinOcr.OcrFile(path, token), MaxChars);
    }

    private static bool HasPdfHeader(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Permit a short preamble like tolerant PDF readers, but do not send extension-only
            // garbage to WinRT, where it would linger in the pending OCR retry queue.
            const int scanBytes = 1024;
            Span<byte> prefix = stackalloc byte[scanBytes + 8];
            int read = file.ReadAtLeast(prefix, prefix.Length, false);
            for (int i = 0; i < scanBytes && i+8 <= read; i++)
            {
                if (prefix[i] != (byte)'%' || !prefix.Slice(i,5).SequenceEqual("%PDF-"u8)) continue;
                if ((uint)(prefix[i+5] - (byte)'0') <= 9 && prefix[i+6] == (byte)'.' &&
                    (uint)(prefix[i+7] - (byte)'0') <= 9) return true;
            }
            return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static PdfIndexPlan? ReadPdfIndexPlan(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (new FileInfo(path) is not { Exists: true, Length: > 0 and <= MaxPdfBytes } || !HasPdfHeader(path)) return null;
        var pages = new List<PdfIndexPage>();
        int chars = 0;
        try
        {
            using var document = PdfDocument.Open(path, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            int limit = Math.Min(document.NumberOfPages, MaxNativePdfPages);
            for (int n = 1; n <= limit && chars < MaxChars; n++)
            {
                token.ThrowIfCancellationRequested();
                string text = "";
                bool scan = true;
                try
                {
                    var page = document.GetPage(n);
                    text = Clean(page.Text ?? "");
                    // A page with native text can still contain a scan, for example a typed report heading
                    // above a scanned page. Allow even small figures but ignore decorative icon-sized rasters.
                    int visibleCharacters = text.Length < 24 ? text.Count(char.IsLetterOrDigit) : text.Length;
                    scan = visibleCharacters < 4 || page.GetImages().Any(image =>
                        image.WidthInSamples >= 64 && image.HeightInSamples >= 24 &&
                        Math.Abs(image.BoundingBox.Width * image.BoundingBox.Height) >= Math.Max(48, Math.Abs(page.Width * page.Height) * .002));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                pages.Add(new(n, text, scan));
                chars += text.Length;
            }
            return new(pages, false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return new(pages, true); }
    }

    private static string MergePdfIndexPages(List<PdfIndexPage> native, List<OcrPage> recognized, bool headings)
    {
        Dictionary<int, string> basePages = native.ToDictionary(x => x.Number, x => x.Text);
        Dictionary<int, string> rasterPages = recognized.ToDictionary(x => x.Number, x => x.Text);
        var body = new StringBuilder();
        foreach (int n in basePages.Keys.Union(rasterPages.Keys).Order())
        {
            string original = basePages.GetValueOrDefault(n, "");
            string raster = rasterPages.GetValueOrDefault(n, "");
            string extra = RemoveAlreadyInPdf(raster, original);
            if (original.Length == 0 && extra.Length == 0) continue;
            if (headings) body.AppendLine(L10n.T($"【第 {n} 页】", $"[Page {n}]"));
            if (original.Length != 0) body.AppendLine(original);
            if (extra.Length != 0) body.AppendLine(extra);
            body.AppendLine();
            if (body.Length >= MaxChars) break;
        }
        return Clean(body.ToString());
    }

    private static string RemoveAlreadyInPdf(string recognition, string native)
    {
        if (recognition.Length == 0 || native.Length == 0) return recognition;
        string baseline = ComparisonKey(native);
        var additional = new StringBuilder();
        foreach (string line in recognition.Split('\n'))
        {
            string candidate = line.Trim();
            if (candidate.Length == 0) continue;
            string key = ComparisonKey(candidate);
            if (key.Length != 0 && baseline.Contains(key, StringComparison.Ordinal)) continue;
            additional.AppendLine(candidate);
        }
        return additional.ToString().Trim();
    }

    private static string ComparisonKey(string value)
    {
        var key = new StringBuilder(value.Length);
        foreach (char ch in value)
            if (char.IsLetterOrDigit(ch)) key.Append(char.ToUpperInvariant(ch));
        return key.ToString();
    }

    private static string ImagePageText(List<OcrPage> pages)
    {
        if (pages.Count <= 1) return pages.Count == 0 ? "" : pages[0].Text;
        var result = new StringBuilder();
        foreach (var page in pages)
        {
            if (page.Text.Length == 0) continue;
            result.AppendLine(L10n.T($"【第 {page.Number} 页】", $"[Page {page.Number}]"));
            result.AppendLine(page.Text).AppendLine();
            if (result.Length >= MaxChars) break;
        }
        return Clean(result.ToString());
    }
}
