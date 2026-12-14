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
        sb.AppendLine(L10n.T("# DiskAtlas 索引健康报告", "# DiskAtlas index health report"));
        sb.AppendLine();
        sb.AppendLine((L10n.IsEnglish ? $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}" : $"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}"));
        sb.AppendLine((L10n.IsEnglish ? $"Index: {engine.TotalNodes:N0} items · Drives [{string.Join(" ", engine.Letters)}]" : $"索引规模：{engine.TotalNodes:N0} 个对象 · 卷 [{string.Join(" ", engine.Letters)}]")
            + (engine.VolumeCount == 0 ? L10n.T("（索引为空，以下各节按无数据处理）", "(The index is empty. The sections below have no data.)") : string.Empty));
        sb.AppendLine((L10n.IsEnglish ? $"Sync: {(config.EnableUsnSync ? "Incremental sync on" : "Incremental sync off; changes are not tracked automatically")}" : $"运行模式：{(config.EnableUsnSync ? "后台增量同步已开启" : "后台增量同步已关闭（索引不会自动跟进磁盘变化）")}")
            + (L10n.IsEnglish ? $" · {(config.ShowHiddenFiles ? "Hidden items included" : "Hidden items excluded")}" : $" · {(config.ShowHiddenFiles ? "含隐藏项" : "隐藏项不显示")}"));
        sb.AppendLine();

        sb.AppendLine(L10n.T("## 1. 索引体检（抽样核对磁盘与索引是否一致）", "## 1. Index health: sample compared with disk"));
        sb.AppendLine();
        try
        {
            var health = IndexInsights.CheckHealth(engine, config, ct);
            sb.AppendLine(health.Summary);
            sb.AppendLine();
            sb.AppendLine((L10n.IsEnglish ? $"- Items sampled: {health.SampledNodes:N0}; missing from disk: {health.MissingOnDisk:N0}" : $"- 抽样对象：{health.SampledNodes:N0}，其中磁盘上已不存在：{health.MissingOnDisk:N0}")
                + (L10n.IsEnglish ? $" (mismatch rate: {health.DriftRatio:P1}; consider rebuilding above 3%)" : $"（偏差率 {health.DriftRatio:P1}，> 3% 建议重建索引）"));
            sb.AppendLine((L10n.IsEnglish ? $"- Folders sampled: {health.SampledDirectories:N0}; unindexed files: {health.UnindexedFiles:N0}" : $"- 抽样目录：{health.SampledDirectories:N0}，发现未入索引的文件：{health.UnindexedFiles:N0}"));
            if (health.Samples.Count > 0)
            {
                sb.AppendLine(L10n.T("- 样本：", "- Sample:"));
                foreach (string sample in health.Samples.Take(10))
                {
                    sb.AppendLine($"  - {sample}");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Health check incomplete: {ex.Message}" : $"体检未完成：{ex.Message}"));
        }

        sb.AppendLine();

        sb.AppendLine(L10n.T("## 2. 索引覆盖（哪些目录进了索引、哪些被规则排除）", "## 2. Index coverage and exclusions"));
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
                sb.AppendLine((L10n.IsEnglish ? $"- {StateLabel(group.Key)}: {group.Count():N0} items" : $"- {StateLabel(group.Key)}：{group.Count():N0} 项")
                    + (L10n.IsEnglish ? $" (an estimated {group.Sum(entry => entry.ObjectEstimate):N0} objects)" : $"（估算对象 {group.Sum(entry => entry.ObjectEstimate):N0}）"));
            }

            sb.AppendLine();
            sb.AppendLine(L10n.T("| 状态 | 目录 | 对象估算 |", "| Status | Folder | Estimated items |"));
            sb.AppendLine("|---|---|---|");
            foreach (var entry in coverage.Where(e => e.State != CoverageState.Indexed)
                         .OrderByDescending(entry => entry.ObjectEstimate).Take(40))
            {
                sb.AppendLine($"| {StateLabel(entry.State)} | {entry.Directory} | {entry.ObjectEstimate:N0} |");
            }

            if (coverage.Count(entry => entry.State != CoverageState.Indexed) > 40)
            {
                sb.AppendLine((L10n.IsEnglish ? $"| … | {coverage.Count(entry => entry.State != CoverageState.Indexed) - 40:N0} more entries omitted | |" : $"| … | 其余 {coverage.Count(entry => entry.State != CoverageState.Indexed) - 40:N0} 项从略 | |"));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Coverage incomplete: {ex.Message}" : $"覆盖统计未完成：{ex.Message}"));
        }

        sb.AppendLine();

        sb.AppendLine(L10n.T("## 3. 最近 7 天空间增长榜", "## 3. Storage growth over the last 7 days"));
        sb.AppendLine();
        try
        {
            var growth = IndexInsights.GrowthLedger(engine, 7, ct);
            if (growth.Count == 0)
            {
                sb.AppendLine(L10n.T("近 7 天没有可归属的新增对象（或索引里没有带创建时间的条目）。", "No additions could be linked to a folder, or creation times are missing."));
            }
            else
            {
                sb.AppendLine(L10n.T("| 目录 | 新增字节 | 新增项 | 删除项（仅计数） |", "| Folder | Bytes added | Items added | Deleted (count only) |"));
                sb.AppendLine("|---|---|---|---|");
                foreach (var entry in growth.Take(15))
                {
                    sb.AppendLine($"| {entry.Directory} | {InsightFormat.Bytes(entry.AddedBytes)} | "
                        + $"{entry.AddedCount:N0} | {entry.RemovedCount:N0} |");
                }

                sb.AppendLine();
                sb.AppendLine(L10n.T("> USN 的删除事件不携带文件大小，所以删除量只给条数、不给字节 —— ", "> USN deletion events omit file sizes. Deletions are counted, ")
                    + L10n.T("榜上的\"新增字节\"不是净值。", "but bytes added do not represent net growth."));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Growth report incomplete: {ex.Message}" : $"增长榜未完成：{ex.Message}"));
        }

        sb.AppendLine();

        sb.AppendLine(L10n.T("## 4. 异常批量改写检测（mtime 分布，不下结论）", "## 4. Unusual modification times (not a diagnosis)"));
        sb.AppendLine();
        try
        {
            var alerts = AnomalyDetector.Scan(engine, ct: ct);
            if (alerts.Count == 0)
            {
                sb.AppendLine(L10n.T("近 7 天没有发现\"短时间内大量既有文件被集中改写\"的时间桶。", "No clusters of bulk changes in the last 7 days."));
            }
            else
            {
                sb.AppendLine((L10n.IsEnglish ? $"{alerts.Count:N0} flagged hours, sorted by file count (up to 10 shown):" : $"发现 {alerts.Count:N0} 个异常时间桶（按影响文件数降序，最多列 10 个）："));
                sb.AppendLine();
                foreach (var alert in alerts.Take(10))
                {
                    sb.AppendLine((L10n.IsEnglish ? $"- {alert.HourBucket:yyyy-MM-dd HH}:00 · {alert.AffectedFiles:N0} files · " : $"- {alert.HourBucket:yyyy-MM-dd HH}:00 · {alert.AffectedFiles:N0} 个文件 · ")
                        + (L10n.IsEnglish ? $"Main type: {DiskAtlas.Core.Stats.FileClassifier.DisplayLabel(alert.TopCategory)} · Severity: {InsightLabels.Severity(alert.Severity)}" : $"类型集中在「{alert.TopCategory}」 · 严重度 {alert.Severity}")
                        + (string.IsNullOrEmpty(alert.TopDirectory) ? string.Empty : (L10n.IsEnglish ? $" · concentrated in {alert.TopDirectory}" : $" · 集中在 {alert.TopDirectory}")));
                }

                sb.AppendLine();
                sb.AppendLine(L10n.T("> 这可能是勒索/同步/备份/构建工具的行为，也可能是你自己在批量整理。", "> This pattern can result from ransomware, sync, backup, builds or manual file management. ")
                    + L10n.T("报告只描述分布，不断言原因。", "The report shows the distribution, not the cause."));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Anomaly check incomplete: {ex.Message}" : $"异常检测未完成：{ex.Message}"));
        }

        sb.AppendLine();

        sb.AppendLine(L10n.T("## 5. 索引内存构成与进程内存", "## 5. Index and process memory"));
        sb.AppendLine();
        try
        {
            sb.AppendLine(IndexMetricsCollector.Sample(engine, ct).ToMarkdown());
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Memory sample unavailable: {ex.Message}" : $"仪表盘采样未完成：{ex.Message}"));
        }

        sb.AppendLine(L10n.T("## 6. 最近一期磁盘周报", "## 6. Latest weekly report"));
        sb.AppendLine();
        try
        {
            var digest = WeeklyDigest.LoadLatest();
            if (digest is null)
            {
                sb.AppendLine(L10n.T("还没有生成过周报：到「索引洞察 → 磁盘周报」点「立即生成」。", "No weekly report yet. Open Index insights → Weekly report and choose Generate."));
            }
            else
            {
                sb.AppendLine(digest.Markdown);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine((L10n.IsEnglish ? $"Weekly report unavailable: {ex.Message}" : $"周报读取未完成：{ex.Message}"));
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine(L10n.T("本报告全部由本地已有索引与变更日志派生，未读取任何文件内容、未联网。", "Generated from the local index and change log. No file contents were read and no network connection was used."));
        return sb.ToString();
    }

    private static string StateLabel(CoverageState state) => state switch
    {
        CoverageState.Indexed => L10n.T("已索引", "Indexed"),
        CoverageState.ExcludedByRule => L10n.T("被规则排除", "Excluded by rule"),
        CoverageState.PermissionDenied => L10n.T("无权限", "Access denied"),
        CoverageState.ReadError => L10n.T("读取失败", "Read failed"),
        CoverageState.NotScanned => L10n.T("未扫描", "Not scanned"),
        CoverageState.UnsupportedFileSystem => L10n.T("文件系统不支持", "Unsupported file system"),
        _ => state.ToString(),
    };
}
