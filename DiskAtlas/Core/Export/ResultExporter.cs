using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Export;

public enum ResultExportFormat
{
    Csv = 0,
    Tsv = 1,
    Txt = 2,
    Json = 3,

    /// <summary>Everything file list (EFU): five CSV columns, importable by Everything.</summary>
    Efu = 4,
}

/// <summary>Result export with no third-party dependencies.</summary>
public static class ResultExporter
{
    public static ResultExportFormat FormatFromPath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".tsv" => ResultExportFormat.Tsv,
            ".txt" => ResultExportFormat.Txt,
            ".json" => ResultExportFormat.Json,
            ".efu" => ResultExportFormat.Efu,
            _ => ResultExportFormat.Csv,
        };

    public static string DefaultExtension(ResultExportFormat format) => format switch
    {
        ResultExportFormat.Tsv => "tsv",
        ResultExportFormat.Txt => "txt",
        ResultExportFormat.Json => "json",
        ResultExportFormat.Efu => "efu",
        _ => "csv",
    };

    /// <summary>Writes a temp file and swaps it in atomically, so a failure leaves no partial file.</summary>
    public static void Export(
        string path,
        IReadOnlyList<SearchHit> hits,
        IReadOnlyList<ColumnLayout> columns,
        ResultExportFormat format,
        CancellationToken ct = default)
    {
        string temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                switch (format)
                {
                    case ResultExportFormat.Txt:
                        WriteTxt(stream, hits, ct);
                        break;
                    case ResultExportFormat.Json:
                        WriteJson(stream, hits, columns, ct);
                        break;
                    case ResultExportFormat.Efu:
                        WriteEfu(stream, hits, ct);
                        break;
                    case ResultExportFormat.Tsv:
                        WriteDelimited(stream, hits, columns, '\t', ct);
                        break;
                    default:
                        WriteDelimited(stream, hits, columns, ',', ct);
                        break;
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // A leftover temp file is harmless.
            }

            throw;
        }
    }

    /// <summary>Same formatting as <see cref="Export"/>, returned as a string.</summary>
    public static string Build(
        IReadOnlyList<SearchHit> hits,
        IReadOnlyList<ColumnLayout> columns,
        ResultExportFormat format,
        CancellationToken ct = default)
    {
        using var stream = new MemoryStream();
        switch (format)
        {
            case ResultExportFormat.Txt:
                WriteTxt(stream, hits, ct);
                break;
            case ResultExportFormat.Json:
                WriteJson(stream, hits, columns, ct);
                break;
            case ResultExportFormat.Efu:
                WriteEfu(stream, hits, ct);
                break;
            case ResultExportFormat.Tsv:
                WriteDelimited(stream, hits, columns, '\t', ct);
                break;
            default:
                WriteDelimited(stream, hits, columns, ',', ct);
                break;
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteTxt(Stream stream, IReadOnlyList<SearchHit> hits, CancellationToken ct)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
        for (int i = 0; i < hits.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            writer.WriteLine(hits[i].Path);
        }
    }

    private static void WriteDelimited(
        Stream stream,
        IReadOnlyList<SearchHit> hits,
        IReadOnlyList<ColumnLayout> columns,
        char separator,
        CancellationToken ct)
    {
        // Excel decodes BOM-less CSV/TSV as ANSI; the UTF-8 BOM is what keeps non-ASCII intact.
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 1 << 16, leaveOpen: true);

        var visible = VisibleColumns(columns);
        writer.WriteLine(string.Join(separator, visible.Select(c => Escape(c.Title, separator))));

        for (int i = 0; i < hits.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var hit = hits[i];
            var values = visible.Select(column => Escape(CellValue(hit, column.Name), separator));
            writer.WriteLine(string.Join(separator, values));
        }
    }

    private static void WriteJson(
        Stream stream,
        IReadOnlyList<SearchHit> hits,
        IReadOnlyList<ColumnLayout> columns,
        CancellationToken ct)
    {
        var visible = VisibleColumns(columns);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartArray();

        for (int i = 0; i < hits.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var hit = hits[i];
            writer.WriteStartObject();
            foreach (var column in visible)
            {
                string name = column.Name.ToLowerInvariant();
                switch (name)
                {
                    case "size":
                        writer.WriteNumber(column.Name, Math.Max(0, hit.Node.Size));
                        break;
                    case "modified":
                        writer.WriteString(column.Name, FormatTime(hit.Node.Modified));
                        break;
                    case "created":
                        writer.WriteString(column.Name, FormatTime(hit.Node.Created));
                        break;
                    case "type":
                        writer.WriteString(column.Name, hit.Node.IsDirectory ? "文件夹" : "文件");
                        break;
                    case "ext":
                        writer.WriteString(column.Name, VolumeIndex.ExtensionOf(hit.Path));
                        break;
                    case "drive":
                        writer.WriteString(column.Name, hit.Letter.ToString());
                        break;
                    case "attributes":
                        writer.WriteString(column.Name, AttributesOf(hit));
                        break;
                    case "path":
                        writer.WriteString(column.Name, hit.Path);
                        break;
                    case "name":
                        writer.WriteString(column.Name, hit.Name);
                        break;
                    default:
                        writer.WriteString(column.Name, CellValue(hit, column.Name));
                        break;
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();
    }

    /// <summary>
    /// EFU: Everything's file list, fixed header Filename,Size,Date Modified,Date Created,Attributes;
    /// times are FILETIME and attributes raw FILE_ATTRIBUTE values.
    /// </summary>
    private static void WriteEfu(Stream stream, IReadOnlyList<SearchHit> hits, CancellationToken ct)
    {
        // EFU must stay BOM-less: with a BOM Everything reads the first column as "\uFEFFFilename".
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 1 << 16, leaveOpen: true);
        writer.WriteLine("Filename,Size,Date Modified,Date Created,Attributes");

        for (int i = 0; i < hits.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var hit = hits[i];
            string size = Math.Max(0, hit.Node.Size).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string modified = Math.Max(0, hit.Node.Modified).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string created = Math.Max(0, hit.Node.Created).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string attributes = EfuAttributes(hit).ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Filename is always quoted; Everything reads it back the same way.
            string quotedPath = "\"" + hit.Path.Replace("\"", "\"\"") + "\"";
            writer.WriteLine($"{quotedPath},{size},{modified},{created},{attributes}");
        }
    }

    private static List<ColumnLayout> VisibleColumns(IReadOnlyList<ColumnLayout> columns)
    {
        var visible = columns.Where(c => c.Visible).OrderBy(c => c.Order).ToList();
        if (visible.Count == 0)
        {
            visible.Add(new ColumnLayout { Name = "name", Title = L10n.T("名称", "Name") });
            visible.Add(new ColumnLayout { Name = "path", Title = L10n.T("路径", "Path") });
        }

        return visible;
    }

    private static string CellValue(SearchHit hit, string columnName) => columnName.ToLowerInvariant() switch
    {
        "name" => hit.Name,
        "path" => hit.Path,
        "size" => hit.Node.Size < 0 ? string.Empty : FormatSize(hit.Node.Size),
        "modified" => FormatTime(hit.Node.Modified),
        "created" => FormatTime(hit.Node.Created),
        "type" => hit.Node.IsDirectory ? "文件夹" : "文件",
        "ext" => VolumeIndex.ExtensionOf(hit.Path),
        "drive" => hit.Letter.ToString(),
        "attributes" => AttributesOf(hit),
        _ => string.Empty,
    };

    private static string FormatTime(long fileTime) =>
        fileTime <= 0 ? string.Empty : DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>Same semantics as the grid's attributes column; reads index bits only, no disk probing.</summary>
    public static string AttributesOf(in SearchHit hit)
    {
        var parts = new List<string>(6);
        var node = hit.Node;
        if (node.IsDirectory) parts.Add("目录");
        if ((node.Flags & NodeFlags.IsHidden) != 0) parts.Add("隐藏");
        if ((node.Flags & NodeFlags.IsSystem) != 0) parts.Add("系统");
        if ((node.Flags & NodeFlags.IsCompressed) != 0) parts.Add("压缩");
        if ((node.Flags & NodeFlags.IsSymlink) != 0) parts.Add("链接");
        if (node.IsOffline) parts.Add("离线");
        if (node.IsEncrypted) parts.Add("加密");
        if (node.IsSparse) parts.Add("稀疏");
        if (node.IsCloudPlaceholder) parts.Add("云占位");
        if (node.IsNotContentIndexed) parts.Add("不索引");
        return parts.Count == 0 ? "普通" : string.Join(" ", parts);
    }

    private static uint EfuAttributes(in SearchHit hit)
    {
        const uint FileAttributeDirectory = 0x10;
        const uint FileAttributeHidden = 0x2;
        const uint FileAttributeSystem = 0x4;
        const uint FileAttributeCompressed = 0x800;
        const uint FileAttributeReparsePoint = 0x400;
        const uint FileAttributeOffline = 0x1000;
        const uint FileAttributeEncrypted = 0x4000;
        const uint FileAttributeSparse = 0x200;
        const uint FileAttributeNotContentIndexed = 0x2000;

        uint attributes = 0;
        var node = hit.Node;
        if (node.IsDirectory) attributes |= FileAttributeDirectory;
        if ((node.Flags & NodeFlags.IsHidden) != 0) attributes |= FileAttributeHidden;
        if ((node.Flags & NodeFlags.IsSystem) != 0) attributes |= FileAttributeSystem;
        if ((node.Flags & NodeFlags.IsCompressed) != 0) attributes |= FileAttributeCompressed;
        if ((node.Flags & NodeFlags.IsSymlink) != 0) attributes |= FileAttributeReparsePoint;
        if (node.IsOffline) attributes |= FileAttributeOffline;
        if (node.IsEncrypted) attributes |= FileAttributeEncrypted;
        if (node.IsSparse) attributes |= FileAttributeSparse;
        if (node.IsNotContentIndexed) attributes |= FileAttributeNotContentIndexed;
        return attributes;
    }

    /// <summary>
    /// Quotes values containing the separator, quotes or newlines, doubling inner quotes.
    /// TSV has no standard quoting, so tabs and newlines collapse to spaces instead.
    /// </summary>
    private static string Escape(string value, char separator)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (separator == '\t')
        {
            return value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        bool needsQuote = value.IndexOf(separator) >= 0 || value.IndexOf('"') >= 0 ||
                          value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0;
        if (!needsQuote)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>Human-readable size (B/KB/MB/GB/TB, one decimal), matching the grid.</summary>
    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }
}
