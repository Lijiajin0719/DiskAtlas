using System.Text.RegularExpressions;

namespace DiskAtlas.Core.Content;

public static partial class ContentText
{
    internal static Func<string?, bool>? PrepareTextFilter(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return null;
        var tokens = Lex(expression);
        if (tokens.Count == 0) return null;
        int position = 0;
        TokKind? Peek() => position < tokens.Count ? tokens[position].Kind : null;
        Tok Take() => tokens[position++];
        Func<string, bool> Primary()
        {
            var k = Peek();
            if (k is null) return _ => true;
            if (k == TokKind.LParen)
            {
                Take();
                var group = Or();
                if (Peek() == TokKind.RParen) Take();
                return group;
            }
            if (k is TokKind.Term or TokKind.Phrase)
            {
                string term = Take().Text.ToLowerInvariant();
                return lower => lower.Contains(term, StringComparison.Ordinal);
            }
            Take();
            return _ => true;
        }
        Func<string, bool> Unary()
        {
            if (Peek() != TokKind.Not) return Primary();
            Take();
            var inner = Unary();
            return text => !inner(text);
        }
        Func<string, bool> And()
        {
            var first = Unary();
            List<Func<string, bool>>? rest = null;
            while (Peek() is TokKind kind)
            {
                if (kind == TokKind.And) Take();
                else if (kind is not (TokKind.Term or TokKind.Phrase or TokKind.Not or TokKind.LParen)) break;
                (rest ??= []).Add(Unary());
            }
            if (rest is null) return first;
            return text =>
            {
                if (!first(text)) return false;
                foreach (var test in rest) if (!test(text)) return false;
                return true;
            };
        }
        Func<string, bool> Or()
        {
            var first = And();
            List<Func<string, bool>>? rest = null;
            while (Peek() == TokKind.Or)
            {
                Take();
                (rest ??= []).Add(And());
            }
            if (rest is null) return first;
            return text =>
            {
                if (first(text)) return true;
                foreach (var test in rest) if (test(text)) return true;
                return false;
            };
        }
        try
        {
            var predicate = Or();
            return text => predicate((text ?? string.Empty).ToLowerInvariant());
        }
        catch { return null; }
    }

    internal static Func<string, bool> PrepareAdvanced(ContentAdvancedOptions options)
    {
        (string Lower, Regex? Boundary)[] Make(List<string> terms) => terms.Where(term => term.Length > 0)
            .Select(term => (term.ToLowerInvariant(), options.Exact && !ContainsCjk(term)
                ? new Regex(@"(?<![0-9A-Za-z_])" + Regex.Escape(term) + @"(?![0-9A-Za-z_])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)
                : null)).ToArray();
        var all = Make(options.IncludeAll);
        var any = Make(options.IncludeAny);
        var exclude = Make(options.Exclude);
        bool sameParagraph = options.SameParagraph;
        int maxGap = options.MaxGap;
        bool needLower = (all.Length >= 2 && (sameParagraph || maxGap > 0)) ||
            all.Any(x => x.Boundary is null) || any.Any(x => x.Boundary is null) || exclude.Any(x => x.Boundary is null);
        return content =>
        {
            if (string.IsNullOrEmpty(content)) return false;
            string lower = needLower ? content.ToLowerInvariant() : content;
            bool Has((string Lower, Regex? Boundary) term) => term.Boundary?.IsMatch(content) ??
                lower.Contains(term.Lower, StringComparison.Ordinal);
            foreach (var term in all) if (!Has(term)) return false;
            if (any.Length > 0 && !any.Any(Has)) return false;
            foreach (var term in exclude) if (Has(term)) return false;
            if (all.Length < 2) return true;
            if (sameParagraph)
            {
                var left = lower.AsSpan();
                while (true)
                {
                    int end = left.IndexOf('\n');
                    var line = end < 0 ? left : left[..end];
                    bool matched = true;
                    foreach (var t in all)
                        if (line.IndexOf(t.Lower.AsSpan(), StringComparison.Ordinal) < 0) { matched = false; break; }
                    if (matched) return true;
                    if (end < 0) return false;
                    left = left[(end + 1)..];
                }
            }
            if (maxGap <= 0) return true;
            int min = int.MaxValue, max = 0;
            foreach (var t in all)
            {
                int p = lower.IndexOf(t.Lower, StringComparison.Ordinal);
                if (p < 0) return false;
                min = Math.Min(min, p);
                max = Math.Max(max, p + t.Lower.Length);
            }
            return max - min <= maxGap;
        };
    }
}

