using DiskAtlas.Infra;

namespace DiskAtlas.Core;

/// <summary>Live numbers for the running index operation (build, rebuild, scan or sync).</summary>
public readonly record struct IndexActivity(
    long Done,
    long Total,
    double ItemsPerSecond,
    TimeSpan? Remaining,
    long BytesDone = 0,
    long BytesTotal = 0)
{
    public static readonly IndexActivity None = default;

    public bool HasData => Done > 0 || Total > 0 || BytesTotal > 0;
}

/// <summary>Progress of bulk indexing work; Total &lt;= 0 means the total is unknown.</summary>
public readonly record struct ScanWork(long Done, long Total, long BytesDone = 0, long BytesTotal = 0);

public static class IndexActivityFormat
{
    /// <summary>One-line summary: items done/total, rate and estimated time left.</summary>
    public static string Describe(IndexPhase phase, IndexActivity activity)
    {
        if (!activity.HasData)
        {
            return string.Empty;
        }

        var parts = new List<string>(4);
        if (phase == IndexPhase.Syncing)
        {
            parts.Add(L10n.T($"已处理变更 {activity.Done:N0} 条", $"{activity.Done:N0} changes processed"));
            parts.Add(L10n.T($"{activity.ItemsPerSecond:N0} 条/秒", $"{activity.ItemsPerSecond:N0} changes/s"));
            if (activity.BytesTotal > 0)
            {
                parts.Add($"{activity.BytesDone / 1048576.0:N1} / {activity.BytesTotal / 1048576.0:N1} MB");
            }
        }
        else
        {
            parts.Add(activity.Total > 0
                ? L10n.T($"已处理 {activity.Done:N0} / {activity.Total:N0} 项", $"{activity.Done:N0} / {activity.Total:N0} items")
                : L10n.T($"已处理 {activity.Done:N0} 项", $"{activity.Done:N0} items"));
            parts.Add(L10n.T($"{activity.ItemsPerSecond:N0} 项/秒", $"{activity.ItemsPerSecond:N0} items/s"));
        }

        if (activity.Remaining is { } remaining && remaining > TimeSpan.Zero)
        {
            parts.Add(L10n.T($"预计剩余 {Duration(remaining)}", $"about {Duration(remaining)} left"));
        }

        return string.Join(" · ", parts);
    }

    public static string Duration(TimeSpan span)
    {
        if (span.TotalSeconds < 1)
        {
            return L10n.T("不到 1 秒", "<1 s");
        }

        int seconds = (int)Math.Ceiling(span.TotalSeconds);
        if (seconds < 60)
        {
            return L10n.T($"{seconds} 秒", $"{seconds} s");
        }

        int minutes = seconds / 60;
        int rest = seconds % 60;
        if (minutes < 60)
        {
            return rest > 0
                ? L10n.T($"{minutes} 分 {rest} 秒", $"{minutes} min {rest} s")
                : L10n.T($"{minutes} 分钟", $"{minutes} min");
        }

        int hours = minutes / 60;
        minutes %= 60;
        return minutes > 0
            ? L10n.T($"{hours} 小时 {minutes} 分", $"{hours} h {minutes} min")
            : L10n.T($"{hours} 小时", $"{hours} h");
    }
}
