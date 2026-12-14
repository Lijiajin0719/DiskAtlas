using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Rules;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.Core;

/// <summary>Plain data consumed by <see cref="BatchRenamer.Plan"/>; no disk access.</summary>
public sealed class RenameTemplate
{
    /// <summary>
    /// Pattern placeholders: {name} stem, {ext} extension, {n} counter, {date} yyyyMMdd, {time} HHmm, {size} friendly size.
    /// </summary>
    public string Pattern { get; set; } = "{name}";

    /// <summary>Apply the regex replace to the stem before the pattern.</summary>
    public bool UseRegex { get; set; }

    public string RegexFind { get; set; } = string.Empty;

    public string RegexReplace { get; set; } = string.Empty;

    /// <summary>Case-sensitive regex match; defaults to ignore case.</summary>
    public bool RegexCaseSensitive { get; set; }

    public int StartNumber { get; set; } = 1;

    public int NumberStep { get; set; } = 1;

    /// <summary>Zero-pad width for {n} (3 gives 001).</summary>
    public int NumberPadding { get; set; } = 3;

    /// <summary>Append the original extension when the pattern contains no {ext}.</summary>
    public bool KeepExtension { get; set; } = true;
}

/// <summary>One preview row (old name to new name) with a validity verdict.</summary>
public sealed class RenamePlanItem
{
    public SearchHit Hit { get; set; } = new();

    public string OldPath { get; set; } = string.Empty;

    public string Directory { get; set; } = string.Empty;

    public string NewName { get; set; } = string.Empty;

    public string NewPath => string.IsNullOrEmpty(Directory) ? NewName : Directory + "\\" + NewName;

    public bool Unchanged { get; set; }

    /// <summary>True when this row must not be executed; see <see cref="Reason"/>.</summary>
    public bool Blocked { get; set; }

    /// <summary>Block reason shown to the user; rows are never skipped silently.</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Batch rename: template/regex to preview to execution; every rename is recorded as an undoable transaction.
/// <see cref="Plan"/> is pure except for target-existence probes; <see cref="Execute"/> continues on failure.
/// </summary>
public static class BatchRenamer
{
    public const string TransactionKindRename = "rename";
    public const int MaxItems = 5000;

    private static readonly char[] InvalidNameChars =
    {
        '<', '>', ':', '"', '|', '?', '*', '\\', '/',
    };

    /// <summary>Builds the preview plan in input order, so {n} numbering follows the visible order.</summary>
    public static List<RenamePlanItem> Plan(
        IReadOnlyList<SearchHit> hits,
        RenameTemplate template,
        RuleEngine? rules = null)
    {
        var plan = new List<RenamePlanItem>();
        if (hits is null || hits.Count == 0 || template is null)
        {
            return plan;
        }

        string? patternError = ValidateTemplate(template);
        List<SearchHit> targets = hits.Count > MaxItems ? hits.Take(MaxItems).ToList() : new List<SearchHit>(hits);

        // Pass 1: compute names and count duplicates; every collision is blocked, no auto-suffix surprises.
        var newNameCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stems = new List<string>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            stems.Add(BuildStem(targets[i], template, i, out _));
        }

        for (int i = 0; i < targets.Count; i++)
        {
            string newName = BuildName(targets[i], template, stems[i], i);
            string directory = DirectoryOf(targets[i].Path);
            string key = directory.Length == 0 ? newName : directory + "\\" + newName;
            newNameCount.TryGetValue(key, out int count);
            newNameCount[key] = count + 1;

            plan.Add(new RenamePlanItem
            {
                Hit = targets[i],
                OldPath = targets[i].Path,
                Directory = directory,
                NewName = newName,
                Unchanged = string.Equals(targets[i].Path, key, StringComparison.OrdinalIgnoreCase),
            });
        }

        // Pass 2: validate characters, conflicts and protection.
        foreach (var item in plan)
        {
            if (patternError is not null)
            {
                item.Blocked = true;
                item.Reason = patternError;
                continue;
            }

            if (item.Unchanged)
            {
                continue;
            }

            string problem = ValidateName(item.NewName);
            if (problem.Length > 0)
            {
                item.Blocked = true;
                item.Reason = problem;
                continue;
            }

            try
            {
                if (File.Exists(item.NewPath) || Directory.Exists(item.NewPath))
                {
                    item.Blocked = true;
                    item.Reason = L10n.T("目标名字在当前目录已被占用", "The name is already in use in this folder.");
                    continue;
                }
            }
            catch
            {
                // Probe failed: leave the outcome to the execution stage.
            }

            if (newNameCount.GetValueOrDefault(item.NewPath, 0) > 1)
            {
                item.Blocked = true;
                item.Reason = L10n.T("本次改名里有多个对象落到同一个名字（重名），请调整模板或序号",
                    "Multiple items would have the same name. Adjust the template or numbering.");
                continue;
            }

            if (rules is not null && rules.IsProtected(item.NewPath))
            {
                item.Blocked = true;
                item.Reason = L10n.T("目标落在系统保护路径内，已拒绝", "The destination is protected by Windows.");
            }
        }

        return plan;
    }

    /// <summary>Rows that are neither blocked nor unchanged.</summary>
    public static List<RenamePlanItem> Actionable(IEnumerable<RenamePlanItem> plan) =>
        plan.Where(item => !item.Blocked && !item.Unchanged).ToList();

    /// <summary>
    /// Renames item by item, continuing on failure; the transaction stores the reverse mapping for undo.
    /// The index needs no manual update: USN sync reflects new names on its next pass.
    /// </summary>
    public static BatchResult Execute(
        IReadOnlyList<RenamePlanItem> items,
        IProgress<(int Done, int Total)>? progress = null,
        System.Threading.CancellationToken ct = default)
    {
        var result = new BatchResult();
        if (items is null || items.Count == 0)
        {
            result.Rejected = true;
            result.RejectReason = L10n.T("没有可执行的改名项", "No eligible items to rename.");
            return result;
        }

        var done = new List<OperationItem>();
        int executed = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (ct.IsCancellationRequested)
            {
                result.Cancelled = true;
                break;
            }

            if (item.Blocked || item.Unchanged)
            {
                result.Failed.Add((item.OldPath, item.Blocked ? item.Reason : L10n.T("名字未变化", "Name unchanged.")));
                progress?.Report((i + 1, items.Count));
                continue;
            }

            try
            {
                if (item.Hit.Node.IsDirectory)
                {
                    Directory.Move(item.OldPath, item.NewPath);
                }
                else
                {
                    File.Move(item.OldPath, item.NewPath, overwrite: false);
                }

                done.Add(new OperationItem { From = item.OldPath, To = item.NewPath });
                executed++;
            }
            catch (UnauthorizedAccessException)
            {
                result.Failed.Add((item.OldPath, L10n.T("权限不足或文件被占用", "Access denied or the file is in use.")));
            }
            catch (IOException ex)
            {
                result.Failed.Add((item.OldPath, L10n.T("重命名失败：", "Rename failed: ") + ex.Message));
            }
            catch (Exception ex)
            {
                result.Failed.Add((item.OldPath, ex.Message));
            }

            progress?.Report((i + 1, items.Count));
        }

        // Same convention as move (From=old, To=new), so undo reuses the reverse-move branch.
        if (done.Count > 0)
        {
            var transaction = OperationTransactionStore.Begin(TransactionKindRename, done);
            OperationTransactionStore.Complete(
                transaction.Id, result.Cancelled ? "cancelled" : "completed");
            result.TransactionId = transaction.Id;
        }

        result.Executed = executed;
        return result;
    }

    /// <summary>Returns the pattern error, or null when the template is valid.</summary>
    public static string? ValidateTemplate(RenameTemplate template)
    {
        if (string.IsNullOrWhiteSpace(template.Pattern))
        {
            return L10n.T("命名模板为空：至少要有 {name} 或 {n}", "Enter a template containing {name} or {n}.");
        }

        if (template.Pattern.Any(c => Array.IndexOf(InvalidNameChars, c) >= 0 && c != ':'))
        {
            // Colons pass this check but are rejected just below.
            return L10n.T("命名模板含有非法字符（<>:\"|?* 与路径分隔符都不能出现在文件名里）",
                "The template contains invalid characters. File names cannot contain <>:\"|?* or path separators.");
        }

        if (template.Pattern.Contains(':'))
        {
            return L10n.T("命名模板含有非法字符（<>:\"|?* 与路径分隔符都不能出现在文件名里）",
                "The template contains invalid characters. File names cannot contain <>:\"|?* or path separators.");
        }

        if (template.UseRegex)
        {
            if (string.IsNullOrEmpty(template.RegexFind))
            {
                return L10n.T("启用了正则替换，但查找内容为空", "Enter a search pattern for regex replacement.");
            }

            try
            {
                _ = new System.Text.RegularExpressions.Regex(template.RegexFind,
                    template.RegexCaseSensitive
                        ? System.Text.RegularExpressions.RegexOptions.None
                        : System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch (Exception ex)
            {
                return L10n.T("正则无效：", "Invalid regular expression: ") + ex.Message;
            }
        }

        if (template.NumberPadding is < 0 or > 9)
        {
            return L10n.T("序号补零位数只能在 0~9 之间", "Number padding must be between 0 and 9 digits.");
        }

        if (template.NumberStep == 0)
        {
            return L10n.T("序号步长不能为 0", "The numbering step cannot be zero.");
        }

        return null;
    }

    private static string BuildStem(SearchHit hit, RenameTemplate template, int index, out string extension)
    {
        string fileName = hit.Name.Length > 0 ? hit.Name : System.IO.Path.GetFileName(hit.Path);
        extension = ExtensionOf(fileName);
        string stem = extension.Length > 0 ? fileName[..^(extension.Length + 1)] : fileName;

        if (template.UseRegex && template.RegexFind.Length > 0)
        {
            try
            {
                var options = template.RegexCaseSensitive
                    ? System.Text.RegularExpressions.RegexOptions.None
                    : System.Text.RegularExpressions.RegexOptions.IgnoreCase;
                stem = System.Text.RegularExpressions.Regex.Replace(stem, template.RegexFind,
                    template.RegexReplace ?? string.Empty, options);
            }
            catch
            {
                // Runtime regex failure: keep the original stem; conflict checks still report it.
            }
        }

        return stem;
    }

    private static string BuildName(SearchHit hit, RenameTemplate template, string stem, int index)
    {
        string fileName = hit.Name.Length > 0 ? hit.Name : System.IO.Path.GetFileName(hit.Path);
        string extension = ExtensionOf(fileName);
        DateTime modified = hit.Node.Modified == 0 ? DateTime.Now : DateTime.FromFileTimeUtc(hit.Node.Modified).ToLocalTime();

        string number = template.NumberPadding > 0
            ? (template.StartNumber + index * template.NumberStep).ToString(new string('0', template.NumberPadding))
            : (template.StartNumber + index * template.NumberStep).ToString();

        string body = template.Pattern
            .Replace("{name}", stem, StringComparison.OrdinalIgnoreCase)
            .Replace("{n}", number, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", modified.ToString("yyyyMMdd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", modified.ToString("HHmm"), StringComparison.OrdinalIgnoreCase)
            .Replace("{size}", hit.Node.Size > 0 ? DiskAtlas.Core.Insights.InsightFormat.Bytes(hit.Node.Size) : string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{ext}", extension, StringComparison.OrdinalIgnoreCase);

        // With KeepExtension, append the original extension unless the pattern has {ext}.
        if (template.KeepExtension && !template.Pattern.Contains("{ext}", StringComparison.OrdinalIgnoreCase))
        {
            body = body + (extension.Length > 0 ? "." + extension : string.Empty);
        }

        return body.Trim();
    }

    private static string ExtensionOf(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        return dot > 0 && dot < fileName.Length - 1 ? fileName[(dot + 1)..] : string.Empty;
    }

    private static string DirectoryOf(string path)
    {
        int slash = path.LastIndexOf('\\');
        return slash > 0 ? path[..slash] : string.Empty;
    }

    private static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return L10n.T("新名字为空", "The new name is empty.");
        }

        if (name.IndexOfAny(InvalidNameChars) >= 0)
        {
            return L10n.T("新名字含非法字符（<>:\"|?* 与 \\ /）", "The new name cannot contain <>:\"|?* or path separators.");
        }

        if (name.EndsWith(".") || name.EndsWith(" "))
        {
            return L10n.T("新名字不能以点或空格结尾", "The new name cannot end in a period or space.");
        }

        if (name.Length > 200)
        {
            return L10n.IsEnglish ? $"The new name is too long ({name.Length} characters, limit 200)." : $"新名字过长（{name.Length} 字符，上限 200）";
        }

        // Windows reserved device names (case-insensitive, extension ignored).
        string head = name.Split('.')[0].ToUpperInvariant();
        if (head is "CON" or "PRN" or "AUX" or "NUL" ||
            (head.Length == 4 && head.StartsWith("COM") && char.IsDigit(head[3])) ||
            (head.Length == 4 && head.StartsWith("LPT") && char.IsDigit(head[3])))
        {
            return L10n.T("新名字是 Windows 保留名（CON/PRN/AUX/NUL/COM1…/LPT1…）",
                "This name is reserved by Windows (CON, PRN, AUX, NUL, COM1, LPT1, etc.).");
        }

        return string.Empty;
    }
}
