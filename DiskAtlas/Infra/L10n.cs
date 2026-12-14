global using DiskAtlas.Infra;

using System.Globalization;

namespace DiskAtlas.Infra;

internal static class L10n
{
    private static volatile bool _english;

    internal static bool IsEnglish => _english;
    internal static CultureInfo UiCulture => CultureInfo.GetCultureInfo(_english ? "en-US" : "zh-CN");
    internal static string DeleteWord => T("删除", "DELETE");
    internal static string PurgeWord => T("永久删除", "PURGE");

    internal static string T(string zh, string en) => _english ? en : zh;

    internal static void SetLanguage(string? language)
    {
        _english = language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;
        var culture = UiCulture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
