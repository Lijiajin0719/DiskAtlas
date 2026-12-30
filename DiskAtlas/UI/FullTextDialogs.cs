using DiskAtlas.Core.Content;

namespace DiskAtlas.UI;

/// <summary>The same DeskDialog sheet, title, command and focus treatment as the other app tools.</summary>
public abstract class FullTextSheet : DeskDialog
{
    protected FullTextSheet(AppShell shell, string title, bool resizable = false)
    {
        var t = shell.Theme;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = resizable ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog;
        Font = t.FontBody;
        BackColor = t.Surface;
        ForeColor = t.TextPrimary;
        KeyPreview = true;
    }

    protected Label Caption(string text, bool description = false)
    {
        var t = Theme.Current;
        return new Label
        {
            Parent = this, Text = text, AutoEllipsis = false, AutoSize = false, UseMnemonic = false,
            Font = description ? t.FontCaption : t.FontBodyMedium,
            ForeColor = description ? t.TextSecondary : t.TextPrimary, BackColor = t.Surface,
            TextAlign = ContentAlignment.MiddleLeft
        };
    }

    protected Label Headline(string text, AppIcon icon)
    {
        var label = Caption(text);
        label.Font = Theme.Current.FontSubtitle;
        DialogStyle.Title(label, icon);
        return label;
    }

    protected FluentButton Command(string text, bool primary = false, DialogResult dialogResult = DialogResult.None)
    {
        return new FluentButton { Parent = this, Text = text, AccessibleName = text, DialogResult = dialogResult,
            Tone = primary ? FluentButton.ButtonTone.Primary : FluentButton.ButtonTone.Neutral };
    }

    protected static void StyleDocument(RichTextBox view, bool wrap)
    {
        var t = Theme.Current;
        view.ReadOnly = true; view.DetectUrls = false;
        view.WordWrap = wrap;
        view.ScrollBars = wrap ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.Both;
        view.BorderStyle = BorderStyle.None;
        view.BackColor = t.SecondarySurface;
        view.ForeColor = t.TextPrimary;
        view.Font = wrap ? t.FontBody : t.FontCode;
    }
}

internal sealed class FullTextEditorFrame : Panel
{
    internal TextBox Editor { get; } = new();
    internal FullTextEditorFrame(string name)
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Editor.AccessibleName = name;
        Editor.Dock = DockStyle.Fill;
        Editor.Multiline = true;
        Editor.AcceptsReturn = true;
        Editor.ScrollBars = ScrollBars.Vertical;
        Editor.BorderStyle = BorderStyle.None;
        Editor.Font = Theme.Current.FontBody;
        Editor.BackColor = Theme.Current.SecondarySurface;
        Editor.ForeColor = Theme.Current.TextPrimary;
        Editor.GotFocus += (_, _) => Invalidate();
        Editor.LostFocus += (_, _) => Invalidate();
        Controls.Add(Editor);
    }
    protected override void OnLayout(LayoutEventArgs levent)
    {
        var padding = new Padding(LogicalToDeviceUnits(10), LogicalToDeviceUnits(7), LogicalToDeviceUnits(10), LogicalToDeviceUnits(7));
        if (Padding != padding) Padding = padding;
        base.OnLayout(levent);
    }
    protected override void OnPaint(PaintEventArgs e) =>
        NightFieldChrome.Editor(e.Graphics, this, Theme.Current, ContainsFocus ? 1 : 0, quiet: true);
}

internal sealed class FullTextAdvancedDialog : FullTextSheet
{
    public ContentAdvancedOptions? Result { get; private set; }
    private readonly TextBox _all, _any, _excl;
    private readonly ThemedCheckBox _exact = new() { Text = L10n.T("完全匹配", "Exact match"), Checked = true };
    private readonly ThemedCheckBox _same = new() { Text = L10n.T("同一段落或行", "Same paragraph or line") };
    private readonly ThemedCheckBox _gapOn = new() { Text = L10n.T("限制最大词间距", "Limit max word gap") };
    private readonly ThemedNumericBox _gap = new() { Minimum = 1, Maximum = 99999, Value = 511, ThousandsSeparator = false };

    internal FullTextAdvancedDialog(AppShell shell, string initial)
        : base(shell, L10n.T("高级搜索", "Advanced search"))
    {
        var title = Headline(L10n.T("设置正文匹配条件", "Refine content matches"), AppIcon.Filter);
        var hint = Caption(L10n.T("用分号或换行分隔词语。至少填一组包含条件。", "Separate terms with semicolons or line breaks. Add at least one inclusion term."), true);
        var all = Caption(L10n.T("必须包含", "Must include"));
        var any = Caption(L10n.T("包含任意一个", "Include any"));
        var excl = Caption(L10n.T("排除", "Exclude"));
        var a = new FullTextEditorFrame(all.Text) { Parent = this };
        var b = new FullTextEditorFrame(any.Text) { Parent = this };
        var c = new FullTextEditorFrame(excl.Text) { Parent = this };
        _all = a.Editor; _any = b.Editor; _excl = c.Editor;
        _all.Text = initial;
        foreach (var check in new[] { _exact, _same, _gapOn })
        {
            check.Parent = this;
            check.AccessibleName = check.Text;
        }
        _gap.Parent = this;
        _gap.AccessibleName = L10n.T("最大词间距", "Maximum word gap");
        _gap.ApplyTheme();
        _gap.Enabled = false;
        _gapOn.CheckedChanged += (_, _) => _gap.Enabled = _gapOn.Checked;
        var validation = Caption("", true);
        var start = Command(L10n.T("搜索", "Search"), primary: true);
        var cancel = Command(L10n.T("取消", "Cancel"), dialogResult: DialogResult.Cancel);
        AcceptButton = start;
        CancelButton = cancel;
        start.Click += (_, _) =>
        {
            static List<string> Split(string value) => value.Split([';', '；', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var required = Split(_all.Text); var optional = Split(_any.Text);
            if (required.Count == 0 && optional.Count == 0)
            {
                validation.Text = L10n.T("请填写至少一个需要包含的词。", "Enter at least one term to include.");
                _all.Focus(); return;
            }
            Result = new ContentAdvancedOptions
            {
                IncludeAll = required, IncludeAny = optional, Exclude = Split(_excl.Text),
                Exact = _exact.Checked, SameParagraph = _same.Checked,
                MaxGap = _gapOn.Checked ? (int)_gap.Value : 0
            };
            DialogResult = DialogResult.OK;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyData == (Keys.Control | Keys.Enter)) { e.SuppressKeyPress = true; start.PerformClick(); }
        };
        DialogStyle.Layout(this, 602, sheet =>
        {
            int y = sheet.Paragraph(hint, sheet.Heading(title));
            foreach (var (label, panel) in new[] { (all,a), (any,b), (excl,c) })
            {
                label.SetBounds(sheet.Left, y, sheet.Span, sheet.Px(23));
                panel.SetBounds(sheet.Left, label.Bottom+sheet.Px(3), sheet.Span, sheet.Px(52));
                y = panel.Bottom + sheet.Space;
            }
            _exact.SetBounds(sheet.Left, y, _exact.MeasureContentWidth(), sheet.Px(30));
            _same.SetBounds(_exact.Right+sheet.Px(16), y, _same.MeasureContentWidth(), sheet.Px(30));
            y += sheet.Px(33);
            _gapOn.SetBounds(sheet.Left, y, _gapOn.MeasureContentWidth(), sheet.Row);
            _gap.SetBounds(_gapOn.Right+sheet.Space, y, sheet.Px(104), sheet.Row);
            validation.SetBounds(_gap.Right+sheet.Space, y, Math.Max(1,sheet.Right-_gap.Right-sheet.Space), sheet.Row);
            return sheet.Buttons(y + sheet.Row + sheet.Px(20), true, start, cancel);
        }, shell.Main?.DeviceDpi);
        Shown += (_, _) => _all.Focus();
    }
}

internal sealed class FullTextFloatingPreview : FullTextSheet
{
    private readonly Label _title, _path;
    private readonly FluentButton _close;
    internal RichTextBox Document { get; } = new();

    internal FullTextFloatingPreview(AppShell shell)
        : base(shell, L10n.T("浮动预览", "Floating preview"), resizable: true)
    {
        TopMost = true;
        _title = Headline(Text, AppIcon.Doc);
        _path = Caption(L10n.T("选择搜索结果以预览正文。", "Select a result to see its contents."), true);
        _path.AutoEllipsis = true;
        Document.Parent = this;
        Document.AccessibleName = L10n.T("文档正文", "Document contents");
        StyleDocument(Document, wrap: true);
        _close = Command(L10n.T("关闭", "Close"), dialogResult: DialogResult.Cancel);
        _close.Click += (_, _) => Close();
        CancelButton = _close;
        DialogStyle.Layout(this, 456, sheet =>
        {
            int y = sheet.Heading(_title);
            _path.SetBounds(sheet.Left,y,sheet.Span,sheet.Px(26));
            Document.SetBounds(sheet.Left,_path.Bottom+sheet.Space,sheet.Span,sheet.Px(170)+sheet.Extra);
            return sheet.Buttons(Document.Bottom+sheet.Px(18), true, _close);
        }, shell.Main?.DeviceDpi, new Size(584,455));
    }

    internal void ApplyDocumentTheme()
    {
        var t = Theme.Current;
        Font = t.FontBody;
        BackColor = t.Surface;
        ForeColor = t.TextPrimary;
        _title.Font = t.FontSubtitle;
        _title.BackColor = _path.BackColor = t.Surface;
        _title.ForeColor = t.TextPrimary;
        _path.Font = t.FontCaption;
        _path.ForeColor = t.TextSecondary;
        DialogStyle.Command(_close);
        _close.CornerBackdrop = t.Background;
        StyleDocument(Document, wrap: true);
        _deskBar?.RefreshChrome();
        if (IsHandleCreated) t.ApplyFormWindowAttributes(this);
        Invalidate(true);
    }

    internal void SetDocument(ContentHit? hit, string content)
    {
        _title.Text = hit?.Name ?? Text;
        _title.AutoEllipsis = true;
        _path.Text = hit?.Path ?? L10n.T("选择搜索结果以预览正文。", "Select a result to see its contents.");
        if (Document.Text != content) Document.Text = content;
    }
}
