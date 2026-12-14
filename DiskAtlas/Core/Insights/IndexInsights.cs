using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Read-only index analysis; full-node scans must run on a background thread.</summary>
public static class IndexInsights
{

    /// <summary>
    /// Ranks directories by growth in the last N days rather than absolute size; cache the result.
    /// </summary>
    public static List<GrowthEntry> GrowthLedger(IndexEngine engine, int days, CancellationToken token = default)
    {
        if (days <= 0)
        {
            days = 7;
        }

        long since = DateTime.UtcNow.AddDays(-days).ToFileTimeUtc();
        var map = new Dictionary<string, GrowthEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var nodes = volume.Nodes;
            int count = Math.Min(nodes.Count, InsightLimits.MaxScanNodes);

            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                var node = nodes[i];
                if (node.Modified < since || node.IsDirectory)
                {
                    continue;
                }

                string directory = volume.GetDirectory(i);
                if (directory.Length == 0)
                {
                    continue;
                }

                if (!map.TryGetValue(directory, out var entry))
                {
                    entry = new GrowthEntry { Directory = directory };
                    map[directory] = entry;
                }

                entry.AddedCount++;
                entry.AddedBytes += Math.Max(0, node.Size);
            }
        }

        // USN deletes carry no size, so only counts are added; deletes whose parent
        // is no longer in the index are skipped.
        try
        {
            foreach (var (key, count) in TimeTravelLog.Current.CountDeletedSince(DateTime.Now.AddDays(-days)))
            {
                token.ThrowIfCancellationRequested();

                var volume = engine.GetVolume(key.Volume);
                if (volume is null)
                {
                    continue;
                }

                if (!volume.TryGetIndex(key.ParentFrn, out int parentIndex))
                {
                    continue;
                }

                string directory = volume.GetDirectory(parentIndex);
                if (directory.Length == 0)
                {
                    continue;
                }

                if (!map.TryGetValue(directory, out var entry))
                {
                    entry = new GrowthEntry { Directory = directory };
                    map[directory] = entry;
                }

                entry.RemovedCount += count;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Missing or corrupt history must not fail the whole ledger.
        }

        return map.Values
            .OrderByDescending(e => e.AddedBytes)
            .ThenByDescending(e => e.AddedCount)
            .ThenByDescending(e => e.RemovedCount)
            .Take(InsightLimits.MaxGrowthRows)
            .ToList();
    }


    /// <summary>Samples nodes and directories to measure drift between index and disk.</summary>
    public static HealthReport CheckHealth(IndexEngine engine, AppConfig config, CancellationToken token = default)
    {
        var report = new HealthReport { CheckedAt = DateTime.Now };
        var samplePaths = new List<string>(InsightLimits.HealthSampleSize);
        var sampleDirs = new List<string>(24);

        var random = new Random(20261020); // Fixed seed: repeated checks sample the same items.

        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null || volume.Count == 0)
            {
                continue;
            }

            int want = InsightLimits.HealthSampleSize / Math.Max(1, engine.VolumeCount);
            for (int i = 0; i < want; i++)
            {
                int index = random.Next(volume.Count);
                string path;
                try
                {
                    path = volume.GetPath(index);
                }
                catch
                {
                    continue;
                }

                if (path.Length == 0)
                {
                    continue;
                }

                samplePaths.Add(path);

                if (sampleDirs.Count < 24)
                {
                    string dir = volume.GetDirectory(index);
                    if (dir.Length > 0 && !sampleDirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                    {
                        sampleDirs.Add(dir);
                    }
                }
            }
        }

        foreach (string path in samplePaths)
        {
            token.ThrowIfCancellationRequested();
            report.SampledNodes++;

            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    report.MissingOnDisk++;
                    if (report.Samples.Count < 8)
                    {
                        report.Samples.Add(path);
                    }
                }
            }
            catch
            {
                // Unreadable entries are a permission issue, not drift.
            }
        }

        var indexedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in sampleDirs)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                report.SampledDirectories++;
                indexedNames.Clear();

                char letter = char.ToUpperInvariant(dir[0]);
                var volume = engine.GetVolume(letter);
                if (volume is null)
                {
                    continue;
                }

                string prefix = dir.EndsWith('\\') ? dir : dir + "\\";
                for (int i = 0; i < volume.Count; i++)
                {
                    if (!string.Equals(volume.GetDirectory(i), dir, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    indexedNames.Add(volume.GetName(i));
                }

                foreach (string file in Directory.EnumerateFiles(dir).Take(400))
                {
                    if (!indexedNames.Contains(System.IO.Path.GetFileName(file)))
                    {
                        report.UnindexedFiles++;
                    }
                }
            }
            catch
            {
            }
        }

        report.Summary = BuildHealthSummary(report);
        return report;
    }

    private static string BuildHealthSummary(HealthReport report)
    {
        if (report.SampledNodes == 0)
        {
            return L10n.T("索引还没有可抽样的节点，先完成一次建立索引。", "Build the index before running a sample check.");
        }

        double drift = report.DriftRatio * 100;
        string level = drift switch
        {
            < 1 => L10n.T("索引与磁盘高度一致", "Index closely matches disk"),
            < 3 => L10n.T("索引基本可信，有少量过期项", "Index mostly up to date, with a few stale entries"),
            < 10 => L10n.T("索引已明显漂移，建议重建", "Index drift detected. Consider rebuilding"),
            _ => L10n.T("索引严重过期，请立即重建", "Index severely outdated. Rebuild now"),
        };

        return (L10n.IsEnglish ? $"{level}: {report.SampledNodes:N0} items sampled, {report.MissingOnDisk} missing from disk" : $"{level}：抽样 {report.SampledNodes:N0} 项，{report.MissingOnDisk} 项已不在磁盘上") +
               (L10n.IsEnglish ? $" ({drift:0.0}% mismatch). {report.SampledDirectories} folders checked, " : $"（偏差 {drift:0.0}%）；抽查 {report.SampledDirectories} 个目录，") +
               (L10n.IsEnglish ? $"{report.UnindexedFiles} files missing from the index." : $"发现 {report.UnindexedFiles} 个文件未入索引。");
    }


    /// <summary>Reports which scopes are indexed and which are excluded by rules.</summary>
    public static List<CoverageEntry> BuildCoverage(
        IndexEngine engine,
        AppConfig config,
        IReadOnlyCollection<string> ignoredPaths,
        CancellationToken token = default)
    {
        var rows = new List<CoverageEntry>();

        foreach (char letter in engine.Letters)
        {
            var volume = engine.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            rows.Add(new CoverageEntry
            {
                Directory = $"{letter}:\\",
                State = CoverageState.Indexed,
                ObjectEstimate = volume.Count,
            });
        }

        foreach (string excluded in config.ExcludedDirectories)
        {
            token.ThrowIfCancellationRequested();

            string normalized = NormalizeDirectory(excluded);
            if (normalized.Length == 0)
            {
                continue;
            }

            int hit = CountUnder(engine, normalized, token);
            rows.Add(new CoverageEntry
            {
                Directory = normalized,
                // Still in the index: the rule was added after indexing.
                State = hit > 0 ? CoverageState.Indexed : CoverageState.ExcludedByRule,
                ObjectEstimate = hit,
            });
        }

        foreach (string included in config.IncludeDirectories)
        {
            token.ThrowIfCancellationRequested();

            string normalized = NormalizeDirectory(included);
            if (normalized.Length == 0)
            {
                continue;
            }

            bool exists = false;
            try
            {
                exists = Directory.Exists(normalized);
            }
            catch
            {
            }

            int hit = CountUnder(engine, normalized, token);
            rows.Add(new CoverageEntry
            {
                Directory = normalized,
                State = hit > 0
                    ? CoverageState.Indexed
                    : (exists ? CoverageState.NotScanned : CoverageState.ReadError),
                ObjectEstimate = hit,
            });
        }

        foreach (string ignored in ignoredPaths)
        {
            string normalized = NormalizeDirectory(ignored);
            if (normalized.Length == 0)
            {
                continue;
            }

            rows.Add(new CoverageEntry
            {
                Directory = normalized,
                State = CoverageState.ExcludedByRule,
                ObjectEstimate = CountUnder(engine, normalized, token),
            });
        }

        return rows
            .OrderBy(r => r.State)
            .ThenByDescending(r => r.ObjectEstimate)
            .Take(InsightLimits.MaxCoverageRows)
            .ToList();
    }

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));

        // Strip the \\?\ prefix and trailing separators; matches FileOps normalization.
        if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            value = value.Substring(4);
        }

        value = value.Replace('/', '\\').TrimEnd('\\');
        return value.Length switch
        {
            0 => string.Empty,
            2 => value + "\\",
            _ => value,
        };
    }

    /// <summary>Counts nodes under a prefix, capped at one million.</summary>
    private static int CountUnder(IndexEngine engine, string directory, CancellationToken token)
    {
        if (directory.Length < 3)
        {
            return 0;
        }

        char letter = char.ToUpperInvariant(directory[0]);
        var volume = engine.GetVolume(letter);
        if (volume is null)
        {
            return 0;
        }

        token.ThrowIfCancellationRequested();
        string prefix = directory.Length == 3 ? directory : directory + "\\";
        int count = 0;
        var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
        int capacity = Math.Min(volume.Directories.Count, Math.Min(nodes.Length, 1 << 20));
        var matches = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            matches.AsSpan(0, capacity).Clear();
            for (int i = 0; i < nodes.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int id = nodes[i].DirId;
                bool cached = (uint)id < (uint)capacity;
                byte state = cached ? matches[id] : (byte)0;
                if (state == 0)
                {
                    state = volume.GetDirectory(i).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? (byte)1 : (byte)2;
                    if (cached) matches[id] = state;
                }
                if (state == 1 && ++count == 1_000_000) break;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(matches);
        }

        return count;
    }

    public static (string Label, bool Warning) DescribeCoverage(CoverageEntry entry) => entry.State switch
    {
        CoverageState.Indexed => ((L10n.IsEnglish ? $"Indexed · {entry.ObjectEstimate:N0} items" : $"已索引 · {entry.ObjectEstimate:N0} 项"), false),
        CoverageState.ExcludedByRule => ((L10n.IsEnglish ? $"Excluded by rule · {entry.ObjectEstimate:N0} indexed items" : $"被规则排除 · 索引内 {entry.ObjectEstimate:N0} 项"), true),
        CoverageState.PermissionDenied => (L10n.T("权限不足，未索引", "Not indexed: permission denied"), true),
        CoverageState.ReadError => (L10n.T("目录不可访问", "Folder inaccessible"), true),
        CoverageState.NotScanned => (L10n.T("尚未扫描（不在索引中）", "Not scanned yet"), true),
        CoverageState.UnsupportedFileSystem => (L10n.T("文件系统不支持", "Unsupported file system"), true),
        _ => (L10n.T("未知", "Unknown"), true),
    };
}
