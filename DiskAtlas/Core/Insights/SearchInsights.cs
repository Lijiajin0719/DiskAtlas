using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

/// <summary>Secondary analysis over existing results; safe on a background thread.</summary>
public static class SearchInsights
{

    /// <summary>Describes scan cost and hit count from the existing SearchResult.</summary>
    public static QueryBudgetReport DescribeBudget(SearchResult result, int maxResults)
    {
        var report = new QueryBudgetReport
        {
            Scanned = result.Scanned,
            ElapsedMs = result.ElapsedMs,
            Hits = result.Hits.Count,
            Truncated = result.Truncated,
            MaxResults = maxResults,
        };

        report.Verdict = BuildVerdict(report);
        return report;
    }

    private static string BuildVerdict(QueryBudgetReport report)
    {
        if (report.Scanned <= 0)
        {
            return L10n.T("未扫描任何节点（索引可能尚未加载）", "No nodes scanned. The index may not be ready.");
        }

        string speed = report.ElapsedMs <= 0
            ? L10n.T("小于 1ms", "Under 1 ms")
            : $"{report.ElapsedMs}ms";

        string verdict = (L10n.IsEnglish ? $"{report.Scanned:N0} nodes scanned in {speed} · {report.Hits:N0} matches" : $"扫描 {report.Scanned:N0} 个节点，用时 {speed}，命中 {report.Hits:N0} 项");

        var notes = new List<string>();

        if (report.NanosPerNode > 120)
        {
            notes.Add(L10n.T("单节点耗时偏高，通常是模糊匹配(~)或正则拖慢的", "Fuzzy search (~) or regex may be slowing the scan."));
        }

        if (report.Truncated)
        {
            notes.Add((L10n.IsEnglish ? $"Showing the first {report.MaxResults:N0} results" : $"已达上限 {report.MaxResults:N0}，结果被截断"));
        }

        if (report.Scanned > 3_000_000 && report.ElapsedMs > 300)
        {
            notes.Add(L10n.T("全量扫描，建议加扩展名或路径条件缩小范围", "Full scan. Narrow the search by extension or path."));
        }

        return notes.Count == 0 ? verdict : verdict + L10n.T("；", "; ") + string.Join(L10n.T("；", "; "), notes);
    }


    /// <summary>Replays matching for the few visible rows instead of storing reasons on SearchHit.</summary>
    public static MatchReason Explain(Query query, SearchHit hit)
    {
        var reasons = MatchReason.Filter;

        if (hit.Node.Modified != 0 &&
            DateTime.FromFileTimeUtc(hit.Node.Modified) >= DateTime.UtcNow.AddDays(-2))
        {
            reasons |= MatchReason.Recent;
        }

        if (query.OrGroups.Count == 0)
        {
            return reasons;
        }

        foreach (var group in query.OrGroups)
        {
            var groupReasons = MatchReason.None;
            bool groupMatched = true;

            foreach (var term in group)
            {
                var termReason = ExplainTerm(term, hit.Name, hit.Path);
                bool matched = termReason != MatchReason.None;

                if (term.Negate)
                {
                    if (matched)
                    {
                        groupMatched = false;
                        break;
                    }
                }
                else if (!matched)
                {
                    groupMatched = false;
                    break;
                }
                else
                {
                    groupReasons |= termReason;
                }
            }

            if (groupMatched)
            {
                return reasons | groupReasons;
            }
        }

        return reasons;
    }

    private static MatchReason ExplainTerm(QueryTerm term, string name, string path)
    {
        if (term.PathSegments is { Length: > 0 } segments)
        {
            int cursor = 0;
            foreach (var segment in segments)
            {
                int index = path.AsSpan(cursor).IndexOf(segment.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    return MatchReason.None;
                }

                cursor += index + segment.Length;
            }

            return MatchReason.PathSegment;
        }

        if (Matches(term, name))
        {
            return term.Mode switch
            {
                MatchMode.Wildcard => MatchReason.Wildcard,
                MatchMode.Fuzzy => MatchReason.Fuzzy,
                _ => MatchReason.FileName,
            };
        }

        if (term.MatchPath && Matches(term, path))
        {
            return MatchReason.PathSegment;
        }

        return MatchReason.None;
    }

    private static bool Matches(QueryTerm term, string text)
    {
        var span = text.AsSpan();
        bool ignoreCase = !term.CaseSensitive;
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return term.Mode switch
        {
            MatchMode.Substring => span.Contains(term.Text.AsSpan(), comparison),
            MatchMode.Wildcard => Wildcard.IsMatch(span, term.Text.AsSpan(), ignoreCase),
            MatchMode.Fuzzy => Fuzzy.IsSubsequence(span, term.Text.AsSpan(), ignoreCase),
            MatchMode.Regex => term.Expression is not null && term.Expression.IsMatch(text),
            _ => false,
        };
    }

    public static string DescribeReason(MatchReason reason)
    {
        var parts = new List<string>(3);

        if ((reason & MatchReason.FileName) != 0) parts.Add(L10n.T("文件名命中", "File name"));
        if ((reason & MatchReason.PathSegment) != 0) parts.Add(L10n.T("路径段命中", "Path segment"));
        if ((reason & MatchReason.Wildcard) != 0) parts.Add(L10n.T("通配符命中", "Wildcard"));
        if ((reason & MatchReason.Fuzzy) != 0) parts.Add(L10n.T("模糊匹配", "Fuzzy match"));
        if ((reason & MatchReason.Recent) != 0) parts.Add(L10n.T("最近修改", "Recently modified"));

        return parts.Count == 0 ? L10n.T("条件过滤命中", "Filter match") : string.Join(" · ", parts);
    }


    /// <summary>Groups hits by file name in O(n) over the current results.</summary>
    public static List<NameClan> BuildNameClans(IEnumerable<SearchHit> hits)
    {
        var map = new Dictionary<string, NameClan>(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in hits)
        {
            if (hit.Name.Length == 0 || hit.Node.IsDirectory)
            {
                continue;
            }

            if (!map.TryGetValue(hit.Name, out var clan))
            {
                clan = new NameClan { Name = hit.Name };
                map[hit.Name] = clan;
            }

            clan.Members.Add(new ClanMember
            {
                Path = hit.Path,
                Size = Math.Max(0, hit.Node.Size),
                Modified = hit.Node.ModifiedUtc,
                IsDirectory = hit.Node.IsDirectory,
            });
        }

        return map.Values
            .Where(c => c.Members.Count > 1)
            .OrderByDescending(c => c.Members.Count)
            .ThenByDescending(c => c.TotalSize)
            .Take(InsightLimits.MaxGroups)
            .ToList();
    }


    private static readonly Regex VersionSuffix = new(
        @"(\s*[-_ ]?\s*(v|ver|version|rev)\s*\d+(\.\d+)*)|(\s*[-_ ]?\s*(final|finale|done|ok|latest|new|old|copy|backup|bak))|(\s*[-_ ]?\s*副本)|(\s*[-_ ]?\s*最终版?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BracketCopy = new(
        @"\s*[\(\（]\s*\d+\s*[\)\）]\s*$",
        RegexOptions.Compiled);

    private static readonly Regex DateSuffix = new(
        @"[-_ ](20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])$",
        RegexOptions.Compiled);

    /// <summary>Strips version, copy and date suffixes to group versions of the same document.</summary>
    public static List<VersionGroup> BuildVersionGroups(IEnumerable<SearchHit> hits, int minVersions = 2)
    {
        var map = new Dictionary<string, VersionGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var hit in hits)
        {
            if (hit.Node.IsDirectory || hit.Name.Length == 0)
            {
                continue;
            }

            string extension = System.IO.Path.GetExtension(hit.Name);
            string stem = System.IO.Path.GetFileNameWithoutExtension(hit.Name);
            string label = string.Empty;

            var dateMatch = DateSuffix.Match(stem);
            if (dateMatch.Success)
            {
                label = dateMatch.Groups[0].Value.TrimStart('-', '_', ' ');
                stem = stem[..dateMatch.Index];
            }

            var bracketMatch = BracketCopy.Match(stem);
            if (bracketMatch.Success)
            {
                if (label.Length == 0) label = bracketMatch.Value.Trim();
                stem = stem[..bracketMatch.Index];
            }

            var versionMatch = VersionSuffix.Match(stem);
            if (versionMatch.Success && versionMatch.Index > 0)
            {
                if (label.Length == 0) label = versionMatch.Value.Trim(' ', '-', '_');
                stem = stem[..versionMatch.Index];
            }

            stem = stem.Trim(' ', '-', '_', '.');
            if (stem.Length < 2)
            {
                continue;
            }

            string key = stem + "|" + extension.ToLowerInvariant();
            if (!map.TryGetValue(key, out var group))
            {
                group = new VersionGroup { Stem = stem, Extension = extension };
                map[key] = group;
            }

            group.Versions.Add(new VersionEntry
            {
                Path = hit.Path,
                Name = hit.Name,
                Size = Math.Max(0, hit.Node.Size),
                Modified = hit.Node.ModifiedUtc,
                Label = label,
            });
        }

        return map.Values
            .Where(g => g.Versions.Count >= Math.Max(2, minVersions))
            .OrderByDescending(g => g.Versions.Count)
            .Take(InsightLimits.MaxGroups)
            .ToList();
    }

}
