using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

/// <summary>Facade the UI uses instead of individual insight modules.</summary>
public static class InsightServices
{
    public static string Explain(Query query, SearchHit hit)
    {
        try
        {
            return SearchInsights.DescribeReason(SearchInsights.Explain(query, hit));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Moves hits opened for this query earlier without changing the hit set or relative order.
    /// </summary>
    public static List<SearchHit> ApplyMemoryBoost(List<SearchHit> hits, string queryText, bool userSorted)
    {
        if (userSorted || hits.Count < 2 || string.IsNullOrWhiteSpace(queryText))
        {
            return hits;
        }

        try
        {
            var boosted = new List<SearchHit>(hits.Count);
            var rest = new List<SearchHit>(hits.Count);

            foreach (var hit in hits)
            {
                if (QueryMemory.BoostOf(queryText, hit.Path) > 0)
                {
                    boosted.Add(hit);
                }
                else
                {
                    rest.Add(hit);
                }
            }

            if (boosted.Count == 0 || boosted.Count == hits.Count)
            {
                return hits;
            }

            // OrderBy is stable; List.Sort would reorder equal-boost hits on every query.
            boosted = boosted
                .OrderByDescending(h => QueryMemory.BoostOf(queryText, h.Path))
                .ToList();

            boosted.AddRange(rest);
            return boosted;
        }
        catch
        {
            return hits;
        }
    }

    public static string DescribeBudget(SearchResult result, int maxResults) =>
        SearchInsights.DescribeBudget(result, maxResults).Verdict;


    public static bool IsQuietEnvironment() => FocusGuard.IsQuiet;

    public static string DescribeQuietState() => FocusGuard.Describe();
}
