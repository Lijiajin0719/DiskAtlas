using DiskAtlas.Core.Rules;

namespace DiskAtlas.Core;

/// <summary>Which copy of a duplicate group to keep.</summary>
public enum KeepStrategy
{
    PathOrder = 0,
    Newest = 1,
    Earliest = 2,
    ShortestPath = 3,
    LargestSize = 4,
}

/// <summary>Applies a keep strategy: picks the keeper and fills Keep/Savings/Advice. Pure, no IO.</summary>
public static class DuplicateKeeper
{
    public static string Label(KeepStrategy strategy) => strategy switch
    {
        KeepStrategy.Newest => "最新修改",
        KeepStrategy.Earliest => "最早修改",
        KeepStrategy.ShortestPath => "路径最短",
        KeepStrategy.LargestSize => "体积最大",
        _ => "按路径序",
    };

    /// <summary>
    /// Picks the keeper and fills Keep/Savings/Advice. With <paramref name="approximate"/>,
    /// savings sum all but the keeper because near-duplicate sizes differ.
    /// </summary>
    public static CleanupSuggestion? Apply(DuplicateGroup group, KeepStrategy strategy, bool approximate = false)
    {
        if (group.Files.Count == 0)
        {
            group.Keep = null;
            group.Savings = 0;
            return null;
        }

        CleanupSuggestion keep = strategy switch
        {
            KeepStrategy.Newest => MaxBy(group.Files, file => file.Modified),
            KeepStrategy.Earliest => MinBy(group.Files, file => file.Modified == 0 ? long.MaxValue : file.Modified),
            KeepStrategy.ShortestPath => MinBy(group.Files, file => (long)file.Path.Length),
            KeepStrategy.LargestSize => MaxBy(group.Files, file => file.Size),
            _ => group.Files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).First(),
        };

        group.Keep = keep;
        group.Savings = approximate
            ? Math.Max(0, group.Files.Sum(file => file.Size) - keep.Size)
            : group.Size * Math.Max(0, group.Files.Count - 1);

        foreach (var file in group.Files)
        {
            file.Advice = ReferenceEquals(file, keep)
                ? $"按「{Label(strategy)}」保留这一份"
                : (approximate ? "与保留项画面近似，可删除（保留项已按策略选定）"
                               : "与保留项内容完全一致，可删除");
        }

        return keep;
    }

    private static CleanupSuggestion MaxBy(List<CleanupSuggestion> files, Func<CleanupSuggestion, long> key)
    {
        CleanupSuggestion best = files[0];
        long bestKey = key(best);
        foreach (var file in files)
        {
            long candidate = key(file);
            // Ties go to the lower path, so repeated scans pick the same keeper.
            if (candidate > bestKey ||
                (candidate == bestKey && string.CompareOrdinal(file.Path, best.Path) < 0))
            {
                best = file;
                bestKey = candidate;
            }
        }

        return best;
    }

    private static CleanupSuggestion MinBy(List<CleanupSuggestion> files, Func<CleanupSuggestion, long> key)
    {
        CleanupSuggestion best = files[0];
        long bestKey = key(best);
        foreach (var file in files)
        {
            long candidate = key(file);
            if (candidate < bestKey ||
                (candidate == bestKey && string.CompareOrdinal(file.Path, best.Path) < 0))
            {
                best = file;
                bestKey = candidate;
            }
        }

        return best;
    }
}
