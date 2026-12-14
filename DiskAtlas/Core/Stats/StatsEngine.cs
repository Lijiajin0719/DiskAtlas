namespace DiskAtlas.Core.Stats;

public enum FileKind
{
    Other,
    File,
    Folder,
    Image,
    Video,
    Audio,
    Document,
    Spreadsheet,
    Presentation,
    Archive,
    Executable,
    Code,
    Database,
    Font,
    System,
}

// Short-lived per sort or volume. Cache misses keep the exact invariant casing rules.
internal sealed class ExtensionCache
{
    private readonly (ReadOnlyMemory<char> Source, string Value)[] _slots = new (ReadOnlyMemory<char>, string)[256];

    internal string Lower(string name, int start)
    {
        var suffix = name.AsSpan(start);
        ref var slot = ref _slots[string.GetHashCode(suffix) & (_slots.Length - 1)];
        if (!suffix.SequenceEqual(slot.Source.Span))
            slot = (name.AsMemory(start), name.Substring(start).ToLowerInvariant());
        return slot.Value;
    }
}

public static class FileClassifier
{
    private readonly struct Extension(string source, int offset) : IEquatable<Extension>
    {
        public string Source { get; } = source;
        private ReadOnlySpan<char> Text => Source.AsSpan(offset);

        public static implicit operator Extension(string text) => new(text, 0);
        public bool Equals(Extension other) => Text.Equals(other.Text, StringComparison.OrdinalIgnoreCase);
        public override bool Equals(object? obj) => obj is Extension other && Equals(other);
        public override int GetHashCode() => string.GetHashCode(Text, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<Extension, FileKind> Map = new()
    {
        ["jpg"] = FileKind.Image,
        ["jpeg"] = FileKind.Image,
        ["png"] = FileKind.Image,
        ["gif"] = FileKind.Image,
        ["bmp"] = FileKind.Image,
        ["webp"] = FileKind.Image,
        ["svg"] = FileKind.Image,
        ["ico"] = FileKind.Image,
        ["tif"] = FileKind.Image,
        ["tiff"] = FileKind.Image,
        ["heic"] = FileKind.Image,
        ["psd"] = FileKind.Image,
        ["raw"] = FileKind.Image,
        ["mp4"] = FileKind.Video,
        ["mkv"] = FileKind.Video,
        ["avi"] = FileKind.Video,
        ["mov"] = FileKind.Video,
        ["wmv"] = FileKind.Video,
        ["flv"] = FileKind.Video,
        ["webm"] = FileKind.Video,
        ["m4v"] = FileKind.Video,
        ["mpg"] = FileKind.Video,
        ["mpeg"] = FileKind.Video,
        ["mp3"] = FileKind.Audio,
        ["wav"] = FileKind.Audio,
        ["flac"] = FileKind.Audio,
        ["aac"] = FileKind.Audio,
        ["ogg"] = FileKind.Audio,
        ["wma"] = FileKind.Audio,
        ["m4a"] = FileKind.Audio,
        ["opus"] = FileKind.Audio,
        ["txt"] = FileKind.Document,
        ["md"] = FileKind.Document,
        ["rtf"] = FileKind.Document,
        ["pdf"] = FileKind.Document,
        ["doc"] = FileKind.Document,
        ["docx"] = FileKind.Document,
        ["xls"] = FileKind.Spreadsheet,
        ["xlsx"] = FileKind.Spreadsheet,
        ["csv"] = FileKind.Spreadsheet,
        ["ods"] = FileKind.Spreadsheet,
        ["ppt"] = FileKind.Presentation,
        ["pptx"] = FileKind.Presentation,
        ["odp"] = FileKind.Presentation,
        ["zip"] = FileKind.Archive,
        ["rar"] = FileKind.Archive,
        ["7z"] = FileKind.Archive,
        ["tar"] = FileKind.Archive,
        ["gz"] = FileKind.Archive,
        ["bz2"] = FileKind.Archive,
        ["xz"] = FileKind.Archive,
        ["cab"] = FileKind.Archive,
        ["iso"] = FileKind.Archive,
        ["exe"] = FileKind.Executable,
        ["msi"] = FileKind.Executable,
        ["bat" ] = FileKind.Executable,
        ["cmd"] = FileKind.Executable,
        ["com"] = FileKind.Executable,
        ["ps1"] = FileKind.Executable,
        ["appx"] = FileKind.Executable,
        ["cs"] = FileKind.Code,
        ["csproj"] = FileKind.Code,
        ["sln"] = FileKind.Code,
        ["c"] = FileKind.Code,
        ["h"] = FileKind.Code,
        ["cpp"] = FileKind.Code,
        ["hpp"] = FileKind.Code,
        ["java"] = FileKind.Code,
        ["kt"] = FileKind.Code,
        ["py"] = FileKind.Code,
        ["js"] = FileKind.Code,
        ["ts"] = FileKind.Code,
        ["tsx"] = FileKind.Code,
        ["jsx"] = FileKind.Code,
        ["html"] = FileKind.Code,
        ["css"] = FileKind.Code,
        ["scss"] = FileKind.Code,
        ["json"] = FileKind.Code,
        ["xml"] = FileKind.Code,
        ["yaml"] = FileKind.Code,
        ["yml"] = FileKind.Code,
        ["rs"] = FileKind.Code,
        ["go"] = FileKind.Code,
        ["rb"] = FileKind.Code,
        ["php"] = FileKind.Code,
        ["swift"] = FileKind.Code,
        ["sql"] = FileKind.Database,
        ["db"] = FileKind.Database,
        ["sqlite"] = FileKind.Database,
        ["mdb"] = FileKind.Database,
        ["accdb"] = FileKind.Database,
        ["duckdb"] = FileKind.Database,
        ["ttf"] = FileKind.Font,
        ["otf"] = FileKind.Font,
        ["fon"] = FileKind.Font,
        ["woff"] = FileKind.Font,
        ["woff2"] = FileKind.Font,
        ["dll"] = FileKind.System,
        ["sys"] = FileKind.System,
        ["drv"] = FileKind.System,
        ["ocx"] = FileKind.System,
        ["lnk"] = FileKind.System,
        ["url"] = FileKind.System,
        ["ini"] = FileKind.System,
        ["inf"] = FileKind.System,
        ["reg"] = FileKind.System,
        ["dmp"] = FileKind.System,
        ["evtx"] = FileKind.System,
    };

    public static FileKind Classify(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return FileKind.Folder;
        }

        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        if (dot < 0 || dot <= slash || dot == path.Length - 1)
        {
            return FileKind.File;
        }

        return Map.TryGetValue(new Extension(path, dot + 1), out var kind) ? kind : FileKind.File;
    }

    /// <summary>Extensions belonging to a kind label (stats drill-down).</summary>
    public static IEnumerable<string> ForKind(string label)
    {
        FileKind target;
        if (label == Label(FileKind.File))
        {
            target = FileKind.File;
        }
        else
        {
            target = FileKind.Other;
            foreach (var kind in Enum.GetValues<FileKind>())
            {
                if (kind != FileKind.Other && Label(kind) == label)
                {
                    target = kind;
                    break;
                }
            }

            if (target == FileKind.Other || target == FileKind.Folder)
            {
                return Array.Empty<string>();
            }
        }

        var result = new List<string>();
        foreach (var pair in Map)
        {
            if (pair.Value == target)
            {
                result.Add(pair.Key.Source);
            }
        }

        return result;
    }

    public static string DisplayLabel(FileKind kind) => DisplayLabel(Label(kind));

    public static string DisplayLabel(string key) => !L10n.IsEnglish ? key : key switch
    {
        "文件夹" => "Folder", "图片" => "Image", "视频" => "Video", "音频" => "Audio",
        "文档" => "Document", "表格" => "Spreadsheet", "演示文稿" => "Presentation",
        "压缩包" => "Archive", "程序" => "Application", "代码" => "Code",
        "数据库" => "Database", "字体" => "Font", "系统" => "System",
        "文件" => "File", "其他" => "Other", _ => key
    };

    public static string Label(FileKind kind) => kind switch
    {
        FileKind.Folder => "文件夹",
        FileKind.Image => "图片",
        FileKind.Video => "视频",
        FileKind.Audio => "音频",
        FileKind.Document => "文档",
        FileKind.Spreadsheet => "表格",
        FileKind.Presentation => "演示文稿",
        FileKind.Archive => "压缩包",
        FileKind.Executable => "程序",
        FileKind.Code => "代码",
        FileKind.Database => "数据库",
        FileKind.Font => "字体",
        FileKind.System => "系统",
        FileKind.File => "文件",
        _ => "其他",
    };
}

public static class SizeBuckets
{
    public static readonly string[] Labels =
    {
        "0 字节",
        "< 1 KB",
        "1 KB - 1 MB",
        "1 MB - 100 MB",
        "100 MB - 1 GB",
        "> 1 GB",
        "未知",
    };

    public static int Index(long size)
    {
        if (size < 0)
        {
            return 6;
        }
        if (size == 0)
        {
            return 0;
        }
        if (size < 1024)
        {
            return 1;
        }
        if (size < 1024 * 1024)
        {
            return 2;
        }
        if (size < 100L * 1024 * 1024)
        {
            return 3;
        }
        if (size < 1024L * 1024 * 1024)
        {
            return 4;
        }
        return 5;
    }

    public static string Label(long size) => Labels[Index(size)];
}

public static class TimeBuckets
{
    public static readonly string[] Labels =
    {
        "今天",
        "昨天",
        "本周",
        "本月",
        "今年",
        "更早",
        "未知",
    };

    private static readonly long MaxFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

    public static int Index(long fileTime) => Index(fileTime, DateTime.Today);

    internal static int Index(long fileTime, DateTime today)
    {
        if (fileTime <= 0 || fileTime > MaxFileTime)
        {
            return 6;
        }

        var time = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
        if (time.Date == today)
        {
            return 0;
        }
        if (time.Date == today.AddDays(-1))
        {
            return 1;
        }
        if (time.Date >= StartOfWeek(today))
        {
            return 2;
        }
        if (time.Year == today.Year && time.Month == today.Month)
        {
            return 3;
        }
        if (time.Year == today.Year)
        {
            return 4;
        }
        return 5;
    }

    public static string Label(long fileTime) => Labels[Index(fileTime)];

    public static DateTime StartOfWeek(DateTime date)
    {
        var day = date.DayOfWeek;
        int delta = day == DayOfWeek.Sunday ? 6 : ((int)day - 1);
        return date.AddDays(-delta).Date;
    }
}

public enum StatsDimension
{
    Kind,
    Extension,
    TopFolder,
    Drive,
    SizeBucket,
    TimeBucket,
}

public sealed class StatsRow
{
    internal StatsDimension? Dimension { get; init; }
    internal string DisplayKey => !L10n.IsEnglish ? Key : Dimension switch
    {
        StatsDimension.Kind => FileClassifier.DisplayLabel(Key),
        StatsDimension.SizeBucket or StatsDimension.TimeBucket => Key switch
        {
            "0 字节" => "0 bytes", "今天" => "Today", "昨天" => "Yesterday",
            "本周" => "This week", "本月" => "This month", "今年" => "This year",
            "更早" => "Earlier", "未知" => "Unknown", _ => Key
        },
        StatsDimension.Extension when Key == "（无扩展名）" => "(No extension)",
        StatsDimension.Extension when Key == "（文件夹）" => "(Folder)",
        _ => Key
    };

    public string Key { get; set; } = string.Empty;
    public long Count { get; set; }
    public long Bytes { get; set; }
    public long Unknown { get; set; }
}

public sealed class StatsReport
{
    public StatsDimension Dimension { get; set; }
    public List<StatsRow> Rows { get; } = new();
    public long TotalCount { get; set; }
    public long TotalBytes { get; set; }
    public long UnknownSize { get; set; }
    public long ElapsedMs { get; set; }
    public long TodayFiles { get; set; }
    public string Error { get; set; } = string.Empty;

    public string DimensionLabel => Dimension switch
    {
        StatsDimension.Kind => L10n.T("类型", "Type"),
        StatsDimension.Extension => L10n.T("扩展名", "Extension"),
        StatsDimension.TopFolder => L10n.T("所在文件夹", "Folder"),
        StatsDimension.Drive => L10n.T("磁盘分区", "Drive"),
        StatsDimension.SizeBucket => L10n.T("大小区间", "Size range"),
        StatsDimension.TimeBucket => L10n.T("时间维度", "Date range"),
        _ => Dimension.ToString(),
    };
}

public sealed class StatsEngine
{
    private readonly IndexEngine _index;

    public StatsEngine(IndexEngine index)
    {
        _index = index;
    }

    public StatsReport Compute(StatsDimension dimension, bool includeDirectories, CancellationToken ct = default)
        => Compute(dimension,includeDirectories,ct,null);

    public StatsReport Compute(StatsDimension dimension, bool includeDirectories, CancellationToken ct, Search.SearchEngine? search)
    {
        var today = DateTime.Today;
        long midnight = today.ToUniversalTime().ToFileTimeUtc();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var report = new StatsReport { Dimension = dimension };
        var letters = _index.Letters;
        var localReports = new StatsReport[letters.Count];

        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Search.SearchEngine.SearchDegreeOfParallelism };

        try
        {
            Parallel.For(0, letters.Count, options, ordinal =>
            {
                char letter = letters[ordinal];
                var volume = _index.GetVolume(letter);
                if (volume is null || volume.Nodes.Count == 0)
                {
                    localReports[ordinal] = new StatsReport { Dimension = dimension };
                    return;
                }

                var local = new StatsReport { Dimension = dimension };
                var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
                var rows = new Dictionary<string, StatsRow>(StringComparer.OrdinalIgnoreCase);
                long totalCount = 0;
                long totalBytes = 0;
                long unknown = 0;
                var extensions = dimension == StatsDimension.Extension ? new ExtensionRows() : null;
                var buckets = dimension switch
                {
                    StatsDimension.Kind => new StatsRow?[(int)FileKind.System + 1],
                    StatsDimension.SizeBucket => new StatsRow?[SizeBuckets.Labels.Length],
                    StatsDimension.TimeBucket => new StatsRow?[TimeBuckets.Labels.Length],
                    StatsDimension.Drive => new StatsRow?[1],
                    StatsDimension.TopFolder => new StatsRow?[volume.Directories.Count],
                    _ => null
                };
                byte[]? mask = null;

                for (int i = 0; i < nodes.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();

                    ref var node = ref nodes[i];
                    if (node.Frn == 0)
                    {
                        continue;
                    }
                    if (node.IsDirectory && !includeDirectories)
                    {
                        continue;
                    }

                    if (search != null && !node.IsDirectory && node.Modified >= midnight &&
                        VisibleToday(search, volume, i, node, ref mask)) local.TodayFiles++;

                    int slot = dimension switch
                    {
                        StatsDimension.Kind => (int)(node.IsDirectory ? FileKind.Folder : FileClassifier.Classify(volume.GetName(i), false)),
                        StatsDimension.SizeBucket => SizeBuckets.Index(node.Size),
                        StatsDimension.TimeBucket => TimeBuckets.Index(node.Modified, today),
                        StatsDimension.Drive => 0,
                        StatsDimension.TopFolder => node.DirId,
                        _ => -1
                    };
                    bool indexed = buckets != null && (uint)slot < (uint)buckets.Length;
                    var row = indexed ? buckets![slot] : extensions?.GetRow(volume, i, node.IsDirectory, rows);
                    if (row == null)
                    {
                        string key = dimension switch
                        {
                            StatsDimension.Kind => FileClassifier.Label((FileKind)slot),
                            StatsDimension.SizeBucket => SizeBuckets.Labels[slot],
                            StatsDimension.TimeBucket => TimeBuckets.Labels[slot],
                            StatsDimension.Drive => volume.Letter + ":",
                            StatsDimension.TopFolder when indexed && volume.Directories.Parent(slot) is int parent && parent >= 0 =>
                                volume.Directories[parent],
                            StatsDimension.TopFolder => FolderKey(volume.GetDirectory(i)),
                            _ => string.Empty
                        };
                        if (key.Length == 0) continue;
                        if (!rows.TryGetValue(key, out row))
                            rows[key] = row = new StatsRow { Key = key };
                        if (indexed) buckets![slot] = row;
                    }

                    row.Count++;
                    totalCount++;
                    if (node.Size >= 0)
                    {
                        row.Bytes += node.Size;
                        totalBytes += node.Size;
                    }
                    else if (!node.IsDirectory)
                    {
                        row.Unknown++;
                        unknown++;
                    }
                }

                local.Rows.AddRange(rows.Values);
                local.TotalCount = totalCount;
                local.TotalBytes = totalBytes;
                local.UnknownSize = unknown;
                localReports[ordinal] = local;
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return report;
        }

        var merged = new Dictionary<string, StatsRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in localReports)
        {
            if (local is null)
            {
                continue;
            }
            report.TodayFiles += local.TodayFiles;
            report.TotalCount += local.TotalCount;
            report.TotalBytes += local.TotalBytes;
            report.UnknownSize += local.UnknownSize;
            foreach (var row in local.Rows)
            {
                if (ct.IsCancellationRequested) return new StatsReport { Dimension = dimension };
                if (!merged.TryGetValue(row.Key, out var target))
                {
                    target = new StatsRow { Key = row.Key, Dimension = dimension };
                    merged[row.Key] = target;
                }
                target.Count += row.Count;
                target.Bytes += row.Bytes;
                target.Unknown += row.Unknown;
            }
        }

        report.Rows.AddRange(dimension is StatsDimension.Extension or StatsDimension.TopFolder
            ? merged.Values.OrderByDescending(r => r.Count).Take(300).ToList()
            : merged.Values.OrderByDescending(r => r.Count).ToList());

        report.ElapsedMs = sw.ElapsedMilliseconds;
        return report;
    }

    private sealed class ExtensionRows
    {
        private readonly (ReadOnlyMemory<char> Text, StatsRow? Row)[] _slots = new (ReadOnlyMemory<char>, StatsRow?)[256];

        public StatsRow GetRow(VolumeIndex volume, int index, bool folder, Dictionary<string, StatsRow> rows)
        {
            string name = folder ? "（文件夹）" : volume.GetName(index);
            int start = folder ? 0 : name.LastIndexOf('.') + 1;
            if (!folder && (start == 0 || start == name.Length))
            {
                name = "（无扩展名）";
                start = 0;
            }
            var suffix = name.AsSpan(start);
            ref var slot = ref _slots[string.GetHashCode(suffix) & (_slots.Length - 1)];
            if (slot.Row != null && suffix.SequenceEqual(slot.Text.Span)) return slot.Row;
            string key = name.Substring(start).ToLowerInvariant();
            if (!rows.TryGetValue(key, out var row)) rows[key] = row = new StatsRow { Key = key };
            slot = (name.AsMemory(start), row);
            return row;
        }
    }

    private static string FolderKey(string dir)
    {
        int slash = dir.LastIndexOf('\\');
        return slash > 2 ? dir.Substring(0, slash) : dir;
    }

    private static bool VisibleToday(Search.SearchEngine search, VolumeIndex volume, int index, in FileNode node, ref byte[]? mask)
    {
        mask ??= !search.ShowHiddenFiles || !search.ShowSystemFiles ? volume.DirVisibilityMask : Array.Empty<byte>();
        return search.VisibleForStats(node, mask) && (search.IgnorePaths.Count == 0 || !search.IsIgnored(volume.GetPath(index)));
    }

    public List<StatsRow> ComputeDirectorySizes(int top) => ComputeDirectoryReport(top, false, default, null).Rows;

    internal StatsReport ComputeDirectoryReport(int top, bool includeDirectories, CancellationToken ct, Search.SearchEngine? search)
    {
        ct.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        long midnight = DateTime.Today.ToUniversalTime().ToFileTimeUtc();
        var report = new StatsReport { Dimension = StatsDimension.TopFolder };
        var perDirectory = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var letter in _index.Letters)
        {
            var volume = _index.GetVolume(letter);
            if (volume is null || volume.Nodes.Count == 0) continue;

            var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
            // Accumulate by directory ID first. Keep the first file's encounter order, not ID
            // order: stable ties and the spelling of common ancestors must survive the fold.
            int count = volume.Directories.Count;
            // A stale directory table can be much larger than the remaining file set.
            // IDs outside this bounded cache use the same uncached path expansion.
            int capacity = Math.Min(nodes.Length, count + 1);
            var slots = new int[capacity];
            var direct = new List<(string Path, long Bytes)>(capacity);
            byte[]? mask = null;
            for (int i = 0; i < nodes.Length; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                ref readonly var node = ref nodes[i];
                if (node.Frn == 0 || (node.IsDirectory && !includeDirectories)) continue;
                if (search != null)
                {
                    report.TotalCount++;
                    if (node.Size >= 0) report.TotalBytes += node.Size;
                    else if (!node.IsDirectory) report.UnknownSize++;
                    if (!node.IsDirectory && node.Modified >= midnight && VisibleToday(search, volume, i, node, ref mask))
                        report.TodayFiles++;
                }
                if (node.IsDirectory || node.Size <= 0) continue;

                int id = (uint)node.DirId < (uint)count ? node.DirId : count;
                int slot = id < capacity ? slots[id] - 1 : -1;
                if (slot < 0)
                {
                    direct.Add((volume.GetDirectory(i), node.Size));
                    if (id < capacity) slots[id] = direct.Count;
                }
                else
                {
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(direct)[slot].Bytes += node.Size;
                }
            }

            // Walk the path rather than table parents: unindexed ancestors also contribute.
            foreach (var item in direct)
            {
                ct.ThrowIfCancellationRequested();
                string dir = item.Path;
                while (dir.Length > 2)
                {
                    ref long total = ref System.Runtime.InteropServices.CollectionsMarshal
                        .GetValueRefOrAddDefault(perDirectory, dir, out _);
                    total += item.Bytes;
                    int slash = dir.LastIndexOf('\\');
                    if (slash <= 2) break;
                    dir = dir.Substring(0, slash);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        report.Rows.AddRange(perDirectory
            .OrderByDescending(kvp => kvp.Value)
            .Take(Math.Max(1, top))
            .Select(kvp => new StatsRow { Key = kvp.Key, Bytes = kvp.Value, Count = 1 }));
        report.ElapsedMs = timer.ElapsedMilliseconds;
        return report;
    }
}
