using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

internal sealed class ContentTypePickerDialog : FullTextSheet
{
    private enum Category { All, Documents, Images, Archives, Code, Data, Other }

    private sealed class FormatGrid : DataGridView
    {
        internal FormatGrid() => DoubleBuffered = true;
    }

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "tex", "bib", "rst", "adoc", "org", "rtf", "pdf", "doc", "dot", "xls", "xla", "xlsb",
        "ppt", "pps", "pot", "mht", "mhtml", "eml", "msg", "epub", "fb2", "mobi", "azw", "azw3", "prc", "xmind", "mmap",
        "wps", "et", "dps", "ofd", "one", "chm", "caj", "hwp", "hwpx", "pages", "numbers", "keynote", "ceb", "cebx",
        "wpt", "dpt", "ett", "fodt", "fods", "fodp", "srt", "ass", "ssa", "vtt", "lrc"
    };
    private static readonly HashSet<string> Data = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "jsonl", "xml", "csv", "tsv", "toml", "yaml", "yml", "ini", "cfg", "conf", "properties", "env", "log",
        "list", "plist", "xbel", "opml", "rss", "atom", "reg", "inf", "gitignore", "psd1", "csproj", "vcxproj", "sln"
    };

    private readonly string[] _supported = ContentExtractor.Extensions;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Category, FluentButton> _categories = new();
    private readonly FormatGrid _formats;
    private readonly ThemedTextBox _filter;
    private readonly Label _count;
    private readonly Label _empty;
    private readonly FluentButton _save;
    private readonly FluentButton _selectVisible;
    private readonly FluentButton _clearVisible;
    private readonly bool _ocrOn;
    private string[] _visible = [];
    private Category _category;
    private ContentIndexTypeMode _draft;

    internal (ContentIndexTypeMode Mode, string[] Extensions)? Choice { get; private set; }

    internal ContentTypePickerDialog(AppShell shell)
        : base(shell, L10n.T("全文搜索文件类型", "Full-text file types"), resizable: true)
    {
        _ocrOn = shell.Config.ContentOcrEnabled;
        _draft = shell.Config.ContentIndexTypeMode;
        _selected.UnionWith(ConfiguredExtensions(_draft, shell.Config.ContentIndexCustomExtensions));
        _selected.IntersectWith(_supported);
        var title = Headline(Text, AppIcon.Filter);
        var note = Caption(L10n.T("新增类型需更新文字索引；移除的类型会立即从全文搜索中排除。保存不会启动重建。",
            "Update the text index to add new types. Removed types are excluded from search now. Saving does not start a rebuild."), description: true);
        _filter = new ThemedTextBox
        {
            Parent = this, TabIndex = 0, AccessibleName = L10n.T("查找扩展名", "Find an extension"),
            PlaceholderText = L10n.T("在当前分类中查找扩展名，例如 pdf", "Find an extension in this category, e.g. pdf")
        };
        _filter.ApplyTheme();
        string[] labels = [L10n.T("全部", "All"), L10n.T("文档", "Documents"), L10n.T("图片", "Images"),
            L10n.T("压缩包", "Archives"), L10n.T("代码", "Code"), L10n.T("数据与配置", "Data / config"), L10n.T("其他", "Other")];
        foreach (var category in Enum.GetValues<Category>())
        {
            int count = category == Category.All ? _supported.Length : _supported.Count(ext => Classify(ext) == category);
            var button = Command($"{labels[(int)category]}  {count}");
            button.Name = "category-" + category;
            button.TabIndex = 1 + (int)category;
            button.Click += (_, _) => { _category = category; FilterRows(); };
            _categories.Add(category, button);
        }
        _selectVisible = Command(L10n.T("选中当前结果", "Select results"));
        _selectVisible.Name = "select-visible";
        _clearVisible = Command(L10n.T("清除当前结果", "Clear results"));
        _clearVisible.Name = "clear-visible";
        var all = Command(L10n.T("全选全部", "Select all"));
        all.Name = "select-all";
        var defaults = Command(L10n.T("恢复默认", "Restore defaults"));
        defaults.Name = "restore-defaults";
        var clear = Command(L10n.T("清空全部", "Clear all"));
        clear.Name = "clear-all";
        FluentButton[] actions = [_selectVisible, _clearVisible, all, defaults, clear];
        for (int i = 0; i < actions.Length; i++) actions[i].TabIndex = 8 + i;
        _count = Caption("", description: true);
        _formats = new FormatGrid
        {
            Parent = this, Name = "format-grid", TabIndex = 13, VirtualMode = true, ReadOnly = true,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            AllowUserToResizeColumns = false, AllowUserToOrderColumns = false, RowHeadersVisible = false,
            ColumnHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.CellSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BorderStyle = BorderStyle.None,
            CellBorderStyle = DataGridViewCellBorderStyle.None, BackgroundColor = shell.Theme.Surface,
            ScrollBars = ScrollBars.Vertical, ShowCellToolTips = true,
            AccessibleName = L10n.T("可索引的文件类型", "Indexable file types"),
            AccessibleDescription = L10n.T("方向键移动，空格勾选或取消；切换分类不会丢失选择。", "Use arrows to move and Space to toggle. Category changes preserve selections.")
        };
        _formats.DefaultCellStyle.Font = shell.Theme.FontBody;
        _empty = new Label
        {
            Parent = _formats, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = L10n.T("当前分类没有匹配的格式\n请更换分类或清空搜索内容", "No matching formats in this category\nChoose another category or clear the search"),
            ForeColor = shell.Theme.TextSecondary, BackColor = shell.Theme.Surface, Visible = false
        };
        _formats.CellValueNeeded += (_, e) =>
        {
            if (ExtensionAt(e.RowIndex, e.ColumnIndex) is { } ext)
                e.Value = "." + ext + (_selected.Contains(ext) ? L10n.T("，已勾选", ", checked") : L10n.T("，未勾选", ", not checked")) + OcrHint(ext);
        };
        _formats.CellToolTipTextNeeded += (_, e) =>
        {
            if (ExtensionAt(e.RowIndex, e.ColumnIndex) is { } ext) e.ToolTipText = "." + ext + OcrHint(ext);
        };
        _formats.CellPainting += PaintFormat;
        _formats.CellMouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Toggle(ExtensionAt(e.RowIndex, e.ColumnIndex)); };
        _formats.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Space) return;
            e.Handled = e.SuppressKeyPress = true;
            if (_formats.CurrentCell is { } cell) Toggle(ExtensionAt(cell.RowIndex, cell.ColumnIndex));
        };
        _save = Command(L10n.T("保存", "Save"), primary: true);
        _save.Name = "save-types";
        _save.TabIndex = 14;
        var cancel = Command(L10n.T("取消", "Cancel"), dialogResult: DialogResult.Cancel);
        cancel.TabIndex = 15;
        AcceptButton = _save;
        CancelButton = cancel;
        _filter.TextChanged += (_, _) => FilterRows();
        _selectVisible.Click += (_, _) => { _selected.UnionWith(_visible); SelectionChanged(); };
        _clearVisible.Click += (_, _) => { _selected.ExceptWith(_visible); SelectionChanged(); };
        all.Click += (_, _) => SetDraft(ContentIndexTypeMode.All, _supported);
        defaults.Click += (_, _) => SetDraft(ContentIndexTypeMode.Default, ContentFormats.DefaultIndexExts);
        clear.Click += (_, _) => SetDraft(ContentIndexTypeMode.Custom, []);
        _save.Click += (_, _) =>
        {
            if (_selected.Count == 0) return;
            Choice = (_draft, _draft == ContentIndexTypeMode.Custom ? _supported.Where(_selected.Contains).ToArray() : []);
            DialogResult = DialogResult.OK;
            Close();
        };
        DialogStyle.Layout(this, 680, sheet =>
        {
            int y = sheet.Heading(title);
            y = ArrangeCommands(sheet, y, _categories.Values);
            _filter.SetBounds(sheet.Left, y, sheet.Span, sheet.Row);
            y = ArrangeCommands(sheet, _filter.Bottom + sheet.Space, actions);
            _count.SetBounds(sheet.Left, y, sheet.Span, sheet.Px(24));
            _formats.SetBounds(sheet.Left, _count.Bottom + sheet.Px(4), sheet.Span, sheet.Px(240) + sheet.Extra);
            ReflowGrid(sheet.Px(128), sheet.Px(46));
            y = sheet.Paragraph(note, _formats.Bottom + sheet.Space);
            return sheet.Buttons(y, true, _save, cancel);
        }, shell.Main?.DeviceDpi, new Size(800, 580));
        FilterRows();
        Shown += (_, _) => _filter.FocusInput();
    }

    internal static IEnumerable<string> ConfiguredExtensions(ContentIndexTypeMode mode, IEnumerable<string> extensions) => mode switch
    {
        ContentIndexTypeMode.All => ContentExtractor.Extensions,
        ContentIndexTypeMode.Custom => extensions,
        _ => ContentFormats.DefaultIndexExts
    };

    private static Category Classify(string ext)
    {
        if (ContentFormats.ImageExts.Contains(ext) || ext is "svg" or "psd" or "ai" or "xd") return Category.Images;
        if (ContentFormats.ArchiveExts.Contains(ext)) return Category.Archives;
        if (ContentFormats.OfficeExts.Contains(ext) || Documents.Contains(ext)) return Category.Documents;
        if (Data.Contains(ext)) return Category.Data;
        if (ContentFormats.PlainExts.Contains(ext) || ext is "html" or "htm" or "xhtml" or "xht") return Category.Code;
        return Category.Other;
    }

    private static int ArrangeCommands(DialogStyle.Sheet sheet, int y, IEnumerable<FluentButton> buttons)
    {
        int x = sheet.Left;
        foreach (var button in buttons)
        {
            int width = button.MeasureContentWidth();
            if (x > sheet.Left && x + width > sheet.Right) { x = sheet.Left; y += sheet.Row + sheet.Space; }
            button.SetBounds(x, y, width, sheet.Row);
            x += width + sheet.Space;
        }
        return y + sheet.Row + sheet.Space;
    }

    private string? ExtensionAt(int row, int column)
    {
        if (row < 0 || column < 0) return null;
        int index = row * _formats.ColumnCount + column;
        return (uint)index < (uint)_visible.Length ? _visible[index] : null;
    }

    private string OcrHint(string ext) => !_ocrOn && ContentFormats.ImageExts.Contains(ext) ? L10n.T(" · 需开启 OCR", " · Requires OCR") : "";

    private void ReflowGrid(int cellWidth, int rowHeight)
    {
        int columns = Math.Clamp((_formats.Width - SystemInformation.VerticalScrollBarWidth) / cellWidth, 3, 6);
        if (_formats.ColumnCount != columns)
        {
            string? current = _formats.CurrentCell is { } cell ? ExtensionAt(cell.RowIndex, cell.ColumnIndex) : null;
            _formats.CurrentCell = null;
            _formats.RowCount = 0;
            _formats.Columns.Clear();
            for (int i = 0; i < columns; i++) _formats.Columns.Add(new DataGridViewTextBoxColumn { SortMode = DataGridViewColumnSortMode.NotSortable });
            _formats.RowTemplate.Height = rowHeight;
            SetRows(current);
        }
        _formats.RowTemplate.Height = rowHeight;
        foreach (DataGridViewRow row in _formats.Rows) row.Height = rowHeight;
    }

    private void SetRows(string? current)
    {
        _formats.CurrentCell = null;
        _formats.RowCount = (_visible.Length + _formats.ColumnCount - 1) / _formats.ColumnCount;
        if (_visible.Length > 0)
        {
            int index = Math.Max(0, Array.IndexOf(_visible, current));
            _formats.CurrentCell = _formats[index % _formats.ColumnCount, index / _formats.ColumnCount];
        }
        _empty.Visible = _visible.Length == 0;
        _formats.Invalidate();
    }

    private void FilterRows()
    {
        string filter = _filter.Text.Trim().TrimStart('.');
        _visible = _supported.Where(ext => (_category == Category.All || Classify(ext) == _category) && ext.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var (category, button) in _categories) button.Toggled = category == _category;
        SetRows(null);
        UpdateCount();
    }

    private void SetDraft(ContentIndexTypeMode mode, IEnumerable<string> extensions)
    {
        _draft = mode;
        _selected.Clear();
        _selected.UnionWith(extensions);
        UpdateCount();
    }

    private void Toggle(string? ext)
    {
        if (ext is null) return;
        if (!_selected.Add(ext)) _selected.Remove(ext);
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        _draft = _selected.Count == _supported.Length ? ContentIndexTypeMode.All
            : _selected.SetEquals(ContentFormats.DefaultIndexExts) ? ContentIndexTypeMode.Default : ContentIndexTypeMode.Custom;
        UpdateCount();
    }

    private void UpdateCount()
    {
        _save.Enabled = _selected.Count > 0;
        _selectVisible.Enabled = _visible.Any(ext => !_selected.Contains(ext));
        _clearVisible.Enabled = _visible.Any(_selected.Contains);
        int visibleSelected = _visible.Count(_selected.Contains);
        _count.Text = L10n.T($"已选 {_selected.Count} / {_supported.Length} 种  ·  当前结果 {_visible.Length} 种，已选 {visibleSelected} 种",
            $"{_selected.Count} / {_supported.Length} selected  ·  {_visible.Length} results, {visibleSelected} selected");
        _formats.Invalidate();
    }

    private void PaintFormat(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
        var theme = Theme.Current;
        var g = e.Graphics!;
        bool contrast = SystemInformation.HighContrast;
        using (var background = new SolidBrush(contrast ? SystemColors.Window : theme.Surface)) g.FillRectangle(background, e.CellBounds);
        e.Handled = true;
        if (ExtensionAt(e.RowIndex, e.ColumnIndex) is not { } ext) return;
        int D(int n) => _formats.LogicalToDeviceUnits(n);
        bool selected = _selected.Contains(ext);
        var bounds = Rectangle.Inflate(e.CellBounds, -D(3), -D(3));
        Color fill = contrast ? (selected ? SystemColors.Highlight : SystemColors.Window) : selected ? theme.PrimarySubtle : theme.SecondarySurface;
        Color ink = contrast ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) : selected ? theme.Primary : theme.TextPrimary;
        using (var brush = new SolidBrush(fill)) Theme.FillRoundedRectangle(g, brush, bounds, D(6));
        var box = CheckMarkMetrics.Box(new Rectangle(bounds.Left + D(6), bounds.Top, D(24), bounds.Height), DeviceDpi, true);
        if (contrast) ControlPaint.DrawCheckBox(g, box, selected ? ButtonState.Checked : ButtonState.Normal);
        else CheckMarkMetrics.Draw(g, box, selected ? CheckState.Checked : CheckState.Unchecked, theme, true, false);
        var text = new Rectangle(bounds.Left + D(34), bounds.Top, Math.Max(1, bounds.Width - D(40)), bounds.Height);
        string hint = OcrHint(ext);
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        if (hint.Length > 0)
        {
            int height = Math.Max(D(17), TextRenderer.MeasureText("Ag", theme.FontCaption).Height);
            text.Height = Math.Max(height, bounds.Height - height);
            TextRenderer.DrawText(g, hint.TrimStart(' ', '·'), theme.FontCaption, new Rectangle(text.Left, text.Bottom, text.Width, height), contrast ? ink : theme.TextSecondary, flags);
        }
        TextRenderer.DrawText(g, "." + ext, theme.FontBody, text, ink, flags);
        if (_formats.Focused && _formats.CurrentCell?.RowIndex == e.RowIndex && _formats.CurrentCell.ColumnIndex == e.ColumnIndex)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(bounds, -D(1), -D(1)), ink, fill);
    }
}
