using System.Text.RegularExpressions;
using DiskAtlas.Core.Stats;

namespace DiskAtlas.Core.Search;

internal static class QueryComposer
{
    private static readonly Regex Filter = new(
        @"(?<time>今天|今日|昨天|昨日|这一周|本周|这周|本月|这个月|今年|(?:最近|近|过去)\s*(?:一周|一个月|\d{1,4}\s*天))\s*(?<event>新建|创建|修改|更新|改动|下载)?(?:过|了)?(?:的)?" +
        @"|(?<op>不小于|不少于|至少|不大于|不超过|至多|最多|大于|超过|小于|不到|>=|<=|>|<)\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>[kmgt]i?b|[kmgt]|b)(?:的)?" +
        @"|(?<![a-z0-9_.])(?<ext>pdf|xlsx?|docx?|pptx?|csv|txt|md|log|zip|rar|7z|png|jpe?g|gif|webp|mp4|mov|mp3|py|json)(?![a-z0-9_.])" +
        @"|(?<kind>压缩文件|压缩包|图片|图像|照片|截图|视频|影片|录屏|音频|音乐|录音|文档|表格|演示文稿|代码|源码|文件夹|目录)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(75));

    private static readonly Regex Operation = new(
        """(?:^|[\s|"!])(?:del|move)\s*[:：]|^(?:请|帮我|请帮我)?(?:删除|移动|移除|清空)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(75));

    internal static bool TryGenerate(string text, string recipe, out string expression, out string feedback)
    {
        expression = "";
        text = text.Trim();
        recipe = recipe.Trim();
        feedback = L10n.T("输入文件名或条件，也可以先选一个模板。", "Enter a name or filter, or choose a template.");
        if (text.Length + recipe.Length == 0) return false;
        if (text.Length + recipe.Length > 1024 || text.Any(char.IsControl) || recipe.Any(char.IsControl))
        {
            feedback = L10n.T("请使用一行，查询总长不超过 1,024 个字符。", "Use one line with no more than 1,024 characters.");
            return false;
        }
        if (text.Count(c => c == '"') % 2 != 0 || recipe.Count(c => c == '"') % 2 != 0)
        {
            feedback = L10n.T("请补全双引号。", "Close the double quotation marks.");
            return false;
        }

        try
        {
            if (Operation.IsMatch(text) || Operation.IsMatch(recipe))
            {
                feedback = L10n.T("这里只能生成检索条件，不支持删除或移动指令。", "Only search queries are allowed. Delete and move commands are not supported.");
                return false;
            }
            string value = Prepare(text, recipe.Length == 0);
            var fields = QueryParser.Tokenize(value).Select(Field).ToHashSet(StringComparer.Ordinal);
            if (value.Contains("type:folder", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("type:dir", StringComparison.OrdinalIgnoreCase))
            {
                fields.Add("ext");
                fields.Add("size");
            }
            var defaults = QueryParser.Tokenize(recipe).Where(t => !fields.Contains(Field(t)));
            string output = string.Join(" ", defaults.Append(value)).Trim();
            var parsed = QueryParser.Parse(output);
            if (parsed.HasOperation || Operation.IsMatch(output))
            {
                feedback = L10n.T("这里只能生成检索条件，不支持删除或移动指令。", "Only search queries are allowed. Delete and move commands are not supported.");
                return false;
            }
            if (parsed.Errors.Count != 0)
            {
                feedback = parsed.Errors[0];
                return false;
            }
            if (parsed.IsEmpty) return false;
            expression = output;
            feedback = L10n.T("复制指令，或直接应用到文件检索。", "Copy the query or run it in File search.");
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException or OverflowException)
        {
            feedback = L10n.T("暂时无法理解，请简化条件或直接输入查询语法。", "Try simpler conditions or enter the query syntax directly.");
            return false;
        }
    }

    private static string Field(string token)
    {
        int colon = token.IndexOf(':');
        if (colon < 0) return "";
        return token[..colon].ToLowerInvariant() switch
        {
            "dm" or "dc" => "date",
            "kind" => "ext",
            var other => other
        };
    }

    private static string Prepare(string text, bool standalone)
    {
        if (text.Length == 0) return "";
        string path = text.Trim('"');
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' &&
            !path.Contains('"') && !path.AsSpan(2).Contains(':'))
            return "path:\"" + path.Replace('/', '\\') + "\"";
        if (text.IndexOfAny([':', '*', '?', '|', '!', '~']) >= 0) return text;
        text = Regex.Replace(text, @"^(?:请)?(?:(?:帮我|给我)(?:查找|搜索|找一下|搜一下|找|搜)|查找|搜索|找一下|搜一下)\s*", "");
        bool nameOnly = Regex.IsMatch(text, @"^(?:文件名|名字|名称)(?:包含|包括|含有|带有|为)");
        if (nameOnly)
            text = Regex.Replace(text, @"^(?:文件名|名字|名称)(?:包含|包括|含有|带有|为)\s*", "");
        if (text.Length == 0) return "";
        if (nameOnly || text.Contains('"') || Regex.IsMatch(text, @"\.[A-Za-z0-9]{1,12}$"))
            return standalone ? "type:file " + text : text;

        var parts = new List<string>();
        var extensions = new List<string>();
        string rest = Filter.Replace(text, match =>
        {
            string key = match.Groups["time"].Value;
            if (key.Length != 0)
            {
                string field = match.Groups["event"].Value is "新建" or "创建" or "下载" ? "dc" : "date";
                string value = key switch
                {
                    "今天" or "今日" => "today",
                    "昨天" or "昨日" => "yesterday",
                    "本周" or "这周" or "这一周" => "week",
                    "本月" or "这个月" => "month",
                    "今年" => "year",
                    _ when key.EndsWith("一周") => "7d",
                    _ when key.EndsWith("一个月") => "30d",
                    _ => Regex.Match(key, @"\d+").Value + "d"
                };
                parts.Add(field + ":" + value);
            }
            else if (match.Groups["op"].Success)
            {
                string op = match.Groups["op"].Value switch
                {
                    "至少" or "不小于" or "不少于" or ">=" => ">=",
                    "不超过" or "不大于" or "至多" or "最多" or "<=" => "<=",
                    "小于" or "不到" or "<" => "<",
                    _ => ">"
                };
                parts.Add("size:" + op + match.Groups["num"].Value + match.Groups["unit"].Value.ToUpperInvariant());
            }
            else if (match.Groups["ext"].Success)
                extensions.Add(match.Value.ToLowerInvariant());
            else
                parts.Add(match.Value switch
                {
                    "图片" or "图像" or "照片" or "截图" => "kind:image",
                    "视频" or "影片" or "录屏" => "kind:video",
                    "音频" or "音乐" or "录音" => "kind:audio",
                    "表格" => "kind:spreadsheet",
                    "演示文稿" => "kind:presentation",
                    "文档" => "kind:document",
                    "代码" or "源码" => "kind:code",
                    "压缩文件" or "压缩包" => "kind:archive",
                    _ => "type:folder"
                });
            return " ";
        });
        if (parts.Count == 0 && extensions.Count == 0) return standalone ? "type:file " + text : text;
        var kinds = parts.Where(f => f.StartsWith("kind:", StringComparison.Ordinal)).Distinct().ToArray();
        if (kinds.Length > 1 || (kinds.Length == 1 && extensions.Count != 0))
        {
            foreach (string field in kinds)
            {
                if (!QueryParser.TryResolveKind(field[5..], out var kind)) continue;
                if (kinds.Length > 1 || extensions.Any(e => FileClassifier.Classify("x." + e, false) != kind))
                    extensions.AddRange(FileClassifier.ForKind(FileClassifier.Label(kind)));
            }
            parts.RemoveAll(f => f.StartsWith("kind:", StringComparison.Ordinal));
        }
        if (extensions.Count > 0) parts.Add("ext:" + string.Join(",", extensions.Distinct()));
        string name = Regex.Replace(rest, @"[，。、；,\s]+", " ").Trim();
        name = Regex.Replace(name, @"^(?:(?:请|帮我|给我|搜索|查找|找一下|找出|找|所有|文件名包含|名称包含|名为|叫做|叫|的)\s*)+", "");
        name = Regex.Replace(name, @"(?:^| )(?:文件|格式|的文件|的|和|及|与|或|或者|以及)(?= |$)", "").Trim();
        if (name.Length > 0) parts.Add(name);
        return string.Join(" ", parts.Distinct(StringComparer.Ordinal));
    }
}
