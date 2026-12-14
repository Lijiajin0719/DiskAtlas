namespace DiskAtlas.Core.Search;

internal enum FolderDifference { OnlyA, OnlyB, Both, Changed }

internal sealed record FolderComparisonRow(
    string RelativePath, FolderDifference Kind, string? PathA, string? PathB,
    long? SizeA, long? SizeB, DateTime? ModifiedA, DateTime? ModifiedB)
{
    internal bool IsDirectoryA => PathA != null && SizeA == null;
    internal bool IsDirectoryB => PathB != null && SizeB == null;
}

internal sealed record FolderComparisonResult(
    IReadOnlyList<FolderComparisonRow> Rows, int ScannedA, int ScannedB,
    int OnlyA, int OnlyB, int Common, int Changed, bool Complete, string Coverage);

internal static class FolderComparison
{
    internal const int MaxFiles = 20_000;
    private const int MaxFolders = 8_000;
    private const int MaxPathChars = 2_000_000;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly SemaphoreSlim Slot = new(1, 1);

    private sealed record Metadata(string Path, long Size, DateTime Modified);

    private sealed class Scan
    {
        internal Dictionary<string, Metadata> Files { get; } = new(Names);
        internal Dictionary<string, string> Directories { get; } = new(Names);
        internal int Unreadable;
        internal int Links;
        internal string Limit = "";

        internal string Warning
        {
            get
            {
                var reasons = new List<string>();
                if (Unreadable != 0) reasons.Add((L10n.IsEnglish ? $"{Unreadable:N0} unreadable" : $"{Unreadable:N0} 处无法读取"));
                if (Links != 0) reasons.Add((L10n.IsEnglish ? $"Skipped {Links:N0} links or reparse points" : $"跳过 {Links:N0} 项链接或重解析点"));
                if (Limit.Length != 0) reasons.Add(Limit);
                return string.Join(L10n.T("、", ", "), reasons);
            }
        }
    }

    internal static async Task<FolderComparisonResult> CompareAsync(string a, string b, CancellationToken ct)
    {
        await Slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Compare(a, b, ct), ct).ConfigureAwait(false);
        }
        finally { Slot.Release(); }
    }

    internal static FolderComparisonResult Compare(string a, string b, CancellationToken ct,
        int maxFiles = MaxFiles, Func<string, IEnumerable<FileSystemInfo>>? enumerate = null)
    {
        ct.ThrowIfCancellationRequested();
        string left = Normalize(a, "A"), right = Normalize(b, "B");
        if (Names.Equals(left, right))
            throw new ArgumentException(L10n.T("A 和 B 指向同一目录，请选择两个不同的文件夹。", "A and B are the same folder. Choose two different folders."));
        if (left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(left, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(L10n.T("两个文件夹不能互相包含，请换一个目录。", "One folder is inside the other. Choose separate folders."));

        CheckRoot(left, "A", ct);
        CheckRoot(right, "B", ct);
        enumerate ??= static dir => new DirectoryInfo(dir).EnumerateFileSystemInfos();
        var first = Read(left, "A", maxFiles, enumerate, ct);
        var second = Read(right, "B", maxFiles, enumerate, ct);
        ct.ThrowIfCancellationRequested();

        string warningA = first.Warning, warningB = second.Warning;
        bool complete = warningA.Length == 0 && warningB.Length == 0;
        int onlyA = 0, onlyB = 0, common = 0, changed = 0;
        var rows = new List<FolderComparisonRow>(first.Files.Count + second.Files.Count);
        foreach (var (key, value) in first.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (second.Files.TryGetValue(key, out var peer))
            {
                common++;
                bool differs = value.Size != peer.Size || value.Modified != peer.Modified;
                if (differs) changed++;
                rows.Add(new(key, differs ? FolderDifference.Changed : FolderDifference.Both,
                    value.Path, peer.Path, value.Size, peer.Size, value.Modified, peer.Modified));
            }
            else if (second.Directories.TryGetValue(key, out var folder))
            {
                common++;
                changed++;
                rows.Add(new(key, FolderDifference.Changed, value.Path, folder, value.Size, null, value.Modified, null));
            }
            else if (complete)
            {
                onlyA++;
                rows.Add(new(key, FolderDifference.OnlyA, value.Path, null, value.Size, null, value.Modified, null));
            }
        }
        // Absence is not evidence of a difference when either walk was incomplete.
        foreach (var (key, value) in second.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (first.Files.ContainsKey(key)) continue;
            if (first.Directories.TryGetValue(key, out var folder))
            {
                common++;
                changed++;
                rows.Add(new(key, FolderDifference.Changed, folder, value.Path, null, value.Size, null, value.Modified));
            }
            else if (complete)
            {
                onlyB++;
                rows.Add(new(key, FolderDifference.OnlyB, null, value.Path, null, value.Size, null, value.Modified));
            }
        }

        rows.Sort(static (x, y) => Names.Compare(x.RelativePath, y.RelativePath));
        ct.ThrowIfCancellationRequested();
        string coverage = complete
            ? L10n.T("按相对路径对照文件，只比类型、大小和修改时间，不验内容，不单列目录。", "Matches by relative path. Checks type, size and modified time, not file contents or empty folders.")
            : L10n.T("未完成，仅列已配对的文件。", "Incomplete comparison. Only paired files are shown.") +
              (warningA.Length == 0 ? "" : (L10n.IsEnglish ? $" A: {warningA}." : $" A：{warningA}。")) +
              (warningB.Length == 0 ? "" : (L10n.IsEnglish ? $" B: {warningB}." : $" B：{warningB}。"));
        return new(rows, first.Files.Count, second.Files.Count, onlyA, onlyB, common, changed, complete, coverage);
    }

    private static string Normalize(string path, string side)
    {
        string value = path.Trim().Trim('"').Replace('/', '\\');
        if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
            value.AsSpan(2).IndexOfAny(Path.GetInvalidPathChars()) >= 0 || value.AsSpan(2).IndexOfAny(':', '*', '?') >= 0)
            throw new ArgumentException((L10n.IsEnglish ? $"Enter a full local path for {side}, e.g. D:\\Documents." : $"{side} 需要本机文件夹的完整路径，例如 D:\\资料。"));

        string absolute = Path.GetFullPath(value);
        foreach (string part in absolute[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (part.EndsWith('.') || part.EndsWith(' '))
                throw new ArgumentException((L10n.IsEnglish ? $"{side} contains an invalid folder name." : $"{side} 包含无效的目录名。"));
        return Path.TrimEndingDirectorySeparator(absolute).TrimEnd('\\') + "\\";
    }

    private static void CheckRoot(string path, string side, CancellationToken ct)
    {
        if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new ArgumentException((L10n.IsEnglish ? $"{side} must be on a local drive." : $"{side} 只支持本机磁盘上的文件夹。"));
        try
        {
            for (int pos = 2; pos >= 0; pos = path.IndexOf('\\', pos + 1))
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(pos == 2 ? path[..3] : path[..pos]);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException((L10n.IsEnglish ? $"{side} passes through a link or reparse point. Choose the target folder directly." : $"{side} 路径经过链接或重解析点，请选择实际目录。"));
                if ((attributes & FileAttributes.Directory) == 0)
                    throw new ArgumentException((L10n.IsEnglish ? $"{side} is not a folder." : $"{side} 不是文件夹。"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException((L10n.IsEnglish ? $"{side} is missing, disconnected or inaccessible." : $"{side} 文件夹不存在、已断开或没有访问权限。"), ex);
        }
    }

    private static Scan Read(string root, string side, int maxFiles,
        Func<string, IEnumerable<FileSystemInfo>> enumerate, CancellationToken ct)
    {
        var result = new Scan();
        var pending = new Stack<string>();
        pending.Push(root);
        int folders = 1, chars = 0;
        var names = new HashSet<string>(Names);
        while (pending.TryPop(out string? dir))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    result.Links++;
                    continue;
                }

                names.Clear();
                foreach (var item in enumerate(dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((chars += item.FullName.Length) > MaxPathChars)
                    {
                        result.Limit = L10n.T("累计路径过长，请缩小范围", "Combined paths exceed the limit. Narrow the scope");
                        return result;
                    }
                    if (!names.Add(item.Name))
                        throw new ArgumentException((L10n.IsEnglish ? $"{side} contains names differing only in case. Narrow the scope." : $"{side} 包含仅大小写不同的同名项，请缩小范围。"));
                    var attrs = item.Attributes;
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        result.Links++;
                        continue;
                    }
                    if (item is DirectoryInfo folder)
                    {
                        if (++folders > MaxFolders)
                        {
                            result.Limit = (L10n.IsEnglish ? $"Over {MaxFolders:N0} folders. Narrow the scope" : $"超过 {MaxFolders:N0} 个目录，请缩小范围");
                            return result;
                        }
                        result.Directories.Add(folder.FullName[root.Length..], folder.FullName);
                        pending.Push(folder.FullName);
                    }
                    else if (item is FileInfo file)
                    {
                        if (result.Files.Count >= maxFiles)
                        {
                            result.Limit = (L10n.IsEnglish ? $"Over {maxFiles:N0} files. Narrow the scope" : $"超过 {maxFiles:N0} 个文件，请缩小范围");
                            return result;
                        }
                        string key = file.FullName[root.Length..];
                        result.Files.Add(key, new(file.FullName, file.Length, file.LastWriteTimeUtc));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (dir == root)
                    throw new IOException((L10n.IsEnglish ? $"Could not fully read {side}. Check permissions or choose another folder." : $"{side} 无法完整读取所选目录，请检查权限或重新选择。"), ex);
                result.Unreadable++;
            }
        }
        return result;
    }
}
