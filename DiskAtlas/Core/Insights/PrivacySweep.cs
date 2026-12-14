using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

/// <summary>Exposure level: 1 = low, 2 = medium, 3 = high.</summary>
public enum PrivacyLevel
{
    Low = 1,
    Medium = 2,
    High = 3,
}

/// <summary>One sensitive-file pattern; matches on name and path only, never content.</summary>
public sealed class PrivacyPattern
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Category label shown in the UI.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Wildcard on the file name; at least one of NamePattern/PathContains must be set.</summary>
    public string NamePattern { get; set; } = string.Empty;

    /// <summary>Lowercased substring of the full path, e.g. <c>\.aws\credentials</c>.</summary>
    public string PathContains { get; set; } = string.Empty;

    /// <summary>Base level; the final level may be raised by location.</summary>
    public PrivacyLevel BaseLevel { get; set; } = PrivacyLevel.Medium;

    public string Advice { get; set; } = string.Empty;
}

public sealed class PrivacyFinding
{
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public long Size;

    public long Modified;

    public char Letter;

    public int NodeIndex;

    public bool IsDirectory;

    public PrivacyPattern Pattern { get; set; } = new();

    /// <summary>Base level raised one step for desktop/download/sync locations, capped at high.</summary>
    public PrivacyLevel Level = PrivacyLevel.Medium;

    public string Exposure { get; set; } = string.Empty;
}

public sealed class PrivacyScanResult
{
    public List<PrivacyFinding> Findings { get; } = new();

    public long ScannedNodes;

    public bool Truncated;

    public DateTime ScannedAt = DateTime.Now;

    public int PatternsUsed;

    public string Note { get; set; } = string.Empty;

    public long TotalBytes => Findings.Sum(finding => Math.Max(0, finding.Size));

    public int CountAt(PrivacyLevel level) => Findings.Count(finding => finding.Level == level);

    public int CountByCategory(string category) =>
        Findings.Count(finding => string.Equals(finding.Pattern.Category, category, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Name/path-only privacy sweep over the existing index; no file content is read and nothing is deleted.
/// </summary>
public static class PrivacySweep
{
    /// <summary>Caps rendering cost.</summary>
    public const int MaxFindings = 5000;

    /// <summary>Lowercased path markers that raise the exposure level.</summary>
    private static readonly (string Marker, string Label)[] HighExposureMarkers =
    {
        ("\\desktop\\", L10n.T("桌面", "Desktop")),
        ("\\downloads\\", L10n.T("下载目录", "Downloads")),
        ("\\download\\", L10n.T("下载目录", "Downloads")),
        ("\\onedrive\\", L10n.T("OneDrive 同步盘", "OneDrive")),
        ("\\dropbox\\", L10n.T("Dropbox 同步盘", "Dropbox")),
        ("\\google drive\\", L10n.T("Google Drive 同步盘", "Google Drive")),
        ("\\googledrive\\", L10n.T("Google Drive 同步盘", "Google Drive")),
        ("\\iclouddrive\\", L10n.T("iCloud 同步盘", "iCloud")),
        ("\\坚果云\\", L10n.T("坚果云同步盘", "Nutstore")),
        ("\\wps云\\", L10n.T("WPS 云文档", "WPS Cloud")),
        ("\\百度网盘\\", L10n.T("百度网盘同步盘", "Baidu Netdisk")),
        ("\\baidunetdisk\\", L10n.T("百度网盘同步盘", "Baidu Netdisk")),
        ("\\skydrive\\", L10n.T("OneDrive 同步盘", "OneDrive")),
        ("\\sync\\", L10n.T("同步目录", "Synced folder")),
    };

    private static List<PrivacyPattern>? _patterns;

    /// <summary>The built-in pattern list, exposed read-only.</summary>
    public static IReadOnlyList<PrivacyPattern> BuiltInPatterns() => DefaultPatterns();

    /// <summary>A privacy-patterns.json in the data directory replaces the built-in list when valid.</summary>
    public static IReadOnlyList<PrivacyPattern> LoadPatterns(string? fileOverride = null)
    {
        if (_patterns is not null && fileOverride is null)
        {
            return _patterns;
        }

        var defaults = DefaultPatterns();
        try
        {
            string file = fileOverride ?? Path.Combine(Infra.Paths.DataDir, "privacy-patterns.json");
            if (File.Exists(file))
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<List<PrivacyPattern>>(
                    File.ReadAllText(file, System.Text.Encoding.UTF8));
                if (loaded is { Count: > 0 })
                {
                    var merged = loaded
                        .Where(pattern => pattern is not null &&
                                          (!string.IsNullOrWhiteSpace(pattern.NamePattern) ||
                                           !string.IsNullOrWhiteSpace(pattern.PathContains)) &&
                                          !string.IsNullOrWhiteSpace(pattern.Category))
                        .ToList();
                    if (merged.Count > 0)
                    {
                        if (fileOverride is null)
                        {
                            _patterns = merged;
                        }

                        return merged;
                    }
                }
            }
        }
        catch
        {
            // Fall back to built-ins when the custom file is unreadable.
        }

        if (fileOverride is null)
        {
            _patterns = defaults;
        }

        return defaults;
    }

    internal static void ResetPatternsCache() => _patterns = null;

    /// <summary>Scans the index and returns findings sorted by level, then size.</summary>
    public static PrivacyScanResult Scan(
        IndexEngine index,
        IProgress<double>? progress = null,
        System.Threading.CancellationToken ct = default,
        IEnumerable<PrivacyPattern>? patterns = null,
        IEnumerable<string>? ignoredPrefixes = null)
    {
        var result = new PrivacyScanResult();
        var active = (patterns ?? LoadPatterns())
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern.NamePattern) ||
                              !string.IsNullOrWhiteSpace(pattern.PathContains))
            .ToList();
        result.PatternsUsed = active.Count;

        // Ignored prefixes skip the whole subtree.
        var ignored = (ignoredPrefixes ?? Array.Empty<string>())
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .Select(prefix => PathUtil.Normalize(prefix))
            .ToList();

        var raw = new List<PrivacyFinding>();
        long scanned = 0;
        int letterIndex = 0;
        int letterTotal = index.Letters.Count();

        foreach (char letter in index.Letters)
        {
            ct.ThrowIfCancellationRequested();
            var volume = index.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
            var names = volume.Names;
            var paths = volume.Paths;
            for (int i = 0; i < nodes.Length; i++)
            {
                ref var node = ref nodes[i];
                if (node.Frn == 0)
                {
                    continue;
                }

                scanned++;
                string name = names[i];
                string path = paths[i];
                PrivacyPattern? matched = Match(active, name, path);
                if (matched is null)
                {
                    continue;
                }

                if (IsIgnored(path, ignored))
                {
                    continue;
                }

                var (level, exposure) = Grade(matched, path);
                raw.Add(new PrivacyFinding
                {
                    Path = path,
                    Name = name,
                    Size = node.IsDirectory ? 0 : node.Size,
                    Modified = node.Modified,
                    Letter = letter,
                    NodeIndex = i,
                    IsDirectory = node.IsDirectory,
                    Pattern = matched,
                    Level = level,
                    Exposure = exposure,
                });
            }

            letterIndex++;
            progress?.Report(letterTotal == 0 ? 1d : (double)letterIndex / letterTotal * 0.9);
        }

        result.ScannedNodes = scanned;

        // Level first, then size.
        var ordered = raw
            .OrderByDescending(finding => (int)finding.Level)
            .ThenByDescending(finding => finding.Size)
            .ThenBy(finding => finding.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ordered.Count > MaxFindings)
        {
            result.Truncated = true;
            ordered = ordered.GetRange(0, MaxFindings);
        }

        result.Findings.AddRange(ordered);
        progress?.Report(1d);
        return result;
    }

    /// <summary>Separator-boundary prefix check, so D:\proj does not match D:\projects.</summary>
    private static bool IsIgnored(string path, List<string> ignoredPrefixes)
    {
        if (ignoredPrefixes.Count == 0)
        {
            return false;
        }

        foreach (string prefix in ignoredPrefixes)
        {
            if (SearchEngine.IsInsideFolder(path, prefix) ||
                string.Equals(path, prefix.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns the first matching pattern; name via wildcard, path via substring.</summary>
    public static PrivacyPattern? Match(IReadOnlyList<PrivacyPattern> patterns, string name, string path)
    {
        string lowerPath = path.ToLowerInvariant();
        foreach (var pattern in patterns)
        {
            if (pattern.PathContains.Length > 0 &&
                !lowerPath.Contains(pattern.PathContains.ToLowerInvariant(), StringComparison.Ordinal))
            {
                continue;
            }

            if (pattern.NamePattern.Length > 0)
            {
                if (Wildcard.IsMatch(name, pattern.NamePattern.AsSpan(), ignoreCase: true))
                {
                    return pattern;
                }

                continue;
            }

            if (pattern.PathContains.Length > 0)
            {
                return pattern;
            }
        }

        return null;
    }

    /// <summary>Applies the location bump and returns the exposure label.</summary>
    public static (PrivacyLevel Level, string Exposure) Grade(PrivacyPattern pattern, string path)
    {
        string lowerPath = path.ToLowerInvariant();
        int bumps = 0;
        string exposure = string.Empty;
        foreach (var (marker, label) in HighExposureMarkers)
        {
            if (lowerPath.Contains(marker, StringComparison.Ordinal))
            {
                bumps++;
                if (exposure.Length == 0)
                {
                    exposure = label;
                }

                break;
            }
        }

        PrivacyLevel level = pattern.BaseLevel switch
        {
            PrivacyLevel.High => PrivacyLevel.High,
            PrivacyLevel.Medium => bumps > 0 ? PrivacyLevel.High : PrivacyLevel.Medium,
            _ => bumps > 0 ? PrivacyLevel.Medium : PrivacyLevel.Low,
        };

        return (level, exposure);
    }

    public static string LevelLabel(PrivacyLevel level) => level switch
    {
        PrivacyLevel.High => L10n.T("高危", "High"),
        PrivacyLevel.Medium => L10n.T("中危", "Medium"),
        _ => L10n.T("低危", "Low"),
    };

    /// <summary>Built-in patterns; the Advice string is the UI copy.</summary>
    public static List<PrivacyPattern> DefaultPatterns() => new()
    {
        new() { Id = "ssh-rsa", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "id_rsa", BaseLevel = PrivacyLevel.High, Advice = L10n.T("SSH 私钥：确认只有本人可读，不要放在桌面/下载/同步盘", "SSH private key. Restrict access and keep it out of shared or synced folders.") },
        new() { Id = "ssh-ed25519", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "id_ed25519", BaseLevel = PrivacyLevel.High, Advice = L10n.T("SSH 私钥：同上", "SSH private key. Keep it private and outside sync folders.") },
        new() { Id = "ssh-ecdsa", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "id_ecdsa", BaseLevel = PrivacyLevel.High, Advice = L10n.T("SSH 私钥：同上", "SSH private key. Keep it private and outside sync folders.") },
        new() { Id = "ssh-dsa", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "id_dsa", BaseLevel = PrivacyLevel.High, Advice = L10n.T("SSH 私钥（算法已过时）：建议换 ed25519 并轮换", "Obsolete SSH key. Consider replacing it with Ed25519.") },
        new() { Id = "ppk", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.ppk", BaseLevel = PrivacyLevel.High, Advice = L10n.T("PuTTY 私钥", "PuTTY private key") },
        new() { Id = "pem", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.pem", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("PEM 可能是证书也可能是私钥：打开确认首行是否 PRIVATE KEY", "A PEM may contain a certificate or private key. Check its type before sharing.") },
        new() { Id = "key", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.key", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("私钥 / TLS 密钥文件", "Private key or TLS key file") },
        new() { Id = "pfx", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.pfx", BaseLevel = PrivacyLevel.High, Advice = L10n.T("PKCS#12 含私钥：确认已设口令保护", "PKCS#12 may contain a private key. Use password protection.") },
        new() { Id = "p12", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.p12", BaseLevel = PrivacyLevel.High, Advice = L10n.T("PKCS#12 含私钥：确认已设口令保护", "PKCS#12 may contain a private key. Use password protection.") },
        new() { Id = "jks", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.jks", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Java KeyStore：确认口令强度", "Java KeyStore. Check password strength.") },
        new() { Id = "keystore", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.keystore", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Android KeyStore 文件", "Android KeyStore") },
        new() { Id = "asc", Category = L10n.T("密钥与证书", "Keys and certificates"), NamePattern = "*.asc", BaseLevel = PrivacyLevel.Low, Advice = L10n.T("ASCII 文本化密钥：多为公钥，确认后再处理", "ASCII key file. Verify whether it is public before sharing.") },
        new() { Id = "gnupg", Category = L10n.T("密钥与证书", "Keys and certificates"), PathContains = "\\.gnupg\\", BaseLevel = PrivacyLevel.High, Advice = L10n.T("GnuPG 密钥环目录：整体属于秘密，勿复制到同步盘", "GnuPG keyring. Keep it out of sync folders.") },
        new() { Id = "ssh-dir", Category = L10n.T("密钥与证书", "Keys and certificates"), PathContains = "\\.ssh\\", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("SSH 配置目录：里面通常同时有私钥与 known_hosts", "SSH settings may include private keys and known_hosts.") },

        new() { Id = "kdbx", Category = L10n.T("密码管理器", "Password managers"), NamePattern = "*.kdbx", BaseLevel = PrivacyLevel.High, Advice = L10n.T("KeePass 密码库：确认主口令强度，避免放同步盘", "KeePass database. Use a strong master password and avoid sync folders.") },
        new() { Id = "kdb", Category = L10n.T("密码管理器", "Password managers"), NamePattern = "*.kdb", BaseLevel = PrivacyLevel.High, Advice = L10n.T("旧版 KeePass 密码库", "Legacy KeePass database") },
        new() { Id = "keychain", Category = L10n.T("密码管理器", "Password managers"), NamePattern = "*.keychain", BaseLevel = PrivacyLevel.High, Advice = L10n.T("钥匙串数据库", "Keychain database") },
        new() { Id = "keychain-db", Category = L10n.T("密码管理器", "Password managers"), NamePattern = "*.keychain-db", BaseLevel = PrivacyLevel.High, Advice = L10n.T("钥匙串数据库（新版格式）", "Keychain database (new format)") },

        new() { Id = "credentials", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "credentials", BaseLevel = PrivacyLevel.High, Advice = L10n.T("明文凭证文件", "Plaintext credential file") },
        new() { Id = "credentials-xml", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "credentials.xml", BaseLevel = PrivacyLevel.High, Advice = L10n.T("程序保存的凭证文件", "Credentials saved by an app") },
        new() { Id = "netrc", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".netrc", BaseLevel = PrivacyLevel.High, Advice = L10n.T("FTP / curl 明文凭证", "Plaintext FTP or curl credentials") },
        new() { Id = "netrc-win", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "_netrc", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Windows 上常见的 .netrc 变体", "Windows .netrc variant") },
        new() { Id = "git-credentials", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".git-credentials", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Git 明文令牌：建议改用凭据管理器并轮换", "Plaintext Git token. Use a credential manager and rotate it.") },
        new() { Id = "npmrc", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".npmrc", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("npmrc 常带 _authToken", "npmrc may include _authToken.") },
        new() { Id = "pypirc", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".pypirc", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("PyPI 上传凭证", "PyPI upload credentials") },
        new() { Id = "htpasswd", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "*.htpasswd", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Basic 认证口令文件", "Basic authentication password file") },
        new() { Id = "htpasswd2", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "htpasswd", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Basic 认证口令文件", "Basic authentication password file") },
        new() { Id = "env", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".env", BaseLevel = PrivacyLevel.High, Advice = L10n.T("项目环境变量常含数据库/API 口令：确认已被 .gitignore 排除", "Project environment variables may hold database or API secrets. Check .gitignore.") },
        new() { Id = "env-local", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".env.local", BaseLevel = PrivacyLevel.High, Advice = L10n.T("本地环境变量（常含真实口令）", "Local environment variables may contain real passwords.") },
        new() { Id = "env-prod", Category = L10n.T("凭证文件", "Credentials"), NamePattern = ".env.production", BaseLevel = PrivacyLevel.High, Advice = L10n.T("生产环境变量", "Production environment variables") },
        new() { Id = "env-any", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "*.env", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("环境变量文件：确认不含真实口令", "Check for real passwords in environment files.") },
        new() { Id = "aws-credentials", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\.aws\\credentials", BaseLevel = PrivacyLevel.High, Advice = L10n.T("AWS AccessKey：建议改用短期凭证并轮换", "AWS access key. Prefer short-lived credentials and rotate as needed.") },
        new() { Id = "aws-dir", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\.aws\\", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("AWS CLI 配置目录", "AWS CLI settings") },
        new() { Id = "azure-dir", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\.azure\\", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Azure CLI 凭据目录", "Azure CLI credentials") },
        new() { Id = "gcloud-dir", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\.config\\gcloud\\", BaseLevel = PrivacyLevel.High, Advice = L10n.T("gcloud 账号凭据（含 access token）", "Google Cloud account credentials") },
        new() { Id = "kubeconfig", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\.kube\\config", BaseLevel = PrivacyLevel.High, Advice = L10n.T("kubeconfig 常内嵌集群证书与令牌", "Kubeconfig may contain certificates and tokens.") },
        new() { Id = "tfstate", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "*.tfstate", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Terraform state 明文保存变量：确认没有 secret 落入", "Terraform state may contain secrets in plaintext.") },
        new() { Id = "tfvars", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "*.tfvars", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("tfvars 常被写入口令变量", "Terraform variables may include passwords.") },
        new() { Id = "secrets-any", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "secrets.*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("文件名即 secrets：确认内容并移出同步目录", "File name suggests secrets. Review before syncing.") },
        new() { Id = "secret-yaml", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "secret*.yaml", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("K8s / 配置清单里的 Secret 定义", "Secret definition in a configuration manifest") },
        new() { Id = "service-account", Category = L10n.T("凭证文件", "Credentials"), NamePattern = "service-account*.json", BaseLevel = PrivacyLevel.High, Advice = L10n.T("服务账号 JSON 密钥：确认是否泄露并轮换", "Service account key. Check for exposure and rotate if necessary.") },
        new() { Id = "gh-hosts", Category = L10n.T("凭证文件", "Credentials"), PathContains = "\\gh\\hosts.yml", BaseLevel = PrivacyLevel.High, Advice = L10n.T("GitHub CLI 令牌", "GitHub CLI token") },

        new() { Id = "nm-password", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*password*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("文件名含 password：确认是否明文记录口令（password_manager.exe 这类程序可忽略）", "Name contains password. Check for plaintext. App names can be false positives.") },
        new() { Id = "nm-passwd", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*passwd*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("文件名含 passwd", "Name contains passwd") },
        new() { Id = "nm-pwd", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*pwd*", BaseLevel = PrivacyLevel.Low, Advice = L10n.T("文件名含 pwd：多为脚本或临时文件", "Name contains pwd. This may be a script or temporary file.") },
        new() { Id = "nm-secret", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*secret*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("文件名含 secret", "Name contains secret") },
        new() { Id = "nm-token", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*token*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("文件名含 token", "Name contains token") },
        new() { Id = "nm-apikey", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*api*key*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("文件名含 api key", "Name suggests an API key") },
        new() { Id = "nm-密码", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*密码*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("中文文件名直接写「密码」：多为账号表，建议改放密码管理器", "Name suggests a password list. Consider a password manager.") },
        new() { Id = "nm-口令", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*口令*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("中文文件名含「口令」", "Name refers to a passphrase.") },
        new() { Id = "nm-账号", Category = L10n.T("口令相关命名", "Sensitive names"), NamePattern = "*账号*密码*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("「账号+密码」同名的表格文件：最高优先处理", "Name suggests account and password data. Review promptly.") },

        new() { Id = "nm-身份证", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*身份证*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("身份证扫描件：建议加密保存，不要放同步盘", "ID scan. Encrypt and keep it out of sync folders.") },
        new() { Id = "nm-户口本", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*户口本*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("户口本扫描件", "Household registration scan") },
        new() { Id = "nm-护照", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*护照*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("护照扫描件", "Passport scan") },
        new() { Id = "nm-passport", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*passport*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("护照扫描件（英文命名）", "Passport scan") },
        new() { Id = "nm-驾照", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*驾照*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("驾驶证扫描件", "Driver’s license scan") },
        new() { Id = "nm-license", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*driving*license*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("驾驶证扫描件（英文命名）", "Driver’s license scan") },
        new() { Id = "nm-银行卡", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*银行卡*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("银行卡照片：卡号+有效期+CVV 齐全时风险很高", "Bank card photo. Protect the card number, expiry and security code.") },
        new() { Id = "nm-社保", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*社保*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("社保/医保材料", "Social security or health insurance records") },
        new() { Id = "nm-resume", Category = L10n.T("身份证件", "Identity documents"), NamePattern = "*简历*", BaseLevel = PrivacyLevel.Low, Advice = L10n.T("简历含手机号/住址，对外发送前可脱敏", "A résumé may include contact details. Redact before sharing.") },

        new() { Id = "nm-工资", Category = L10n.T("财务资料", "Financial records"), NamePattern = "*工资*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("工资/薪资材料", "Payroll records") },
        new() { Id = "nm-salary", Category = L10n.T("财务资料", "Financial records"), NamePattern = "*salary*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("薪资材料（英文命名）", "Payroll records") },
        new() { Id = "nm-对账", Category = L10n.T("财务资料", "Financial records"), NamePattern = "*对账单*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("银行对账单", "Bank statement") },
        new() { Id = "nm-statement", Category = L10n.T("财务资料", "Financial records"), NamePattern = "*bank*statement*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("银行流水（英文命名）", "Bank statement") },
        new() { Id = "nm-税", Category = L10n.T("财务资料", "Financial records"), NamePattern = "*报税*", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("税务申报材料", "Tax filing") },

        new() { Id = "chrome-login", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), PathContains = "\\user data\\default\\login data", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Chrome 登录数据（含保存的口令，加密但同机可解）", "Chrome sign-in data. Treat saved passwords as sensitive.") },
        new() { Id = "chrome-cookies", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), PathContains = "\\user data\\default\\cookies", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("浏览器 Cookie 库：可能含会话令牌", "Browser cookies may contain session tokens.") },
        new() { Id = "firefox-logins", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "logins.json", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Firefox 登录数据", "Firefox sign-in data") },
        new() { Id = "firefox-key", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "key4.db", BaseLevel = PrivacyLevel.High, Advice = L10n.T("Firefox 私钥数据库", "Firefox private key database") },
        new() { Id = "wallet-dat", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "wallet.dat", BaseLevel = PrivacyLevel.High, Advice = L10n.T("加密货币钱包文件：备份即秘密，务必加密", "Wallet file. Encrypt backups.") },
        new() { Id = "wallet-any", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "*.wallet", BaseLevel = PrivacyLevel.High, Advice = L10n.T("钱包文件", "Wallet file") },
        new() { Id = "wallet-json", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "*wallet*.json", BaseLevel = PrivacyLevel.High, Advice = L10n.T("钱包 JSON（MetaMask 导出等）：含私钥/助记词", "Wallet export may contain keys or a recovery phrase.") },
        new() { Id = "keystore-dir", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), PathContains = "\\keystore\\", BaseLevel = PrivacyLevel.High, Advice = L10n.T("以太坊 keystore 目录", "Ethereum keystore") },
        new() { Id = "mnemonic", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "*mnemonic*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("助记词文件：等于资产本身", "Recovery phrase. Keep it private.") },
        new() { Id = "seed-phrase", Category = L10n.T("浏览器与钱包数据", "Browser and wallet data"), NamePattern = "*seed*phrase*", BaseLevel = PrivacyLevel.High, Advice = L10n.T("种子短语文件：等于资产本身", "Seed phrase. Keep it private.") },

        new() { Id = "pst", Category = L10n.T("邮件与归档", "Email and archives"), NamePattern = "*.pst", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Outlook 数据文件：含全部邮件与附件", "Outlook data file containing mail and attachments") },
        new() { Id = "ost", Category = L10n.T("邮件与归档", "Email and archives"), NamePattern = "*.ost", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Outlook 缓存数据文件", "Outlook cache") },
        new() { Id = "mbox", Category = L10n.T("邮件与归档", "Email and archives"), NamePattern = "*.mbox", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("邮件归档", "Mail archive") },
        new() { Id = "vback", Category = L10n.T("邮件与归档", "Email and archives"), NamePattern = "*.vbak", BaseLevel = PrivacyLevel.Medium, Advice = L10n.T("Access 备份数据库", "Access database backup") },
    };
}
