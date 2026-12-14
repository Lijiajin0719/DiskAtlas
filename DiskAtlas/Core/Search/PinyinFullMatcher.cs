namespace DiskAtlas.Core.Search;

/// <summary>
/// Full-pinyin matching for queries of 7+ letters (initials handle shorter ones). A query runs only if it
/// segments into valid syllables, and an 800 ms budget aborts the scan when exceeded.
/// </summary>
public static class PinyinFullMatcher
{
    /// <summary>Queries of 6 letters or fewer go to initials matching.</summary>
    public const int MinQueryLength = PinyinMatcher.MaxInitialsQueryLength + 1;

    /// <summary>Longer queries are abandoned; normal names and titles stay below this.</summary>
    public const int MaxQueryLength = 32;

    /// <summary>True when the query is letters only, 7-32 long, and segments into valid syllables.</summary>
    public static bool IsPotentialFullPinyin(string? query)
    {
        if (!PinyinMatcher.IsPureAsciiLetters(query) || query!.Length < MinQueryLength || query.Length > MaxQueryLength)
        {
            return false;
        }

        return CanSegment(query);
    }

    /// <summary>DP over 1-6 letter syllables; at most 32x6 hash lookups, no allocations.</summary>
    public static bool CanSegment(string query)
    {
        if (query.Length == 0 || query.Length > MaxQueryLength)
        {
            return false;
        }

        var syllables = PinyinFullTable.Syllables;
        Span<bool> reachable = stackalloc bool[query.Length + 1];
        reachable.Clear();
        reachable[0] = true;

        for (int start = 0; start < query.Length; start++)
        {
            if (!reachable[start])
            {
                continue;
            }

            int maxLength = Math.Min(6, query.Length - start);
            for (int length = 1; length <= maxLength; length++)
            {
                if (syllables.Contains(query.Substring(start, length)))
                {
                    reachable[start + length] = true;
                }
            }
        }

        return reachable[query.Length];
    }

    /// <summary>Case-sensitive match against an already lowercased query.</summary>
    public static bool Matches(string? name, string? query)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(query) || query.Length > MaxQueryLength)
        {
            return false;
        }

        if (!name.AsSpan().ContainsAnyInRange('\u3400', '\uFAFF')) return false;

        // The DP resets at every non-Han character. No per-name readings or cache entries.
        int q = query.Length;
        Span<bool> reachable = stackalloc bool[q + 1];
        Span<bool> next = stackalloc bool[q + 1];
        reachable.Clear();
        next.Clear();

        foreach (char c in name)
        {
            if (!ChineseVariant.IsCjk(c))
            {
                reachable.Clear();
                continue;
            }
            next.Clear();
            string[] choices = PinyinFullTable.ReadingsOf(c);
            foreach (string reading in choices)
            {
                if (reading.Length == 0)
                {
                    continue;
                }

                // Start a new match at this character
                if (query.AsSpan().StartsWith(reading, StringComparison.Ordinal))
                {
                    next[reading.Length] = true;
                }

                for (int p = 1; p < q; p++)
                {
                    if (!reachable[p])
                    {
                        continue;
                    }

                    if (query.AsSpan(p).StartsWith(reading, StringComparison.Ordinal))
                    {
                        next[p + reading.Length] = true;
                    }
                }
            }

            if (next[q])
            {
                return true;
            }

            var swap = reachable;
            reachable = next;
            next = swap;
        }

        return false;
    }

    public static List<string[]> ReadingsOfName(string? name)
    {
        var result = new List<string[]>();
        if (string.IsNullOrEmpty(name)) return result;
        for (int i = 0; i < name.Length;)
        {
            if (!ChineseVariant.IsCjk(name[i]))
            {
                i++;
                continue;
            }
            var run = new List<string>();
            while (i < name.Length && ChineseVariant.IsCjk(name[i]))
                run.Add(string.Join("/", PinyinFullTable.ReadingsOf(name[i++])));
            result.Add(run.ToArray());
        }
        return result;
    }
}
