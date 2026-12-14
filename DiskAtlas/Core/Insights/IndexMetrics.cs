using System.Text;

namespace DiskAtlas.Core.Insights;

/// <summary>Estimated memory breakdown for one volume, same accounting as mem-audit.</summary>
public sealed class VolumeMetric
{
    public char Letter;

    public string FileSystem = "NTFS";

    public string Root = string.Empty;

    public long Nodes;

    public long DeadNodes;

    public long NameSlots;

    public long UniqueNames;

    public long NameChars;

    public long Directories;

    public long UnusedDirectories;

    /// <summary>48 bytes per node (FileNode size with padding).</summary>
    public long NodeBytes => Nodes * 48;

    public long NameSlotBytes => NameSlots * 8;

    /// <summary>16-byte header + 4-byte length + 2 bytes per char, 8-aligned.</summary>
    public long UniqueNameBytes;

    public long DirectoryBytes;

    public long ReclaimableDirectoryBytes => UnusedDirectories * 90;

    public long TotalBytes => NodeBytes + NameSlotBytes + UniqueNameBytes + DirectoryBytes;
}

public sealed class IndexMetrics
{
    public List<VolumeMetric> Volumes { get; } = new();

    public long TotalNodes => Volumes.Sum(volume => volume.Nodes);

    public long LiveNodes => Volumes.Sum(v => v.Nodes - v.DeadNodes);

    public long TotalBytes => Volumes.Sum(v => v.TotalBytes);

    public long GcHeapBytes;

    public long WorkingSetBytes;

    public long PrivateMemoryBytes;

    public long IndexFileBytes;

    public int FormatVersion;

    public DateTime SampledAt = DateTime.Now;

    public long ElapsedMs;

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"采样时间：{SampledAt:yyyy-MM-dd HH:mm:ss}（耗时 {ElapsedMs:N0} ms）");
        sb.AppendLine();
        sb.AppendLine($"| 卷 | 文件系统 | 节点数 | 墓碑 | 唯一短名 | 名字表 | 目录表 | 估算占用 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var volume in Volumes)
        {
            sb.AppendLine($"| {volume.Letter}: | {volume.FileSystem} | {volume.Nodes:N0} | {volume.DeadNodes:N0} | "
                + $"{volume.UniqueNames:N0} | {InsightFormat.Bytes(volume.NameSlotBytes + volume.UniqueNameBytes)} | "
                + $"{volume.Directories:N0} | {InsightFormat.Bytes(volume.TotalBytes)} |");
        }

        sb.AppendLine();
        sb.AppendLine($"- 索引估算合计：**{InsightFormat.Bytes(TotalBytes)}**（{LiveNodes:N0} 个有效对象，"
            + $"约 {InsightFormat.Bytes(LiveNodes > 0 ? TotalBytes / LiveNodes : 0)}/对象）");
        sb.AppendLine($"- 进程：GC 堆 {InsightFormat.Bytes(GcHeapBytes)} · 工作集 {InsightFormat.Bytes(WorkingSetBytes)} · "
            + $"私有内存 {InsightFormat.Bytes(PrivateMemoryBytes)}");
        sb.AppendLine($"- 索引文件：{InsightFormat.Bytes(IndexFileBytes)}（格式 v{FormatVersion}）");
        sb.AppendLine();
        sb.AppendLine("> 口径说明：字符串对象按「对象头 16 + 长度 4 + 2×字符数，8 字节对齐」估算，"
            + "与 mem-audit 测试工具一致；GC 堆含临时对象，与任务管理器的工作集不等。");
        return sb.ToString();
    }
}

/// <summary>Read-only side sampling of index memory; ~300-500 ms on 6.5M nodes.</summary>
public static class IndexMetricsCollector
{
    public static IndexMetrics Sample(DiskAtlas.Core.IndexEngine engine, System.Threading.CancellationToken ct = default)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var metrics = new IndexMetrics();

        foreach (char letter in engine.Letters)
        {
            ct.ThrowIfCancellationRequested();
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var metric = new VolumeMetric
            {
                Letter = letter,
                FileSystem = volume.FileSystem,
                Root = volume.Root,
                Nodes = volume.Nodes.Count,
                NameSlots = volume.Names.Count,
                Directories = volume.Directories.Count,
            };

            var used = new bool[Math.Max(1, volume.Directories.Count)];
            var unique = new HashSet<string>(StringComparer.Ordinal);
            long nameChars = 0;
            long uniqueBytes = 0;

            int nodeCount = volume.Nodes.Count;
            for (int i = 0; i < nodeCount; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var node = volume.Nodes[i];
                if (node.Frn == 0)
                {
                    metric.DeadNodes++;
                }

                int dirId = node.DirId;
                if ((uint)dirId < (uint)used.Length)
                {
                    used[dirId] = true;
                }
            }

            for (int i = 0; i < volume.Names.Count; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                string name = volume.Names[i] ?? string.Empty;
                nameChars += name.Length;
                if (unique.Add(name))
                {
                    uniqueBytes += AlignedStringBytes(name.Length);
                }
            }

            long dirBytes = 0;
            for (int i = 0; i < volume.Directories.Count; i++)
            {
                dirBytes += AlignedStringBytes(volume.Directories[i]?.Length ?? 0);
                if (!used[i])
                {
                    metric.UnusedDirectories++;
                }
            }

            metric.NameChars = nameChars;
            metric.UniqueNames = unique.Count;
            metric.UniqueNameBytes = uniqueBytes;
            metric.DirectoryBytes = dirBytes + volume.Directories.Count * 8;
            metrics.Volumes.Add(metric);
        }

        metrics.GcHeapBytes = GC.GetTotalMemory(false);
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            metrics.WorkingSetBytes = process.WorkingSet64;
            metrics.PrivateMemoryBytes = process.PrivateMemorySize64;
        }
        catch
        {
        }

        try
        {
            string indexFile = System.IO.Path.Combine(Infra.Paths.DataDir, "index.daidx");
            if (File.Exists(indexFile))
            {
                metrics.IndexFileBytes = new FileInfo(indexFile).Length;
            }

            metrics.FormatVersion = DiskAtlas.Core.IndexStore.CurrentFormatVersion;
        }
        catch
        {
        }

        metrics.ElapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - started)
            / System.Diagnostics.Stopwatch.Frequency * 1000);
        return metrics;
    }

    private static long AlignedStringBytes(int length)
    {
        long raw = 16 + 4 + 2L * length;
        return (raw + 7) / 8 * 8;
    }
}
