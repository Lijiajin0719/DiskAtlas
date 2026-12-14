using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

// In-memory only. Paths are never opened, indexed, written or persisted here.
internal sealed record SearchBenchSnapshot(string Query, string[] Paths, string Coverage)
{
    internal const int MaxPaths = 2000;

    internal static SearchBenchSnapshot Capture(string query, IEnumerable<string> paths,
        int resultCount, string coverage)
    {
        var distinct = paths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal).Take(MaxPaths + 1).ToArray();
        if (distinct.Length > MaxPaths)
        {
            distinct = distinct[..MaxPaths];
            coverage = AddCoverage(coverage, (L10n.IsEnglish ? $"First {MaxPaths:N0} unique paths out of {resultCount:N0} results" : $"只取前 {MaxPaths:N0} 个唯一结果（原结果 {resultCount:N0} 项）"));
        }
        return new(query, distinct, coverage);
    }

    internal static string AddCoverage(string current, string note) =>
        string.IsNullOrEmpty(current) ? note : current + L10n.T("；", "; ") + note;

    internal static (string[] Added, string[] Removed, int Common) Compare(
        SearchBenchSnapshot baseline, SearchBenchSnapshot current)
    {
        var a = new HashSet<string>(baseline.Paths, StringComparer.Ordinal);
        var b = new HashSet<string>(current.Paths, StringComparer.Ordinal);
        var added = current.Paths.Where(x => !a.Contains(x)).ToArray();
        var removed = baseline.Paths.Where(x => !b.Contains(x)).ToArray();
        return (added, removed, b.Count - added.Length);
    }
}

internal sealed partial class SearchBenchDialog : NightDeskWindow
{
    internal static (string Name, string Query)[] Recipes =>
    [
        (L10n.T("近期资料", "Docs"), "type:file ext:pdf,docx,pptx,md date:7d"),
        (L10n.T("大型文件", "Large files"), "type:file size:>=512mb"),
        (L10n.T("今日图片", "Pictures"), "type:file ext:png,jpg,webp dc:today"),
        (L10n.T("代码与配置", "Code"), "type:file ext:cs,py,js,ts,json,yaml date:7d"),
        (L10n.T("历史快照", "Snapshot"), "asof:-3d type:file"),
        (L10n.T("自由输入", "Custom"), ""),
    ];

    private readonly StudioPanel _work = new() { Name = "DeskMainLayout" };
    private readonly StudioPanel _tools = new(true) { Name = "DeskComposer" };
    private readonly StudioPanel _desk = new(true) { Name = "DeskComparison" };
    private readonly StudioPanel _footer = new() { Name = "DeskCommandFooter" };
    private readonly StudioPanel _output = new(true) { Name = "DeskOutput" };
    private readonly ThemedTextBox _input = Field("DeskInput", L10n.T("查询内容", "Search for"), L10n.T("例如：昨天修改的 PDF", "e.g. ext:pdf date:yesterday"));
    private readonly TextBox _code = new()
    {
        Name = "DeskExpression", AccessibleName = L10n.T("生成的搜索指令", "Generated search query"), ReadOnly = true,
        AccessibleDescription = L10n.T("按 Ctrl+C 或 Alt+C 复制完整指令。", "Press Ctrl+C or Alt+C to copy the full query."), WordWrap = true,
        Multiline = true, BorderStyle = BorderStyle.None, TabStop = true, ShortcutsEnabled = true,
        ScrollBars = ScrollBars.None
    };
    private readonly Label _title = Line(L10n.T("查询模板", "Query templates"));
    private readonly Label _inputTitle = Line(L10n.T("查询内容", "Search for"));
    private readonly Label _outputTitle = Line(L10n.T("搜索指令", "Query"));
    private readonly Label _feedback = Line("");
    private readonly Label _copyHint = Line(L10n.T("Alt+C 复制", "Alt+C to copy"));
    private readonly (string Name, string Query)[] _recipes = Recipes;
    private readonly RecipeTile[] _tiles;
    private readonly FluentButton _copy, _apply, _close;
    private string _generated = "";
    private int _recipe;
    private bool _ready, _layingOut;

    internal string? QueryToApply { get; private set; }
    internal bool PinCurrent { get; private set; }
    internal bool ClearBaseline { get; private set; }
    internal Action<string> WriteClipboard { get; set; } = Clipboard.SetText;

    private static Label Line(string text) => new()
    {
        Text = text, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        UseMnemonic = false, AutoSize = false, TabStop = false
    };

    private static ThemedTextBox Field(string id, string name, string hint) => new()
    {
        Name = id, AccessibleName = name, PlaceholderText = hint, TabStop = false, MaxLength = 32767
    };

    private static FluentButton ActionButton(string name, string text, Action onClick, bool primary = false)
    {
        var button = new FluentButton
        {
            Name = name, Text = text, AccessibleName = text, AutoFit = false,
            Tone = primary ? FluentButton.ButtonTone.Primary : FluentButton.ButtonTone.Neutral
        };
        DialogStyle.Command(button);
        button.Click += (_, _) => onClick();
        return button;
    }

    internal SearchBenchDialog(Theme theme, string initial, SearchBenchSnapshot? baseline,
        SearchBenchSnapshot? current, List<string> basket, IReadOnlyList<string> selectedPaths,
        AppShell? shell = null)
    {
        _baseline = baseline;
        _snapshot = current;
        _basket = basket;
        _selectedPaths = selectedPaths;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MaximizeBox = MinimizeBox = true;
        Size = new Size(1090, 690);
        Font = theme.FontBody;
        _work.Controls.AddRange([_tools, _desk, _footer]);
        _work.SizeChanged += (_, _) => Arrange();

        _tools.Controls.Add(_title);
        _tiles = new RecipeTile[_recipes.Length];
        _recipe = _recipes.Length - 1;
        for (int i = 0; i < _recipes.Length; i++)
        {
            int index = i;
            var tile = _tiles[i] = new RecipeTile(index, _recipes[i].Name);
            tile.Click += (_, _) =>
            {
                _recipe = index;
                Generate();
                _input.FocusInput();
            };
            _tools.Controls.Add(tile);
        }
        _input.Text = initial;
        _input.TextChanged += (_, _) => Generate();
        _tools.Controls.AddRange([_inputTitle, _input, _output, _feedback]);
        _copy = ActionButton("DeskCopyExpression", L10n.T("复制", "Copy"), CopyCommand);
        _copy.AccessibleName = L10n.T("复制搜索指令 (Alt+C)", "Copy query (Alt+C)");
        _copy.Visible = false;
        _output.Controls.AddRange([_outputTitle, _code, _copyHint, _copy]);
        _copy.BringToFront();
        foreach (Control c in _output.Controls.Cast<Control>().Append(_output))
        {
            c.MouseEnter += (_, _) => RevealCopy(true);
            c.MouseLeave += (_, _) => RevealCopy(false);
            c.GotFocus += (_, _) => RevealCopy(true);
        }
        _output.Leave += (_, _) =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(() => RevealCopy(false));
        };
        _code.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C)
            {
                e.SuppressKeyPress = true;
                CopyCommand();
            }
        };
        _apply = ActionButton("DeskApply", L10n.T("应用到搜索", "Run search"), () =>
        {
            if (_generated.Length == 0) return;
            QueryToApply = _generated;
            DialogResult = DialogResult.OK;
        }, true);
        _close = ActionButton("DeskClose", L10n.T("关闭", "Close"), () => DialogResult = DialogResult.Cancel);
        _close.DialogResult = DialogResult.Cancel;
        CancelButton = _close;
        _footer.Controls.Add(_apply);
        BuildComparison();
        _footer.Controls.Add(_close);
        InstallDeskFrame(_work, shell, L10n.T("对照与收藏", "Compare & save"));
        _ready = true;
        Generate();
        SelectMode(Mode.Folders);
        Shown += (_, _) => { FitOutput(); _input.FocusInput(); };
        ResizeEnd += (_, _) => FitOutput();
    }

    private void Generate()
    {
        for (int i = 0; i < _tiles.Length; i++) _tiles[i].Selected = i == _recipe;
        bool ok = QueryComposer.TryGenerate(_input.Text, _recipes[_recipe].Query, out string generated, out string note);
        _generated = ok ? generated : "";
        _code.Text = _generated;
        FitOutput();
        _code.SelectionStart = 0;
        _code.ScrollToCaret();
        _code.AccessibleDescription = ok ? L10n.T("按 Ctrl+C 或 Alt+C 复制完整指令。", "Press Ctrl+C or Alt+C to copy the full query.") : note;
        _copy.Enabled = _apply.Enabled = ok;
        _copyHint.ForeColor = ok ? Theme.Current.TextSecondary : Theme.Current.TextMuted;
        _feedback.ForeColor = ok || string.IsNullOrWhiteSpace(_input.Text) ? Theme.Current.TextSecondary : Theme.Current.Danger;
        _feedback.Text = ok ? note : string.IsNullOrWhiteSpace(_input.Text)
            ? L10n.T("选择模板或输入要找的内容，自动生成搜索指令。", "Choose a template or type a name or filter to build a query.") : note;
        _feedback.AccessibleName = _feedback.Text;
    }

    private void FitOutput()
    {
        if (!_code.IsHandleCreated) return;
        int lines = _code.GetLineFromCharIndex(_code.TextLength) + 1;
        if (lines * _code.Font.Height <= _code.Height)
            _code.ScrollBars = ScrollBars.None;
        else if (_code.TextLength > 0)
            _code.ScrollBars = ScrollBars.Vertical;
    }

    private void RevealCopy(bool hot)
    {
        if (IsDisposed || Disposing) return;
        bool show = hot || _output.ContainsFocus || _output.ClientRectangle.Contains(_output.PointToClient(Cursor.Position));
        _copy.Visible = show;
        _copyHint.Visible = !show;
    }

    private void CopyCommand()
    {
        if (_generated.Length > 0)
            _feedback.Text = TryCopy(_generated) ? L10n.T("已复制。可直接粘贴到文件检索框。", "Copied. Paste the query in File search.") : L10n.T("剪贴板正忙，请稍后再试。", "Clipboard busy. Try again shortly.");
    }

    private bool TryCopy(string text)
    {
        try { WriteClipboard(text); return true; }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Alt | Keys.C)) { CopyCommand(); return true; }
        if (keyData == (Keys.Control | Keys.Enter) && _input.ContainsFocus) { _apply.PerformClick(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void ApplyDeskTheme()
    {
        if (!_ready) return;
        var t = Theme.Current;
        _work.BackColor = _footer.BackColor = t.Background;
        _tools.BackColor = _desk.BackColor = t.Surface;
        _output.BackColor = _code.BackColor = t.SecondarySurface;
        _code.ForeColor = t.TextPrimary;
        _code.Font = t.FontCode;
        foreach (var pane in new[] { _tools, _desk, _output, _footer })
        {
            foreach (Control c in pane.Controls)
            {
                if (c is FluentButton b) b.Font = b.Tone == FluentButton.ButtonTone.Primary ? t.FontBodyMedium : t.FontBody;
                if (c is ThemedTextBox box) { box.Font = t.FontBody; box.ApplyTheme(); }
                if (c is Label label)
                {
                    bool heading = label == _title || label == _rightTitle;
                    bool section = label == _inputTitle || label == _outputTitle;
                    label.BackColor = pane.BackColor;
                    label.ForeColor = heading || section ? t.TextPrimary : t.TextSecondary;
                    label.Font = heading ? t.FontSubtitle : section ? t.FontBodyMedium : t.FontCaption;
                }
            }
        }
        StyleResults();
        Generate();
        Arrange();
    }

    private int D(int value) => LogicalToDeviceUnits(value);

    private void Arrange()
    {
        if (!_ready || _layingOut || _work.Width < D(500) || _work.Height < D(300)) return;
        _layingOut = true;
        try
        {
            int outer = D(10), gap = D(12), h = DialogStyle.Height(this);
            int left = (int)Math.Round((_work.Width - outer*2 - gap)*.395);
            int foot = h + D(24);
            int paneHeight = _work.Height - outer - foot;
            _tools.SetBounds(outer, outer, left, paneHeight);
            int edge = _tools.Right + gap;
            _desk.SetBounds(edge, outer, _work.Width - outer - edge, paneHeight);
            _footer.SetBounds(outer, _tools.Bottom, _work.Width - outer*2, foot);
            int y = (foot + Padding.Bottom - h)/2;
            _apply.SetBounds(0, y, D(124), h);
            _close.SetBounds(_footer.Width - D(82), y, D(82), h);
            _compare.SetBounds(_close.Left - D(8) - D(112), y, D(112), h);
            ArrangeComposer(h);
            ArrangeResults(h);
        }
        finally { _layingOut = false; }
    }

    private void ArrangeComposer(int h)
    {
        int pad = D(16), gap = D(8), w = _tools.Width - 2 * pad;
        bool compact = _tools.Height < D(490);
        int top = compact ? D(10) : pad;
        _title.SetBounds(pad, top, w, h);
        int bottom = _tools.Height - top;
        int note = D(40);
        _feedback.SetBounds(pad, bottom - note, w, note);
        int output = Math.Clamp(_tools.Height / 5, D(compact ? 86 : 96), D(150));
        _output.SetBounds(pad, _feedback.Top - D(4) - output, w, output);
        _copy.SetBounds(w - D(82), D(4), D(76), h);
        _copyHint.SetBounds(w - D(112), _copy.Top, D(100), h);
        _copyHint.TextAlign = ContentAlignment.MiddleRight;
        _outputTitle.SetBounds(D(12), _copy.Top, _copyHint.Left - D(16), h);
        _code.SetBounds(D(12), _copy.Bottom + D(2), w - D(20), _output.Height - _copy.Bottom - D(9));
        _input.SetBounds(pad, _output.Top - gap - h, w, h);
        _inputTitle.SetBounds(pad, _input.Top - D(29), w, D(26));
        int start = _title.Bottom + gap, rows = _inputTitle.Top - gap - start;
        for (int i = 0; i < _tiles.Length; i++)
        {
            int col = i % 2, row = i / 2;
            int x = col * ((w + gap) / 2);
            int y = (rows + gap) * row / 3;
            _tiles[i].SetBounds(pad+x, start+y, (col == 0 ? (w-gap)/2 : w-x),
                (rows+gap)*(row+1)/3 - gap - y);
        }
    }
}
