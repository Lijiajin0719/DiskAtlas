using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DiskAtlas.Core.Content;

internal static class DocumentParts
{
    private const int PartBudget = 64 << 20;
    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        MaxCharactersInDocument = PartBudget
    };

    private static IEnumerable<XElement> Elements(ZipArchiveEntry entry, string name)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != name) continue;
            using var subtree = reader.ReadSubtree();
            yield return XElement.Load(subtree, LoadOptions.PreserveWhitespace);
        }
    }

    private static string Runs(XElement item) =>
        string.Concat(item.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value));

    private static string Cell(XElement cell, List<string> shared)
    {
        string? value = cell.Elements().FirstOrDefault(t => t.Name.LocalName == "v")?.Value;
        return (string?)cell.Attribute("t") switch
        {
            "s" => int.TryParse(value, out int n) && (uint)n < (uint)shared.Count ? shared[n] : "",
            "inlineStr" => Runs(cell),
            "b" when value is not null => value == "1" ? "TRUE" : "FALSE",
            _ => value ?? ""
        };
    }

    private static int Number(ZipArchiveEntry entry)
    {
        var m = Regex.Match(entry.Name, @"(\d+)\.xml$");
        return int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    }

    public static string Extract(string path, string extension)
    {
        using var zip = ZipFile.OpenRead(path);
        var text = new StringBuilder();
        long left = 512L << 20;
        bool Admit(ZipArchiveEntry e)
        {
            if (e.Length > PartBudget || e.Length > left || text.Length >= ContentFormats.MaxChars) return false;
            left -= e.Length;
            return true;
        }
        if (extension[0] == 'x')
        {
            var shared = new List<string>();
            if (zip.GetEntry("xl/sharedStrings.xml") is { } strings && Admit(strings))
                foreach (var item in Elements(strings, "si")) shared.Add(Runs(item));
            if (zip.GetEntry("xl/workbook.xml") is { } book && Admit(book))
            {
                var names = Elements(book, "sheet").Select(x => (string?)x.Attribute("name")).Where(s => !string.IsNullOrEmpty(s));
                text.AppendJoin(' ', names).Append('\n');
            }
            foreach (var sheet in zip.Entries.Where(e => Regex.IsMatch(e.FullName, @"^xl/worksheets/sheet\d+\.xml$")).OrderBy(Number))
            {
                if (!Admit(sheet)) continue;
                foreach (var row in Elements(sheet, "row"))
                {
                    var values = row.Elements().Where(c => c.Name.LocalName == "c").Select(c => Cell(c, shared)).Where(s => s.Length != 0);
                    int start = text.Length;
                    text.AppendJoin('\t', values);
                    if (text.Length != start) text.Append('\n');
                    if (text.Length >= ContentFormats.MaxChars) break;
                }
            }
        }
        else
        {
            bool slides = extension[0] == 'p';
            var entries = slides
                ? zip.Entries.Where(e => Regex.IsMatch(e.FullName, @"^ppt/(slides/slide|notesSlides/notesSlide)\d+\.xml$"))
                    .OrderBy(e => e.FullName.StartsWith("ppt/notes", StringComparison.Ordinal)).ThenBy(Number)
                : zip.Entries.Where(e => Regex.IsMatch(e.FullName, @"^word/(document|header\d*|footer\d*|footnotes|endnotes|comments)\.xml$"))
                    .OrderBy(e => e.Name != "document.xml").ThenBy(e => e.Name, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (!Admit(entry)) continue;
                foreach (var item in Elements(entry, "p"))
                {
                    int start = text.Length;
                    foreach (var part in item.Descendants())
                    {
                        switch (part.Name.LocalName)
                        {
                            case "t": text.Append(part.Value); break;
                            case "tab" when !slides: text.Append('\t'); break;
                            case "br": case "cr" when !slides: text.Append('\n'); break;
                        }
                    }
                    if (!slides || text.Length != start) text.Append('\n');
                    if (text.Length >= ContentFormats.MaxChars) break;
                }
            }
        }
        return ContentFormats.Clean(text.ToString());
    }

    public static string XmlText(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, XmlSettings);
        var text = new StringBuilder();
        while (reader.Read() && text.Length < ContentFormats.MaxChars)
        {
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA)) continue;
            string value = reader.Value.Trim();
            if (value.Length != 0) text.Append(value).Append(' ');
        }
        return ContentFormats.Clean(text.ToString());
    }
}
