using System.Security.Cryptography;
using System.Text;

namespace DiskAtlas.Core.AgentStorage;

internal enum AgentKind { Chat, Cache, Settings, Database, Log, Other }

internal sealed record AgentFile(string Root, string Relative, string FullPath, long Size, DateTime Updated,
    DateTime Created, AgentKind Kind, bool Held = false)
{
    public string Category => Held ? L10n.T("已暂存", "Held files") : Kind switch
    {
        AgentKind.Chat => L10n.T("会话", "Chats"),
        AgentKind.Cache => L10n.T("缓存", "Cache"),
        AgentKind.Settings => L10n.T("配置与凭据", "Settings"),
        AgentKind.Database => L10n.T("数据库", "Database"),
        AgentKind.Log => L10n.T("日志", "Logs"),
        _ => L10n.T("其他", "Other")
    };

    public string Impact => Held ? L10n.T("已移出原目录，仍占磁盘空间。可原位还原；要释放空间，请定位暂存文件后在资源管理器中处理。",
        "Held files still take up space. Restore this file to its original folder or manage the held copy in File Explorer.") : Kind switch
    {
        AgentKind.Chat => L10n.T("移走可能导致历史记录无法打开、续聊或回退。不会同步清除云端或其他索引中的记录。",
            "Moving a chat can prevent opening, resuming, or reverting its history. Cloud copies and other indexes are unaffected."),
        AgentKind.Cache => L10n.T("通常可重建。移走后可能重新下载或延长首次加载时间；不会按缓存规则处理会话。",
            "The app can usually rebuild this cache. Removing it may trigger a download or a slower first launch. Chats are handled separately."),
        AgentKind.Settings => L10n.T("可能保存账号、密钥、偏好或工具权限。移走可能导致退出登录或丢失配置，不读取内容。",
            "May contain accounts, keys, preferences, or tool permissions. Moving it can sign you out or reset settings. Its contents are not read."),
        AgentKind.Database => L10n.T("可能同时包含会话、索引与应用状态。请使用原应用管理，不直接编辑或移走。",
            "May store chats, indexes, and app state together. Manage it in the original app rather than editing or moving it."),
        AgentKind.Log => L10n.T("可能含诊断信息与上下文。故障排查时有用，请优先使用原应用的日志清理功能。",
            "May contain diagnostic details and context. Keep it for troubleshooting or use the app’s own log cleanup."),
        _ => L10n.T("可能包含工作区、附件、模型或其他应用数据。无法判断用途，不建议直接移走。",
            "May contain workspaces, attachments, models, or other app data. Its purpose is unclear, so leave it in place.")
    };
}

internal sealed record AgentInventory(IReadOnlyList<AgentFile> Files, int Skipped, bool Limited)
{
    internal const int MaxFiles = 80000;
    internal const string HoldSuffix = ".diskatlas-hold";

    private static readonly HashSet<string> Chromium = new(StringComparer.OrdinalIgnoreCase)
    {
        "chatgpt", "claude-desktop", "cursor", "code", "windsurf", "trae", "workbuddy", "codex",
        "trae-cn", "trae-solo-cn", "qoder", "qoder-cn", "workbuddy-ai", "raccoon", "kiro",
        "antigravity", "codebuddy", "deepseek-harness"
    };

    internal static bool IsWorkspaceEditor(string id) => id is
        "code" or "cursor" or "windsurf" or "trae" or "trae-cn" or "trae-solo-cn" or "qoder" or "qoder-cn" or "kiro" or "antigravity" or "codebuddy";

    internal static AgentKind Classify(string id, string relative)
    {
        var path = relative.ToLowerInvariant();
        var file = Path.GetFileName(path);
        var ext = Path.GetExtension(file);
        if (file.StartsWith(".env") || file.StartsWith("credentials") || file.StartsWith("auth.") ||
            file.Contains("token") || file.Contains("secret") || file.Contains("cookie") ||
            file is "login data" or "local state" or "preferences" or "secure preferences" or "config" ||
            ext is ".key" or ".pem" or ".pfx" or ".ini" or ".toml" or ".yaml" or ".yml" or ".config" ||
            file is "settings.json" or "settings.local.json" or "config.json" or "mcp.json" or "accounts.json")
            return AgentKind.Settings;
        if (ext is ".db" or ".sqlite" or ".sqlite3" or ".vscdb" or ".ldb" or ".db3" ||
            file.EndsWith("-wal") || file.EndsWith("-shm") || path.Contains(@"leveldb\") ||
            path.Contains(@"indexeddb\") || path.Contains(@"local storage\"))
            return AgentKind.Database;

        if (ext is ".jsonl" or ".json")
        {
            var parts = path.Split('\\');
            if (id == "codex" && parts[0] is "sessions" or "archived_sessions" &&
                file.StartsWith("rollout-") && ext == ".jsonl") return AgentKind.Chat;
            if (id == "claude" && parts.Length >= 3 && parts[0] == "projects" && ext == ".jsonl" &&
                (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out _) ||
                (parts[^2] == "subagents" && file.StartsWith("agent-")))) return AgentKind.Chat;
            if (id is "gemini" or "qwen" && parts.Length == 4 && parts[0] == "tmp" && parts[2] == "chats"
                && file.StartsWith("session-")) return AgentKind.Chat;
            if (IsWorkspaceEditor(id) && parts.Length == 5 &&
                parts[0] == "user" && parts[1] == "workspacestorage" && parts[3] == "chatsessions")
                return AgentKind.Chat;
        }
        if (Chromium.Contains(id) && (path.StartsWith(@"cache\cache_data\") ||
            path.StartsWith(@"code cache\js\") || path.StartsWith(@"code cache\wasm\") ||
            path.StartsWith(@"gpucache\"))) return AgentKind.Cache;
        if (ext == ".log" || path.StartsWith(@"logs\") || path.StartsWith(@"log\")) return AgentKind.Log;
        return AgentKind.Other;
    }

    internal static bool Eligible(string id, AgentFile file)
    {
        if (file.Kind != Classify(id, file.Relative)) return false;
        var parts = file.Relative.ToLowerInvariant().Split('\\');
        string name = parts[^1];
        if (file.Kind == AgentKind.Cache)
        {
            if (parts.Length != 3 || parts[0] == "gpucache") return false;
            int split = name.IndexOf('_');
            return split == 16 && name.Length == 18 && name[^1] is '0' or '1' or 's'
                && name[..16].All(char.IsAsciiHexDigit);
        }
        if (file.Kind != AgentKind.Chat) return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        return id switch
        {
            "claude" => parts.Length == 3 && Guid.TryParseExact(stem, "D", out _),
            "codex" => parts.Length == 2 && parts[0] == "archived_sessions"
                && stem.Length >= 45 && Guid.TryParseExact(stem[^36..], "D", out _),
            _ => false
        };
    }

    internal static string Vault(string id, string root, string location)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(id + "|" + root.ToUpperInvariant()));
        return Path.Combine(location, id, Convert.ToHexString(key.AsSpan(0, 16)));
    }

    internal static AgentInventory Scan(AgentProfile profile, string? vaultBase, CancellationToken token)
    {
        int skipped = 0, entries = 0;
        var files = new List<AgentFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in profile.Roots)
        {
            token.ThrowIfCancellationRequested();
            if (!AgentPaths.Valid(root)) { skipped++; continue; }
            if (vaultBase != null && !profile.ReadOnly)
            {
                string hold = Vault(profile.Id, root, vaultBase);
                if (AgentPaths.Folder(hold)) Walk(root, hold, true);
            }
            if (profile.LegacyVaultOnly) continue;
            if (AgentPaths.Folder(root)) Walk(root, root, false);
            else skipped++;
        }
        return new(files, skipped, entries >= MaxFiles);

        void Walk(string root, string start, bool held)
        {
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((start, 0));
            while (queue.TryDequeue(out var branch) && entries < MaxFiles)
            {
                token.ThrowIfCancellationRequested();
                if (!AgentPaths.Folder(branch.Path)) { skipped++; continue; }
                try
                {
                    foreach (var entry in new DirectoryInfo(branch.Path).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if (++entries > MaxFiles) return;
                        try
                        {
                            if ((entry.Attributes & AgentPaths.Unsafe) != 0 ||
                                entry.Name.EndsWith(' ') || entry.Name.EndsWith('.')) { skipped++; continue; }
                            if (entry is DirectoryInfo)
                            {
                                if (branch.Depth < 32) queue.Enqueue((entry.FullName, branch.Depth + 1));
                                else skipped++;
                                continue;
                            }
                            if (entry is not FileInfo file || !seen.Add(file.FullName)) continue;
                            var relative = Path.GetRelativePath(start, file.FullName);
                            if (held)
                            {
                                if (!relative.EndsWith(HoldSuffix, StringComparison.Ordinal)) { skipped++; continue; }
                                relative = relative[..^HoldSuffix.Length];
                            }
                            files.Add(new(root, relative, file.FullName, file.Length, file.LastWriteTimeUtc,
                                file.CreationTimeUtc, Classify(profile.Id, relative), held));
                        }
                        catch (Exception ex) when (AgentPaths.Expected(ex)) { skipped++; }
                    }
                }
                catch (Exception ex) when (AgentPaths.Expected(ex)) { skipped++; }
            }
        }
    }
}
