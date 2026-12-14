using System.Text.RegularExpressions;

namespace DiskAtlas.Core.Search;

public enum MatchMode
{
    Substring,
    Wildcard,
    Regex,
    Fuzzy,
}

public sealed class QueryTerm
{
    public string Text = string.Empty;
    public MatchMode Mode = MatchMode.Substring;
    public bool Negate;
    public bool CaseSensitive;
    public bool MatchPath;
    public Regex? Expression;

    /// <summary>Traversal segments like <c>dl/co/se</c>, matched in order along the full path.</summary>
    public string[]? PathSegments;

    public QueryTerm CloneAsNegated() => new()
    {
        Text = Text,
        Mode = Mode,
        Negate = !Negate,
        CaseSensitive = CaseSensitive,
        MatchPath = MatchPath,
        Expression = Expression,
    };

    public QueryTerm Clone() => new()
    {
        Text = Text,
        Mode = Mode,
        Negate = Negate,
        CaseSensitive = CaseSensitive,
        MatchPath = MatchPath,
        Expression = Expression,
    };
}

/// <summary>del:/move: intent; plain searches stay <see cref="None"/>.</summary>
public enum QueryOperationKind
{
    None = 0,

    /// <summary>Delete matched objects; the executor only recycles.</summary>
    Delete = 1,

    Move = 2,
}

public enum DupeMode
{
    NameAndSize = 0,

    NameOnly = 1,

    SizeOnly = 2,
}

/// <summary>OR groups (OR inside) joined by AND.</summary>
public sealed class Query
{
    public List<List<QueryTerm>> OrGroups { get; } = new();

    public List<string> Extensions { get; } = new();

    public List<string> ExcludedExtensions { get; } = new();

    public long? MinSize { get; set; }

    public long? MaxSize { get; set; }

    public long? MinModified { get; set; }

    public long? MaxModified { get; set; }

    public long? MinCreated { get; set; }

    public long? MaxCreated { get; set; }

    public bool? WantsFile { get; set; }

    /// <summary>File-kind filter for kind:; the stats drill-down relies on it instead of ext: rewrites.</summary>
    public DiskAtlas.Core.Stats.FileKind? KindFilter { get; set; }

    private string? _pathContains;

    /// <summary>Path substring filter (';' splits alternatives); fragments are split once so matching never allocates.</summary>
    public string? PathContains
    {
        get => _pathContains;
        set
        {
            _pathContains = value;
            _pathContainsParts = null;
        }
    }

    private string[]? _pathContainsParts;

    /// <summary>Pre-split fragments; empty means no filter.</summary>
    public string[] PathContainsParts =>
        _pathContainsParts ??= SplitFragments(_pathContains);

    private string? _pathNotContains;

    /// <summary>Excluded path substrings (';' splits alternatives).</summary>
    public string? PathNotContains
    {
        get => _pathNotContains;
        set
        {
            _pathNotContains = value;
            _pathNotContainsParts = null;
        }
    }

    private string[]? _pathNotContainsParts;

    public string[] PathNotContainsParts =>
        _pathNotContainsParts ??= SplitFragments(_pathNotContains);

    private static string[] SplitFragments(string? value) =>
        string.IsNullOrEmpty(value)
            ? Array.Empty<string>()
            : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Name-only predicates: zero-allocation span compares that never look at the path.

    public string? NameStartsWith { get; set; }

    public string? NameEndsWith { get; set; }

    public string? NameExact { get; set; }

    /// <summary>Name length in characters, extension included.</summary>
    public int? MinNameLength { get; set; }

    public int? MaxNameLength { get; set; }

    /// <summary>Depth below the volume root; files directly under it are 1.</summary>
    public int? MinDepth { get; set; }

    public int? MaxDepth { get; set; }

    /// <summary>Keeps rows whose name+size occurs more than once; a post-filter, not a scan change.</summary>
    public bool DuplicatesOnly { get; set; }

    public DupeMode DuplicatesMode { get; set; } = DupeMode.NameAndSize;

    /// <summary>Sort key; a leading '-' sorts descending.</summary>
    public string? SortKey { get; set; }

    public bool SortDescending { get; set; }

    /// <summary>
    /// Folder subtree scope: a normalized absolute prefix ending in '\', matched on separator boundaries.
    /// Stays out of <see cref="HasPathFilter"/> so scans compare prefixes without building paths.
    /// </summary>
    public string? FolderScope { get; set; }

    /// <summary>From asof:; SearchEngine.Run ignores it and the UI routes to TimeMachine.</summary>
    public DateTime? AsOf { get; set; }

    /// <summary>Reset to None with an error unless a scope predicate is present and asof: is absent.</summary>
    public QueryOperationKind OperationKind { get; set; }

    /// <summary>Absolute target for move:; null for del:.</summary>
    public string? OperationTarget { get; set; }

    public bool HasOperation => OperationKind != QueryOperationKind.None;

    /// <summary>tag: filter (AND); applied after the scan via TagStore.</summary>
    public List<string> Tags { get; } = new();

    /// <summary>attr: filter (AND) over node flag bits; unsupported names are rejected at parse time.</summary>
    public List<string> Attributes { get; } = new();

    public bool HasTagFilter => Tags.Count > 0;

    /// <summary>content: terms (AND); reading happens only on the reduced result set, and a scope predicate is required.</summary>
    public List<string> ContentTerms { get; } = new();

    public bool HasContentFilter => ContentTerms.Count > 0;

    public string ContentNote { get; set; } = string.Empty;

    public bool HasAttributeFilter => Attributes.Count > 0;

    public List<string> Errors { get; } = new();

    public string Raw { get; set; } = string.Empty;

    public bool HasTerms => OrGroups.Count > 0;

    public bool HasFilters =>
        Extensions.Count > 0 ||
        ExcludedExtensions.Count > 0 ||
        MinSize.HasValue ||
        MaxSize.HasValue ||
        MinModified.HasValue ||
        MaxModified.HasValue ||
        MinCreated.HasValue ||
        MaxCreated.HasValue ||
        WantsFile.HasValue ||
        KindFilter.HasValue ||
        !string.IsNullOrEmpty(PathContains) ||
        !string.IsNullOrEmpty(PathNotContains) ||
        !string.IsNullOrEmpty(NameStartsWith) ||
        !string.IsNullOrEmpty(NameEndsWith) ||
        !string.IsNullOrEmpty(NameExact) ||
        MinNameLength.HasValue ||
        MaxNameLength.HasValue ||
        MinDepth.HasValue ||
        MaxDepth.HasValue ||
        DuplicatesOnly ||
        !string.IsNullOrEmpty(SortKey) ||
        !string.IsNullOrEmpty(FolderScope) ||
        AsOf.HasValue ||
        OperationKind != QueryOperationKind.None ||
        Tags.Count > 0 ||
        Attributes.Count > 0;

    public bool HasPathFilter =>
        !string.IsNullOrEmpty(PathContains) ||
        !string.IsNullOrEmpty(PathNotContains) ||
        MinDepth.HasValue ||
        MaxDepth.HasValue ||
        OrGroups.Any(g => g.Any(t => t.MatchPath));

    public bool IsEmpty => !HasTerms && !HasFilters;

    public static readonly Query Empty = new();

    /// <summary>Positive name-substring terms, used for highlighting.</summary>
    public IEnumerable<QueryTerm> PositiveTerms
    {
        get
        {
            foreach (var group in OrGroups)
            {
                foreach (var term in group)
                {
                    if (!term.Negate && !term.MatchPath && term.Mode == MatchMode.Substring)
                    {
                        yield return term;
                    }
                }
            }
        }
    }

    public Query Clone()
    {
        var clone = new Query
        {
            Raw = Raw,
            MinSize = MinSize,
            MaxSize = MaxSize,
            MinModified = MinModified,
            MaxModified = MaxModified,
            MinCreated = MinCreated,
            MaxCreated = MaxCreated,
            WantsFile = WantsFile,
            KindFilter = KindFilter,
            PathContains = PathContains,
            PathNotContains = PathNotContains,
            NameStartsWith = NameStartsWith,
            NameEndsWith = NameEndsWith,
            NameExact = NameExact,
            MinNameLength = MinNameLength,
            MaxNameLength = MaxNameLength,
            MinDepth = MinDepth,
            MaxDepth = MaxDepth,
            DuplicatesOnly = DuplicatesOnly,
            DuplicatesMode = DuplicatesMode,
            SortKey = SortKey,
            SortDescending = SortDescending,
            FolderScope = FolderScope,
            AsOf = AsOf,
            OperationKind = OperationKind,
            OperationTarget = OperationTarget,
        };
        clone.OrGroups.AddRange(OrGroups.Select(g => g.Select(t => t.Clone()).ToList()));
        clone.Extensions.AddRange(Extensions);
        clone.ExcludedExtensions.AddRange(ExcludedExtensions);
        clone.Errors.AddRange(Errors);
        clone.Tags.AddRange(Tags);
        clone.Attributes.AddRange(Attributes);
        // Clone must carry content: terms, or the top-up search re-adds rows never content-checked.
        clone.ContentTerms.AddRange(ContentTerms);
        clone.ContentNote = ContentNote;
        return clone;
    }
}

public static class QueryParser
{
    public static Query Parse(string input)
    {
        var query = new Query { Raw = input ?? string.Empty };
        if (string.IsNullOrWhiteSpace(input))
        {
            return query;
        }

        var tokens = Tokenize(input);
        if (input.Contains('|'))
        {
            tokens = ExpandNameAlternatives(tokens).ToList();
        }
        if (tokens.Count == 0)
        {
            return query;
        }

        var currentGroup = new List<QueryTerm>();

        // case: is global; pre-scan so terms before and after it get the same semantics.
        bool? caseOverride = null;
        foreach (var token in tokens)
        {
            if (!token.StartsWith("case:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = token.Substring("case:".Length).Trim();
            if (value.Length == 0 ||
                value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                caseOverride = true;
            }
            else if (value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                caseOverride = false;
            }
        }

        void FlushGroup()
        {
            if (currentGroup.Count > 0)
            {
                query.OrGroups.Add(currentGroup);
                currentGroup = new List<QueryTerm>();
            }
        }

        foreach (var token in tokens)
        {
            if (token.Length == 1 && token[0] == '|')
            {
                FlushGroup();
                continue;
            }

            int colon = token.IndexOf(':');
            if (colon > 0)
            {
                string prefix = token.Substring(0, colon).ToLowerInvariant();
                string value = token.Substring(colon + 1);
                switch (prefix)
                {
                    case "ext":
                        ParseExtensions(query, value);
                        continue;
                    case "path":
                        ParsePathFilter(query, value, negate: false);
                        continue;
                    case "size":
                        ParseSize(query, value);
                        continue;
                    case "date":
                    case "dm":
                    case "dc":
                        ParseDate(query, prefix, value);
                        continue;
                    case "type":
                        ParseType(query, value);
                        continue;
                    case "asof":
                        ParseAsOf(query, value);
                        continue;
                    case "kind":
                        ParseKind(query, value);
                        continue;
                    case "del":
                        // del: takes no value; validated after all predicates are parsed.
                        ParseOperation(query, QueryOperationKind.Delete, value);
                        continue;
                    case "move":
                        ParseOperation(query, QueryOperationKind.Move, value);
                        continue;
                    case "tag":
                        // tag: filter, AND across terms.
                        ParseTag(query, value);
                        continue;
                    case "attr":
                        ParseAttribute(query, value);
                        continue;
                    case "content":
                        // content: reads text only for the reduced result set; no content index.
                        ParseContent(query, value);
                        continue;
                    case "case":
                        // case:on/off was pre-scanned; case:<word> marks that single term case-sensitive.
                        if (value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                            value.Length == 0)
                        {
                            continue;
                        }


                        currentGroup.Add(new QueryTerm
                        {
                            Text = value.Trim('"'),
                            Mode = MatchMode.Substring,
                            CaseSensitive = true,
                        });
                        continue;
                    case "startwith":
                    case "sw":
                        ParseNamePrefix(query, value, startsWith: true);
                        continue;
                    case "endwith":
                    case "ew":
                        ParseNamePrefix(query, value, startsWith: false);
                        continue;
                    case "exact":
                        ParseExactName(query, value);
                        continue;
                    case "len":
                    case "length":
                        ParseLengthRange(query, value);
                        continue;
                    case "depth":
                        ParseDepthRange(query, value);
                        continue;
                    case "dupe":
                        ParseDupe(query, value);
                        continue;
                    case "sort":
                        ParseSort(query, value);
                        continue;
                    case "path!":
                    case "!path":
                        // Negated path filter; without this prefix !path: parses as a plain term.
                        ParsePathFilter(query, value, negate: true);
                        continue;
                    case "regex":
                        AddRegex(query, currentGroup, value, negate: false, caseSensitive: false);
                        continue;
                    default:
                        query.Errors.Add((L10n.IsEnglish ? $"Unknown filter “{token}”. Treated as plain text." : $"未知过滤语法 “{token}”，已按普通词处理"));
                        break;
                }
            }

            // The lexer already emitted OR separators; adjacent words stay in their AND group regardless of spacing.
            string valueText = token;
            bool negate = valueText.StartsWith("!", StringComparison.Ordinal);
            if (negate) valueText = valueText[1..];
            bool fuzzy = valueText.StartsWith("~", StringComparison.Ordinal);
            if (fuzzy) valueText = valueText[1..];
            valueText = valueText.Trim('"');
            if (valueText.Length == 0) continue;

            var term = new QueryTerm
            {
                Text = valueText,
                Negate = negate,
                Mode = fuzzy ? MatchMode.Fuzzy : MatchMode.Substring,
                CaseSensitive = caseOverride ?? false,
            };
            if (!fuzzy && (valueText.Contains('*') || valueText.Contains('?')))
            {
                term.Mode = MatchMode.Wildcard;
            }
            else if (!fuzzy && valueText.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                var segments = valueText.Split(new[] { '/', '\\' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (segments.Length >= 2)
                {
                    term.PathSegments = segments;
                    term.MatchPath = true;
                }
            }
            currentGroup.Add(term);
        }

        FlushGroup();

        if (caseOverride.HasValue)
        {
            foreach (var group in query.OrGroups)
            {
                foreach (var term in group)
                {
                    term.CaseSensitive = caseOverride.Value;
                }
            }
        }

        ValidateOperation(query);
        ValidateContent(query);
        return query;
    }

    /// <summary>content: budgets; reading stops once they are exceeded.</summary>
    public const int ContentFileCeiling = 20_000;
    public const long ContentByteBudget = 200L * 1024 * 1024;
    public const long ContentMaxFileBytes = 2L * 1024 * 1024;

    /// <summary>Office files get a 64 MB cap; pictures dominate the archive while the text stays small.</summary>
    public const long ContentOfficeMaxFileBytes = 64L * 1024 * 1024;

    /// <summary>Extensions content: reads; binary and encrypted files are never opened.</summary>
    public static readonly string[] ContentTextExtensions =
    {
        "txt", "md", "markdown", "log", "csv", "tsv", "json", "jsonl", "xml", "html", "htm",
        "yaml", "yml", "toml", "ini", "cfg", "conf", "properties", "env", "editorconfig",
        "py", "js", "ts", "jsx", "tsx", "vue", "java", "kt", "go", "rs", "rb", "php", "c", "cc",
        "cpp", "h", "hpp", "cs", "sql", "sh", "bat", "cmd", "ps1", "srt", "ass", "lrc", "rst", "adoc",
        // Office/OpenDocument text via OfficeText, extracted per entry.
        "docx", "docm", "dotx", "xlsx", "xlsm", "xltx", "pptx", "pptm", "potx",
        "odt", "ods", "odp",
    };

    /// <summary>Parses content: terms (AND); reading happens in SearchEngine.ApplyContentFilter.</summary>
    private static void ParseContent(Query query, string value)
    {
        string term = UnquoteValue(value);
        if (term.Length == 0)
        {
            query.Errors.Add(L10n.T("content: 需要一段要搜的文字，例如 content:超时 或 content:\"connection string\"", "content: requires text, e.g. content:timeout or content:\"connection string\""));
            return;
        }

        if (query.ContentTerms.Count >= 4)
        {
            query.Errors.Add(L10n.T("content: 最多 4 个词（多个为 AND）：词越多读盘量与误配都上升，请缩小范围", "content: accepts up to four terms, all of which must match. Narrow your search."));
            return;
        }

        if (!query.ContentTerms.Contains(term, StringComparer.Ordinal))
        {
            query.ContentTerms.Add(term);
        }
    }

    /// <summary>content: requires a scope predicate and rejects del:/move: and asof: pairings.</summary>
    private static void ValidateContent(Query query)
    {
        if (!query.HasContentFilter)
        {
            return;
        }

        bool hasScope = query.FolderScope is { Length: > 1 } ||
                        query.Extensions.Count > 0 ||
                        query.KindFilter is not null ||
                        !string.IsNullOrEmpty(query.PathContains);
        if (!hasScope)
        {
            query.ContentTerms.Clear();
            query.Errors.Add(L10n.T("content: 需要伴随范围谓词缩小范围，例如 ext:md,txt / path:D:\\notes / kind:文档；", "Use content: with ext:md,txt, path:D:\\notes or kind:document. ")
                + L10n.T("不加范围会读遍全盘文件，已拒绝执行", "Reading every file on the drive is not allowed."));
            return;
        }

        if (query.HasOperation)
        {
            query.ContentTerms.Clear();
            query.Errors.Add(L10n.T("content: 不能与 del:/move: 同时使用：先用 content: 找到目标，确认后再单独发起操作", "Do not combine content: with del: or move:. Find and review the files first, then start a separate action."));
            return;
        }

        if (query.AsOf.HasValue)
        {
            query.ContentTerms.Clear();
            query.Errors.Add(L10n.T("content: 不能与 asof: 同时使用：历史快照里的文件可能已改名或删除，内容不可读取", "content: cannot be used with asof:. Historical files may have been renamed or deleted."));
            return;
        }

        query.ContentNote = (L10n.IsEnglish ? $"Content is read on demand: up to {ContentFileCeiling:N0} files or " : $"内容检索为按需读取：最多 {ContentFileCeiling:N0} 个文件 / ")
            + (L10n.IsEnglish ? $"{ContentByteBudget / 1024 / 1024:N0} MB total, {ContentMaxFileBytes / 1024 / 1024:N0} MB per file. " : $"{ContentByteBudget / 1024 / 1024:N0} MB，单文件上限 {ContentMaxFileBytes / 1024 / 1024:N0} MB，")
            + L10n.T("只读文本类扩展名", "Only text file extensions are checked.");
    }

    /// <summary>Parses tag:&lt;name&gt;; multiple tags AND, quotes allow spaces.</summary>
    private static void ParseTag(Query query, string value)
    {
        string tag = UnquoteValue(value);
        if (tag.Length == 0)
        {
            query.Errors.Add(L10n.T("tag: 需要一个标签名，例如 tag:重要 或 tag:\"重要 项目\"", "tag: requires a label, e.g. tag:important or tag:\"important project\""));
            return;
        }

        if (!query.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            query.Tags.Add(tag);
        }
    }

    /// <summary>Attribute names backed by real node flag bits.</summary>
    public static readonly string[] SupportedAttributes =
    {
        "compressed", "hidden", "system", "symlink", "offline",
        "encrypted", "sparse", "cloud", "notindexed",
    };

    /// <summary>Only collected with extended flag bits; zero flags in older indexes mean "not collected", not "absent".</summary>
    public static readonly string[] ExtendedAttributes =
    {
        "encrypted", "sparse", "cloud", "notindexed",
    };

    /// <summary>True when the attribute needs an index with extended flag bits (aliases are normalized first).</summary>
    public static bool IsExtendedAttribute(string attribute)
    {
        if (string.IsNullOrEmpty(attribute))
        {
            return false;
        }

        string name = AttributeAliases.TryGetValue(attribute.ToLowerInvariant(), out string? alias)
            ? alias
            : attribute.ToLowerInvariant();
        return ExtendedAttributes.Contains(name);
    }

    /// <summary>Localized aliases mapped to canonical attribute names.</summary>
    private static readonly Dictionary<string, string> AttributeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["加密"] = "encrypted",
        ["efs"] = "encrypted",
        ["稀疏"] = "sparse",
        ["云"] = "cloud",
        ["云占位"] = "cloud",
        ["占位文件"] = "cloud",
        ["onedrive"] = "cloud",
        ["仅联机"] = "cloud",
        ["不索引"] = "notindexed",
        ["隐藏"] = "hidden",
        ["系统"] = "system",
        ["压缩"] = "compressed",
        ["链接"] = "symlink",
        ["符号链接"] = "symlink",
        ["离线"] = "offline",
    };

    /// <summary>Parses attr:&lt;name&gt; (AND); only attributes actually collected are accepted.</summary>
    private static void ParseAttribute(Query query, string value)
    {
        string attribute = UnquoteValue(value).ToLowerInvariant();
        if (attribute.Length == 0)
        {
            query.Errors.Add(L10n.T("attr: 需要一个属性名，当前支持：", "attr: requires an attribute. Supported values: ") + string.Join(" / ", SupportedAttributes));
            return;
        }

        if (AttributeAliases.TryGetValue(attribute, out string? alias))
        {
            attribute = alias;
        }

        if (!SupportedAttributes.Contains(attribute))
        {
            query.Errors.Add((L10n.IsEnglish ? $"Unknown attribute “{value}”. Supported values: " : $"attr: 不支持的属性 “{value}”；当前支持：") + string.Join(" / ", SupportedAttributes));
            return;
        }

        if (!query.Attributes.Contains(attribute))
        {
            query.Attributes.Add(attribute);
        }
    }

    private static string UnquoteValue(string value)
    {
        string text = value.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
        }

        return text;
    }

    /// <summary>Collects del:/move: intent only; validation runs after all predicates are parsed.</summary>
    private static void ParseOperation(Query query, QueryOperationKind kind, string value)
    {
        string text = value.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
        }

        if (query.HasOperation)
        {
            if (query.OperationKind != kind)
            {
                query.Errors.Add(L10n.T("同一条查询只能包含一个操作意图（del: 或 move:），后出现的操作已被忽略", "Use one action per query (del: or move:). Later actions were ignored."));
            }

            return;
        }

        if (kind == QueryOperationKind.Delete)
        {
            if (text.Length > 0)
            {
                query.Errors.Add((L10n.IsEnglish ? $"del: takes no argument (received “{value}”). Limit the items to delete with path:, ext: or kind:." : $"del: 不接受参数（收到 “{value}”）；del: 表示「删除当前查询命中的对象」，范围请用 path: / ext: / kind: 限定"));
                return;
            }

            query.OperationKind = QueryOperationKind.Delete;
            return;
        }

        if (text.Length == 0)
        {
            query.Errors.Add(L10n.T("move: 缺少目标目录，例如 move:\"D:\\归档\"", "move: requires a destination folder, e.g. move:\"D:\\Archive\""));
            return;
        }

        string normalized = PathUtil.Normalize(text);
        if (normalized.Length < 3 || normalized[1] != ':' || !char.IsLetter(normalized[0]))
        {
            query.Errors.Add((L10n.IsEnglish ? $"move: requires a full folder path (received “{value}”), e.g. move:\"D:\\Archive\"" : $"move: 目标必须是绝对目录路径（收到 “{value}”），例如 move:\"D:\\归档\""));
            return;
        }

        query.OperationKind = QueryOperationKind.Move;
        query.OperationTarget = normalized;
    }

    /// <summary>Resets bare or asof:-paired del:/move: intents and records an error.</summary>
    private static void ValidateOperation(Query query)
    {
        if (!query.HasOperation)
        {
            return;
        }

        string op = query.OperationKind == QueryOperationKind.Delete ? "del:" : "move:";

        bool hasScope =
            !string.IsNullOrEmpty(query.PathContains) ||
            !string.IsNullOrEmpty(query.FolderScope) ||
            query.Extensions.Count > 0 ||
            query.KindFilter.HasValue ||
            query.OrGroups.Any(group => group.Any(term => term.MatchPath));

        if (!hasScope)
        {
            query.Errors.Add(
                (L10n.IsEnglish ? $"{op} requires path:, ext:, kind: or a path with a drive letter. " : $"{op} 必须配合范围谓词使用（path: / ext: / kind: / 带盘符的路径片段），") +
                (L10n.IsEnglish ? $"Try path:\"D:\\Temp\" {op} or ext:tmp {op}. " : $"例如 path:\"D:\\临时\" {op} 或 ext:tmp {op}；") +
                (L10n.IsEnglish ? $"An unrestricted {op} would affect the entire index and has been blocked." : $"裸 {op} 等于对整个索引执行操作，可能误伤全盘，已拒绝。"));
            query.OperationKind = QueryOperationKind.None;
            query.OperationTarget = null;
            return;
        }

        if (query.AsOf.HasValue)
        {
            query.Errors.Add(L10n.T("asof: 历史快照是只读的，不能与 del:/move: 操作意图同用；请去掉其中一个再执行。", "Snapshots are read-only. Do not combine asof: with del: or move:."));
            query.OperationKind = QueryOperationKind.None;
            query.OperationTarget = null;
        }
    }

    /// <summary>250 ms regex cap; catastrophic backtracking counts as no match.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static void AddRegex(Query query, List<QueryTerm> group, string pattern, bool negate, bool caseSensitive)
    {
        try
        {
            var regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
            group.Add(new QueryTerm
            {
                Text = pattern,
                Mode = MatchMode.Regex,
                Negate = negate,
                CaseSensitive = caseSensitive,
                Expression = regex,
            });
        }
        catch (Exception ex)
        {
            query.Errors.Add((L10n.IsEnglish ? $"Invalid regex “{pattern}”: {ex.Message}" : $"正则 “{pattern}” 无效：{ex.Message}"));
        }
    }

    private static void ParseNamePrefix(Query query, string value, bool startsWith)
    {
        string text = UnquoteValue(value);
        if (text.Length == 0)
        {
            query.Errors.Add((startsWith ? "startwith:" : "endwith:") + L10n.T(" 需要一个非空的文件名片段", " requires part of a file name"));
            return;
        }

        if (startsWith)
        {
            query.NameStartsWith = text;
        }
        else
        {
            query.NameEndsWith = text;
        }
    }

    /// <summary>Parses exact:; case sensitivity follows case:on/off.</summary>
    private static void ParseExactName(Query query, string value)
    {
        string text = UnquoteValue(value);
        if (text.Length == 0)
        {
            query.Errors.Add(L10n.T("exact: 需要一个完整的文件名，例如 exact:readme.md", "exact: requires a full file name, e.g. exact:readme.md"));
            return;
        }

        query.NameExact = text;
    }

    private static bool TryParseIntRange(string value, out int? min, out int? max)
    {
        min = null;
        max = null;
        string text = value.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        int range = text.IndexOf("..", StringComparison.Ordinal);
        if (range >= 0)
        {
            string left = text.Substring(0, range).Trim();
            string right = text.Substring(range + 2).Trim();
            if (left.Length > 0)
            {
                if (!int.TryParse(left, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsedLeft))
                {
                    return false;
                }
                min = parsedLeft;
            }
            if (right.Length > 0)
            {
                if (!int.TryParse(right, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsedRight))
                {
                    return false;
                }
                max = parsedRight;
            }
            return min.HasValue || max.HasValue;
        }

        string op = string.Empty;
        if (text.StartsWith(">=", StringComparison.Ordinal) || text.StartsWith("<=", StringComparison.Ordinal))
        {
            op = text.Substring(0, 2);
            text = text.Substring(2).Trim();
        }
        else if (text.StartsWith(">", StringComparison.Ordinal) || text.StartsWith("<", StringComparison.Ordinal) ||
                 text.StartsWith("=", StringComparison.Ordinal))
        {
            op = text.Substring(0, 1);
            text = text.Substring(1).Trim();
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int number) || number < 0)
        {
            return false;
        }

        switch (op)
        {
            case ">":
                min = number + 1;
                break;
            case ">=":
                min = number;
                break;
            case "<":
                max = Math.Max(0, number - 1);
                break;
            case "<=":
                max = number;
                break;
            default:
                min = number;
                max = number;
                break;
        }

        return true;
    }

    private static void ParseLengthRange(Query query, string value)
    {
        if (!TryParseIntRange(value, out int? min, out int? max))
        {
            query.Errors.Add((L10n.IsEnglish ? $"Invalid len: value “{value}”. Try len:>100, len:10..20 or len:8." : $"len: 语法错误 “{value}”，示例：len:>100 / len:10..20 / len:8"));
            return;
        }

        query.MinNameLength = min;
        query.MaxNameLength = max;
    }

    private static void ParseDepthRange(Query query, string value)
    {
        if (!TryParseIntRange(value, out int? min, out int? max))
        {
            query.Errors.Add((L10n.IsEnglish ? $"Invalid depth: value “{value}”. Try depth:2, depth:>3 or depth:1..2." : $"depth: 语法错误 “{value}”，示例：depth:2 / depth:>3 / depth:1..2"));
            return;
        }

        query.MinDepth = min;
        query.MaxDepth = max;
    }

    private static void ParseDupe(Query query, string value)
    {
        string mode = UnquoteValue(value).ToLowerInvariant();
        query.DuplicatesOnly = true;
        query.DuplicatesMode = mode switch
        {
            "" or "all" or "both" => DupeMode.NameAndSize,
            "name" => DupeMode.NameOnly,
            "size" => DupeMode.SizeOnly,
            _ => DupeMode.NameAndSize,
        };

        if (mode is not ("" or "all" or "both" or "name" or "size"))
        {
            query.Errors.Add((L10n.IsEnglish ? $"Unknown dupe: value “{value}”. Using name and size. Try dupe:, dupe:name or dupe:size." : $"dupe: 只支持 dupe: / dupe:name / dupe:size（收到 “{value}”），已按默认同名+同大小处理"));
        }
    }

    /// <summary>Parses sort: over name/path/size/modified/created/ext/type/drive/relevance; '-' means descending.</summary>
    private static void ParseSort(Query query, string value)
    {
        string text = UnquoteValue(value).Trim();
        if (text.Length == 0)
        {
            query.Errors.Add(L10n.T("sort: 需要一个字段，例如 sort:size / sort:-modified / sort:relevance", "sort: requires a field, e.g. sort:size, sort:-modified or sort:relevance"));
            return;
        }

        bool descending = false;
        if (text.StartsWith("-", StringComparison.Ordinal))
        {
            descending = true;
            text = text.Substring(1);
        }
        else if (text.StartsWith("+", StringComparison.Ordinal))
        {
            text = text.Substring(1);
        }

        string key = text.ToLowerInvariant() switch
        {
            "name" => "name",
            "path" => "path",
            "size" => "size",
            "modified" or "date" or "mtime" => "modified",
            "created" or "ctime" => "created",
            "ext" or "extension" => "ext",
            "type" => "type",
            "drive" => "drive",
            "relevance" or "rank" or "score" or "相关度" => "relevance",
            _ => string.Empty,
        };

        if (key.Length == 0)
        {
            query.Errors.Add((L10n.IsEnglish ? $"Unknown sort field “{value}”. Use name, path, size, modified, created, ext, type, drive or relevance." : $"sort: 不支持的字段 “{value}”；支持 name / path / size / modified / created / ext / type / drive / relevance"));
            return;
        }

        query.SortKey = key;
        query.SortDescending = key == "relevance" ? !descending : descending;
    }

    private static void ParseExtensions(Query query, string value)
    {
        bool found = false;
        foreach (string item in UnquoteValue(value).Split(new[] { ',', ';' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool exclude = item.StartsWith("!", StringComparison.Ordinal);
            string ext = exclude ? item[1..] : item;
            if (ext.StartsWith("*.", StringComparison.Ordinal)) ext = ext[2..];
            else ext = ext.TrimStart('.');
            if (ext.Length == 0) continue;

            var target = exclude ? query.ExcludedExtensions : query.Extensions;
            ext = ext.ToLowerInvariant();
            if (!target.Contains(ext)) target.Add(ext);
            found = true;
        }
        if (!found) query.Errors.Add(L10n.T("ext: 需要至少一个扩展名，例如 ext:pdf;docx 或 ext:!.tmp", "ext: requires an extension, e.g. ext:pdf;docx or ext:!.tmp"));
    }

    private static void ParsePathFilter(Query query, string value, bool negate)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            query.Errors.Add(L10n.T("path: 过滤需要一个路径片段", "path: requires all or part of a path"));
            return;
        }

        // Paths contain spaces, so callers quote them; the lexer keeps the quotes, which would never match.
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1].Trim();
        }

        if (value.Length == 0)
        {
            query.Errors.Add(L10n.T("path: 过滤需要一个路径片段", "path: requires all or part of a path"));
            return;
        }

        if (negate)
        {
            query.PathNotContains = string.IsNullOrEmpty(query.PathNotContains)
                ? value
                : query.PathNotContains + ";" + value;
        }
        else
        {
            query.PathContains = string.IsNullOrEmpty(query.PathContains)
                ? value
                : query.PathContains + ";" + value;
        }
    }

    /// <summary>Parses kind:; accepts localized labels or enum names.</summary>
    private static void ParseKind(Query query, string value)
    {
        string token = value.Trim();
        if (token.Length == 0)
        {
            query.Errors.Add(L10n.T("kind: 需要一个分类，例如 kind:图片 或 kind:code", "kind: requires a category, e.g. kind:image or kind:code"));
            return;
        }

        if (TryResolveKind(token, out var kind))
        {
            query.KindFilter = kind;
            return;
        }

        query.Errors.Add((L10n.IsEnglish ? $"Unknown kind: “{value}”" : $"无法识别的 kind：“{value}”"));
    }

    /// <summary>Accepts either a label or an enum name, case-insensitive.</summary>
    public static bool TryResolveKind(string token, out DiskAtlas.Core.Stats.FileKind kind)
    {
        foreach (DiskAtlas.Core.Stats.FileKind candidate in Enum.GetValues<DiskAtlas.Core.Stats.FileKind>())
        {
            if (string.Equals(candidate.ToString(), token, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(DiskAtlas.Core.Stats.FileClassifier.Label(candidate), token, StringComparison.OrdinalIgnoreCase))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }

    private static void ParseType(Query query, string value)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "file":
            case "files":
                query.WantsFile = true;
                break;
            case "folder":
            case "dir":
            case "directory":
                query.WantsFile = false;
                break;
            default:
                query.Errors.Add((L10n.IsEnglish ? $"type: accepts only file or folder (received “{value}”)" : $"type: 只支持 file 或 folder（收到 “{value}”）"));
                break;
        }
    }

    /// <summary>Takes an absolute YYYY-MM-DD[THH:mm] or relative -3d / -12h / -30min / -2w; history depth is TimeMachine's concern.</summary>
    private static void ParseAsOf(Query query, string value)
    {
        string text = value.Trim();
        // Quoted times keep their spaces through Tokenize; strip the quotes.
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
        }
        if (text.Length == 0)
        {
            query.Errors.Add(L10n.T("asof: 需要一个时间点，例如 asof:2026-10-01 或 asof:-3d", "asof: requires a time, e.g. asof:2026-10-01 or asof:-3d"));
            return;
        }

        try
        {
            if (text[0] == '-')
            {
                string body = text.Substring(1).ToLowerInvariant();
                DateTime now = DateTime.Now;
                if (body.EndsWith("min", StringComparison.Ordinal))
                {
                    query.AsOf = now.AddMinutes(-ParseDouble(body[..^3]));
                }
                else if (body.EndsWith("d", StringComparison.Ordinal))
                {
                    query.AsOf = now.AddDays(-ParseDouble(body[..^1]));
                }
                else if (body.EndsWith("h", StringComparison.Ordinal))
                {
                    query.AsOf = now.AddHours(-ParseDouble(body[..^1]));
                }
                else if (body.EndsWith("w", StringComparison.Ordinal))
                {
                    query.AsOf = now.AddDays(-ParseDouble(body[..^1]) * 7);
                }
                else
                {
                    query.Errors.Add((L10n.IsEnglish ? $"Invalid relative time “{text}”. Try -3d, -12h, -30min or -2w." : $"asof: 无法识别的相对时间 “{text}”（支持 -3d / -12h / -30min / -2w）"));
                }
                return;
            }

            query.AsOf = ParseDateOnly(text);
        }
        catch (Exception ex)
        {
            query.Errors.Add(L10n.T("asof: 时间语法错误 “", "Invalid asof: time “") + text + L10n.T("”：", "”: ") + ex.Message);
        }
    }

    private static double ParseDouble(string text) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value)
            ? value
            : throw new ArgumentException((L10n.IsEnglish ? $"Invalid number “{text}”" : $"无法解析数值 “{text}”"));

    private static void ParseSize(Query query, string value)
    {
        string text = value.Trim();
        try
        {
            int rangeIndex = text.IndexOf("..", StringComparison.Ordinal);
            if (rangeIndex > 0)
            {
                query.MinSize = ParseSizeValue(text.Substring(0, rangeIndex));
                query.MaxSize = ParseSizeValue(text.Substring(rangeIndex + 2));
                return;
            }

            if (text.StartsWith(">=", StringComparison.Ordinal))
            {
                query.MinSize = ParseSizeValue(text.Substring(2));
                return;
            }
            if (text.StartsWith("<=", StringComparison.Ordinal))
            {
                query.MaxSize = ParseSizeValue(text.Substring(2));
                return;
            }
            if (text.StartsWith(">", StringComparison.Ordinal) || text.StartsWith("+", StringComparison.Ordinal))
            {
                query.MinSize = ParseSizeValue(text.Substring(1));
                return;
            }
            if (text.StartsWith("<", StringComparison.Ordinal) || text.StartsWith("-", StringComparison.Ordinal))
            {
                query.MaxSize = ParseSizeValue(text.Substring(1));
                return;
            }
            if (text.StartsWith("=", StringComparison.Ordinal))
            {
                long exact = ParseSizeValue(text.Substring(1));
                query.MinSize = exact;
                query.MaxSize = exact;
                return;
            }

            long parsed = ParseSizeValue(text);
            query.MinSize = parsed;
            query.MaxSize = parsed;
        }
        catch (Exception ex)
        {
            query.Errors.Add((L10n.IsEnglish ? $"Invalid size “{text}”: {ex.Message}" : $"size: 语法错误 “{text}”：{ex.Message}"));
        }
    }

    /// <summary>Parses sizes like "10MB" or "1.5GB"; bare numbers are bytes.</summary>
    public static long ParseSizeValue(string text)
    {
        string input = text.Trim().ToLowerInvariant();
        if (input.Length == 0)
        {
            throw new ArgumentException(L10n.T("空的数值", "Missing number"));
        }

        int unitIndex = 0;
        while (unitIndex < input.Length && (char.IsDigit(input[unitIndex]) || input[unitIndex] == '.' || input[unitIndex] == '-' || input[unitIndex] == ' '))
        {
            unitIndex++;
        }

        string numberText = input.Substring(0, unitIndex).Trim();
        string unit = input.Substring(unitIndex).Trim();
        if (!double.TryParse(numberText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
        {
            throw new ArgumentException((L10n.IsEnglish ? $"Invalid number “{text}”" : $"无法解析数值 “{text}”"));
        }

        long multiplier = unit switch
        {
            "" or "b" or "byte" or "bytes" => 1L,
            "k" or "kb" or "kib" => 1024L,
            "m" or "mb" or "mib" => 1024L * 1024L,
            "g" or "gb" or "gib" => 1024L * 1024L * 1024L,
            "t" or "tb" or "tib" => 1024L * 1024L * 1024L * 1024L,
            _ => throw new ArgumentException((L10n.IsEnglish ? $"Unknown unit “{unit}”. Use B, KB, MB, GB or TB." : $"未知单位 “{unit}”（支持 B/KB/MB/GB/TB）")),
        };

        return (long)(value * multiplier);
    }

    private static void ParseDate(Query query, string prefix, string value)
    {
        string text = value.Trim();
        if (text.Length == 0)
        {
            query.Errors.Add(prefix + L10n.T(": 需要一个时间条件", ": a date condition is required"));
            return;
        }

        try
        {
            string kind = text.ToLowerInvariant();
            DateTime nowLocal = DateTime.Now;
            DateTime? from = null;
            DateTime? to = null;

            switch (kind)
            {
                case "today":
                    from = nowLocal.Date;
                    break;
                case "yesterday":
                    from = nowLocal.Date.AddDays(-1);
                    to = nowLocal.Date;
                    break;
                case "week":
                    from = StartOfWeek(nowLocal);
                    break;
                case "month":
                    from = new DateTime(nowLocal.Year, nowLocal.Month, 1);
                    break;
                case "year":
                    from = new DateTime(nowLocal.Year, 1, 1);
                    break;
                case "all":
                    break;
                default:
                    if (kind.EndsWith("d", StringComparison.OrdinalIgnoreCase) && kind.Length > 1 &&
                        double.TryParse(kind.Substring(0, kind.Length - 1), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double days))
                    {
                        from = nowLocal.AddDays(-days);
                        break;
                    }

                    if (kind.StartsWith(">", StringComparison.Ordinal))
                    {
                        from = ParseDateOnly(kind.Substring(1));
                        break;
                    }

                    if (kind.StartsWith("<", StringComparison.Ordinal))
                    {
                        to = ParseDateOnly(kind.Substring(1));
                        break;
                    }

                    int separator = text.IndexOf("..", StringComparison.Ordinal);
                    if (separator > 0)
                    {
                        string left = text.Substring(0, separator).Trim();
                        string right = text.Substring(separator + 2).Trim();
                        if (left.Length > 0)
                        {
                            from = ParseDateOnly(left);
                        }
                        if (right.Length > 0)
                        {
                            to = ParseDateOnly(right).AddDays(1);
                        }
                        break;
                    }

                    DateTime single = ParseDateOnly(text);
                    from = single;
                    to = single.AddDays(1);
                    break;
            }

            long? fromFile = from.HasValue ? from.Value.ToUniversalTime().ToFileTime() : null;
            long? toFile = to.HasValue ? to.Value.ToUniversalTime().ToFileTime() : null;

            if (prefix == "dc")
            {
                query.MinCreated = fromFile;
                query.MaxCreated = toFile;
            }
            else
            {
                query.MinModified = fromFile;
                query.MaxModified = toFile;
            }
        }
        catch (Exception ex)
        {
            query.Errors.Add(prefix + L10n.T(": 时间语法错误 “", ": invalid date “") + text + L10n.T("”：", "”: ") + ex.Message);
        }
    }


    /// <summary>Parses yyyy-MM-dd / yyyy/M/d / yyyyMMdd and similar.</summary>
    public static DateTime ParseDateOnly(string text)
    {
        string value = text.Trim();
        string[] formats =
        {
            "yyyy-MM-dd", "yyyy/M/d", "yyyy.M.d", "yyyyMMdd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm",   // asof: also accepts a date with time of day
        };
        if (DateTime.TryParseExact(value, formats, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var parsed))
        {
            return parsed;
        }

        if (DateTime.TryParse(value, out var fallback))
        {
            return fallback;
        }

        throw new ArgumentException((L10n.IsEnglish ? $"Invalid date “{value}”. Try 2025-01-31." : $"无法解析日期 “{value}”，示例：2025-01-31"));
    }

    private static DateTime StartOfWeek(DateTime date)
    {
        var day = date.DayOfWeek;
        int delta = day == DayOfWeek.Sunday ? 6 : ((int)day - 1);
        return date.AddDays(-delta).Date;
    }

    // Tokenize is also consumed by the editor, so its public output must stay unchanged; only the parser
    // expands OR between name terms, never inside quoted text or a field value (regex:a|b, content:"a|b").
    private static IEnumerable<string> ExpandNameAlternatives(List<string> tokens)
    {
        foreach (string token in tokens)
        {
            if (!token.Contains('|') || token == "|")
            {
                yield return token;
                continue;
            }

            int start = 0;
            bool quoted = false;
            for (int i = 0; i < token.Length; i++)
            {
                char ch = token[i];
                if (ch == '"') { quoted = !quoted; continue; }
                if (quoted) continue;
                if (ch == ':' && i > start) break;
                if (ch != '|') continue;
                if (i > start) yield return token[start..i];
                yield return "|";
                start = i + 1;
            }
            if (start < token.Length) yield return start == 0 ? token : token[start..];
        }
    }

    /// <summary>Splits the query into tokens, keeping spaces inside quotes.</summary>
    public static List<string> Tokenize(string input)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuote = false;

        foreach (var c in input)
        {
            if (c == '"')
            {
                inQuote = !inQuote;
                current.Append(c);
                continue;
            }

            if (!inQuote && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}