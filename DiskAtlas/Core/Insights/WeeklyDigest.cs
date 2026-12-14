using System.Globalization;
using System.Text;
using System.Text.Json;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

public sealed class DigestModel
{
    /// <summary>Monday 00:00, local time.</summary>
    public DateTime WeekStart { get; set; }

    /// <summary>Sunday 00:00; stats cover WeekStart up to generation time.</summary>
    public DateTime WeekEnd { get; set; }

    public string WeekLabel { get; set; } = string.Empty;

    /// <summary>Creates this week from the change log; deletes are counted only.</summary>
    public long CreatedCount { get; set; }

    public long DeletedCount { get; set; }

    public List<GrowthEntry> TopGrowth { get; set; } = new();

    public List<(DateTime Hour, int Count)> AnomalyHours { get; set; } = new();

    public List<(string Dir, int Count)> TopActiveDirs { get; set; } = new();

    /// <summary>Stored verbatim in data/digests/weekly-YYYYWW.md.</summary>
    public string Markdown { get; set; } = string.Empty;

    public DateTime GeneratedAt { get; set; }

    /// <summary>True when loaded from disk instead of recomputed.</summary>
    public bool FromCache { get; set; }
}

/// <summary>
/// Weekly digest over existing insights; the same ISO week is generated once and reused.
/// Read-only, runs on a background thread.
/// </summary>
public static class WeeklyDigest
{
    public static string Directory => Path.Combine(Paths.DataDir, "digests");

    public static string PathForWeek(DateTime weekStart) =>
        Path.Combine(Directory, $"weekly-{IsoWeekTag(weekStart)}.md");

    public static DateTime WeekStartOf(DateTime time)
    {
        int offset = ((int)time.DayOfWeek + 6) % 7;   // Monday = 0
        return time.Date.AddDays(-offset);
    }

    public static string IsoWeekLabel(DateTime anyDayInWeek) =>
        $"{ISOWeek.GetYear(anyDayInWeek):D4}-W{ISOWeek.GetWeekOfYear(anyDayInWeek):D2}";

    private static string IsoWeekTag(DateTime weekStart) =>
        $"{ISOWeek.GetYear(weekStart):D4}{ISOWeek.GetWeekOfYear(weekStart):D2}";

    public static DigestModel Generate(
        IndexEngine engine,
        AppConfig config,
        bool force = false,
        CancellationToken ct = default)
    {
        DateTime now = DateTime.Now;
        DateTime weekStart = WeekStartOf(now);
        DateTime weekEnd = weekStart.AddDays(6);
        string markdownPath = PathForWeek(weekStart);

        if (!force && File.Exists(markdownPath))
        {
            var cached = TryLoadWeek(weekStart, markdownPath);
            if (cached is not null)
            {
                return cached;
            }
        }

        var model = new DigestModel
        {
            WeekStart = weekStart,
            WeekEnd = weekEnd,
            WeekLabel = IsoWeekLabel(weekStart),
            GeneratedAt = now,
        };

        // One streaming pass over the log; names are not read.
        long created = 0;
        long deleted = 0;
        long totalEvents = 0;
        bool cancelled = false;
        int inspected = 0;
        TimeTravelLog.Current.StreamRecords(weekStart, raw =>
        {
            if ((++inspected & 0x7FF) == 0 && ct.IsCancellationRequested)
            {
                cancelled = true;
                return false;
            }

            totalEvents++;
            switch (raw.Kind)
            {
                case ChangeKind.Created:
                    created++;
                    break;
                case ChangeKind.Deleted:
                    deleted++;
                    break;
            }

            return true;
        });

        if (cancelled)
        {
            ct.ThrowIfCancellationRequested();
        }

        model.CreatedCount = created;
        model.DeletedCount = deleted;

        // Clamp the heat window to 1 hour so early Monday does not fall back to 7 days.
        TimeSpan heatWindow = now - weekStart;
        if (heatWindow < TimeSpan.FromHours(1))
        {
            heatWindow = TimeSpan.FromHours(1);
        }

        var heatmap = ActivityHeatmap.Build(engine, letter: null, heatWindow, ct);
        model.TopActiveDirs.AddRange(heatmap.TopDirs.Take(10));

        // Growth window: days since Monday, rounded up.
        int growthDays = Math.Max(1, (int)Math.Ceiling((now - weekStart).TotalDays));
        var growth = IndexInsights.GrowthLedger(engine, growthDays, ct);
        model.TopGrowth.AddRange(growth.Take(5));

        // Keep alerts inside this week; Scan returns them sorted.
        var alerts = AnomalyDetector.Scan(engine, AnomalyDetector.DefaultThresholdFiles, ct);
        int anomalyTotal = 0;
        foreach (var alert in alerts)
        {
            if (alert.HourBucket < weekStart || alert.HourBucket > now)
            {
                continue;
            }

            model.AnomalyHours.Add((alert.HourBucket, alert.AffectedFiles));
            anomalyTotal++;
            if (model.AnomalyHours.Count >= 10)
            {
                break;
            }
        }

        // Health check is read-only and takes milliseconds.
        HealthReport health;
        try
        {
            health = IndexInsights.CheckHealth(engine, config, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            health = new HealthReport { Summary = L10n.T("索引体检未完成：", "Index check incomplete: ") + ex.Message };
        }

        model.Markdown = RenderMarkdown(model, heatmap, health, totalEvents, anomalyTotal, alerts);
        Persist(model, markdownPath);
        return model;
    }

    private static DateTime? ParseWeekStartFromFileName(string file)
    {
        try
        {
            string name = Path.GetFileNameWithoutExtension(file);
            const string prefix = "weekly-";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                name.Length != prefix.Length + 6 ||
                !int.TryParse(name.AsSpan(prefix.Length), out int yearWeek))
            {
                return null;
            }

            int year = yearWeek / 100;
            int week = yearWeek % 100;
            if (year < 2000 || week is < 1 or > 53)
            {
                return null;
            }

            return ISOWeek.ToDateTime(year, week, DayOfWeek.Monday);
        }
        catch
        {
            return null;
        }
    }

    public static DigestModel? LoadLatest()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return null;
            }

            string? latest = System.IO.Directory
                .EnumerateFiles(Directory, "weekly-*.md")
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .FirstOrDefault();

            if (latest is null)
            {
                return null;
            }

            // The file name is authoritative; fall back to the file mtime.
            DateTime weekStart = ParseWeekStartFromFileName(latest) ?? WeekStartOf(File.GetLastWriteTime(latest));
            return TryLoadWeek(weekStart, latest);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Runs once per process, 10 s after startup, and skips weeks already generated.</summary>
    internal static void AutoGenerate(IndexEngine engine, AppConfig config, DiskAtlas.Infra.Log log)
    {
        if (Interlocked.Exchange(ref _autoStarted, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                string markdownPath = PathForWeek(DateTime.Now);
                if (File.Exists(markdownPath))
                {
                    // Same week already generated.
                    log.Info((L10n.IsEnglish ? $"Weekly report already exists. Skipped: {markdownPath}" : $"周报已存在，跳过自动生成：{markdownPath}"));
                    return;
                }

                var digest = Generate(engine, config, force: false);
                log.Info((L10n.IsEnglish ? $"Weekly report generated: {digest.WeekLabel}, {digest.Markdown.Length} characters, {markdownPath}" : $"周报自动生成完成：{digest.WeekLabel}，{digest.Markdown.Length} 字符，{markdownPath}"));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Warn(L10n.T("周报自动生成失败：", "Weekly report generation failed: ") + ex.Message);
            }
        });
    }

    private static int _autoStarted;

    private static void Persist(DigestModel model, string markdownPath)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(markdownPath, model.Markdown, Encoding.UTF8);

            // JSON sidecar; the .md is authoritative, a broken sidecar is ignored.
            var dto = DigestFileDto.FromModel(model);
            File.WriteAllText(
                Path.ChangeExtension(markdownPath, ".json"),
                JsonSerializer.Serialize(dto, JsonOptions),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存周报失败：", "Could not save weekly report: ") + ex.Message);
        }
    }

    private static DigestModel? TryLoadWeek(DateTime weekStart, string markdownPath)
    {
        try
        {
            if (!File.Exists(markdownPath))
            {
                return null;
            }

            string markdown = File.ReadAllText(markdownPath, Encoding.UTF8);
            string jsonPath = Path.ChangeExtension(markdownPath, ".json");
            DigestFileDto? dto = null;

            try
            {
                if (File.Exists(jsonPath))
                {
                    dto = JsonSerializer.Deserialize<DigestFileDto>(
                        File.ReadAllText(jsonPath, Encoding.UTF8), JsonOptions);
                }
            }
            catch
            {
                // Broken sidecar: fall back to a Markdown-only model.
            }

            if (dto is not null)
            {
                var model = dto.ToModel();
                model.Markdown = markdown;
                model.FromCache = true;
                return model;
            }

            return new DigestModel
            {
                WeekStart = weekStart,
                WeekEnd = weekStart.AddDays(6),
                WeekLabel = IsoWeekLabel(weekStart),
                Markdown = markdown,
                GeneratedAt = File.GetLastWriteTime(markdownPath),
                FromCache = true,
            };
        }
        catch
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };


    private static string RenderMarkdown(
        DigestModel model,
        HeatmapData heatmap,
        HealthReport health,
        long totalEvents,
        int anomalyAlerts,
        List<AnomalyAlert> alerts)
    {
        var sb = new StringBuilder(4096);

        sb.AppendLine((L10n.IsEnglish ? $"# DiskAtlas weekly report · {model.WeekLabel}" : $"# DiskAtlas 磁盘周报 · {model.WeekLabel}"));
        sb.AppendLine();
        sb.AppendLine((L10n.IsEnglish ? $"**Period:** {model.WeekStart:yyyy-MM-dd} (Mon) to {model.WeekEnd:MM-dd} (Sun), through {model.GeneratedAt:yyyy-MM-dd HH:mm}" : $"**统计区间：** {model.WeekStart:yyyy-MM-dd}（周一）至 {model.WeekEnd:MM-dd}（周日），本周至今截止 {model.GeneratedAt:yyyy-MM-dd HH:mm}"));
        sb.AppendLine();
        sb.AppendLine((L10n.IsEnglish ? $"**This week:** {model.CreatedCount:N0} created · {model.DeletedCount:N0} deleted · {totalEvents:N0} events · {anomalyAlerts} flagged hours" : $"**本周至今：** 新建 {model.CreatedCount:N0} 项 · 删除 {model.DeletedCount:N0} 项 · 变更事件 {totalEvents:N0} 条 · 异常时段 {anomalyAlerts} 个"));
        sb.AppendLine();

        sb.AppendLine(L10n.T("## 增长最快的目录", "## Fastest-growing folders"));
        if (model.TopGrowth.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("_本周还没有明显增长的目录。_", "_No significant growth this week._"));
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("| 目录 | 新增文件 | 新增大小 | 删除(仅计数) |", "| Folder | New files | Added size | Deleted (count only) |"));
            sb.AppendLine("| --- | ---: | ---: | ---: |");
            foreach (var growth in model.TopGrowth)
            {
                sb.AppendLine(
                    $"| {Escape(growth.Directory)} | {growth.AddedCount:N0} | {InsightFormat.Bytes(growth.AddedBytes)} | {growth.RemovedCount:N0} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine(L10n.T("## 异常时段（疑似批量改写）", "## Hours with possible bulk edits"));
        if (model.AnomalyHours.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("_本周未发现超过阈值的批量改写。_", "_No hourly activity exceeded the threshold this week._"));
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("以下时段有大量文件的修改时间集中落点，**只提示可能原因，不下结论**：", "Many files share a modification time in these hours. **Possible causes only, not a diagnosis.**"));
            sb.AppendLine();
            sb.AppendLine(L10n.T("| 时段 | 文件数 | 可能原因 |", "| Hour | Files | Possible causes |"));
            sb.AppendLine("| --- | ---: | --- |");
            foreach (var (hour, count) in model.AnomalyHours)
            {
                sb.AppendLine((L10n.IsEnglish ? $"| {hour:MM-dd HH:mm} | {count:N0} | Backup or restore, builds, setup, synchronization, security scans, encryption or ransomware |" : $"| {hour:MM-dd HH:mm} | {count:N0} | 备份/还原、编译或安装、同步盘、杀毒扫描或加密、勒索软件 |"));
            }

            // Show only the strongest alert detail.
            var strongest = alerts.FirstOrDefault(a => a.HourBucket >= model.WeekStart && a.HourBucket <= model.GeneratedAt);
            if (strongest is not null)
            {
                sb.AppendLine();
                sb.AppendLine($"> {Escape(strongest.Summary)}");
            }
        }

        sb.AppendLine();
        sb.AppendLine(L10n.T("## 最活跃的目录", "## Most active folders"));
        if (model.TopActiveDirs.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("_本周没有可归属的变更事件（变更日志为空，或事件所属目录已不存在）。_", "_No changes could be linked to folders this week. The log may be empty or the folders may be gone._"));
        }
        else
        {
            sb.AppendLine();
            foreach (var (dir, count) in model.TopActiveDirs)
            {
                sb.AppendLine((L10n.IsEnglish ? $"- {Escape(dir)} — {count:N0} changes" : $"- {Escape(dir)} — {count:N0} 次变更"));
            }
        }

        sb.AppendLine();
        sb.AppendLine(L10n.T("## 索引体检", "## Index health"));
        sb.AppendLine();
        sb.AppendLine(Escape(health.Summary));
        if (health.Samples.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L10n.T("抽样发现已不在磁盘上的项（前几条）：", "Sample entries missing from disk:"));
            foreach (string sample in health.Samples.Take(5))
            {
                sb.AppendLine($"- {Escape(sample)}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(L10n.T("**数据来源与局限：** 变更事件来自 USN 增量旁路日志（保留 7 天，进程关闭期间的事件在下次启动后补记）；", "**Sources and limits:** USN change events are retained for 7 days. Offline changes are collected on the next launch. ") +
                      L10n.T("异常时段依据索引中文件的修改时间（mtime）聚合，复制/解压可能保留源文件的旧时间，因此不代表改写就发生在该时刻；", "Modification times can be preserved during copies or extraction, so flagged hours may not reflect the actual time of a change. ") +
                      (L10n.IsEnglish ? $"Activity window: {heatmap.WindowStart:MM-dd HH:mm} to {heatmap.WindowEnd:MM-dd HH:mm}" : $"活动热力窗口 {heatmap.WindowStart:MM-dd HH:mm} ~ {heatmap.WindowEnd:MM-dd HH:mm}") +
                      (heatmap.WindowClamped ? L10n.T("（超过 7 天部分已按保留期截短）", " (limited to 7 days)") : string.Empty) + "。");

        return sb.ToString();
    }

    private static string Escape(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");


    private sealed class DigestFileDto
    {
        public DateTime WeekStart { get; set; }

        public DateTime WeekEnd { get; set; }

        public string WeekLabel { get; set; } = string.Empty;

        public long CreatedCount { get; set; }

        public long DeletedCount { get; set; }

        public DateTime GeneratedAt { get; set; }

        public List<GrowthDto> TopGrowth { get; set; } = new();

        public List<HourDto> AnomalyHours { get; set; } = new();

        public List<DirDto> TopActiveDirs { get; set; } = new();

        public static DigestFileDto FromModel(DigestModel model)
        {
            var dto = new DigestFileDto
            {
                WeekStart = model.WeekStart,
                WeekEnd = model.WeekEnd,
                WeekLabel = model.WeekLabel,
                CreatedCount = model.CreatedCount,
                DeletedCount = model.DeletedCount,
                GeneratedAt = model.GeneratedAt,
            };

            foreach (var growth in model.TopGrowth)
            {
                dto.TopGrowth.Add(new GrowthDto
                {
                    Directory = growth.Directory,
                    AddedBytes = growth.AddedBytes,
                    AddedCount = growth.AddedCount,
                    RemovedBytes = growth.RemovedBytes,
                    RemovedCount = growth.RemovedCount,
                });
            }

            foreach (var (hour, count) in model.AnomalyHours)
            {
                dto.AnomalyHours.Add(new HourDto { Hour = hour, Count = count });
            }

            foreach (var (dir, count) in model.TopActiveDirs)
            {
                dto.TopActiveDirs.Add(new DirDto { Dir = dir, Count = count });
            }

            return dto;
        }

        public DigestModel ToModel()
        {
            var model = new DigestModel
            {
                WeekStart = WeekStart,
                WeekEnd = WeekEnd,
                WeekLabel = WeekLabel,
                CreatedCount = CreatedCount,
                DeletedCount = DeletedCount,
                GeneratedAt = GeneratedAt,
            };

            foreach (var growth in TopGrowth)
            {
                model.TopGrowth.Add(new GrowthEntry
                {
                    Directory = growth.Directory,
                    AddedBytes = growth.AddedBytes,
                    AddedCount = growth.AddedCount,
                    RemovedBytes = growth.RemovedBytes,
                    RemovedCount = growth.RemovedCount,
                });
            }

            foreach (var hour in AnomalyHours)
            {
                model.AnomalyHours.Add((hour.Hour, hour.Count));
            }

            foreach (var dir in TopActiveDirs)
            {
                model.TopActiveDirs.Add((dir.Dir, dir.Count));
            }

            return model;
        }
    }

    private sealed class GrowthDto
    {
        public string Directory { get; set; } = string.Empty;

        public long AddedBytes { get; set; }

        public int AddedCount { get; set; }

        public long RemovedBytes { get; set; }

        public int RemovedCount { get; set; }
    }

    private sealed class HourDto
    {
        public DateTime Hour { get; set; }

        public int Count { get; set; }
    }

    private sealed class DirDto
    {
        public string Dir { get; set; } = string.Empty;

        public int Count { get; set; }
    }
}
