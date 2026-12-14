using System.Text;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Read-only preflight analysis: deletion impact and operation forecasts.</summary>
public static class FileInsights
{
    private static readonly string[] ReferencingExtensions =
    {
        ".sln", ".csproj", ".vbproj", ".vcxproj", ".fsproj", ".props", ".targets",
        ".json", ".config", ".xml", ".yml", ".yaml", ".toml",
        ".html", ".htm", ".cshtml", ".razor", ".vue", ".jsx", ".tsx", ".css", ".scss",
        ".md", ".txt", ".tex", ".bib",
    };

    private const long MaxSourceBytes = 2 * 1024 * 1024;
    private const int MaxTargets = 200;
    private const int MaxSourcesPerFolder = 40;


    /// <summary>
    /// Heuristic scan of project/web files near the targets; a miss does not prove safety.
    /// </summary>
    public static ImpactReport AnalyzeImpact(IReadOnlyList<string> targetPaths, CancellationToken token = default)
    {
        var report = new ImpactReport();

        var targetsByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in targetPaths.Take(MaxTargets))
        {
            string name = System.IO.Path.GetFileName(path);
            if (name.Length < 2)
            {
                continue;
            }

            if (!targetsByName.TryGetValue(name, out var list))
            {
                list = new List<string>();
                targetsByName[name] = list;
            }

            list.Add(path);
        }

        if (targetsByName.Count == 0)
        {
            return report;
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in targetPaths.Take(MaxTargets))
        {
            try
            {
                string? dir = System.IO.Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir))
                {
                    folders.Add(dir);
                    if (folders.Count >= 120)
                    {
                        break;
                    }

                    // Two levels at most; higher reaches the project root.
                    string? parent = System.IO.Path.GetDirectoryName(dir);
                    if (string.IsNullOrEmpty(parent) || parent.Length <= 3)
                    {
                        break;
                    }

                    break;
                }

                string? up = System.IO.Path.GetDirectoryName(dir!);
                if (!string.IsNullOrEmpty(up))
                {
                    folders.Add(up);
                }
            }
            catch
            {
            }
        }

        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long budgetBytes = 24L * 1024 * 1024;

        foreach (string folder in folders)
        {
            token.ThrowIfCancellationRequested();

            if (report.References.Count >= 400 || budgetBytes <= 0)
            {
                report.Truncated = true;
                break;
            }

            IEnumerable<string> sources;
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                sources = Directory.EnumerateFiles(folder)
                    .Where(f => ReferencingExtensions.Contains(
                        System.IO.Path.GetExtension(f).ToLowerInvariant()))
                    .Take(MaxSourcesPerFolder)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (string source in sources)
            {
                token.ThrowIfCancellationRequested();

                if (!seenSources.Add(source))
                {
                    continue;
                }

                string text;
                long length;
                try
                {
                    length = new FileInfo(source).Length;
                    if (length <= 0 || length > MaxSourceBytes)
                    {
                        continue;
                    }

                    // Editors usually hold these files open.
                    using var stream = new FileStream(source, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    text = reader.ReadToEnd();
                }
                catch
                {
                    continue;
                }

                budgetBytes -= length;
                report.ScannedProjects++;

                foreach (var pair in targetsByName)
                {
                    if (!text.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (string target in pair.Value)
                    {
                        report.References.Add(new ImpactReference
                        {
                            SourcePath = source,
                            TargetPath = target,
                            Kind = DescribeKind(source),
                        });
                        report.TotalReferences++;
                    }

                    if (report.References.Count >= 400)
                    {
                        report.Truncated = true;
                        break;
                    }
                }
            }
        }

        return report;
    }

    private static string DescribeKind(string source) =>
        System.IO.Path.GetExtension(source).ToLowerInvariant() switch
        {
            ".csproj" or ".vbproj" or ".vcxproj" or ".fsproj" or ".sln" or ".props" or ".targets" => "工程引用",
            ".html" or ".htm" or ".cshtml" or ".razor" or ".vue" or ".jsx" or ".tsx" or ".css" or ".scss" => "网页引用",
            ".json" or ".xml" or ".yml" or ".yaml" or ".toml" or ".config" => "配置引用",
            ".md" or ".txt" or ".tex" or ".bib" => "文档引用",
            _ => "文本引用",
        };
}

/// <summary>Empirical estimate from item count, size and past failure rates; not a measurement.</summary>
public static class OperationPredictor
{
    /// <summary>Recycle throughput on SSD; deliberately conservative.</summary>
    private const double BytesPerMs = 0.3 * 1024 * 1024;

    private const double MsPerItem = 1.2;

    /// <summary>Predicts duration and expected failures for a batch operation.</summary>
    public static OperationForecast Predict(
        IReadOnlyList<(string Path, long Size)> items,
        bool isDelete,
        OperationLog? history = null)
    {
        var forecast = new OperationForecast
        {
            ItemCount = items.Count,
            TotalBytes = items.Sum(i => Math.Max(0, i.Size)),
        };

        double bulk = forecast.TotalBytes / BytesPerMs;
        double overhead = items.Count * MsPerItem;
        double totalMs = bulk + overhead;

        // Network/removable volumes measured ~4x slower, especially on small files.
        if (items.Count > 0 && IsSlowVolume(items[0].Path))
        {
            totalMs *= 4;
        }

        forecast.EstimatedSeconds = Math.Max(0.1, totalMs / 1000.0);

        double failureRate = isDelete ? EstimateFailureRate(history) : 0;
        forecast.ExpectedFailures = (int)Math.Round(items.Count * failureRate);

        // Recycle-bin deletes free nothing until the bin is emptied.
        forecast.ReclaimBytes = isDelete ? 0 : 0;

        forecast.LowConfidence = history is null || history.Entries.Count(e => e.Operation.Contains("删除")) < 5;

        forecast.Summary = BuildSummary(forecast, isDelete, failureRate);
        return forecast;
    }

    private static double EstimateFailureRate(OperationLog? history)
    {
        if (history is null)
        {
            return 0.02;
        }

        var deletes = history.Entries
            .Where(e => e.Operation.Contains("删除") || e.Operation.Contains("回收"))
            .ToList();

        if (deletes.Count < 5)
        {
            return 0.02;
        }

        int failed = deletes.Count(e => e.Result.Contains("失败"));
        double rate = (double)failed / deletes.Count;

        // Shrink toward 2% when samples are few.
        double weight = Math.Min(1.0, deletes.Count / 40.0);
        return 0.02 * (1 - weight) + rate * weight;
    }

    private static bool IsSlowVolume(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return true;
            }

            string root = System.IO.Path.GetPathRoot(path) ?? string.Empty;
            if (root.Length < 2)
            {
                return false;
            }

            var drive = new DriveInfo(root);
            return drive.DriveType is DriveType.Network or DriveType.Removable;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildSummary(OperationForecast forecast, bool isDelete, double failureRate)
    {
        string time = forecast.EstimatedSeconds < 1
            ? "不到 1 秒"
            : forecast.EstimatedSeconds < 60
                ? $"约 {forecast.EstimatedSeconds:0} 秒"
                : $"约 {forecast.EstimatedSeconds / 60:0.0} 分钟";

        var parts = new List<string>
        {
            $"{forecast.ItemCount:N0} 项 · {InsightFormat.Bytes(forecast.TotalBytes)}",
            $"预计 {time}",
        };

        if (forecast.ExpectedFailures > 0)
        {
            parts.Add($"其中约 {forecast.ExpectedFailures} 项可能被占用而失败");
        }

        if (isDelete)
        {
            parts.Add("删除进回收站，清空后才释放空间");
        }

        if (forecast.LowConfidence)
        {
            parts.Add("（历史样本不足，仅供参考）");
        }

        return string.Join("；", parts);
    }
}
