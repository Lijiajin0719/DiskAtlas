using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

internal static class RowColoring
{
    public static string Label(int tone) => ((RowTone)Math.Clamp(tone, 0, (int)RowTone.DefCount - 1)) switch
    {
        RowTone.Primary => L10n.T("主色（蓝）", "Primary (blue)"),
        RowTone.Success => L10n.T("绿色", "Green"),
        RowTone.Warning => L10n.T("琥珀", "Amber"),
        RowTone.Danger => L10n.T("红色", "Red"),
        RowTone.Purple => L10n.T("紫", "Purple"),
        RowTone.Cyan => L10n.T("青", "Cyan"),
        _ => L10n.T("琥珀", "Amber"),
    };

    /// <summary>Tint plus a darker selected tint, so a selected row stays legible.</summary>
    public static (Color Tint, Color SelectedTint, Color Accent) Get(Theme theme, int tone)
    {
        Color accent = TagPalette.Get(theme, tone);
        Color tint = TagPalette.Tint(theme, tone);
        return (tint, Theme.Blend(tint, accent, 0.30), accent);
    }

    public static int? Tone(AppConfig config, DiskAtlas.Core.Search.SearchHit? hit)
    {
        if (!config.RowColoring || hit is null)
        {
            return null;
        }

        return ColorRuleStore.ToneFor(hit);
    }
}

internal sealed class ColorRuleDialog : DeskDialog
{
    private readonly AppShell _shell;
    private readonly Theme _theme;
    private readonly ThemedListBox _list = new();
    private readonly ThemedTextBox _name = new();
    private readonly ThemedTextBox _query = new();
    private readonly TagColorPicker _tone = new();
    private readonly ThemedCheckBox _enabled = new();
    private readonly FluentButton _save = new();
    private readonly Label _status = new();
    private readonly List<ColorRule> _working = new();
    private bool _loading;

    public ColorRuleDialog(AppShell shell)
    {
        _shell = shell;
        _theme = shell.Theme;
        Text = L10n.T("结果行着色规则", "Result row colors");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = _theme.Surface;
        ForeColor = _theme.TextPrimary;
        Font = _theme.FontBody;
        KeyPreview = true;

        foreach (var rule in ColorRuleStore.Load())
        {
            _working.Add(rule);
        }

        var title = new Label
        {
            Parent = this,
            Text = L10n.T("按条件突出显示", "Highlight matching rows"),
            Font = _theme.FontSubtitle,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            UseMnemonic = false,
        };

        var hint = new Label
        {
            Parent = this,
            Text = L10n.T("条件和文件检索使用相同的写法，例如 size:>1GB。多条规则匹配时，按列表顺序使用第一条。", "Conditions use the same syntax as search. For example: size:>1GB. The first matching rule wins."),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextSecondary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        _list.Parent = this;
        _list.AccessibleName = L10n.T("着色规则，按优先级排列", "Color rules in priority order");
        DialogStyle.StyleList(_list, i =>
        {
            if ((uint)i >= (uint)_working.Count) return null;
            var rule = _working[i];
            return new DialogStyle.ListRow(string.IsNullOrEmpty(rule.Name) ? L10n.T("未命名", "Untitled") : rule.Name,
                rule.Enabled ? rule.Query : L10n.T("已停用", "Disabled"), rule.Enabled ? TagPalette.Get(_theme, rule.Tone) : _theme.TextMuted);
        });
        _list.SelectedIndexChanged += (_, _) => LoadSelectedIntoFields();

        Label FieldLabel(string text)
        {
            return new Label
            {
                Parent = this,
                Text = text,
                Font = _theme.FontCaption,
                ForeColor = _theme.TextPrimary,
                BackColor = _theme.Surface,
                AutoSize = false,
                UseMnemonic = false,
            };
        }

        var nameLabel = FieldLabel(L10n.T("名称：", "Name:"));
        _name.Parent = this;
        _name.PlaceholderText = L10n.T("例如：超大文件", "For example: Very large files");
        _name.ApplyTheme();
        _name.TextChanged += (_, _) => CommitFields();

        var queryLabel = FieldLabel(L10n.T("条件：", "Condition:"));
        _query.Parent = this;
        _query.PlaceholderText = L10n.T("例如：type:file size:>1GB", "For example: type:file size:>1GB");
        _query.ApplyTheme();
        _query.TextChanged += (_, _) => CommitFields();

        var colorLabel = FieldLabel(L10n.T("颜色：", "Color:"));
        _tone.Parent = this;
        _tone.ApplyTheme(_theme);
        _tone.SelectionChanged += _ => CommitFields();

        _enabled.Parent = this;
        _enabled.Text = L10n.T("启用这条规则", "Enable this rule");
        _enabled.AutoSize = false;
        _enabled.BackColor = _theme.Surface;
        _enabled.FitToContent();
        _enabled.CheckedChanged += (_, _) => CommitFields();

        var buttons = new SettingsButtonRow
        {
            Parent = this,
        };
        AddButton(buttons, L10n.T("新建规则", "New rule"), AddRule);
        AddButton(buttons, L10n.T("删除规则", "Delete rule"), RemoveRule, danger: true);

        _status.Parent = this;
        _status.Text = (L10n.IsEnglish ? $"{_working.Count} rules · File: {ColorRuleStore.Path_} (edit it directly, or remove it to restore defaults)" : $"共 {_working.Count} 条规则 · 规则文件：{ColorRuleStore.Path_}（可直接编辑或删除以恢复默认）");
        _status.Font = _theme.FontCaption;
        _status.ForeColor = _theme.TextSecondary;
        _status.BackColor = _theme.Surface;
        _status.AutoSize = false;
        _status.UseMnemonic = false;

        _save.Text = L10n.T("保存规则", "Save rules");
        _save.Parent = this;
        _save.Tone = FluentButton.ButtonTone.Primary;
        _save.Click += (_, _) => Save();

        var cancel = new FluentButton
        {
            Text = L10n.T("关闭", "Close"),
            Parent = this,
            Tone = FluentButton.ButtonTone.Neutral,
        };
        cancel.Click += (_, _) =>
        {
            DialogResult = _saved ? DialogResult.OK : DialogResult.Cancel;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = _saved ? DialogResult.OK : DialogResult.Cancel;
                Close();
            }
        };

        RefreshList(selectIndex: _working.Count > 0 ? 0 : -1);
        Shown += (_, _) => _query.FocusInput();
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(title, AppIcon.Filter);
        _list.IntegralHeight = false;
        foreach (var button in buttons.Buttons) DialogStyle.Command(button);
        DialogStyle.Layout(this, 688, d =>
        {
            int top = d.Paragraph(hint, d.Heading(title));
            int x = d.Left + Math.Max(d.Px(258), d.Span * 2 / 5);
            int col = Math.Max(d.Px(52), Ui.MeasureWidth(queryLabel.Text, queryLabel.Font));
            d.Field(nameLabel, _name, x, top, col, d.Right);
            d.Field(queryLabel, _query, x, _name.Bottom + d.Space, col, d.Right);
            d.Field(colorLabel, _tone, x, _query.Bottom + d.Space, col, d.Right);
            _enabled.SetBounds(_name.Left, _tone.Bottom + d.Space, d.Right - _name.Left, d.Row);
            buttons.SetBounds(x, _enabled.Bottom + d.Space, d.Right - x, d.Row);
            buttons.ApplyMetrics(d.Px(96) / 96f, _theme);
            int bottom = buttons.Top + Math.Max(d.Row, buttons.Height) + d.Extra;
            _list.SetBounds(d.Left, top, x - d.Left - d.Px(16), bottom - top);
            return d.Buttons(d.Paragraph(_status, bottom + d.Space, 2), true, _save, cancel);
        }, shell.Main?.DeviceDpi);
    }

    private bool _saved;

    private static void AddButton(SettingsButtonRow row, string text, Action action, bool danger = false)
    {
        var button = new FluentButton
        {
            Text = text,
            Tone = danger ? FluentButton.ButtonTone.Danger : FluentButton.ButtonTone.Neutral,
            Cursor = Cursors.Hand,
            Margin = new Padding(0),
        };
        button.Click += (_, _) => action();
        row.Add(button);
    }

    private void RefreshList(int selectIndex)
    {
        _loading = true;
        try
        {
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var rule in _working)
            {
                _list.Items.Add($"{(rule.Enabled ? "●" : "○")} {rule.Name} · {RowColoring.Label(rule.Tone)} · {rule.Query}");
            }

            _list.EndUpdate();
            if (selectIndex >= 0 && selectIndex < _list.Items.Count)
            {
                _list.SelectedIndex = selectIndex;
            }
        }
        finally
        {
            _loading = false;
        }

        LoadSelectedIntoFields();
    }

    private int SelectedIndex => _list.SelectedIndex;

    private void LoadSelectedIntoFields()
    {
        int index = SelectedIndex;
        if (index < 0 || index >= _working.Count)
        {
            _loading = true;
            _name.Text = string.Empty;
            _query.Text = string.Empty;
            _enabled.Checked = false;
            _tone.SelectedIndex = (int)RowTone.Warning;
            _loading = false;
            return;
        }

        var rule = _working[index];
        _loading = true;
        _name.Text = rule.Name;
        _query.Text = rule.Query;
        _enabled.Checked = rule.Enabled;
        _tone.SelectedIndex = Math.Clamp(rule.Tone, 0, (int)RowTone.DefCount - 1);
        _loading = false;
    }

    private void CommitFields()
    {
        if (_loading)
        {
            return;
        }

        int index = SelectedIndex;
        if (index < 0 || index >= _working.Count)
        {
            return;
        }

        var rule = _working[index];
        rule.Name = _name.Text.Trim();
        rule.Query = _query.Text.Trim();
        rule.Enabled = _enabled.Checked;
        rule.Tone = Math.Clamp(_tone.SelectedIndex, 0, (int)RowTone.DefCount - 1);

        _loading = true;
        int keep = index;
        _list.Items[index] = (L10n.IsEnglish ? $"{(rule.Enabled ? "●" : "○")} {(rule.Name.Length > 0 ? rule.Name : "(unnamed)")} · {RowColoring.Label(rule.Tone)} · {rule.Query}" : $"{(rule.Enabled ? "●" : "○")} {(rule.Name.Length > 0 ? rule.Name : "(未命名)")} · {RowColoring.Label(rule.Tone)} · {rule.Query}");
        _list.SelectedIndex = keep;
        _loading = false;
    }

    private void AddRule()
    {
        if (_working.Count >= ColorRuleStore.MaxRules)
        {
            _status.Text = (L10n.IsEnglish ? $"Up to {ColorRuleStore.MaxRules} color rules are supported." : $"着色规则最多 {ColorRuleStore.MaxRules} 条。");
            return;
        }

        _working.Add(new ColorRule
        {
            Name = L10n.T("新规则", "New rule"),
            Query = "ext:tmp",
            Tone = (int)RowTone.Warning,
            Enabled = true,
        });
        RefreshList(selectIndex: _working.Count - 1);
    }

    private void RemoveRule()
    {
        int index = SelectedIndex;
        if (index < 0 || index >= _working.Count)
        {
            return;
        }

        _working.RemoveAt(index);
        RefreshList(selectIndex: Math.Min(index, _working.Count - 1));
    }

    private void Save()
    {
        CommitFields();
        var problems = ColorRuleStore.Validate(_working);
        if (problems.Count > 0)
        {
            _status.ForeColor = _theme.Danger;
            _status.Text = L10n.T("没有保存：", "Not saved: ") + string.Join("；", problems.Take(3));
            return;
        }

        ColorRuleStore.Save(_working, out string saveError);   // drops compiled rules and the per-row cache

        _status.ForeColor = saveError.Length > 0 ? _theme.Warning : _theme.Success;
        _status.Text = saveError.Length > 0
            ? L10n.T("已保存（部分规则被忽略）：", "Saved (some rules were skipped):") + saveError
            : (L10n.IsEnglish ? $"Saved {_working.Count} rules. They apply immediately when conditional row colors are enabled in Settings." : $"已保存 {_working.Count} 条规则；结果表立即生效（需勾选设置里的「结果行条件着色」）。");
        _saved = true;
        _shell.Main?.ApplyTheme();
    }
}
