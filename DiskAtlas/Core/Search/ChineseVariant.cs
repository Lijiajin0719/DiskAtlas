using DiskAtlas.Native;

namespace DiskAtlas.Core.Search;

/// <summary>
/// Simplified/traditional mapping via LCMapStringEx. Used only in the second-pass top-up search,
/// and any mapping failure falls back to the original text.
/// </summary>
public static class ChineseVariant
{
    /// <summary>True for CJK ideographs (ext A, base, compatibility); kana and hangul excluded.</summary>
    public static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (char c in text)
        {
            if (IsCjk(c))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsCjk(char c) =>
        c is >= '\u3400' and <= '\u4DBF' or   // extension A
        >= '\u4E00' and <= '\u9FFF' or        // base block
        >= '\uF900' and <= '\uFAFF';          // compatibility

    public static string ToSimplified(string? text) => Map(text, Win32.LCMAP_SIMPLIFIED_CHINESE);

    public static string ToTraditional(string? text) => Map(text, Win32.LCMAP_TRADITIONAL_CHINESE);

    private static string Map(string? text, uint flags)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        try
        {
            // Mapping is 1:1 per character, so a buffer of the source length suffices.
            var buffer = new char[text.Length];
            int mapped = Win32.LCMapStringEx(
                null,
                flags,
                text,
                text.Length,
                buffer,
                buffer.Length,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            if (mapped <= 0)
            {
                return text;   // Mapping failed: return the original, no exception
            }

            return new string(buffer, 0, Math.Min(mapped, buffer.Length));
        }
        catch
        {
            return text;
        }
    }
}
