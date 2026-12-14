namespace DiskAtlas.Core.Search;

/// <summary>
/// Pinyin initials matching for the second-pass top-up search: consecutive CJK runs become initial strings
/// (polyphones offer alternatives), and an ASCII query must consume one run segment.
/// </summary>
public static class PinyinMatcher
{
    /// <summary>Names are matched in place and are no longer retained by this matcher.</summary>
    public const int MaxCacheEntries = 0;

    /// <summary>
    /// Longest query still treated as initials; longer letter-only queries (full pinyin) skip the top-up scan,
    /// which would otherwise cost a full second pass.
    /// </summary>
    public const int MaxInitialsQueryLength = 6;

    /// <summary>Pure ASCII letters of length 2 or more, so it can be an initials query.</summary>
    public static bool IsPureAsciiLetters(string? text)
    {
        if (text is null || text.Length < 2)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Case-insensitive initials match of a file name against a query.</summary>
    public static bool Matches(string? name, string? query)
    {
        return !string.IsNullOrEmpty(name) && IsPureAsciiLetters(query) &&
               MatchesInitials(name, query!.ToLowerInvariant());
    }

    internal static bool MatchesInitials(string name, string lower)
    {
        if (lower.Length is 0 or > 128 || name.Length < lower.Length ||
            !name.AsSpan().ContainsAnyInRange('\u3400', '\uFAFF')) return false;

        // Every character consumes exactly one letter, including polyphonic alternatives.
        for (int start = 0; start <= name.Length - lower.Length; start++)
        {
            int offset = 0;
            while (offset < lower.Length)
            {
                char c = name[start + offset];
                if (!ChineseVariant.IsCjk(c) || !PinyinTable.TryGetInitials(c, out string choices) ||
                    !choices.Contains(lower[offset])) break;
                offset++;
            }
            if (offset == lower.Length) return true;
        }
        return false;
    }

    public static List<string> InitialsOfName(string? name)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(name)) return result;
        for (int i = 0; i < name.Length;)
        {
            if (!ChineseVariant.IsCjk(name[i]))
            {
                i++;
                continue;
            }
            var run = new System.Text.StringBuilder();
            while (i < name.Length && ChineseVariant.IsCjk(name[i]))
                run.Append(PinyinTable.TryGetInitials(name[i++], out var choices) ? choices[0] : '?');
            result.Add(run.ToString());
        }
        return result;
    }
}
