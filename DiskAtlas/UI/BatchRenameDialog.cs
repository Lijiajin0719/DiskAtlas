using DiskAtlas.Core;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

internal sealed class BatchRenameDialog : DeskDialog
{
    private readonly AppShell _shell;
    private readonly Theme _theme;
    private readonly IReadOnlyList<SearchHit> _hits;

    private readonly ThemedTextBox _pattern = new();
    private readonly ThemedTextBox _regexFind = new();
    private readonly ThemedTextBox _regexReplace = new();
    private readonly ThemedTextBox _startNumber = new();
    private readonly ThemedCheckBox _useRegex = new();
    private readonly ThemedCheckBox _keepExtension = new();
    private readonly ThemedCheckBox _regexCase = new();
    private readonly BufferedGrid _preview = new();
    private readonly Label _summary = new();
    private readonly FluentButton _apply = new();

    private readonly List<RenamePlanItem> _plan = new();
    private readonly Dictionary<int, int> _previewToPlan = new();

    public BatchRenameDialog(AppShell shell, IReadOnlyList<SearchHit> hits)
    {
        _shell = shell;
        _hits = hits;
        _theme = shell.Theme;

        Text = (L10n.IsEnglish ? $"Batch rename ({hits.Count:N0} items)" : $"批量重命名（{hits.Count:N0} 项）");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = _theme.Surface;
        ForeColor = _theme.TextPrimary;
        Font = _theme.FontBody;
        KeyPreview = true;

        var title = new Label
        {
            Parent = this,
            Text = L10n.T("模板与正则", "Template and regex"),
            Font = _theme.FontSubtitle,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            UseMnemonic = false,
        };

        var hint = new Label
        {
            Parent = this,
            Text = L10n.T("{name} 原名   {ext} 扩展名   {n} 序号   {date} 修改日期   {time} 修改时间   {size} 大小\n", "{name} name   {ext} extension   {n} number   {date} modified date   {time} modified time   {size} size\n")
                   + L10n.T("预览会标出重名、非法名称和受保护路径。执行后可在运行日志中撤销。", "Preview flags conflicts, invalid names, and protected paths. Undo from Activity log."),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextSecondary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        Label RowLabel(string text) => new Label
        {
            Parent = this,
            Text = text,
            Font = _theme.FontCaption,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        var patternLabel = RowLabel(L10n.T("命名模板：", "Template:"));
        _pattern.Parent = this;
        _pattern.Text = "{name}";
        _pattern.PlaceholderText = L10n.T("例如：{name}_{n} 或 报告{date}", "For example: {name}_{n} or Report{date}");
        _pattern.ApplyTheme();
        _pattern.TextChanged += (_, _) => RefreshPlan();

        _useRegex.Parent = this;
        _useRegex.Text = L10n.T("正则替换（不含扩展名）", "Regex replacement (base name only)");
        _useRegex.AutoSize = false;
        _useRegex.BackColor = _theme.Surface;
        _useRegex.FitToContent();
        _useRegex.CheckedChanged += (_, _) =>
        {
            _regexFind.Enabled = _useRegex.Checked;
            _regexReplace.Enabled = _useRegex.Checked;
            _regexCase.Enabled = _useRegex.Checked;
            RefreshPlan();
        };

        _regexCase.Parent = this;
        _regexCase.Text = L10n.T("区分大小写", "Match case");
        _regexCase.AutoSize = false;
        _regexCase.BackColor = _theme.Surface;
        _regexCase.FitToContent();
        _regexCase.CheckedChanged += (_, _) => RefreshPlan();

        _keepExtension.Parent = this;
        _keepExtension.Text = L10n.T("保留原扩展名", "Keep original extension");
        _keepExtension.AutoSize = false;
        _keepExtension.BackColor = _theme.Surface;
        _keepExtension.Checked = true;
        _keepExtension.FitToContent();
        _keepExtension.CheckedChanged += (_, _) => RefreshPlan();

        var findLabel = RowLabel(L10n.T("查找：", "Find:"));
        _regexFind.Parent = this;
        _regexFind.PlaceholderText = L10n.T(@"例如 _\d+$ 或 ^IMG_", @"For example: _\d+$ or ^IMG_");
        _regexFind.Enabled = false;
        _regexFind.ApplyTheme();
        _regexFind.TextChanged += (_, _) => RefreshPlan();

        var replaceLabel = RowLabel(L10n.T("替换为：", "Replace with:"));
        _regexReplace.Parent = this;
        _regexReplace.PlaceholderText = L10n.T("例如 _001（支持 $1 捕获组）", "For example: _001 (supports $1 groups)");
        _regexReplace.Enabled = false;
        _regexReplace.ApplyTheme();
        _regexReplace.TextChanged += (_, _) => RefreshPlan();

        var numberLabel = RowLabel(L10n.T("序号起点：", "Start number:"));
        _startNumber.Parent = this;
        _startNumber.Text = "1";
        _startNumber.ApplyTheme();
        _startNumber.TextChanged += (_, _) => RefreshPlan();

        _preview.Parent = this;
        _preview.BorderStyle = BorderStyle.None;
        _preview.VirtualMode = true;
        _preview.AllowUserToAddRows = false;
        _preview.AllowUserToDeleteRows = false;
        _preview.ReadOnly = true;
        _preview.RowHeadersVisible = false;
        _preview.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _preview.MultiSelect = false;
        _preview.AutoGenerateColumns = false;
        _preview.Columns.Add(new DataGridViewTextBoxColumn { Name = "old", HeaderText = L10n.T("原名", "Original name"), FillWeight = 300 });
        _preview.Columns.Add(new DataGridViewTextBoxColumn { Name = "new", HeaderText = L10n.T("新名", "New name"), FillWeight = 300 });
        _preview.Columns.Add(new DataGridViewTextBoxColumn { Name = "state", HeaderText = L10n.T("状态", "Status"), FillWeight = 300 });
        _preview.CellValueNeeded += OnPreviewValueNeeded;
        _preview.CellFormatting += OnPreviewFormatting;
        _preview.EmptyIcon = AppIcon.File;
        _preview.EmptyTitle = L10n.T("没有可预览的改名", "No changes to preview");
        _preview.EmptySubtitle = L10n.T("检查模板是否与原名字一致；一致时不需要改名。", "Check whether the template changes the original names.");
        _preview.RowHeightInfoNeeded += (_, e) => e.Height = _preview.RowTemplate.Height;
        Load += (_, _) => Ui.StyleGrid(_preview, _theme);
        _preview.DpiChangedAfterParent += (_, _) =>
        {
            if (!Visible) return;
            var weights = _preview.Columns.Cast<DataGridViewColumn>().Select(c => c.FillWeight).ToArray();
            Ui.StyleGrid(_preview, _theme);
            for (int i = 0; i < weights.Length; i++) _preview.Columns[i].FillWeight = weights[i];
        };

        _summary.Parent = this;
        _summary.Font = _theme.FontCaption;
        _summary.ForeColor = _theme.TextSecondary;
        _summary.BackColor = _theme.Surface;
        _summary.AutoEllipsis = true;
        _summary.UseMnemonic = false;

        _apply.Text = L10n.T("执行改名", "Rename files");
        _apply.Parent = this;
        _apply.Tone = FluentButton.ButtonTone.Primary;
        _apply.Click += (_, _) => Apply();

        var cancel = new FluentButton
        {
            Text = L10n.T("取消", "Cancel"),
            Parent = this,
            Tone = FluentButton.ButtonTone.Neutral,
        };
        cancel.Click += (_, _) =>
        {
            DialogResult = _executed ? DialogResult.OK : DialogResult.Cancel;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = _executed ? DialogResult.OK : DialogResult.Cancel;
                Close();
            }
        };

        Shown += (_, _) =>
        {
            _pattern.Focus();
            _pattern.SelectAll();
            RefreshPlan();
        };
        _pattern.TabIndex = 0;
        _startNumber.TabIndex = 1;
        _useRegex.TabIndex = 2;
        _regexCase.TabIndex = 3;
        _keepExtension.TabIndex = 4;
        _regexFind.TabIndex = 5;
        _regexReplace.TabIndex = 6;
        _preview.TabIndex = 7;
        cancel.TabIndex = 8;
        _apply.TabIndex = 9;
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(title, AppIcon.File);
        DialogStyle.Layout(this, 800, d =>
        {
            int y = d.Paragraph(hint, d.Heading(title));
            int col = Math.Max(d.Px(80), Ui.MeasureWidth(patternLabel.Text, patternLabel.Font));
            int start = d.Right - col - d.Px(110);
            d.Field(patternLabel, _pattern, d.Left, y, col, start - d.Px(20));
            d.Field(numberLabel, _startNumber, start, y, col, d.Right);
            int x = _pattern.Left;
            y = _pattern.Bottom + d.Space;
            foreach (var check in new[] { _useRegex, _regexCase, _keepExtension })
            {
                int w = Ui.MeasureWidth(check.Text, check.Font) + d.Px(36);
                if (x + w > d.Right && x != _pattern.Left) { x = _pattern.Left; y += d.Row + d.Space; }
                check.SetBounds(x, y, w, d.Row);
                x = check.Right + d.Space;
            }
            y += d.Row + d.Space;
            int mid = d.Left + d.Span / 2;
            d.Field(findLabel, _regexFind, d.Left, y, col, mid - d.Space);
            d.Field(replaceLabel, _regexReplace, mid + d.Space, y, d.Px(56), d.Right);
            _preview.SetBounds(d.Left, _regexFind.Bottom + d.Px(16), d.Span, d.Px(128) + d.Extra);
            _summary.SetBounds(d.Left, _preview.Bottom + d.Space, d.Span, Ui.MeasureHeight(_summary.Font) + d.Px(6));
            return d.Buttons(_summary.Bottom + d.Px(14), true, _apply, cancel);
        }, shell.Main?.DeviceDpi, new Size(900, 618));
    }

    private bool _executed;

    /// <summary>Transaction id of the last apply; the caller shows the undo toast from it.</summary>
    public string? TransactionId { get; private set; }

    public int RenamedCount { get; private set; }

    private RenameTemplate BuildTemplate() => new()
    {
        Pattern = _pattern.Text,
        UseRegex = _useRegex.Checked,
        RegexFind = _regexFind.Text,
        RegexReplace = _regexReplace.Text,
        RegexCaseSensitive = _regexCase.Checked,
        KeepExtension = _keepExtension.Checked,
        StartNumber = int.TryParse(_startNumber.Text.Trim(), out int start) ? Math.Max(0, start) : 1,
        NumberStep = 1,
        NumberPadding = 3,
    };

    private void RefreshPlan()
    {
        _plan.Clear();
        _plan.AddRange(BatchRenamer.Plan(_hits, BuildTemplate(), _shell.Service.Rules));
        _previewToPlan.Clear();
        int visible = 0;
        for (int i = 0; i < _plan.Count && visible < Ui.MaxDisplayRows; i++)
        {
            _previewToPlan[visible++] = i;
        }

        Ui.SetRowCount(_preview, visible);
        _preview.Invalidate();

        int blocked = _plan.Count(item => item.Blocked);
        int unchanged = _plan.Count(item => item.Unchanged);
        int actionable = _plan.Count - blocked - unchanged;
        _apply.Enabled = actionable > 0 && !_executed;
        _summary.ForeColor = blocked > 0 ? _theme.Warning : _theme.TextSecondary;
        _summary.Text = (L10n.IsEnglish ? $"{_plan.Count:N0} previewed · {actionable:N0} ready · {blocked:N0} blocked · {unchanged:N0} unchanged" : $"{_plan.Count:N0} 项预览 · 可执行 {actionable:N0} · 重名/非法被拦下 {blocked:N0} · 名字未变化 {unchanged:N0}")
            + (_plan.Count >= BatchRenamer.MaxItems ? (L10n.IsEnglish ? $" (limited to {BatchRenamer.MaxItems:N0} items)" : $"（一次最多 {BatchRenamer.MaxItems:N0} 项，已截断）") : string.Empty);
        _summary.Tag = _summary.Text;
    }

    private void OnPreviewValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (!_previewToPlan.TryGetValue(e.RowIndex, out int planIndex) || planIndex >= _plan.Count)
        {
            e.Value = string.Empty;
            return;
        }

        var item = _plan[planIndex];
        e.Value = e.ColumnIndex switch
        {
            0 => item.Hit.Name.Length > 0 ? item.Hit.Name : System.IO.Path.GetFileName(item.OldPath),
            1 => item.NewName,
            _ => item.Blocked ? L10n.T("拦下：", "Blocked: ") + item.Reason
                    : item.Unchanged ? L10n.T("名字未变化", "Unchanged")
                    : L10n.T("可执行", "Ready"),
        };
    }

    private void OnPreviewFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (!_previewToPlan.TryGetValue(e.RowIndex, out int planIndex) || planIndex >= _plan.Count)
        {
            return;
        }

        var item = _plan[planIndex];
        if (e.ColumnIndex == 1 && !item.Blocked && !item.Unchanged)
        {
            e.CellStyle!.ForeColor = _theme.Primary;
        }
        else if (e.ColumnIndex == 2)
        {
            e.CellStyle!.ForeColor = item.Blocked ? _theme.Danger : item.Unchanged ? _theme.TextMuted : _theme.Success;
        }
    }

    private void Apply()
    {
        var actionable = BatchRenamer.Actionable(_plan);
        if (actionable.Count == 0)
        {
            return;
        }

        string? sample = actionable.FirstOrDefault()?.NewName;
        var confirm = Ui.Confirm(this, L10n.T("确认批量重命名", "Confirm batch rename"),
            (L10n.IsEnglish ? $"Rename {actionable.Count:N0} items.\n\n" : $"将重命名 {actionable.Count:N0} 个对象。\n\n")
            + (L10n.IsEnglish ? $"• Names only; folders and contents are not changed.\n" : $"· 只改名字，不移动目录、不改内容；\n")
            + (L10n.IsEnglish ? $"• Example: {(actionable[0].Hit.Name.Length > 0 ? actionable[0].Hit.Name : "(unnamed)")} → {(sample ?? actionable[0].NewName)}\n" : $"· 例：{(actionable[0].Hit.Name.Length > 0 ? actionable[0].Hit.Name : "(未命名)")} → {(sample ?? actionable[0].NewName)}\n")
            + L10n.T("· 本次操作会写入事务，可在运行日志或完成提示里一键撤销（反向改名）。\n\n是否继续？", "• The transaction is recorded, so you can undo it in Activity log.\n\nContinue?"));
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        BatchResult? result = null;
        string? error = null;
        Ui.SetSummary(_summary, L10n.T("正在改名…", "Renaming…"));
        try
        {
            result = BatchRenamer.Execute(actionable);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (error is not null || result is null)
        {
            _summary.ForeColor = _theme.Danger;
            _summary.Text = L10n.T("改名失败：", "Rename failed: ") + error;
            return;
        }

        _executed = true;
        TransactionId = result.TransactionId;
        RenamedCount = result.Executed;
        _apply.Enabled = false;

        if (result.Executed == 0)
        {
            _summary.ForeColor = _theme.Danger;
            _summary.Text = L10n.T("一项都没改成：", "Nothing was renamed: ") + (result.Failed.Count > 0 ? result.Failed[0].Reason : L10n.T("未知原因", "Unknown reason"));
            return;
        }

        _summary.ForeColor = result.Failed.Count > 0 ? _theme.Warning : _theme.Success;
        _summary.Text = (L10n.IsEnglish ? $"Renamed {result.Executed:N0} items" : $"已改名 {result.Executed:N0} 项")
            + (result.Failed.Count > 0 ? (L10n.IsEnglish ? $", {result.Failed.Count:N0} failed: {result.Failed[0].Reason}" : $"，{result.Failed.Count:N0} 项失败：{result.Failed[0].Reason}") : string.Empty)
            + (result.Cancelled ? L10n.T("（已取消，剩余未执行）", " (cancelled; the rest were not changed)") : string.Empty)
            + L10n.T("。索引会在下一次增量同步里自动更新新旧名字。", ". The index updates on the next incremental sync.");

        _shell.ShowToast(result.Failed.Count > 0 ? L10n.T("批量改名部分完成", "Batch rename partially completed") : L10n.T("批量改名完成", "Batch rename complete"),
            (L10n.IsEnglish ? $"Renamed {result.Executed:N0} items" : $"已重命名 {result.Executed:N0} 项")
            + (result.Failed.Count > 0 ? (L10n.IsEnglish ? $", {result.Failed.Count:N0} not renamed" : $"，{result.Failed.Count:N0} 项未改") : L10n.T("。", "."))
            + (result.TransactionId is null ? string.Empty : L10n.T(" 可以撤销。", " You can undo this.")),
            result.TransactionId is null ? null : L10n.T("撤销", "Undo"),
            result.TransactionId is null ? null : () =>
            {
                try
                {
                    var undo = OperationTransactionStore.Undo(result.TransactionId!);
                    _shell.ShowToast(undo.Failed.Count > 0 ? L10n.T("撤销部分完成", "Undo partially completed") : L10n.T("已撤销改名", "Rename undone"),
                        undo.Message + (undo.Failed.Count > 0 ? (L10n.IsEnglish ? $" ({undo.Failed.Count:N0} failed)" : $"（{undo.Failed.Count:N0} 项失败）") : string.Empty),
                        null, null,
                        undo.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                        undo.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);
                    RefreshPlan();
                }
                catch (Exception ex)
                {
                    _shell.ShowToast(L10n.T("撤销失败", "Undo failed"), ex.Message, null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                }
            },
            result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
            result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);

        RefreshPlan();
    }
}
