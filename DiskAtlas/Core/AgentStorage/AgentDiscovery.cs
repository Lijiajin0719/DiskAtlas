using System.Diagnostics;
using Microsoft.Win32;
using static DiskAtlas.Core.AgentStorage.AgentCatalog;

namespace DiskAtlas.Core.AgentStorage;

internal sealed class AgentDiscovery(string[] roots, string home, string roaming, string local, CancellationToken token)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, Product[]> Images = Products
        .SelectMany(p => p.Processes.Split('|').SelectMany(name => p.Cli
            ? new[] { (name + ".exe", p), (name + ".cmd", p) }
            : new[] { (name + ".exe", p) }))
        .GroupBy(x => x.Item1, Names).ToDictionary(g => g.Key, g => g.Select(x => x.Item2).ToArray(), Names);

    private readonly Dictionary<string, string> _entry = new();
    private readonly Dictionary<string, AgentProfile> _candidates = new(Names);
    private readonly HashSet<string> _checked = new(Names);
    private int _versionChecks;
    private static readonly HashSet<string> Skip = new(Names)
    {
        "Windows", "Users", "Documents and Settings", "ProgramData", "AppData", "Desktop", "Documents",
        "Downloads", "Videos", "Music", "Pictures", "OneDrive", "Recovery", "System Volume Information",
        "Temp", "Cache", "Caches", "Backup", "Backups", "node_modules", "WindowsApps", "Windows.old"
    };

    internal static IReadOnlyList<AgentProfile> Local(string[] drives, IndexEngine? index, CancellationToken token)
    {
        var fixedRoots = new List<string>();
        foreach (var drive in drives)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var d = new DriveInfo(drive);
                if (d.DriveType == DriveType.Fixed && d.IsReady) fixedRoots.Add(d.Name);
            }
            catch (Exception ex) when (AgentPaths.Expected(ex)) { }
        }
        return new AgentDiscovery(fixedRoots.ToArray(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            token).Find(index, includeSystem: true);
    }

    internal IReadOnlyList<AgentProfile> Find(IndexEngine? index, bool includeSystem = false)
    {
        token.ThrowIfCancellationRequested();
        if (includeSystem)
        {
            RunningPrograms();
            RegistryEntries();
        }
        var bases = new List<string>();
        if (InScope(local))
        {
            bases.Add(Path.Combine(local, "Programs"));
            bases.Add(local);
        }
        foreach (string root in roots)
        {
            bases.Add(root);
            foreach (var relative in new[] { "Program Files", "Program Files (x86)", "Programs", "_Programs", "Apps", "Software", "应用程序" })
            {
                var folder = Path.Combine(root, relative);
                if (AgentPaths.Folder(folder)) bases.Add(folder);
            }
        }
        foreach (var product in Products)
        {
            token.ThrowIfCancellationRequested();
            if (_entry.ContainsKey(product.Id)) continue;
            foreach (var relative in product.Programs.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var folder in bases)
                {
                    if (_entry.ContainsKey(product.Id)) break;
                    ProgramPath(Path.Combine(folder, relative));
                }
            }
        }
        if (index != null) IndexedPrograms(index);
        foreach (string root in roots)
            if (index?.GetVolume(root[0]) is not { Count: > 0 }) PortablePrograms(root);

        var result = new List<AgentProfile>();
        foreach (var product in Products)
        {
            token.ThrowIfCancellationRequested();
            if (product.Cli && !_entry.ContainsKey(product.Id)) CommandLine(product);
            var data = DataFolders(product).Where(OrdinaryFolder).Distinct(Names).ToArray();
            if (product.Id == "code" && !data.Any(HasChatData)) continue;
            var exe = _entry.GetValueOrDefault(product.Id);
            if (data.Length > 0 || exe is not null)
                result.Add(new(product.Id, product.Label, exe, data));
            if (!includeSystem) continue;
            if (product.Id is "codex" or "claude")
            {
                var location = Environment.GetEnvironmentVariable(product.Id == "codex" ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR");
                if (!string.IsNullOrWhiteSpace(location))
                {
                    var folder = Path.TrimEndingDirectorySeparator(location);
                    if (OrdinaryFolder(folder) && !data.Contains(folder, Names) &&
                        OrdinaryFolder(Path.Combine(folder, product.Id == "codex" ? "sessions" : "projects")))
                        result.Add(new(product.Id, product.Label + L10n.T(" · 自定义", " · Custom"), exe, [folder], true));
                }
            }
            if (product.Id is "workbuddy-ai" or "trae-cn" && AgentFileAccess.DefaultVault() is { } vault && InScope(vault))
            {
                string oldId = product.Id == "workbuddy-ai" ? "workbuddy" : "trae";
                string[] held = data.Where(path => OrdinaryFolder(AgentInventory.Vault(oldId, path, vault))).ToArray();
                if (held.Length != 0) result.Add(new(oldId, product.Label + L10n.T(" · 原版暂存",
                    " · Legacy holds"), exe, held) { LegacyVaultOnly = true });
            }
        }

        result.AddRange(_candidates.Values.Where(c => !result.Any(p => Names.Equals(p.Executable, c.Executable))));
        return result;
    }

    private IEnumerable<string> DataFolders(Product product)
    {
        foreach (string relative in product.Data.Split('|'))
        {
            string folder = relative[0] switch { '~' => home, 'R' => roaming, _ => local };
            if (InScope(folder)) yield return Path.Combine(folder, relative[2..]);
        }
        if (product.Id is not ("chatgpt" or "codex") || !InScope(local)) yield break;
        var packages = Path.Combine(local, "Packages");
        if (!OrdinaryFolder(packages)) yield break;
        string[] candidates;
        try { candidates = Directory.EnumerateDirectories(packages, $"OpenAI.{product.Label}*_*").Take(8).ToArray(); }
        catch (Exception ex) when (AgentPaths.Expected(ex)) { yield break; }
        foreach (string package in candidates)
            yield return Path.Combine(package, "LocalCache", "Roaming", product.Label);
    }

    private void CommandLine(Product product)
    {
        foreach (string executable in product.Processes.Split('|'))
        {
            if (_entry.ContainsKey(product.Id)) break;
            foreach (var folder in new[] { Path.Combine(home, ".local", "bin"), Path.Combine(home, ".bun", "bin"),
                Path.Combine(home, ".opencode", "bin"), Path.Combine(roaming, "npm"), Path.Combine(local, "pnpm") })
            {
                if (!InScope(folder)) continue;
                ProgramPath(Path.Combine(folder, executable + ".exe"));
                ProgramPath(Path.Combine(folder, executable + ".cmd"));
                if (_entry.ContainsKey(product.Id)) break;
            }
        }
    }

    private void RunningPrograms()
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Exception ex) when (AgentPaths.Expected(ex) || ex is InvalidOperationException) { return; }
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string name = process.ProcessName;
                    if (Images.ContainsKey(name + ".exe") || AgentLike(name))
                    {
                        if (process.MainModule?.FileName is { } path)
                            ProgramPath(path);
                    }
                }
                catch (Exception ex) when (AgentPaths.Expected(ex) || ex is InvalidOperationException) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private void RegistryEntries()
    {
        const string prefix = @"Software\Microsoft\Windows\CurrentVersion\";
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        foreach (var view in new[] { prefix, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\" })
        {
            try
            {
                using var paths = hive.OpenSubKey(view + "App Paths");
                if (paths != null)
                {
                    foreach (string name in paths.GetSubKeyNames().Where(Images.ContainsKey))
                    {
                        token.ThrowIfCancellationRequested();
                        using var path = paths.OpenSubKey(name);
                        if (path?.GetValue(null) is string file) ProgramPath(file.Trim('"'));
                    }
                }

                using var uninstall = hive.OpenSubKey(view + "Uninstall");
                if (uninstall == null) continue;
                foreach (string id in uninstall.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var entry = uninstall.OpenSubKey(id);
                        if (entry?.GetValue("DisplayName") is not string name) continue;
                        Register(name, entry.GetValue("DisplayIcon") as string, entry.GetValue("InstallLocation") as string);
                    }
                    catch (Exception ex) when (AgentPaths.Expected(ex)) { }
                }
            }
            catch (Exception ex) when (AgentPaths.Expected(ex)) { }
        }
    }

    internal void Register(string name, string? displayIcon, string? installLocation)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl)) return;
        var icon = displayIcon?.Trim() ?? "";
        int comma = icon.LastIndexOf(',');
        if (comma > 0 && int.TryParse(icon.AsSpan(comma + 1), out _)) icon = icon[..comma];
        icon = icon.Trim().Trim('"');
        if (InScope(icon)) ProgramPath(icon, name);
        var location = installLocation?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(location) && InScope(icon)) location = Path.GetDirectoryName(icon);
        if (location == null || !InScope(location)) return;
        if (AgentLike(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            ProgramPath(Path.Combine(location, name + ".exe"), name);
        foreach (var p in Products)
        {
            if (_entry.ContainsKey(p.Id) || !name.StartsWith(p.Label, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Length > p.Label.Length && !char.IsWhiteSpace(name[p.Label.Length])) continue;
            foreach (string binary in p.Processes.Split('|'))
            {
                ProgramPath(Path.Combine(location, binary + ".exe"));
                ProgramPath(Path.Combine(location, "bin", binary + ".exe"));
            }
        }
    }

    private void PortablePrograms(string root)
    {
        var queue = new Queue<(string Directory, int Level)>();
        queue.Enqueue((root, 0));
        int entries = 0, visited = 0;
        while (queue.TryDequeue(out var item) && visited++ < 256)
        {
            token.ThrowIfCancellationRequested();
            if (item.Level != 0 && !OrdinaryFolder(item.Directory)) continue;
            try
            {
                foreach (var entry in new DirectoryInfo(item.Directory).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++entries > 8192) return;
                    if ((entry.Attributes & (AgentPaths.Unsafe | FileAttributes.Hidden)) != 0) continue;
                    if (entry is DirectoryInfo)
                    {
                        if (item.Level < 2 && queue.Count < 256 && !Skip.Contains(entry.Name) &&
                            !entry.Name.StartsWith('.') && !entry.Name.StartsWith('$') &&
                            !Names.Equals(entry.FullName, home))
                            queue.Enqueue((entry.FullName, item.Level + 1));
                    }
                    else if (ImageMatch(entry.Name)) ProgramPath(entry.FullName);
                }
            }
            catch (Exception ex) when (AgentPaths.Expected(ex)) { }
        }
    }

    private bool ImageMatch(string name)
    {
        bool exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (!exe && !name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) return false;
        var leaf = Path.GetFileName(name);
        if (Images.TryGetValue(leaf, out var products))
        {
            foreach (var product in products)
                if (!_entry.ContainsKey(product.Id)) return true;
            return false;
        }
        return exe && _versionChecks < 64 && AgentLike(leaf);
    }

    private void IndexedPrograms(IndexEngine index)
    {
        var batch = new List<string>();
        foreach (char letter in index.Letters)
        {
            if (!roots.Any(root => char.ToUpperInvariant(root[0]) == char.ToUpperInvariant(letter))) continue;
            if (index.GetVolume(letter) is not { } volume) continue;
            int cursor = 0, accepted = 0;
            while (accepted < 1024)
            {
                token.ThrowIfCancellationRequested();
                batch.Clear();
                lock (volume)
                {
                    if (cursor >= volume.Count) break;
                    int end = cursor + Math.Min(8192, volume.Count - cursor);
                    for (; cursor < end; cursor++)
                    {
                        var name = volume.GetName(cursor);
                        if (!ImageMatch(name)) continue;
                        var node = volume.Nodes[cursor];
                        if (node.Frn == 0 || node.IsDirectory || node.IsOffline || node.IsCloudPlaceholder ||
                            (node.Flags & NodeFlags.IsSymlink) != 0) continue;
                        batch.Add(volume.GetPath(cursor));
                        if (++accepted >= 1024) break;
                    }
                }

                // Never stat files while holding the index lock.
                foreach (string path in batch) ProgramPath(path);
            }
        }
    }

    internal static bool AgentLike(string name) =>
        name.Contains("AI Agent", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AIAgent", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AI Assistant", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Coding Agent", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AI 助手", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("AI助手", StringComparison.OrdinalIgnoreCase) || name.Contains("智能体") || name.Contains("智能助手");

    private void ProgramPath(string path, string? display = null)
    {
        if (!InScope(path)) return;
        string name = Path.GetFileName(path);
        var known = Images.GetValueOrDefault(name);
        if (known == null && (!AgentLike(display ?? name) || _candidates.Count >= 24 ||
            !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("update", StringComparison.OrdinalIgnoreCase))) return;
        if (!_checked.Add(path) || !AgentPaths.Valid(path)) return;
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null || !AgentPaths.Folder(parent) || !File.Exists(path) ||
                (File.GetAttributes(path) & (AgentPaths.Unsafe | FileAttributes.Directory)) != 0) return;
            if (known == null)
            {
                if (display == null)
                {
                    if (_versionChecks++ >= 64) return;
                    var info = FileVersionInfo.GetVersionInfo(path);
                    if (!AgentLike(info.ProductName ?? "") && !AgentLike(info.FileDescription ?? "")) return;
                    display = Path.GetFileNameWithoutExtension(name);
                }
                string title = display;
                string[] folders = title.Length <= 64 && title.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                    !title.EndsWith('.') && !title.EndsWith(' ')
                    ? new[] { roaming, local }.Where(InScope).Select(b => Path.Combine(b, title))
                        .Where(d => OrdinaryFolder(d) && !Names.Equals(parent, d)).ToArray() : [];
                _candidates.TryAdd(path, new("candidate", title, path, folders, true) { Candidate = true });
                return;
            }

            foreach (var product in known)
            {
                if (product.Id is "claude" or "claude-desktop")
                {
                    bool desktop = path.Contains(@"\Claude\", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains(@"\Claude_", StringComparison.OrdinalIgnoreCase);
                    if (desktop != (product.Id == "claude-desktop")) continue;
                }
                if (product.Id == "code" && !path.Contains("VS Code", StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains("VSCode", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("copilot.exe", StringComparison.OrdinalIgnoreCase) &&
                    !parent.Contains("github", StringComparison.OrdinalIgnoreCase) &&
                    !parent.EndsWith(@"\.local\bin", StringComparison.OrdinalIgnoreCase)) continue;
                if (!_entry.TryGetValue(product.Id, out var other) ||
                    other.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    _entry[product.Id] = path;
            }
        }
        catch (Exception ex) when (AgentPaths.Expected(ex) || ex is BadImageFormatException) { }
    }

    private bool InScope(string path)
    {
        if (path.Length < 4 || path[1] != ':' || path[2] != '\\') return false;
        foreach (var root in roots)
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                (root.EndsWith('\\') || path.Length == root.Length || path[root.Length] == '\\')) return true;
        return false;
    }

    private bool OrdinaryFolder(string path) => InScope(path) && AgentPaths.Folder(path);
}
