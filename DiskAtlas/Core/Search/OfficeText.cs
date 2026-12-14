using System.IO.Compression;
using System.Text;
using System.Xml;

namespace DiskAtlas.Core.Search;

/// <summary>
/// Office/ODF text extraction using BCL only: whitelisted XML entries, 8 MB per entry and 2M chars total,
/// DTDs ignored, XmlResolver null, and every failure treated as "no text".
/// </summary>
public static class OfficeText
{
    public static readonly string[] Extensions =
    {
        "docx", "docm", "dotx", "xlsx", "xlsm", "xltx", "pptx", "pptm", "potx",
        "odt", "ods", "odp",
    };

    private const long MaxEntryBytes = 8L * 1024 * 1024;
    private const int MaxChars = 2_000_000;

    public static bool IsSupported(string extension) =>
        extension.Length > 0 && Array.IndexOf(Extensions, extension) >= 0;

    /// <summary>Extracted text, or null when unsupported/corrupt/encrypted/over quota; paragraphs joined by spaces.</summary>
    public static string? TryExtract(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            var builder = new StringBuilder(16 * 1024);
            int totalChars = 0;

            foreach (var entry in archive.Entries)
            {
                if (!ShouldRead(extension, entry.FullName))
                {
                    continue;
                }

                if (entry.Length <= 0 || entry.Length > MaxEntryBytes)
                {
                    continue;
                }

                using var entryStream = entry.Open();
                totalChars += AppendXmlText(entryStream, builder, MaxChars - totalChars);
                if (totalChars >= MaxChars)
                {
                    break;
                }
            }

            return builder.Length == 0 ? null : builder.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Whitelisted body entries (document.xml, shared strings, slides, content.xml); images and objects are skipped.</summary>
    private static bool ShouldRead(string extension, string entryName)
    {
        string name = entryName.Replace('\\', '/').ToLowerInvariant();
        return extension switch
        {
            "docx" or "docm" or "dotx" =>
                name == "word/document.xml" ||
                (name.StartsWith("word/header", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)) ||
                (name.StartsWith("word/footer", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)) ||
                name == "word/comments.xml" || name == "word/footnotes.xml" || name == "word/endnotes.xml",

            "xlsx" or "xlsm" or "xltx" =>
                name == "xl/sharedStrings.xml" ||
                (name.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)) ||
                (name.StartsWith("xl/comments", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)) ||
                (name.StartsWith("xl/tables/table", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)),

            "pptx" or "pptm" or "potx" =>
                (name.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)) ||
                (name.StartsWith("ppt/notesSlides/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)),

            "odt" or "ods" or "odp" => name == "content.xml",

            _ => false,
        };
    }

    /// <summary>Collects all text nodes; a space at element ends keeps adjacent runs from merging into fake words.</summary>
    private static int AppendXmlText(Stream stream, StringBuilder builder, int budget)
    {
        if (budget <= 0)
        {
            return 0;
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = false,
        };

        int written = 0;
        using var reader = XmlReader.Create(stream, settings);
        while (reader.Read() && written < budget)
        {
            if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA)
            {
                string value = reader.Value;
                if (value.Length == 0)
                {
                    continue;
                }

                int take = Math.Min(value.Length, budget - written);
                builder.Append(value, 0, take);
                written += take;
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }
        }

        return written;
    }
}
