using System.Diagnostics;

namespace DiskAtlas.Core.AgentStorage;

internal sealed record AgentProfile(string Id, string Name, string? Executable, string[] Roots, bool ReadOnly = false)
{
    public bool Candidate { get; init; }
    public bool LegacyVaultOnly { get; init; }
    public override string ToString() => Name;
}

internal static class AgentCatalog
{
    internal readonly record struct Product(string Id, string Label, string Processes, string Programs, string Data, bool Cli = false);

    internal static readonly Product[] Products =
    [
        new("codex", "Codex", "Codex|codex-x86_64-pc-windows-msvc|codex-aarch64-pc-windows-msvc", @"Codex\Codex.exe|OpenAI\Codex\Codex.exe", @"~\.codex|R\Codex", true),
        new("claude", "Claude Code", "claude|claude-code", "", @"~\.claude", true),
        new("gemini", "Gemini CLI", "gemini", "", @"~\.gemini", true),
        new("chatgpt", "ChatGPT", "ChatGPT", @"ChatGPT\ChatGPT.exe|OpenAI\ChatGPT\ChatGPT.exe", @"R\ChatGPT|L\OpenAI\ChatGPT"),
        new("claude-desktop", "Claude Desktop", "Claude", @"Claude\Claude.exe", @"R\Claude|R\Claude-3p"),
        new("cursor", "Cursor", "Cursor", @"Cursor\Cursor.exe", @"R\Cursor|~\.cursor"),
        new("code", "VS Code · Copilot", "Code", @"Microsoft VS Code\Code.exe", @"R\Code"),
        new("windsurf", "Windsurf", "Windsurf", @"Windsurf\Windsurf.exe", @"R\Windsurf|~\.codeium\windsurf"),
        new("trae", "TRAE", "Trae", @"Trae\Trae.exe", @"R\Trae|~\.trae"),
        new("trae-cn", "TRAE CN", "Trae CN", @"Trae CN\Trae CN.exe", @"R\Trae CN|~\.trae-cn"),
        new("trae-solo", "TRAE SOLO", "TRAE SOLO", @"TRAE SOLO\TRAE SOLO.exe", @"R\TRAE SOLO|~\.trae-solo"),
        new("trae-solo-cn", "TRAE SOLO CN", "TRAE SOLO CN", @"TRAE SOLO CN\TRAE SOLO CN.exe", @"R\TRAE SOLO CN|~\.trae-solo-cn"),
        new("workbuddy", "WorkBuddy", "WorkBuddy", @"WorkBuddy\WorkBuddy.exe|WorkBuddy-cn\WorkBuddy.exe", @"R\WorkBuddy|~\.workbuddy|L\WorkBuddy"),
        new("workbuddy-ai", "WorkBuddy AI", "WorkBuddyAI|WorkBuddy AI", @"WorkBuddy-cn\WorkBuddyAI.exe|WorkBuddy AI\WorkBuddy AI.exe|WorkBuddyAI\WorkBuddyAI.exe", @"R\WorkBuddy AI|~\.workbuddy-ai|L\workbuddy-ai"),
        new("opencode", "OpenCode", "opencode|opencode-desktop|opencode-cli", @"OpenCode\OpenCode.exe|OpenCode\opencode-desktop.exe", @"~\.local\share\opencode|~\.config\opencode|~\.local\state\opencode|~\.cache\opencode|R\ai.opencode.desktop|L\ai.opencode.desktop", true),
        new("cline", "Cline", "cline", "", @"~\.cline", true),
        new("qwen", "Qwen Code", "qwen", "", @"~\.qwen", true),
        new("raccoon", "商汤小浣熊", "商汤小浣熊|办公小浣熊|raccoon-ai", @"raccoon-ai\商汤小浣熊.exe|raccoon-ai\办公小浣熊.exe|商汤小浣熊\商汤小浣熊.exe", @"R\office-raccoon|R\raccoon-ai|~\.raccoon-ai"),
        new("qoder", "Qoder", "Qoder|qodercli", @"Qoder\Qoder.exe", @"R\Qoder|R\com.qoder.app.stable|~\.qoder|~\.qoder-cli"),
        new("qoder-cn", "Qoder CN", "Qoder CN|QoderCN", @"Qoder CN\Qoder CN.exe|QoderCN\QoderCN.exe", @"R\Qoder CN|R\com.qodercn.app.stable|~\.qoder-cn"),
        new("qoderwork", "QoderWork", "QoderWork|Qoder Work", @"QoderWork\QoderWork.exe|Qoder Work\Qoder Work.exe", @"R\QoderWork|~\.qoderwork"),
        new("qoderwork-cn", "QoderWork CN", "QoderWork CN|Qoder Work CN", @"QoderWork CN\QoderWork CN.exe|Qoder Work CN\Qoder Work CN.exe", @"R\QoderWork CN|~\.qoderworkcn"),
        new("marvis", "Marvis", "Marvis|MarvisLauncher", @"Marvis\Marvis\Application\MarvisLauncher.exe|Marvis\Application\MarvisLauncher.exe|Marvis\Marvis.exe", @"R\marvis|L\Marvis|~\.marvis"),
        new("deepseek-harness", "DeepSeek Harness", "DeepSeek Harness|dsh", @"dsh\DeepSeek Harness.exe|DeepSeek Harness\DeepSeek Harness.exe", @"R\@deepseek-ai\dsh-desktop|~\.dsh", true),
        new("codebuddy", "CodeBuddy", "CodeBuddy|CodeBuddy CN|codebuddy-code|codebuddy-acp-server", @"CodeBuddy\CodeBuddy.exe|CodeBuddy CN\CodeBuddy CN.exe", @"R\CodeBuddy|R\CodeBuddy CN|~\.codebuddy|L\CodeBuddyExtension", true),
        new("antigravity", "Antigravity", "Antigravity", @"Antigravity\Antigravity.exe", @"R\Antigravity|~\.antigravity"),
        new("kiro", "Kiro", "Kiro|kiro-cli", @"Kiro\Kiro.exe", @"R\Kiro|~\.kiro"),
        new("copilot-cli", "GitHub Copilot CLI", "copilot|github-copilot", @"GitHubCopilotCLI\copilot.exe|GitHub Copilot CLI\copilot.exe", @"~\.copilot|L\github-copilot", true),
        new("openclaw", "OpenClaw", "openclaw", @"OpenClaw\OpenClaw.exe", @"~\.openclaw|R\OpenClaw", true),
        new("hermes", "Hermes Agent", "hermes-agent|hermes", @"Hermes Agent\hermes.exe", @"~\.hermes", true),
    ];

    internal static IReadOnlyList<AgentProfile> Discover(CancellationToken token) => Discover(token, true);

    internal static IReadOnlyList<AgentProfile> Discover(CancellationToken token, bool searchOtherFixedDrives, IndexEngine? index = null)
    {
        token.ThrowIfCancellationRequested();
        if (Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1") return [];
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        var drives = searchOtherFixedDrives ? Environment.GetLogicalDrives() : [system];
        return AgentDiscovery.Local(drives, index, token);
    }

    internal static bool HasChatData(string root)
    {
        if (AgentPaths.Folder(Path.Combine(root, "User", "globalStorage", "github.copilot-chat"))) return true;
        var work = Path.Combine(root, "User", "workspaceStorage");
        try
        {
            return AgentPaths.Folder(work) &&
                Directory.EnumerateDirectories(work).Take(512).Any(path => AgentPaths.Folder(Path.Combine(path, "chatSessions")));
        }
        catch (Exception ex) when (AgentPaths.Expected(ex)) { return false; }
    }

    internal static bool MayBeRunning(AgentProfile profile)
    {
        var product = Products.FirstOrDefault(p => p.Id == profile.Id);
        if (product.Processes is null) return true;
        var processNames = profile.LegacyVaultOnly ? product.Processes + (product.Id == "trae" ? "|Trae CN" : "|WorkBuddyAI|WorkBuddy AI") : product.Processes;
        foreach (var name in processNames.Split('|'))
        {
            try
            {
                var processes = Process.GetProcessesByName(name);
                foreach (var process in processes) process.Dispose();
                if (processes.Length != 0) return true;
            }
            catch (Exception ex) when (AgentPaths.Expected(ex) || ex is InvalidOperationException) { return true; }
        }
        return false;
    }
}

internal static class AgentPaths
{
    internal const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.System | (FileAttributes)0x00440000;

    internal static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException or System.ComponentModel.Win32Exception;

    internal static bool Valid(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') || path.Contains('/')) return false;
        try
        {
            return !path.AsSpan(3).TrimEnd('\\').IsEmpty && Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)
                && new DriveInfo(path[..3]).DriveType == DriveType.Fixed
                && !path[3..].TrimEnd('\\').Split('\\').Any(n => n.Length == 0 || n.EndsWith(' ') || n.EndsWith('.'));
        }
        catch (Exception ex) when (Expected(ex)) { return false; }
    }

    internal static bool Folder(string? path)
    {
        if (!Valid(path)) return false;
        try
        {
            var current = path![..3];
            foreach (var part in path[3..].TrimEnd('\\').Split('\\'))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & (Unsafe | FileAttributes.Directory)) != FileAttributes.Directory) return false;
            }
            return true;
        }
        catch (Exception ex) when (Expected(ex)) { return false; }
    }
}
