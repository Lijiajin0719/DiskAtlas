namespace DiskAtlas.UI;

internal sealed class TagColorPicker : Control
{
    private Theme _theme = Theme.Current;
    private int _selected;
    private int _hover = -1;
    private readonly List<Rectangle> _rects = new();

    public event Action<int>? SelectionChanged;

    public TagColorPicker()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 32;
    }

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            _selected = Math.Clamp(value, 0, TagPalette.Count - 1);
            AccessibleDescription = TagPalette.Label(_theme, _selected);
            Invalidate();
        }
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = theme.Surface;
        Invalidate();
    }

    private float S => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = S;
        int size = Math.Max(10, Math.Min((int)Math.Round(20 * s), (Width - 8) / TagPalette.Count - (int)Math.Round(8 * s)));
        int gap = (int)Math.Round(8 * s);
        _rects.Clear();
        for (int i = 0; i < TagPalette.Count; i++)
        {
            _rects.Add(new Rectangle(4 + i * (size + gap), (Height - size) / 2, size, size));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hover = _rects.FindIndex(r => Rectangle.Inflate(r, 3, 3).Contains(e.Location));
        if (hover != _hover)
        {
            _hover = hover;
            Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int target = e.KeyCode switch
        {
            Keys.Left => _selected - 1,
            Keys.Right => _selected + 1,
            Keys.Home => 0,
            Keys.End => TagPalette.Count - 1,
            _ => -1
        };
        if (target < 0 || target >= TagPalette.Count) return;
        SelectedIndex = target;
        SelectionChanged?.Invoke(target);
        e.Handled = true;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int index = _rects.FindIndex(r => Rectangle.Inflate(r, 3, 3).Contains(e.Location));
        if (index < 0)
        {
            return;
        }

        Focus();
        SelectedIndex = index;
        SelectionChanged?.Invoke(index);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? _theme.Surface);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (_rects.Count != TagPalette.Count)
        {
            OnLayout(new LayoutEventArgs(this, string.Empty));
        }

        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        for (int i = 0; i < _rects.Count; i++)
        {
            Color color = TagPalette.Get(_theme, i);
            using (var brush = new SolidBrush(color))
            {
                g.FillEllipse(brush, _rects[i]);
            }

            if (i == _selected)
            {
                using var ring = new Pen(_theme.TextPrimary, 1.6f);
                g.DrawEllipse(ring, Rectangle.Inflate(_rects[i], 3, 3));
            }
            else if (i == _hover)
            {
                using var ring = new Pen(_theme.BorderStrong, 1f);
                g.DrawEllipse(ring, Rectangle.Inflate(_rects[i], 2, 2));
            }
        }
    }
}

internal sealed class TagEditDialog : DeskDialog
{
    private readonly TagChipList _chips = new();
    private readonly ThemedTextBox _newName = new();
    private readonly TagColorPicker _colors = new();
    private readonly FluentButton _ok = new();
    private readonly Theme _theme;

    public TagEditDialog(AppShell shell, string? title = null, IReadOnlyList<TagInfo>? available = null,
        IReadOnlyList<string>? applied = null, bool allowClear = true)
    {
        _theme = shell.Theme;
        Text = title ?? L10n.T("打标签", "Tag files");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = _theme.Surface;
        ForeColor = _theme.TextPrimary;
        Font = _theme.FontBody;
        KeyPreview = true;

        var header = new Label
        {
            Parent = this,
            Text = L10n.T("给选中项打标签", "Tag the selected items"),
            Font = _theme.FontSubtitle,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            UseMnemonic = false,
        };

        var description = new Label
        {
            Parent = this,
            Text = L10n.T("可同时选择多个标签。点击详情面板里的标签，即可找到使用同一标签的文件。", "Select one or more tags. Click a tag in the details pane to find other files with that tag."),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextSecondary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        var usedLabel = new Label
        {
            Parent = this,
            Text = available is { Count: > 0 } ? L10n.T("选择已有标签", "Choose tags") : L10n.T("还没有标签，在下方输入名称并选择颜色。", "No tags yet. Enter a name and choose a color below."),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        // The tag section has two visible rows; a long collection scrolls here, never over the editor below.
        var tagViewport = new Panel { Parent = this, Name = "TagChipViewport", AutoScroll = true,
            BackColor = _theme.Surface };
        _chips.Parent = tagViewport;
        _chips.Selectable = true;
        _chips.AccessibleName = L10n.T("已用标签", "Assigned tags");
        tagViewport.Visible = available is { Count: > 0 };
        void FitTags() => _chips.Width = Math.Max(1, tagViewport.Width - SystemInformation.VerticalScrollBarWidth);
        FitTags();
        tagViewport.SizeChanged += (_, _) => FitTags();
        _chips.ApplyTheme(_theme);
        _chips.SetItems(available ?? Array.Empty<TagInfo>(), applied);

        var newLabel = new Label
        {
            Parent = this,
            Text = L10n.T("新建标签：", "New tag:"),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        _newName.Parent = this;
        _newName.PlaceholderText = L10n.T("输入新标签名（回车即用）", "Enter a tag name and press Enter");
        _newName.ApplyTheme();

        _colors.Parent = this;
        _colors.AccessibleName = L10n.T("标签颜色", "Tag color");
        _colors.ApplyTheme(_theme);
        _colors.SelectedIndex = 0;

        _ok.Text = L10n.T("保存标签", "Save tags");
        _ok.Parent = this;
        _ok.Tone = FluentButton.ButtonTone.Primary;
        _ok.Click += (_, _) => Accept();
        AcceptButton = _ok;

        var cancel = new FluentButton
        {
            Text = L10n.T("取消", "Cancel"),
            Parent = this,
            Tone = FluentButton.ButtonTone.Neutral,
        };
        cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        FluentButton? clear = null;
        if (allowClear && (applied?.Count ?? 0) > 0)
        {
            clear = new FluentButton
            {
                Text = L10n.T("清除全部标签", "Clear all tags"),
                Parent = this,
                Tone = FluentButton.ButtonTone.Neutral,
            };
            clear.Click += (_, _) =>
            {
                ClearRequested = true;
                DialogResult = DialogResult.OK;
                Close();
            };
        }
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };
        Shown += (_, _) => _newName.FocusInput();
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(header, AppIcon.Star);
        DialogStyle.Layout(this, 616, d =>
        {
            int top = d.Paragraph(usedLabel, d.Paragraph(description, d.Heading(header)));
            tagViewport.SetBounds(d.Left, top, d.Span, (available is { Count: > 0 } ? d.Px(72) : 0) + d.Extra);
            FitTags();
            _colors.SetBounds(d.Right - d.Px(172), tagViewport.Bottom + d.Px(12), d.Px(172), d.Row);
            d.Field(newLabel, _newName, d.Left, _colors.Top, d.Px(86), _colors.Left - d.Space);
            int y = _newName.Bottom + d.Px(16);
            if (clear is not null) d.Buttons(y, false, clear);
            return d.Buttons(y, true, _ok, cancel);
        }, shell.Main?.DeviceDpi);
    }

    public bool ClearRequested { get; private set; }

    public TagEditResult Result { get; } = new();

    private void Accept()
    {
        if (ClearRequested)
        {
            Result.ClearAll = true;
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        Result.Selected.Clear();
        Result.Selected.AddRange(_chips.SelectedNames);
        string name = _newName.Text.Trim();
        if (name.Length > 0)
        {
            Result.NewName = name;
            Result.NewColorIndex = _colors.SelectedIndex;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}

internal sealed class TagManageDialog : DeskDialog
{
    private readonly AppShell _shell;
    private readonly Theme _theme;
    private readonly ThemedListBox _list = new();
    private readonly TagColorPicker _colors = new();
    private readonly FluentButton _rename = new();
    private readonly FluentButton _applyColor = new();
    private readonly FluentButton _delete = new();
    private readonly Label _note = new();
    private List<TagInfo> _tags = new();

    public TagManageDialog(AppShell shell)
    {
        _shell = shell;
        _theme = shell.Theme;
        Text = L10n.T("管理标签", "Manage tags");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = _theme.Surface;
        ForeColor = _theme.TextPrimary;
        Font = _theme.FontBody;

        var title = new Label
        {
            Parent = this,
            Text = L10n.T("已创建的标签", "Existing tags"),
            Font = _theme.FontSubtitle,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            UseMnemonic = false,
        };

        _note.Parent = this;
        _note.Font = _theme.FontCaption;
        _note.ForeColor = _theme.TextSecondary;
        _note.BackColor = _theme.Surface;
        _note.AutoSize = false;
        _note.UseMnemonic = false;

        _list.Parent = this;
        _list.IntegralHeight = false;
        _list.BorderStyle = BorderStyle.None;
        _list.Font = _theme.FontBody;
        _list.AccessibleName = L10n.T("标签和关联项目数", "Tags and item counts");
        DialogStyle.StyleList(_list, i => (uint)i < (uint)_tags.Count
            ? new DialogStyle.ListRow(_tags[i].Name, (L10n.IsEnglish ? $"{_tags[i].Count:N0} items" : $"{_tags[i].Count:N0} 项"), TagPalette.Get(_theme, _tags[i].ColorIndex))
            : null);
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();

        var colorLabel = new Label
        {
            Parent = this,
            Text = L10n.T("新颜色：", "New color:"),
            Font = _theme.FontCaption,
            ForeColor = _theme.TextPrimary,
            BackColor = _theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        _colors.Parent = this;
        _colors.AccessibleName = L10n.T("标签颜色", "Tag color");
        _colors.ApplyTheme(_theme);
        _colors.SelectedIndex = 0;

        void AddButton(FluentButton button, string text, Action click, bool danger = false)
        {
            button.Text = text;
            button.Parent = this;
            button.Tone = danger ? FluentButton.ButtonTone.Danger : FluentButton.ButtonTone.Neutral;
            button.Click += (_, _) => click();
        }

        AddButton(_rename, L10n.T("改名…", "Rename…"), RenameSelected);
        AddButton(_applyColor, L10n.T("应用颜色", "Apply color"), ApplyColor);
        AddButton(_delete, L10n.T("删除标签", "Delete tag"), DeleteSelected, danger: true);

        var close = new FluentButton
        {
            Text = L10n.T("关闭", "Close"),
            Parent = this,
            Tone = FluentButton.ButtonTone.Neutral,
        };
        close.Click += (_, _) => Close();

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        };

        RefreshTags();
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(title, AppIcon.Star);
        DialogStyle.Layout(this, 620, d =>
        {
            int top = d.Paragraph(_note, d.Heading(title), 2);
            _list.SetBounds(d.Left, top, d.Span, d.Px(210) + d.Extra);
            d.Field(colorLabel, _colors, d.Left, _list.Bottom + d.Space, d.Px(86), d.Right);
            int y = _colors.Bottom + d.Px(16);
            d.Buttons(y, false, _rename, _applyColor, _delete);
            return d.Buttons(y, true, close);
        }, shell.Main?.DeviceDpi);
    }

    private TagInfo? SelectedTag()
    {
        int index = _list.SelectedIndex;
        return index >= 0 && index < _tags.Count ? _tags[index] : null;
    }

    private void RefreshTags()
    {
        _tags = TagBridge.All().ToList();
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var tag in _tags)
            {
                _list.Items.Add((L10n.IsEnglish ? $"{tag.Name} ({tag.Count:N0} items)" : $"{tag.Name}（{tag.Count:N0} 项）"));
            }
        }
        finally
        {
            _list.EndUpdate();
        }

        _note.Text = _tags.Count == 0
            ? L10n.T("还没有打任何标签。先对结果行右键「打标签…」，标签会出现在这里用于改名/改色/删除。", "No tags yet. To create one, right-click a result and choose Tag files.")
            : (L10n.IsEnglish ? $"{_tags.Count:N0} tags. Select a tag to rename it, change its color, or delete it." : $"共 {_tags.Count:N0} 个标签；选中一个后可改名、改色或删除（删除前会显示受影响条目数）。");
        if (_tags.Count > 0 && _list.SelectedIndex < 0)
        {
            _list.SelectedIndex = 0;
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool has = SelectedTag() is not null;
        _rename.Enabled = has;
        _applyColor.Enabled = has;
        _delete.Enabled = has;
    }

    private void RenameSelected()
    {
        var tag = SelectedTag();
        if (tag is null)
        {
            return;
        }

        string? newName = _shell.Prompt(L10n.T("重命名标签", "Rename tag"), tag.Name, 60);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), tag.Name, StringComparison.Ordinal))
        {
            return;
        }

        bool ok = TagBridge.Rename(tag.Name, newName.Trim());
        _shell.ShowToast(ok ? L10n.T("标签已重命名", "Tag renamed") : L10n.T("重命名失败", "Could not rename tag"),
            ok ? $"「{tag.Name}」→「{newName.Trim()}」" : L10n.T("名称可能已存在或为空。", "The name may be blank or already in use."),
            null, null, ok ? ToastWindow.ToastAccent.Success : ToastWindow.ToastAccent.Warning,
            ok ? AppIcon.Check : AppIcon.Warning);
        RefreshTags();
    }

    private void ApplyColor()
    {
        var tag = SelectedTag();
        if (tag is null)
        {
            return;
        }

        bool ok = TagBridge.SetColor(tag.Name, _colors.SelectedIndex);
        _shell.ShowToast(ok ? L10n.T("标签颜色已更新", "Tag color updated") : L10n.T("改色失败", "Could not update color"),
            ok ? $"「{tag.Name}」→ {TagPalette.Label(_theme, _colors.SelectedIndex)}" : L10n.T("标签可能已被删除。", "The tag may have been deleted."),
            null, null, ok ? ToastWindow.ToastAccent.Success : ToastWindow.ToastAccent.Warning,
            ok ? AppIcon.Check : AppIcon.Warning);
        RefreshTags();
    }

    private void DeleteSelected()
    {
        var tag = SelectedTag();
        if (tag is null)
        {
            return;
        }

        if (Ui.Confirm(FindForm(), L10n.T("删除标签", "Delete tag"),
                (L10n.IsEnglish ? $"Remove the tag “{tag.Name}” from {tag.Count:N0} items? This does not delete any files." : $"删除标签「{tag.Name}」会把它从所有条目上移除（受影响 {tag.Count:N0} 项），但不会删除任何文件。\n\n是否继续？"))
            != DialogResult.Yes)
        {
            return;
        }

        int affected = TagBridge.Delete(tag.Name);
        _shell.ShowToast(L10n.T("标签已删除", "Tag deleted"), (L10n.IsEnglish ? $"Removed “{tag.Name}” from {affected:N0} items. No files were changed." : $"「{tag.Name}」已从 {affected:N0} 项上移除（文件本身未改动）。"),
            null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        RefreshTags();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _list.Focus();
    }
}
