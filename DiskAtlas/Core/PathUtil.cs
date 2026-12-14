namespace DiskAtlas.Core;

/// <summary>
/// Normalizes paths: / to \, collapsing repeated separators and trimming trailing ones, keeping UNC prefixes.
/// .NET enumeration appends "\name" verbatim, so mixed separators otherwise yield "E://x//y\file".
/// </summary>
public static class PathUtil
{
    public static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        string text = path.Replace('/', '\\');

        // Collapse repeats, keeping the UNC "\\" or device "\\?\" prefix.
        int prefixLen = 0;
        if (text.StartsWith("\\\\?\\", StringComparison.Ordinal))
        {
            prefixLen = 4;
        }
        else if (text.StartsWith("\\\\", StringComparison.Ordinal))
        {
            prefixLen = 2;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        builder.Append(text, 0, prefixLen);
        bool lastWasSep = prefixLen > 0;
        for (int i = prefixLen; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\')
            {
                if (!lastWasSep)
                {
                    builder.Append(c);
                }
                lastWasSep = true;
            }
            else
            {
                builder.Append(c);
                lastWasSep = false;
            }
        }

        string result = builder.ToString();
        // Keep the trailing separator of volume roots like "C:\"; drop it elsewhere.
        if (result.Length > 3 && result.EndsWith('\\') && result[1] == ':')
        {
            result = result.TrimEnd('\\');
        }

        return result;
    }

    public static bool EqualsPath(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
}
