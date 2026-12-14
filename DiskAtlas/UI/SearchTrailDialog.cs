using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

internal sealed record SearchClue(string Path, string Name, string Reason, long Gap);

internal static class SearchTrailDialog
{
    private const int MaximumCandidates = 2000;
    private const long Window = TimeSpan.TicksPerHour * 2;
    internal static IReadOnlyList<SearchClue> Build(SearchHit seed, IReadOnlyList<SearchHit> hits)
    {
        string? parent = Path.GetDirectoryName(seed.Path);
        if (string.IsNullOrEmpty(parent)) return Array.Empty<SearchClue>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { seed.Path };
        var scored = new List<(bool Same, SearchClue Item)>();
        foreach (SearchHit hit in hits.Take(MaximumCandidates))
        {
            if (string.IsNullOrWhiteSpace(hit.Path) || !seen.Add(hit.Path))
                continue;
            string? folder = Path.GetDirectoryName(hit.Path);
            if (folder is null) continue;
            bool same = string.Equals(parent, folder, StringComparison.OrdinalIgnoreCase);
            bool neighboring = !same && Path.GetDirectoryName(parent) is { Length: > 3 } upper &&
                string.Equals(upper, Path.GetDirectoryName(folder), StringComparison.OrdinalIgnoreCase);
            long gap = seed.Node.Modified > 0 && hit.Node.Modified > 0
                ? Math.Max(seed.Node.Modified, hit.Node.Modified) - Math.Min(seed.Node.Modified, hit.Node.Modified)
                : long.MaxValue;
            if (!same && (!neighboring || gap > Window)) continue;
            string rationale = same ? "同一目录" : "相邻目录";
            if (gap <= Window)
                rationale += gap < TimeSpan.TicksPerMinute ? " · 修改相隔不到 1 分钟"
                    : $" · 修改相隔约 {Math.Max(1, (int)(gap / TimeSpan.TicksPerMinute))} 分钟";
            scored.Add((same, new(hit.Path, hit.Name, rationale, gap)));
        }
        return scored.OrderByDescending(p => p.Same).ThenBy(p => p.Item.Gap)
            .ThenBy(p => p.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(12).Select(p => p.Item).ToArray();
    }

    private sealed class TrailForm : DeskDialog { }

    internal static void Show(IWin32Window? owner, Theme theme, SearchHit hit,
        IReadOnlyList<SearchHit> results, Action<string>? refineFolder = null)
    {
        var found = Build(hit, results);
        using var form = new TrailForm
        {
            Text = "找同一批", StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false, MinimizeBox = false, BackColor = theme.Surface,
            Font = theme.FontBody, ForeColor = theme.TextPrimary
        };
        Ui.MakeDialogResizable(form);
        Label Line(string text, Font font, Color color) => new()
        {
            Parent = form, Text = text, Font = font, ForeColor = color,
            UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft
        };
        var heading = Line(hit.Name, theme.FontSubtitle, theme.TextPrimary);
        DialogStyle.Title(heading, AppIcon.File);
        var description = Line($"在当前结果的前 {MaximumCandidates:N0} 项中，按所在目录和修改时间查找关联文件。",
            theme.FontCaption, theme.TextSecondary);
        var list = new ThemedListBox
        {
            Parent = form, IntegralHeight = false, AccessibleName = "相关文件和匹配依据",
            TabIndex = 0
        };
        DialogStyle.StyleList(list, i => (uint)i < (uint)found.Count
            ? new DialogStyle.ListRow(found[i].Name, found[i].Reason,
                found[i].Reason.StartsWith("同一目录", StringComparison.Ordinal) ? theme.Primary : theme.Success)
            : null);
        if (found.Count == 0) list.Items.Add("未找到相关文件，请扩大搜索范围。");
        else list.Items.AddRange(found.Select(x => (object)$"{x.Name}    ·    {x.Reason}").ToArray());
        const string hint = "文件位置和修改时间只是线索，不代表这些文件曾同时打开。";
        var note = Line(hint, theme.FontCaption, theme.TextSecondary);
        list.SelectedIndexChanged += (_, _) =>
        {
            note.Text = list.SelectedIndex >= 0 && list.SelectedIndex < found.Count
                ? found[list.SelectedIndex].Path : hint;
        };
        var close = new FluentButton
        {
            Parent = form, Text = "关闭", AccessibleName = "关闭相关线索",
            DialogResult = DialogResult.Cancel, TabIndex = 2
        };
        form.CancelButton = close;
        var parent = Path.GetDirectoryName(hit.Path);
        var scope = refineFolder != null && !string.IsNullOrEmpty(parent)
            ? new FluentButton
            {
                Parent = form, Text = "搜索同目录", AccessibleName = "把搜索范围改为同目录",
                Tone = FluentButton.ButtonTone.Primary, DialogResult = DialogResult.OK, TabIndex = 1
            } : null;
        DialogStyle.Layout(form, 580, d =>
        {
            int y = d.Paragraph(description, d.Heading(heading));
            list.SetBounds(d.Left, y, d.Span, d.Px(174) + d.Extra);
            note.SetBounds(d.Left, list.Bottom + d.Space, d.Span, d.Row);
            int bottom = note.Bottom + d.Px(12);
            return scope is null ? d.Buttons(bottom, true, close) : d.Buttons(bottom, true, scope, close);
        }, (owner as Control)?.DeviceDpi, new Size(690, 500));
        if (form.ShowDialog(owner) == DialogResult.OK && parent != null) refineFolder?.Invoke(parent);
    }
}
