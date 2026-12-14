namespace DiskAtlas.Infra;

public enum DataDirSwitchMode
{
    /// <summary>Move everything, index included.</summary>
    Migrate,

    /// <summary>Move everything except the index; the new location rebuilds it from scratch.</summary>
    FreshIndex,
}

/// <summary>Copies the data directory before any store is opened, so the source is quiescent.</summary>
public static class DataDirMigrator
{
    private const string TempSuffix = ".qf-migrating";
    private const string BackupSuffix = ".qf-backup";

    public static bool IsIndexArtifact(string fileName) =>
        fileName.StartsWith("index.daidx", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("volumes.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsTransient(string fileName) =>
        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals(".qf-probe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Relative paths of the files a switch would copy.</summary>
    public static IReadOnlyList<string> CollectFiles(string source, DataDirSwitchMode mode)
    {
        var files = new List<string>();
        if (!Directory.Exists(source))
        {
            return files;
        }

        try
        {
            foreach (string full in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(full);
                if (IsTransient(name))
                {
                    continue;
                }

                if (mode == DataDirSwitchMode.FreshIndex && IsIndexArtifact(name))
                {
                    continue;
                }

                files.Add(Path.GetRelativePath(source, full));
            }
        }
        catch (Exception)
        {
            // Unreadable leftovers are not worth failing the whole switch for.
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    public static long MeasureBytes(string source, DataDirSwitchMode mode)
    {
        long total = 0;
        foreach (string relative in CollectFiles(source, mode))
        {
            try
            {
                total += new FileInfo(Path.Combine(source, relative)).Length;
            }
            catch
            {
            }
        }

        return total;
    }

    public static bool HasExistingData(string directory) =>
        Directory.Exists(directory) &&
        (File.Exists(Path.Combine(directory, "index.daidx")) ||
         File.Exists(Path.Combine(directory, "config.json")));

    /// <summary>Returns null when the target is acceptable, otherwise the reason it is not.</summary>
    public static string? Validate(string source, string target, out bool isNetwork)
    {
        isNetwork = false;

        if (string.IsNullOrWhiteSpace(target))
        {
            return L10n.T("请选择一个目录。", "Choose a folder.");
        }

        if (!Path.IsPathRooted(target))
        {
            return L10n.T("数据目录必须是绝对路径。", "The data folder must be an absolute path.");
        }

        string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string to;
        try
        {
            to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        }
        catch (Exception ex)
        {
            return (L10n.IsEnglish ? $"Invalid folder path: {ex.Message}" : $"目录路径无效：{ex.Message}");
        }

        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return L10n.T("与当前数据目录相同，无需更改。", "This is the current data folder. No change is needed.");
        }

        if (IsInside(to, from))
        {
            return L10n.T("不能选择当前数据目录内部的文件夹。", "Choose a folder outside the current data folder.");
        }

        if (IsInside(from, to))
        {
            return L10n.T("不能选择当前数据目录的上级目录。", "Do not choose a parent of the current data folder.");
        }

        try
        {
            Directory.CreateDirectory(to);
        }
        catch (Exception ex)
        {
            return (L10n.IsEnglish ? $"Could not create the folder: {ex.Message}" : $"无法创建该目录：{ex.Message}");
        }

        if (!IsWritableDirectory(to))
        {
            return L10n.T("该目录不可写。", "The folder is not writable.");
        }

        try
        {
            string? root = Path.GetPathRoot(to);
            if (!string.IsNullOrEmpty(root))
            {
                isNetwork = new DriveInfo(root).DriveType == DriveType.Network;
            }
        }
        catch
        {
        }

        return null;
    }

    public static bool HasEnoughSpace(string target, long neededBytes, out long freeBytes)
    {
        freeBytes = 0;
        try
        {
            string? root = Path.GetPathRoot(target);
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            freeBytes = new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            // UNC paths and unusual roots: skip the check rather than block the switch.
            return true;
        }

        return freeBytes >= (long)(neededBytes * 1.1) + (8L << 20);
    }

    /// <summary>Copies the files; existing target files are moved to *.qf-backup and restored on failure.</summary>
    public static void Execute(
        string source,
        string target,
        DataDirSwitchMode mode,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> files = CollectFiles(source, mode);

        long total = 0;
        foreach (string relative in files)
        {
            try
            {
                total += new FileInfo(Path.Combine(source, relative)).Length;
            }
            catch
            {
            }
        }

        var written = new List<string>();
        var backups = new List<(string Backup, string Original)>();
        long done = 0;

        try
        {
            foreach (string relative in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string from = Path.Combine(source, relative);
                string to = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);

                if (File.Exists(to))
                {
                    string backup = to + BackupSuffix;
                    File.Move(to, backup, overwrite: true);
                    backups.Add((backup, to));
                }

                string temp = to + TempSuffix;
                try
                {
                    File.Copy(from, temp, overwrite: true);
                    long expected = new FileInfo(from).Length;
                    long actual = new FileInfo(temp).Length;
                    if (expected != actual)
                    {
                        throw new IOException((L10n.IsEnglish ? $"Copy verification failed: {relative}" : $"复制校验失败：{relative}"));
                    }

                    File.Move(temp, to, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(temp))
                        {
                            File.Delete(temp);
                        }
                    }
                    catch
                    {
                    }

                    throw;
                }

                written.Add(to);
                done += new FileInfo(to).Length;
                progress?.Report(total <= 0 ? 1d : (double)done / total);
            }
        }
        catch
        {
            foreach (string path in written)
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                }
            }

            foreach ((string backup, string original) in backups)
            {
                try
                {
                    File.Move(backup, original, overwrite: true);
                }
                catch
                {
                }
            }

            throw;
        }

        foreach ((string backup, _) in backups)
        {
            try
            {
                File.Delete(backup);
            }
            catch
            {
            }
        }

        progress?.Report(1d);
    }

    public static bool TryDeleteDirectory(string directory, out string error)
    {
        error = string.Empty;
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsInside(string child, string parent)
    {
        string prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWritableDirectory(string directory)
    {
        try
        {
            string probe = Path.Combine(directory, ".qf-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
