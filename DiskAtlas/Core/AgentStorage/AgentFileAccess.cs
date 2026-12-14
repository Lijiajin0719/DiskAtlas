using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskAtlas.Core.AgentStorage;

internal sealed class AgentFileAccess(string? vaultBase, Func<AgentProfile, bool> running)
{
    internal sealed record Ticket(AgentProfile Profile, AgentFile File, string Target, uint Volume, ulong Id);

    internal static string? DefaultVault()
    {
        if (Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1") return null;
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return AgentPaths.Folder(dir) ? Path.Combine(dir, "DiskAtlas", "AgentHold") : null;
    }

    internal static string Restriction(AgentProfile agent, AgentFile file, string? vault)
    {
        if (agent.ReadOnly || agent.Candidate || agent.LegacyVaultOnly && !file.Held) return L10n.T("此目录仅供查看。", "This folder is read-only.");
        if (!AgentInventory.Eligible(agent.Id, file)) return L10n.T("仅查看，请在原应用内管理。", "Read-only. Manage this in the original app.");
        if (vault == null || !string.Equals(Path.GetPathRoot(vault), Path.GetPathRoot(file.Root),
                StringComparison.OrdinalIgnoreCase)) return L10n.T("仅支持同一磁盘内的可还原移动。", "Reversible moves require the same drive.");
        if (!file.Held && file.Updated >= DateTime.UtcNow.AddHours(-24))
            return L10n.T("过去 24 小时仍有更新，暂不移走。", "Updated in the last 24 hours. Leave it in place.");
        return "";
    }

    internal AgentTranscript Preview(AgentProfile agent, AgentFile file, CancellationToken token)
    {
        if (file.Kind != AgentKind.Chat || AgentInventory.Classify(agent.Id, file.Relative) != AgentKind.Chat)
            throw new IOException(L10n.T("只支持已识别的明文会话。", "Only recognized plain-text chats are supported."));
        using var lease = new Lease();
        using var handle = Open(agent, file, lease, false, out _);
        using var stream = new FileStream(handle, FileAccess.Read);
        return AgentTranscript.Parse(agent.Id, file.Relative, stream, token);
    }

    internal Ticket Prepare(AgentProfile agent, AgentFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string target = CheckAction(agent, file);
        using var lease = new Lease();
        using var handle = Open(agent, file, lease, true, out var info);
        if (file.Kind == AgentKind.Chat)
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            if (AgentTranscript.Parse(agent.Id, file.Relative, stream, token).Messages == 0)
                throw new IOException(L10n.T("未识别到可读的对话内容，已保留原文件。", "No readable chat text found. The original file was kept."));
        }
        return new(agent, file, target, info.Volume, info.Id);
    }

    internal void Commit(Ticket ticket)
    {
        var (agent, file, target, volume, id) = ticket;
        if (target != CheckAction(agent, file)) throw Changed();
        using var lease = new Lease();
        using var handle = Open(agent, file, lease, true, out var info);
        if (volume != info.Volume || id != info.Id) throw Changed();
        lease.PinParents(target, create: !file.Held);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException(L10n.T("目标位置已有同名文件，未覆盖。", "A file with this name already exists. Nothing was overwritten."));

        // FILE_RENAME_INFO, zeroed ReplaceIfExists and RootDirectory.
        var name = Encoding.Unicode.GetBytes(@"\\?\" + target);
        int offset = IntPtr.Size * 2;
        var data = new byte[offset + 4 + name.Length + 2];
        BitConverter.TryWriteBytes(data.AsSpan(offset), name.Length);
        name.CopyTo(data, offset + 4);
        if (!SetFileInformationByHandle(handle, 3, data, (uint)data.Length))
            throw new IOException(L10n.IsEnglish
                ? $"Move failed (Windows error {Marshal.GetLastWin32Error()}). Check permissions, the path, and file name conflicts."
                : $"移动失败（Windows {Marshal.GetLastWin32Error()}）。请检查权限、路径和同名文件。");
    }

    internal void DeleteHeldCache(Ticket ticket)
    {
        var (agent, file, target, volume, id) = ticket;
        if (!file.Held || file.Kind != AgentKind.Cache || file.Updated >= DateTime.UtcNow.AddHours(-24) ||
            target != CheckAction(agent, file)) throw Changed();
        using var lease = new Lease();
        using var handle = Open(agent, file, lease, true, out var info);
        if (volume != info.Volume || id != info.Id) throw Changed();
        // FileDispositionInfo marks this open file, not a path that could be replaced.
        if (!SetFileInformationByHandle(handle, 4, [1, 0, 0, 0], 4))
            throw new IOException(L10n.IsEnglish
                ? $"Delete failed (Windows error {Marshal.GetLastWin32Error()}). Check file permissions."
                : $"删除失败（Windows {Marshal.GetLastWin32Error()}）。请检查文件权限。");
    }

    private string CheckAction(AgentProfile agent, AgentFile file)
    {
        string reason = Restriction(agent, file, vaultBase);
        if (reason.Length > 0) throw new IOException(reason);
        if (running(agent)) throw new IOException(L10n.T("应用仍在运行或无法核实状态，请完全退出后再试。",
            "The app is running or its status is unknown. Quit it completely and retry."));
        return Resolve(agent, file, !file.Held);
    }

    private string Resolve(AgentProfile agent, AgentFile file, bool held)
    {
        if (!agent.Roots.Contains(file.Root, StringComparer.OrdinalIgnoreCase) ||
            !AgentPaths.Valid(file.Root) || Path.IsPathRooted(file.Relative) ||
            !AgentCatalog.Products.Any(p => p.Id == agent.Id) || !AgentPaths.Valid(Path.Combine(file.Root, file.Relative)))
            throw Changed();
        if (!held) return Path.Combine(file.Root, file.Relative);
        if (vaultBase == null || !AgentPaths.Valid(vaultBase) ||
            (vaultBase + '\\').StartsWith(file.Root + '\\', StringComparison.OrdinalIgnoreCase) ||
            (file.Root + '\\').StartsWith(vaultBase + '\\', StringComparison.OrdinalIgnoreCase)) throw Changed();
        return Path.Combine(AgentInventory.Vault(agent.Id, file.Root, vaultBase), file.Relative + AgentInventory.HoldSuffix);
    }

    private SafeFileHandle Open(AgentProfile agent, AgentFile file, Lease lease, bool change, out Info info)
    {
        var path = Resolve(agent, file, file.Held);
        if (!string.Equals(path, file.FullPath, StringComparison.Ordinal) || !AgentPaths.Valid(path)) throw Changed();
        lease.PinParents(path, false);
        var handle = CreateFile(@"\\?\" + path, change ? 0x80010000u : 0x80000000u, change ? 0u : 3u, 0, 3, 0x00200000u, 0);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info) || info.Links != 1 ||
                (info.Flags & (AgentPaths.Unsafe | FileAttributes.Directory | FileAttributes.Encrypted)) != 0 ||
                change && (info.Flags & FileAttributes.ReadOnly) != 0 || info.Size != file.Size ||
                info.Modified != file.Updated.ToFileTimeUtc() || info.Born != file.Created.ToFileTimeUtc()) throw Changed();
            var name = new StringBuilder(path.Length + 8);
            if (GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0) == 0 ||
                !string.Equals(name.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase)) throw Changed();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static IOException Changed() => new(L10n.T("文件已变化、正在使用、存在链接或无法验证位置。请刷新后重试。",
        "The file changed, is in use, is linked, or its location could not be verified. Rescan and try again."));

    private sealed class Lease : IDisposable
    {
        private readonly List<SafeFileHandle> _parents = new();

        internal void PinParents(string path, bool create)
        {
            if (!AgentPaths.Valid(path)) throw Changed();
            string current = path[..3];
            foreach (var part in path[3..].Split('\\')[..^1])
            {
                current = Path.Combine(current, part);
                if (create && !Directory.Exists(current)) Directory.CreateDirectory(current);
                var handle = CreateFile(@"\\?\" + current, 0x80u, 3, 0, 3, 0x02200000u, 0);
                _parents.Add(handle);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    (info.Flags & (AgentPaths.Unsafe | FileAttributes.Directory)) != FileAttributes.Directory) throw Changed();
            }
        }

        public void Dispose()
        {
            foreach (var handle in _parents) handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Info
    {
        public FileAttributes Flags;
        public long Born, Accessed, Modified;
        public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
        public readonly long Size => (long)SizeHigh << 32 | SizeLow;
        public readonly ulong Id => (ulong)IdHigh << 32 | IdLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] data, uint length);
}
