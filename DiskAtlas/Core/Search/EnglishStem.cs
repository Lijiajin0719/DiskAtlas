namespace DiskAtlas.Core.Search;

/// <summary>
/// Minimal suffix stemming for the second-pass top-up search only (e.g. running finds run.exe);
/// first-pass matching is never altered. A full Porter stemmer would over-merge distinct words.
/// </summary>
public static class EnglishStem
{
    /// <summary>Words shorter than this are too ambiguous to stem-match.</summary>
    public const int MinWordLength = 4;

    /// <summary>Suffixes, longest first; the first match wins.</summary>
    private static readonly string[] Suffixes =
    {
        "izations", "ization", "ations", "ation", "ments", "ment",
        "ingly", "fully", "ness", "less",
        "ing", "ies", "ied", "est", "ed", "es", "ly", "er", "s", "ful", "ous",
    };

    /// <summary>Stem of a lowercase word; returns the input when it cannot be reduced.</summary>
    public static string Stem(string? word)
    {
        if (string.IsNullOrEmpty(word))
        {
            return string.Empty;
        }

        string value = word.ToLowerInvariant();
        if (value.Length <= 3)
        {
            return value;
        }

        foreach (string suffix in Suffixes)
        {
            if (!value.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            int keep = value.Length - suffix.Length;
            if (keep < 3)
            {
                continue;
            }

            string candidate = value[..keep];

            // ies/ied back to y (stories to story)
            if (suffix is "ies" or "ied")
            {
                return candidate + "y";
            }

            // Undo doubled consonants (running to runn to run)
            if (candidate.Length >= 4 &&
                candidate[^1] == candidate[^2] &&
                IsConsonant(candidate[^1]))
            {
                candidate = candidate[..^1];
            }

            if (candidate.Length >= 3)
            {
                return candidate;
            }
        }

        return value;
    }

    /// <summary>
    /// True when some word in the name shares the query's stem, or the stems are prefixes within 2 chars
    /// (files/file, installation/install).
    /// </summary>
    public static bool Matches(string? name, string? query)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(query) || !IsAsciiLetters(query))
        {
            return false;
        }

        if (query.Length < MinWordLength)
        {
            return false;
        }

        // Cheap pre-filter: stemming only removes suffixes, so the name must contain the query's first 3 letters.
        if (name.AsSpan().IndexOf(query.AsSpan(0, 3), StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        string queryStem = Stem(query);
        if (queryStem.Length < 3)
        {
            return false;
        }

        int tokenStart = -1;
        for (int i = 0; i <= name.Length; i++)
        {
            bool letter = i < name.Length && IsAsciiLetter(name[i]);
            if (letter && tokenStart < 0)
            {
                tokenStart = i;
            }
            else if (!letter && tokenStart >= 0)
            {
                int length = i - tokenStart;
                if (length >= 3)
                {
                    string token = name.AsSpan(tokenStart, length).ToString();
                    if (MatchesStem(token, queryStem))
                    {
                        return true;
                    }
                }

                tokenStart = -1;
            }
        }

        return false;
    }

    private static bool MatchesStem(string token, string queryStem)
    {
        string tokenStem = Stem(token);
        if (tokenStem.Length < 3)
        {
            return false;
        }

        if (tokenStem.Equals(queryStem, StringComparison.Ordinal))
        {
            return true;
        }

        bool tokenIsShorter = tokenStem.Length <= queryStem.Length;
        string shorter = tokenIsShorter ? tokenStem : queryStem;
        string longer = tokenIsShorter ? queryStem : tokenStem;
        return shorter.Length >= 4 &&
               longer.Length - shorter.Length <= 2 &&
               longer.StartsWith(shorter, StringComparison.Ordinal);
    }

    private static bool IsAsciiLetters(string text)
    {
        foreach (char c in text)
        {
            if (!IsAsciiLetter(c))
            {
                return false;
            }
        }

        return text.Length > 0;
    }

    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsConsonant(char c) => c is not ('a' or 'e' or 'i' or 'o' or 'u');
}
