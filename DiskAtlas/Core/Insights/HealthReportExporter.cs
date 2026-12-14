using System.Text;

namespace DiskAtlas.Core.Insights;

/// <summary>
/// Assembles existing read-only insights into one Markdown report; run on a background thread.
/// </summary>
public static class HealthReportExporter
{
    public static string Build(
        DiskAtlas.Core.IndexEngine engine,
        DiskAtlas.Infra.AppConfig config,
        IReadOnlyCollection<string>? ignoredPaths = null,
        System.Threading.CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# DiskAtlas 索引健康报告");
        sb.AppendLine();
        sb.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"索引规模：{engine.TotalNodes:N0} 个对象 · 卷 [{string.Join(" ", engine.Letters)}]"
            + (engine.VolumeCount == 0 ? "（索引为空，以下各节按无数据处理）" : string.Empty));
        sb.AppendLine($"运行模式：{(config.EnableUsnSync ? "后台增量同步已开启" : "后台增量同步已关闭（索引不会自动跟进磁盘变化）")}"
            + $" · {(config.ShowHiddenFiles ? "含隐藏项" : "隐藏项不显示")}");
        sb.AppendLine();

        sb.AppendLine("## 1. 索引体检（抽样核对磁盘与索引是否一致）");
        sb.AppendLine();
        try
        {
            var health = IndexInsights.CheckHealth(engine, config, ct);
            sb.AppendLine(health.Summary);
            sb.AppendLine();
            sb.AppendLine($"- 抽样对象：{health.SampledNodes:N0}，其中磁盘上已不存在：{health.MissingOnDisk:N0}"
                + $"（偏差率 {health.DriftRatio:P1}，> 3% 建议重建索引）");
            sb.AppendLine($"- 抽样目录：{health.SampledDirectories:N0}，发现未入索引的文件：{health.UnindexedFiles:N0}");
            if (health.Samples.Count > 0)
            {
                sb.AppendLine("- 样本：");
                foreach (string sample in health.Samples.Take(10))
                {
                    sb.AppendLine($"  - {sample}");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"体检未完成：{ex.Message}");
        }

        sb.AppendLine();

        sb.AppendLine("## 2. 索引覆盖（哪些目录进了索引、哪些被规则排除）");
        sb.AppendLine();
        try
        {
            var coverage = IndexInsights.BuildCoverage(engine, config,
                ignoredPaths ?? Array.Empty<string>(), ct);
            var grouped = coverage
                .GroupBy(entry => entry.State)
                .OrderByDescending(group => group.Count());
            foreach (var group in grouped)
            {
                sb.AppendLine($"- {StateLabel(group.Key)}：{group.Count():N0} 项"
                    + $"（估算对象 {group.Sum(entry => entry.ObjectEstimate):N0}）");
            }

            sb.AppendLine();
            sb.AppendLine("| 状态 | 目录 | 对象估算 |");
            sb.AppendLine("|---|---|---|");
            foreach (var entry in coverage.Where(e => e.State != CoverageState.Indexed)
                         .OrderByDescending(entry => entry.ObjectEstimate).Take(40))
            {
                sb.AppendLine($"| {StateLabel(entry.State)} | {entry.Directory} | {entry.ObjectEstimate:N0} |");
            }

            if (coverage.Count(entry => entry.State != CoverageState.Indexed) > 40)
            {
                sb.AppendLine($"| … | 其余 {coverage.Count(entry => entry.State != CoverageState.Indexed) - 40:N0} 项从略 | |");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"覆盖统计未完成：{ex.Message}");
        }

        sb.AppendLine();

        sb.AppendLine("## 3. 最近 7 天空间增长榜");
        sb.AppendLine();
        try
        {
            var growth = IndexInsights.GrowthLedger(engine, 7, ct);
            if (growth.Count == 0)
            {
                sb.AppendLine("近 7 天没有可归属的新增对象（或索引里没有带创建时间的条目）。");
            }
            else
            {
                sb.AppendLine("| 目录 | 新增字节 | 新增项 | 删除项（仅计数） |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var entry in growth.Take(15))
                {
                    sb.AppendLine($"| {entry.Directory} | {InsightFormat.Bytes(entry.AddedBytes)} | "
                        + $"{entry.AddedCount:N0} | {entry.RemovedCount:N0} |");
                }

                sb.AppendLine();
                sb.AppendLine("> USN 的删除事件不携带文件大小，所以删除量只给条数、不给字节 —— "
                    + "榜上的\"新增字节\"不是净值。");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"增长榜未完成：{ex.Message}");
        }

        sb.AppendLine();

        sb.AppendLine("## 4. 异常批量改写检测（mtime 分布，不下结论）");
        sb.AppendLine();
        try
        {
            var alerts = AnomalyDetector.Scan(engine, ct: ct);
            if (alerts.Count == 0)
            {
                sb.AppendLine("近 7 天没有发现\"短时间内大量既有文件被集中改写\"的时间桶。");
            }
            else
            {
                sb.AppendLine($"发现 {alerts.Count:N0} 个异常时间桶（按影响文件数降序，最多列 10 个）：");
                sb.AppendLine();
                foreach (var alert in alerts.Take(10))
                {
                    sb.AppendLine($"- {alert.HourBucket:yyyy-MM-dd HH}:00 · {alert.AffectedFiles:N0} 个文件 · "
                        + $"类型集中在「{alert.TopCategory}」 · 严重度 {alert.Severity}"
                        + (string.IsNullOrEmpty(alert.TopDirectory) ? string.Empty : $" · 集中在 {alert.TopDirectory}"));
                }

                sb.AppendLine();
                sb.AppendLine("> 这可能是勒索/同步/备份/构建工具的行为，也可能是你自己在批量整理。"
                    + "报告只描述分布，不断言原因。");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"异常检测未完成：{ex.Message}");
        }

        sb.AppendLine();

        sb.AppendLine("## 5. 索引内存构成与进程内存");
        sb.AppendLine();
        try
        {
            sb.AppendLine(IndexMetricsCollector.Sample(engine, ct).ToMarkdown());
        }
        catch (Exception ex)
        {
            sb.AppendLine($"仪表盘采样未完成：{ex.Message}");
        }

        sb.AppendLine("## 6. 最近一期磁盘周报");
        sb.AppendLine();
        try
        {
            var digest = WeeklyDigest.LoadLatest();
            if (digest is null)
            {
                sb.AppendLine("还没有生成过周报：到「索引洞察 → 磁盘周报」点「立即生成」。");
            }
            else
            {
                sb.AppendLine(digest.Markdown);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"周报读取未完成：{ex.Message}");
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("本报告全部由本地已有索引与变更日志派生，未读取任何文件内容、未联网。");
        return sb.ToString();
    }

    private static string StateLabel(CoverageState state) => state switch
    {
        CoverageState.Indexed => "已索引",
        CoverageState.ExcludedByRule => "被规则排除",
        CoverageState.PermissionDenied => "无权限",
        CoverageState.ReadError => "读取失败",
        CoverageState.NotScanned => "未扫描",
        CoverageState.UnsupportedFileSystem => "文件系统不支持",
        _ => state.ToString(),
    };
}
