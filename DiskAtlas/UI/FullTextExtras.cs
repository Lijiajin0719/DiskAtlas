using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Bookmarks + view history for full-text search (content-library.json).</summary>
public sealed class ContentLibrary
{
    public sealed class Item
    {
        public string Path { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Dir { get; set; } = string.Empty;
        public long Time { get; set; }
    }

    public sealed class Store
    {
        public List<Item> Bookmarks { get; set; } = new();
        public List<Item> History { get; set; } = new();
        public string? LastQuery { get; set; }
    }

    private readonly object _gate = new();
    private readonly string _file = Paths.ContentLibraryFile;
    private Store _store = new();

    public ContentLibrary()
    {
        try
        {
            if (File.Exists(_file))
                _store = JsonSerializer.Deserialize<Store>(File.ReadAllText(_file, Encoding.UTF8)) ?? new Store();
        }
        catch { _store = new Store(); }
    }

    private void SaveCore()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { }
    }

    public List<Item> Bookmarks { get { lock (_gate) return _store.Bookmarks.ToList(); } }
    public List<Item> History { get { lock (_gate) return _store.History.OrderByDescending(x => x.Time).ToList(); } }
    public string? LastQuery { get { lock (_gate) return _store.LastQuery; } set { lock (_gate) { _store.LastQuery = value; SaveCore(); } } }

    public void AddBookmark(string path, string name, string dir)
    {
        lock (_gate)
        {
            if (_store.Bookmarks.All(b => !string.Equals(b.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                _store.Bookmarks.Add(new Item { Path = path, Name = name, Dir = dir, Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                SaveCore();
            }
        }
    }

    public void RemoveBookmark(string path)
    {
        lock (_gate) { _store.Bookmarks.RemoveAll(b => string.Equals(b.Path, path, StringComparison.OrdinalIgnoreCase)); SaveCore(); }
    }

    public void AddHistory(string path, string name, string dir)
    {
        lock (_gate)
        {
            _store.History.RemoveAll(h => string.Equals(h.Path, path, StringComparison.OrdinalIgnoreCase));
            _store.History.Insert(0, new Item { Path = path, Name = name, Dir = dir, Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            if (_store.History.Count > 500) _store.History.RemoveRange(500, _store.History.Count - 500);
            SaveCore();
        }
    }

    public void ClearHistory() { lock (_gate) { _store.History.Clear(); SaveCore(); } }
    public void RemoveHistory(string path) { lock (_gate) { _store.History.RemoveAll(h => string.Equals(h.Path, path, StringComparison.OrdinalIgnoreCase)); SaveCore(); } }
}

/// <summary>Custom-painted multi-tab strip (add / close / context menu).</summary>
public sealed class ContentTabStrip : Control
{
    public List<string> Titles { get; set; } = new();
    public int Current { get; set; }
    public event Action<int>? Selected;
    public event Action<int>? CloseRequested;
    public event Action? AddRequested;
    public event Action<int, Point>? ContextRequested;

    private readonly List<(Rectangle Bounds,int Index)> _visible = new();
    private Rectangle _add, _all;

    public ContentTabStrip()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Cursor = Cursors.Hand;
        AccessibleName = L10n.T("搜索标签", "Search tabs");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var t = Theme.Current;
        var g = e.Graphics;
        int D(int n) => LogicalToDeviceUnits(n);
        g.Clear(t.Background);
        using var line = new Pen(t.Border);
        g.DrawLine(line,0,Height-1,Width,Height-1);
        var widths = Titles.Select((s,i) => Math.Min(D(162),TextMetrics.Width(s, i==Current ? t.FontBodyMedium : t.FontBody)+D(41))).ToArray();
        _visible.Clear();
        int max = Width - D(30);
        bool overflow = widths.Sum()+Titles.Count*D(4) > max;
        if (overflow) max -= D(28);
        int first = 0;
        int used = 0;
        if (overflow)
        {
            for (first = Math.Clamp(Current,0,widths.Length-1); first>0; first--)
            {
                used += widths[first]+D(4);
                if (used+widths[first-1] > max) break;
            }
        }
        int x = 0;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i=first; i<Titles.Count; i++)
        {
            if (x>0 && x+widths[i]>max) break;
            int w = Math.Min(widths[i], max-x);
            if (w < D(44)) break;
            var r = new Rectangle(x,0,w,Height);
            _visible.Add((r,i));
            bool active = i==Current;
            TextRenderer.DrawText(g, Titles[i], active ? t.FontBodyMedium : t.FontBody,
                new Rectangle(x+D(12),0,w-D(37),Height-D(2)), active ? t.Primary : t.TextSecondary,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (active)
            {
                using var fill = new SolidBrush(t.Primary);
                g.FillRectangle(fill,x,Height-D(2),w,D(2));
            }
            using var pen = new Pen(t.TextMuted, Math.Max(1, D(1)));
            int cx = r.Right-D(16), cy = Height/2, d = D(3);
            g.DrawLine(pen,cx-d,cy-d,cx+d,cy+d);
            g.DrawLine(pen,cx-d,cy+d,cx+d,cy-d);
            x += w+D(4);
        }
        _add = new Rectangle(x,0,D(28),Height-D(2));
        _all = overflow ? new Rectangle(_add.Right,0,D(28),Height-D(2)) : Rectangle.Empty;
        Icons.Draw(g,AppIcon.Plus, Rectangle.Inflate(_add,-D(6),-D(6)),t.TextSecondary,1.3f);
        if (overflow) Icons.Draw(g,AppIcon.ChevronDown, Rectangle.Inflate(_all,-D(6),-D(6)),t.TextSecondary,1.3f);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_add.Contains(e.Location) && e.Button == MouseButtons.Left) { AddRequested?.Invoke(); return; }
        if (_all.Contains(e.Location))
        {
            var menu = ThemedMenus.Apply(new ContextMenuStrip());
            for (int i=0; i<Titles.Count; i++)
            {
                int index = i;
                var item = new ToolStripMenuItem(Titles[i].Replace("&","&&")) { Checked = i==Current };
                item.Click += (_,_) => Selected?.Invoke(index);
                menu.Items.Add(item);
            }
            FullTextPage.DisposePopupAfterClose(this, menu);
            menu.Show(this,_all.Left,Height);
            return;
        }
        foreach (var (r,index) in _visible)
        {
            if (!r.Contains(e.Location) || index >= Titles.Count) continue;
            if (e.Button == MouseButtons.Left && e.X >= r.Right - LogicalToDeviceUnits(24)) CloseRequested?.Invoke(index);
            else
            {
                Selected?.Invoke(index);
                if (e.Button == MouseButtons.Right) ContextRequested?.Invoke(index,PointToScreen(e.Location));
            }
            Invalidate();
            return;
        }
    }
}

/// <summary>Export search results dialog (CSV or Excel 2003 XML).</summary>
public sealed class FullTextExportDialog : FullTextSheet
{
    public FullTextExportDialog(AppShell shell, IReadOnlyList<ContentHit> hits)
        : base(shell, L10n.T("导出搜索结果", "Export search results"))
    {
        var title = Headline(Text, AppIcon.Download);
        var description = Caption(L10n.T("选择保存位置、格式和要包含的列。", "Choose a destination, format, and the columns to include."), true);
        var lblDir = Caption(L10n.T("保存位置", "Destination"));
        var dirBox = new ThemedTextBox { Parent = this, AccessibleName = lblDir.Text,
            Text = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
        dirBox.ApplyTheme();
        var browse = Command(L10n.T("浏览…", "Browse…"));
        browse.Click += (_, _) =>
        {
            using var fb = new FolderBrowserDialog { SelectedPath = dirBox.Text };
            if (fb.ShowDialog(this) == DialogResult.OK) dirBox.Text = fb.SelectedPath;
        };
        var lblName = Caption(L10n.T("文件名", "File name"));
        var nameBox = new ThemedTextBox { Parent = this, AccessibleName = lblName.Text,
            Text = "fulltext_export_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") };
        nameBox.ApplyTheme();
        var lblFormat = Caption(L10n.T("文件格式", "File format"));
        var fmt = new ThemedComboBox { Parent = this, AccessibleName = lblFormat.Text, AutoFit = false };
        fmt.Items.AddRange(new object[] { "CSV (.csv)", L10n.T("Excel 表格 (.xls)", "Excel XML (.xls)") });
        fmt.SelectedIndex = 0;
        ThemedCheckBox Option(string label) => new() { Parent = this, Text = label, AccessibleName = label, Checked = true, AutoFit = false };
        var cbPath = Option(L10n.T("完整路径", "Full path"));
        var cbSize = Option(L10n.T("大小", "Size"));
        var cbTime = Option(L10n.T("修改时间", "Modified"));
        var cbSnip = Option(L10n.T("匹配片段", "Snippet"));
        var status = Caption(L10n.T($"将导出当前的 {hits.Count} 条结果。", $"Exporting {hits.Count} current results."), true);
        status.AutoEllipsis = true;
        var ok = Command(L10n.T("导出", "Export"), primary: true);
        var cancel = Command(L10n.T("关闭", "Close"), dialogResult: DialogResult.Cancel);
        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) =>
        {
            string dir = dirBox.Text.Trim();
            if (!Directory.Exists(dir)) { status.Text = L10n.T("导出目录不存在，请选择有效目录。", "The export directory does not exist."); return; }
            string baseName = string.IsNullOrWhiteSpace(nameBox.Text) ? "fulltext_export" : nameBox.Text.Trim();
            if (baseName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || baseName is "." or "..")
            { status.Text = L10n.T("请输入有效的文件名。", "Enter a valid file name."); return; }
            bool excel = fmt.SelectedIndex == 1;
            string outPath = Path.Combine(dir, baseName + (excel ? ".xls" : ".csv"));
            if (File.Exists(outPath) && Ui.Confirm(this, L10n.T("替换已有文件？", "Replace existing file?"), outPath) != DialogResult.Yes) return;
            try
            {
                var header = new List<string> { L10n.T("名称", "Name") };
                if (cbPath.Checked) header.Add(L10n.T("完整路径", "Full path"));
                if (cbSize.Checked) header.Add(L10n.T("大小", "Size"));
                if (cbTime.Checked) header.Add(L10n.T("修改时间", "Modified"));
                if (cbSnip.Checked) header.Add(L10n.T("匹配片段", "Snippet"));
                var rows = new List<string[]>();
                foreach (var h in hits)
                {
                    var vals = new List<string> { h.Name };
                    if (cbPath.Checked) vals.Add(h.Path);
                    if (cbSize.Checked) vals.Add(h.Size.ToString());
                    if (cbTime.Checked) vals.Add(DateTime.FromFileTimeUtc(h.ModifiedFileTime).ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"));
                    if (cbSnip.Checked) vals.Add(h.Snippet);
                    rows.Add(vals.ToArray());
                }
                if (!excel)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine(string.Join(",", header.Select(CsvEscape)));
                    foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(CsvEscape)));
                    File.WriteAllText(outPath, "\uFEFF" + sb, new UTF8Encoding(false));
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<?mso-application progid=\"Excel.Sheet\"?>\n<Workbook xmlns=\"urn:schemas-microsoft-com:office:spreadsheet\" xmlns:ss=\"urn:schemas-microsoft-com:office:spreadsheet\"><Worksheet ss:Name=\"results\"><Table>");
                    sb.Append("<Row>").Append(string.Join("", header.Select(c => $"<Cell><Data ss:Type=\"String\">{XmlEscape(c)}</Data></Cell>"))).Append("</Row>");
                    foreach (var r in rows)
                        sb.Append("<Row>").Append(string.Join("", r.Select(c => $"<Cell><Data ss:Type=\"String\">{XmlEscape(c)}</Data></Cell>"))).Append("</Row>");
                    sb.Append("</Table></Worksheet></Workbook>");
                    File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
                }
                status.Text = L10n.T($"已导出到 {outPath}", $"Exported to {outPath}");
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        DialogStyle.Layout(this, 590, sheet =>
        {
            int y = sheet.Paragraph(description,sheet.Heading(title));
            lblDir.SetBounds(sheet.Left,y,sheet.Span,sheet.Px(24));
            y = lblDir.Bottom+sheet.Px(3);
            sheet.InlineButton(y,browse);
            dirBox.SetBounds(sheet.Left,y,browse.Left-sheet.Left-sheet.Space,sheet.Row);
            y = dirBox.Bottom+sheet.Space;
            int middle = sheet.Left+sheet.Span*3/5;
            lblName.SetBounds(sheet.Left,y,middle-sheet.Left-sheet.Space,sheet.Px(24));
            lblFormat.SetBounds(middle,y,sheet.Right-middle,sheet.Px(24));
            y = lblName.Bottom+sheet.Px(3);
            nameBox.SetBounds(sheet.Left,y,lblName.Width,sheet.Row);
            fmt.SetCommandHeight(sheet.Row);
            fmt.SetBounds(middle,y,sheet.Right-middle,sheet.Row);
            y = nameBox.Bottom+sheet.Space;
            int x = sheet.Left;
            foreach (var check in new[] { cbPath, cbSize, cbTime, cbSnip })
            {
                int width = check.MeasureContentWidth();
                check.SetBounds(x,y,width,sheet.Row);
                x = check.Right+sheet.Px(10);
            }
            status.SetBounds(sheet.Left,y+sheet.Row+sheet.Space,sheet.Span,sheet.Px(30));
            return sheet.Buttons(status.Bottom+sheet.Px(15),true,ok,cancel);
        }, shell.Main?.DeviceDpi);
    }

    private static string CsvEscape(string s) =>
        s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static string XmlEscape(string s) => System.Security.SecurityElement.Escape(s) ?? string.Empty;
}

/// <summary>Bookmarks or view-history list dialog.</summary>
public sealed class ContentLibraryDialog : FullTextSheet
{
    public ContentLibraryDialog(AppShell shell, ContentLibrary lib, bool bookmarks)
        : base(shell, bookmarks ? L10n.T("书签", "Bookmarks") : L10n.T("浏览历史", "View history"), resizable: true)
    {
        var t = shell.Theme;
        var title = Headline(Text, bookmarks ? AppIcon.Star : AppIcon.Clock);
        var info = Caption("", true);
        var status = Caption("", true);
        status.AutoEllipsis = true;
        var list = new ThemedListBox { Parent = this, AccessibleName = Text, TabIndex = 0 };
        DialogStyle.StyleList(list, i => (uint)i < (uint)list.Items.Count && list.Items[i] is ListItem entry
            ? new DialogStyle.ListRow(entry.Item.Name,
                bookmarks ? entry.Item.Dir : DateTimeOffset.FromUnixTimeSeconds(entry.Item.Time).LocalDateTime.ToString("MM-dd HH:mm"),
                bookmarks ? t.Primary : t.TextMuted) : null);
        var open = Command(L10n.T("打开", "Open"), primary: true);
        var locate = Command(L10n.T("打开目录", "Open folder"));
        var remove = Command(L10n.T("移除", "Remove"));
        var clear = !bookmarks ? Command(L10n.T("清空历史", "Clear history")) : null;
        var close = Command(L10n.T("关闭", "Close"), dialogResult: DialogResult.Cancel);
        CancelButton = close;
        ListItem? Selected() => list.SelectedItem as ListItem;
        void UpdateSelection()
        {
            var selected = Selected();
            open.Enabled = locate.Enabled = remove.Enabled = selected != null;
            status.Text = selected?.Item.Path ?? L10n.T("从列表中选择文件。", "Choose a file from the list.");
        }
        void RefreshList(int prefer = 0)
        {
            var items = bookmarks ? lib.Bookmarks : lib.History;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var item in items) list.Items.Add(new ListItem(item, $"{item.Name}    {item.Dir}"));
                info.Text = items.Count == 0
                    ? L10n.T("暂无记录。", "No records yet.") : L10n.T($"{items.Count} 项", $"{items.Count} items");
                if (list.Items.Count > 0) list.SelectedIndex = Math.Clamp(prefer,0,list.Items.Count-1);
                if (clear != null) clear.Enabled = list.Items.Count > 0;
            }
            finally { list.EndUpdate(); }
            UpdateSelection();
        }
        void Open(bool folder)
        {
            if (Selected() is not { } entry) return;
            var result = folder ? DiskAtlas.Core.FileOps.OpenLocation(entry.Item.Path) : DiskAtlas.Core.FileOps.Open(entry.Item.Path);
            if (!result.Success) status.Text = result.Message;
        }
        open.Click += (_, _) => Open(false);
        locate.Click += (_, _) => Open(true);
        list.DoubleClick += (_, _) => Open(false);
        list.KeyDown += (_,e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Open(false); } };
        list.SelectedIndexChanged += (_,_) => UpdateSelection();
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } entry) return;
            int next = list.SelectedIndex;
            if (bookmarks) lib.RemoveBookmark(entry.Item.Path); else lib.RemoveHistory(entry.Item.Path);
            RefreshList(next);
        };
        if (clear != null) clear.Click += (_, _) =>
        {
            if (Ui.Confirm(this, L10n.T("清空浏览历史？", "Clear view history?"),
                L10n.T("这是本应用记录的预览历史，不会删除文件。", "This removes preview history, not files.")) != DialogResult.Yes) return;
            lib.ClearHistory();
            RefreshList();
        };
        DialogStyle.Layout(this, 648, sheet =>
        {
            int y = sheet.Heading(title);
            info.SetBounds(sheet.Left,y,sheet.Span,sheet.Px(25));
            list.SetBounds(sheet.Left,info.Bottom+sheet.Space,sheet.Span,sheet.Px(150)+sheet.Extra);
            status.SetBounds(sheet.Left,list.Bottom+sheet.Space,sheet.Span,sheet.Px(29));
            return clear is null
                ? sheet.Buttons(status.Bottom+sheet.Px(15),true,close,open,locate,remove)
                : sheet.Buttons(status.Bottom+sheet.Px(15),true,close,open,locate,remove,clear);
        }, shell.Main?.DeviceDpi, new Size(760,475));
        RefreshList();
    }

    private sealed class ListItem
    {
        public ContentLibrary.Item Item;
        public string Text;
        public ListItem(ContentLibrary.Item item, string text) { Item = item; Text = text; }
        public override string ToString() => Text;
    }
}

/// <summary>Side-by-side file content compare with line highlighting.</summary>
public sealed class ContentCompareDialog : FullTextSheet
{
    private readonly RichTextBox _left = new(), _right = new();
    private readonly Label _status = new();
    private readonly List<int> _diffLines = new();
    private int _diffIndex = -1;

    public ContentCompareDialog(AppShell shell, ContentHit a, ContentHit b, string ca, string cb)
        : base(shell, L10n.T("文件内容比对", "Compare file contents"), resizable: true)
    {
        var theme = shell.Theme;
        var title = Headline(Text, AppIcon.Doc);
        var la = Caption(L10n.T("左侧：", "Left: ") + a.Name + "  " + a.Path, true);
        var lb = Caption(L10n.T("右侧：", "Right: ") + b.Name + "  " + b.Path, true);
        la.AutoEllipsis = lb.AutoEllipsis = true;
        _status.Parent = this;
        _status.ForeColor = theme.TextSecondary;
        _status.Font = theme.FontCaption;
        _status.AutoEllipsis = true;
        var prev = Command(L10n.T("上一处", "Previous"));
        var next = Command(L10n.T("下一处", "Next"));
        var close = Command(L10n.T("关闭", "Close"), dialogResult: DialogResult.Cancel);
        CancelButton = close;
        var ws = new ThemedCheckBox { Parent = this, Text = L10n.T("忽略空白", "Ignore whitespace"), AutoFit = false };
        var split = new SplitContainer { Parent = this, BackColor = theme.Surface };
        StyleDocument(_left, wrap:false);
        StyleDocument(_right, wrap:false);
        _left.AccessibleName = la.Text;
        _right.AccessibleName = lb.Text;
        _left.Dock = _right.Dock = DockStyle.Fill;
        split.Panel1.Controls.Add(_left);
        split.Panel2.Controls.Add(_right);
        DialogStyle.Layout(this, 650, sheet =>
        {
            int y = sheet.Heading(title);
            la.SetBounds(sheet.Left,y,sheet.Span,sheet.Px(24));
            lb.SetBounds(sheet.Left,la.Bottom,sheet.Span,sheet.Px(24));
            int width = split.Width, divider = split.SplitterDistance;
            split.SplitterWidth = sheet.Px(10);
            split.SetBounds(sheet.Left,lb.Bottom+sheet.Space,sheet.Span,sheet.Px(200)+sheet.Extra);
            if (split.Width > 40 && width != split.Width)
            {
                int candidate = width >= 160 ? divider * split.Width / width : split.Width/2;
                split.SplitterDistance = Math.Clamp(candidate,10,split.Width-split.SplitterWidth-10);
            }
            ws.SetBounds(sheet.Left,split.Bottom+sheet.Space,ws.MeasureContentWidth(),sheet.Row);
            _status.SetBounds(ws.Right+sheet.Space,ws.Top,sheet.Right-ws.Right-sheet.Space,sheet.Row);
            return sheet.Buttons(ws.Bottom+sheet.Px(17),true,close,next,prev);
        }, shell.Main?.DeviceDpi, new Size(940,620));

        void BuildDiff()
        {
            _left.Text = ca; _right.Text = cb;
            var ll = ca.Replace("\r", "").Split('\n');
            var rl = cb.Replace("\r", "").Split('\n');
            bool ignore = ws.Checked;
            string Norm(string s) => ignore ? System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim() : s;
            _diffLines.Clear();
            int n = Math.Max(ll.Length, rl.Length);
            for (int i = 0; i < n; i++)
            {
                string x = i < ll.Length ? Norm(ll[i]) : "";
                string y = i < rl.Length ? Norm(rl[i]) : "";
                if (!string.Equals(x, y, StringComparison.Ordinal))
                {
                    _diffLines.Add(i);
                    ColorLine(_left, i, theme.WarningSubtle);
                    ColorLine(_right, i, theme.DangerSubtle);
                }
            }
            _diffIndex = -1;
            _status.Text = ca == cb ? L10n.T("内容完全相同", "Texts are identical")
                : L10n.T($"{_diffLines.Count} 处差异", $"{_diffLines.Count} difference(s)");
        }

        prev.Click += (_, _) => Jump(-1);
        next.Click += (_, _) => Jump(1);
        ws.CheckedChanged += (_, _) => BuildDiff();
        BuildDiff();

        void Jump(int delta)
        {
            if (_diffLines.Count == 0) return;
            _diffIndex = (_diffIndex + delta + _diffLines.Count) % _diffLines.Count;
            int line = _diffLines[_diffIndex];
            foreach (var box in new[] { _left, _right })
            {
                try
                {
                    box.SelectionStart = box.GetFirstCharIndexFromLine(Math.Min(line, Math.Max(0, box.Lines.Length - 1)));
                    box.ScrollToCaret();
                }
                catch { }
            }
            _status.Text = L10n.T($"{_diffLines.Count} 处差异（第 {line + 1} 行）", $"{_diffLines.Count} difference(s) (line {line + 1})");
        }
    }

    private static void ColorLine(RichTextBox box, int line, Color color)
    {
        try
        {
            if (line < 0 || line >= box.Lines.Length) return;
            int start = box.GetFirstCharIndexFromLine(line);
            if (start < 0) return;
            box.Select(start, box.Lines[line].Length);
            box.SelectionBackColor = color;
            box.Select(0, 0);
        }
        catch { }
    }
}
