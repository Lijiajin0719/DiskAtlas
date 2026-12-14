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
        ("\\desktop\\", "桌面"),
        ("\\downloads\\", "下载目录"),
        ("\\download\\", "下载目录"),
        ("\\onedrive\\", "OneDrive 同步盘"),
        ("\\dropbox\\", "Dropbox 同步盘"),
        ("\\google drive\\", "Google Drive 同步盘"),
        ("\\googledrive\\", "Google Drive 同步盘"),
        ("\\iclouddrive\\", "iCloud 同步盘"),
        ("\\坚果云\\", "坚果云同步盘"),
        ("\\wps云\\", "WPS 云文档"),
        ("\\百度网盘\\", "百度网盘同步盘"),
        ("\\baidunetdisk\\", "百度网盘同步盘"),
        ("\\skydrive\\", "OneDrive 同步盘"),
        ("\\sync\\", "同步目录"),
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
        PrivacyLevel.High => "高危",
        PrivacyLevel.Medium => "中危",
        _ => "低危",
    };

    /// <summary>Built-in patterns; the Advice string is the UI copy.</summary>
    public static List<PrivacyPattern> DefaultPatterns() => new()
    {
        new() { Id = "ssh-rsa", Category = "密钥与证书", NamePattern = "id_rsa", BaseLevel = PrivacyLevel.High, Advice = "SSH 私钥：确认只有本人可读，不要放在桌面/下载/同步盘" },
        new() { Id = "ssh-ed25519", Category = "密钥与证书", NamePattern = "id_ed25519", BaseLevel = PrivacyLevel.High, Advice = "SSH 私钥：同上" },
        new() { Id = "ssh-ecdsa", Category = "密钥与证书", NamePattern = "id_ecdsa", BaseLevel = PrivacyLevel.High, Advice = "SSH 私钥：同上" },
        new() { Id = "ssh-dsa", Category = "密钥与证书", NamePattern = "id_dsa", BaseLevel = PrivacyLevel.High, Advice = "SSH 私钥（算法已过时）：建议换 ed25519 并轮换" },
        new() { Id = "ppk", Category = "密钥与证书", NamePattern = "*.ppk", BaseLevel = PrivacyLevel.High, Advice = "PuTTY 私钥" },
        new() { Id = "pem", Category = "密钥与证书", NamePattern = "*.pem", BaseLevel = PrivacyLevel.Medium, Advice = "PEM 可能是证书也可能是私钥：打开确认首行是否 PRIVATE KEY" },
        new() { Id = "key", Category = "密钥与证书", NamePattern = "*.key", BaseLevel = PrivacyLevel.Medium, Advice = "私钥 / TLS 密钥文件" },
        new() { Id = "pfx", Category = "密钥与证书", NamePattern = "*.pfx", BaseLevel = PrivacyLevel.High, Advice = "PKCS#12 含私钥：确认已设口令保护" },
        new() { Id = "p12", Category = "密钥与证书", NamePattern = "*.p12", BaseLevel = PrivacyLevel.High, Advice = "PKCS#12 含私钥：确认已设口令保护" },
        new() { Id = "jks", Category = "密钥与证书", NamePattern = "*.jks", BaseLevel = PrivacyLevel.Medium, Advice = "Java KeyStore：确认口令强度" },
        new() { Id = "keystore", Category = "密钥与证书", NamePattern = "*.keystore", BaseLevel = PrivacyLevel.Medium, Advice = "Android KeyStore 文件" },
        new() { Id = "asc", Category = "密钥与证书", NamePattern = "*.asc", BaseLevel = PrivacyLevel.Low, Advice = "ASCII 文本化密钥：多为公钥，确认后再处理" },
        new() { Id = "gnupg", Category = "密钥与证书", PathContains = "\\.gnupg\\", BaseLevel = PrivacyLevel.High, Advice = "GnuPG 密钥环目录：整体属于秘密，勿复制到同步盘" },
        new() { Id = "ssh-dir", Category = "密钥与证书", PathContains = "\\.ssh\\", BaseLevel = PrivacyLevel.Medium, Advice = "SSH 配置目录：里面通常同时有私钥与 known_hosts" },

        new() { Id = "kdbx", Category = "密码管理器", NamePattern = "*.kdbx", BaseLevel = PrivacyLevel.High, Advice = "KeePass 密码库：确认主口令强度，避免放同步盘" },
        new() { Id = "kdb", Category = "密码管理器", NamePattern = "*.kdb", BaseLevel = PrivacyLevel.High, Advice = "旧版 KeePass 密码库" },
        new() { Id = "keychain", Category = "密码管理器", NamePattern = "*.keychain", BaseLevel = PrivacyLevel.High, Advice = "钥匙串数据库" },
        new() { Id = "keychain-db", Category = "密码管理器", NamePattern = "*.keychain-db", BaseLevel = PrivacyLevel.High, Advice = "钥匙串数据库（新版格式）" },

        new() { Id = "credentials", Category = "凭证文件", NamePattern = "credentials", BaseLevel = PrivacyLevel.High, Advice = "明文凭证文件" },
        new() { Id = "credentials-xml", Category = "凭证文件", NamePattern = "credentials.xml", BaseLevel = PrivacyLevel.High, Advice = "程序保存的凭证文件" },
        new() { Id = "netrc", Category = "凭证文件", NamePattern = ".netrc", BaseLevel = PrivacyLevel.High, Advice = "FTP / curl 明文凭证" },
        new() { Id = "netrc-win", Category = "凭证文件", NamePattern = "_netrc", BaseLevel = PrivacyLevel.High, Advice = "Windows 上常见的 .netrc 变体" },
        new() { Id = "git-credentials", Category = "凭证文件", NamePattern = ".git-credentials", BaseLevel = PrivacyLevel.High, Advice = "Git 明文令牌：建议改用凭据管理器并轮换" },
        new() { Id = "npmrc", Category = "凭证文件", NamePattern = ".npmrc", BaseLevel = PrivacyLevel.Medium, Advice = "npmrc 常带 _authToken" },
        new() { Id = "pypirc", Category = "凭证文件", NamePattern = ".pypirc", BaseLevel = PrivacyLevel.Medium, Advice = "PyPI 上传凭证" },
        new() { Id = "htpasswd", Category = "凭证文件", NamePattern = "*.htpasswd", BaseLevel = PrivacyLevel.Medium, Advice = "Basic 认证口令文件" },
        new() { Id = "htpasswd2", Category = "凭证文件", NamePattern = "htpasswd", BaseLevel = PrivacyLevel.Medium, Advice = "Basic 认证口令文件" },
        new() { Id = "env", Category = "凭证文件", NamePattern = ".env", BaseLevel = PrivacyLevel.High, Advice = "项目环境变量常含数据库/API 口令：确认已被 .gitignore 排除" },
        new() { Id = "env-local", Category = "凭证文件", NamePattern = ".env.local", BaseLevel = PrivacyLevel.High, Advice = "本地环境变量（常含真实口令）" },
        new() { Id = "env-prod", Category = "凭证文件", NamePattern = ".env.production", BaseLevel = PrivacyLevel.High, Advice = "生产环境变量" },
        new() { Id = "env-any", Category = "凭证文件", NamePattern = "*.env", BaseLevel = PrivacyLevel.Medium, Advice = "环境变量文件：确认不含真实口令" },
        new() { Id = "aws-credentials", Category = "凭证文件", PathContains = "\\.aws\\credentials", BaseLevel = PrivacyLevel.High, Advice = "AWS AccessKey：建议改用短期凭证并轮换" },
        new() { Id = "aws-dir", Category = "凭证文件", PathContains = "\\.aws\\", BaseLevel = PrivacyLevel.Medium, Advice = "AWS CLI 配置目录" },
        new() { Id = "azure-dir", Category = "凭证文件", PathContains = "\\.azure\\", BaseLevel = PrivacyLevel.Medium, Advice = "Azure CLI 凭据目录" },
        new() { Id = "gcloud-dir", Category = "凭证文件", PathContains = "\\.config\\gcloud\\", BaseLevel = PrivacyLevel.High, Advice = "gcloud 账号凭据（含 access token）" },
        new() { Id = "kubeconfig", Category = "凭证文件", PathContains = "\\.kube\\config", BaseLevel = PrivacyLevel.High, Advice = "kubeconfig 常内嵌集群证书与令牌" },
        new() { Id = "tfstate", Category = "凭证文件", NamePattern = "*.tfstate", BaseLevel = PrivacyLevel.High, Advice = "Terraform state 明文保存变量：确认没有 secret 落入" },
        new() { Id = "tfvars", Category = "凭证文件", NamePattern = "*.tfvars", BaseLevel = PrivacyLevel.Medium, Advice = "tfvars 常被写入口令变量" },
        new() { Id = "secrets-any", Category = "凭证文件", NamePattern = "secrets.*", BaseLevel = PrivacyLevel.High, Advice = "文件名即 secrets：确认内容并移出同步目录" },
        new() { Id = "secret-yaml", Category = "凭证文件", NamePattern = "secret*.yaml", BaseLevel = PrivacyLevel.Medium, Advice = "K8s / 配置清单里的 Secret 定义" },
        new() { Id = "service-account", Category = "凭证文件", NamePattern = "service-account*.json", BaseLevel = PrivacyLevel.High, Advice = "服务账号 JSON 密钥：确认是否泄露并轮换" },
        new() { Id = "gh-hosts", Category = "凭证文件", PathContains = "\\gh\\hosts.yml", BaseLevel = PrivacyLevel.High, Advice = "GitHub CLI 令牌" },

        new() { Id = "nm-password", Category = "口令相关命名", NamePattern = "*password*", BaseLevel = PrivacyLevel.Medium, Advice = "文件名含 password：确认是否明文记录口令（password_manager.exe 这类程序可忽略）" },
        new() { Id = "nm-passwd", Category = "口令相关命名", NamePattern = "*passwd*", BaseLevel = PrivacyLevel.Medium, Advice = "文件名含 passwd" },
        new() { Id = "nm-pwd", Category = "口令相关命名", NamePattern = "*pwd*", BaseLevel = PrivacyLevel.Low, Advice = "文件名含 pwd：多为脚本或临时文件" },
        new() { Id = "nm-secret", Category = "口令相关命名", NamePattern = "*secret*", BaseLevel = PrivacyLevel.Medium, Advice = "文件名含 secret" },
        new() { Id = "nm-token", Category = "口令相关命名", NamePattern = "*token*", BaseLevel = PrivacyLevel.Medium, Advice = "文件名含 token" },
        new() { Id = "nm-apikey", Category = "口令相关命名", NamePattern = "*api*key*", BaseLevel = PrivacyLevel.Medium, Advice = "文件名含 api key" },
        new() { Id = "nm-密码", Category = "口令相关命名", NamePattern = "*密码*", BaseLevel = PrivacyLevel.High, Advice = "中文文件名直接写「密码」：多为账号表，建议改放密码管理器" },
        new() { Id = "nm-口令", Category = "口令相关命名", NamePattern = "*口令*", BaseLevel = PrivacyLevel.High, Advice = "中文文件名含「口令」" },
        new() { Id = "nm-账号", Category = "口令相关命名", NamePattern = "*账号*密码*", BaseLevel = PrivacyLevel.High, Advice = "「账号+密码」同名的表格文件：最高优先处理" },

        new() { Id = "nm-身份证", Category = "身份证件", NamePattern = "*身份证*", BaseLevel = PrivacyLevel.High, Advice = "身份证扫描件：建议加密保存，不要放同步盘" },
        new() { Id = "nm-户口本", Category = "身份证件", NamePattern = "*户口本*", BaseLevel = PrivacyLevel.High, Advice = "户口本扫描件" },
        new() { Id = "nm-护照", Category = "身份证件", NamePattern = "*护照*", BaseLevel = PrivacyLevel.High, Advice = "护照扫描件" },
        new() { Id = "nm-passport", Category = "身份证件", NamePattern = "*passport*", BaseLevel = PrivacyLevel.High, Advice = "护照扫描件（英文命名）" },
        new() { Id = "nm-驾照", Category = "身份证件", NamePattern = "*驾照*", BaseLevel = PrivacyLevel.Medium, Advice = "驾驶证扫描件" },
        new() { Id = "nm-license", Category = "身份证件", NamePattern = "*driving*license*", BaseLevel = PrivacyLevel.Medium, Advice = "驾驶证扫描件（英文命名）" },
        new() { Id = "nm-银行卡", Category = "身份证件", NamePattern = "*银行卡*", BaseLevel = PrivacyLevel.High, Advice = "银行卡照片：卡号+有效期+CVV 齐全时风险很高" },
        new() { Id = "nm-社保", Category = "身份证件", NamePattern = "*社保*", BaseLevel = PrivacyLevel.Medium, Advice = "社保/医保材料" },
        new() { Id = "nm-resume", Category = "身份证件", NamePattern = "*简历*", BaseLevel = PrivacyLevel.Low, Advice = "简历含手机号/住址，对外发送前可脱敏" },

        new() { Id = "nm-工资", Category = "财务资料", NamePattern = "*工资*", BaseLevel = PrivacyLevel.Medium, Advice = "工资/薪资材料" },
        new() { Id = "nm-salary", Category = "财务资料", NamePattern = "*salary*", BaseLevel = PrivacyLevel.Medium, Advice = "薪资材料（英文命名）" },
        new() { Id = "nm-对账", Category = "财务资料", NamePattern = "*对账单*", BaseLevel = PrivacyLevel.Medium, Advice = "银行对账单" },
        new() { Id = "nm-statement", Category = "财务资料", NamePattern = "*bank*statement*", BaseLevel = PrivacyLevel.Medium, Advice = "银行流水（英文命名）" },
        new() { Id = "nm-税", Category = "财务资料", NamePattern = "*报税*", BaseLevel = PrivacyLevel.Medium, Advice = "税务申报材料" },

        new() { Id = "chrome-login", Category = "浏览器与钱包数据", PathContains = "\\user data\\default\\login data", BaseLevel = PrivacyLevel.High, Advice = "Chrome 登录数据（含保存的口令，加密但同机可解）" },
        new() { Id = "chrome-cookies", Category = "浏览器与钱包数据", PathContains = "\\user data\\default\\cookies", BaseLevel = PrivacyLevel.Medium, Advice = "浏览器 Cookie 库：可能含会话令牌" },
        new() { Id = "firefox-logins", Category = "浏览器与钱包数据", NamePattern = "logins.json", BaseLevel = PrivacyLevel.High, Advice = "Firefox 登录数据" },
        new() { Id = "firefox-key", Category = "浏览器与钱包数据", NamePattern = "key4.db", BaseLevel = PrivacyLevel.High, Advice = "Firefox 私钥数据库" },
        new() { Id = "wallet-dat", Category = "浏览器与钱包数据", NamePattern = "wallet.dat", BaseLevel = PrivacyLevel.High, Advice = "加密货币钱包文件：备份即秘密，务必加密" },
        new() { Id = "wallet-any", Category = "浏览器与钱包数据", NamePattern = "*.wallet", BaseLevel = PrivacyLevel.High, Advice = "钱包文件" },
        new() { Id = "wallet-json", Category = "浏览器与钱包数据", NamePattern = "*wallet*.json", BaseLevel = PrivacyLevel.High, Advice = "钱包 JSON（MetaMask 导出等）：含私钥/助记词" },
        new() { Id = "keystore-dir", Category = "浏览器与钱包数据", PathContains = "\\keystore\\", BaseLevel = PrivacyLevel.High, Advice = "以太坊 keystore 目录" },
        new() { Id = "mnemonic", Category = "浏览器与钱包数据", NamePattern = "*mnemonic*", BaseLevel = PrivacyLevel.High, Advice = "助记词文件：等于资产本身" },
        new() { Id = "seed-phrase", Category = "浏览器与钱包数据", NamePattern = "*seed*phrase*", BaseLevel = PrivacyLevel.High, Advice = "种子短语文件：等于资产本身" },

        new() { Id = "pst", Category = "邮件与归档", NamePattern = "*.pst", BaseLevel = PrivacyLevel.Medium, Advice = "Outlook 数据文件：含全部邮件与附件" },
        new() { Id = "ost", Category = "邮件与归档", NamePattern = "*.ost", BaseLevel = PrivacyLevel.Medium, Advice = "Outlook 缓存数据文件" },
        new() { Id = "mbox", Category = "邮件与归档", NamePattern = "*.mbox", BaseLevel = PrivacyLevel.Medium, Advice = "邮件归档" },
        new() { Id = "vback", Category = "邮件与归档", NamePattern = "*.vbak", BaseLevel = PrivacyLevel.Medium, Advice = "Access 备份数据库" },
    };
}
