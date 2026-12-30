using System.Drawing.Drawing2D;
using DiskAtlas.Core;
using DiskAtlas.Core.Content;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

public sealed partial class FloatingCommandPanel
{
    private const int QuickContentLimit = 30;
    private FloatingSearchModeButton _modeButton = null!;
    private ContextMenuStrip? _modeMenu;
    private bool _contentMode;
    private volatile bool _waitingForContent;

    private static string ModeLabel(bool content) => content
        ? L10n.T("全文搜索", "Full text")
        : L10n.T("文件检索", "File name");

    private void InitSearchMode()
    {
        _modeButton = new FloatingSearchModeButton();
        _modeButton.Click += (_, _) => ShowModeMenu();
        _searchBox.SetPrefix(_modeButton);
        _shell.Service.Content.Changed += OnContentIndexChanged;
    }

    private void RefreshModeChrome()
    {
        var label = ModeLabel(_contentMode);
        _modeButton.Text = label;
        _modeButton.AccessibleName = L10n.T("搜索方式：", "Search mode: ") + label;
        _modeButton.AccessibleDescription = L10n.T("按 Alt+向下键切换搜索方式", "Press Alt+Down to change search mode");
        _modeButton.ContentMode = _contentMode;
        _modeButton.Font = _shell.Theme.FontBodyMedium;
        _modeButton.BackColor = _searchBox.PrefixBackdrop;
        _modeButton.Invalidate();
        _searchBox.InputAccessibleName = _contentMode
            ? L10n.T("全文搜索关键词", "Full-text query")
            : L10n.T("文件搜索表达式", "File search query");
        _searchBox.PlaceholderText = _contentMode
            ? L10n.T("在文档正文中搜索", "Search document text")
            : L10n.T("输入文件名、通配符或表达式", "File name, wildcard, or query");
        _searchBox.RefreshPrefixLayout();
    }

    private void ShowModeMenu()
    {
        if (_modeMenu?.Visible == true)
        {
            _modeMenu.Close();
            return;
        }

        if (_modeMenu is null)
        {
            _modeMenu = ThemedMenus.Apply(new ContextMenuStrip());
            _modeMenu.AccessibleName = L10n.T("搜索方式", "Search mode");
            _modeMenu.Opened += (_, _) =>
            {
                _modeButton.MenuOpen = true;
                _outsideProbe.Stop();
            };
            _modeMenu.Closed += (_, e) =>
            {
                _modeButton.MenuOpen = false;
                if (Disposing || RecreatingHandle || !Visible) return;
                if (e.CloseReason is ToolStripDropDownCloseReason.ItemClicked or ToolStripDropDownCloseReason.Keyboard)
                {
                    BeginInvoke(() =>
                    {
                        if (!IsDisposed && Visible) _searchBox.RestoreFocusQuietly();
                    });
                }
                else if (e.CloseReason is ToolStripDropDownCloseReason.AppClicked or ToolStripDropDownCloseReason.AppFocusChange
                    && !Bounds.Contains(Cursor.Position))
                {
                    _outsideProbe.Start();
                }
            };
            for (int i = 0; i < 2; i++)
            {
                bool mode = i != 0;
                var item = new TintedMenuItem(ModeLabel(mode)) { Glyph = mode ? AppIcon.Doc : AppIcon.File };
                item.Click += (_, _) => SelectSearchMode(mode);
                _modeMenu.Items.Add(item);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            var item = (TintedMenuItem)_modeMenu.Items[i];
            item.Text = ModeLabel(i != 0);
            item.Checked = _contentMode == (i != 0);
        }
        _modeMenu.Show(_modeButton, new Point(0, _modeButton.Height + Px(4)));
    }

    private void SelectSearchMode(bool content)
    {
        if (_contentMode == content) return;
        _contentMode = content;
        RefreshModeChrome();
        RunSearch(_searchBox.TextValue);
    }

    private void OnContentIndexChanged()
    {
        if (!_waitingForContent) return;
        try { _uiContext.Post(_ => RefreshContentIfWaiting(), null); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.InvalidAsynchronousStateException) { }
    }

    private void RefreshContentIfWaiting()
    {
        if (IsDisposed || Disposing || !Visible || !_contentMode || !_waitingForContent
            || _shell.Service.Engine.TotalNodes == 0) return;
        var content = _shell.Service.Content;
        if (content.HasIndex && (content.IndexedDocs > 0 || !content.IsBusy)) RunSearch(_searchBox.TextValue);
    }

    private void DisposeSearchMode()
    {
        _shell.Service.Content.Changed -= OnContentIndexChanged;
        _modeMenu?.Dispose();
        _modeMenu = null;
    }

    private void ShowContentState(string title, string detail)
    {
        _list.SetPlaceholder(title, detail);
        _detail.SetHint(L10n.T("在主窗口查看全文搜索", "Open the full-text page for more options"));
        SetStatus(title);
    }

    private void RunContentSearch(string queryText)
    {
        var query = queryText.Trim();
        var service = _shell.Service;
        var index = service.Content;
        ClearResults();

        if (!_shell.Config.ContentIndexEnabled)
        {
            ShowContentState(L10n.T("文字索引已停用", "Text index is disabled"),
                L10n.T("在 DiskAtlas 设置中启用文字索引", "Enable text indexing in DiskAtlas Settings"));
            return;
        }

        if (query.Length == 0)
        {
            ShowContentState(L10n.T("在文档中查找", "Search in documents"),
                L10n.T("输入正文中的词句，查找包含它的文档", "Enter words or a phrase from the document text"));
            return;
        }

        if (!index.HasIndex || (index.IsBusy && index.IndexedDocs == 0) || service.Engine.TotalNodes == 0)
        {
            _waitingForContent = true;
            ShowContentState(index.IsBusy ? L10n.T("正在建立文字索引…", "Building text index…")
                : L10n.T("文字索引未就绪", "Text index not ready"),
                L10n.T("在主窗口的全文搜索页查看索引状态", "Check the index status on the Full Text Search page"));
            return;
        }

        ShowContentState(L10n.T("正在搜索正文…", "Searching document text…"),
            L10n.T("输入新关键词可替换这次搜索", "Type a new keyword to replace this search"));
        var request = _searchCts = new CancellationTokenSource();
        var token = request.Token;
        QueueSearch(() =>
        {
            List<SearchHit>? hits = null;
            List<FloatingTextSnippet>? snippets = null;
            double elapsed = 0;
            int total = 0;
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var lease = _shell.Searches.Begin();
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = index.Search(new ContentQuery { Text = query, PageSize = QuickContentLimit },
                    service.Engine, service.Search, token);
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(result.Error))
                {
                    error = result.Error;
                }
                else
                {
                    hits = new List<SearchHit>(result.Hits.Count);
                    snippets = new List<FloatingTextSnippet>(result.Hits.Count);
                    var terms = ContentText.ExtractTerms(ContentText.ParseQuery(query));
                    foreach (var hit in result.Hits)
                    {
                        token.ThrowIfCancellationRequested();
                        hits.Add(new SearchHit
                        {
                            Path = hit.Path,
                            Name = hit.Name,
                            Letter = hit.Volume,
                            NodeIndex = hit.NodeIndex,
                            Node = new FileNode
                            {
                                Frn = hit.Frn, Size = hit.Size, Modified = hit.ModifiedFileTime,
                                Flags = NodeFlags.SizeKnown
                            }
                        });
                        snippets.Add(new FloatingTextSnippet(hit.Snippet, terms));
                    }
                    elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    total = result.Total;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { error = ex.Message; }

            try { _uiContext.Post(_ => Complete(), null); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.InvalidAsynchronousStateException)
            {
                request.Dispose();
            }

            void Complete()
            {
                using (request)
                {
                    if (!ReferenceEquals(request, _searchCts)) return;
                    _searchCts = null;
                    if (IsDisposed || Disposing || !Visible || !_contentMode || token.IsCancellationRequested) return;

                    if (error is not null || hits is null)
                    {
                        ShowContentState(L10n.T("全文搜索未完成", "Full-text search incomplete"),
                            error ?? L10n.T("请稍后重试", "Try again shortly"));
                    }
                    else if (hits.Count == 0)
                    {
                        ShowContentState(L10n.T("没有匹配的文档", "No matching documents"),
                            L10n.T("换个词句，或在主窗口调整条件", "Try another phrase or refine the query in the app"));
                    }
                    else
                    {
                        _hits = hits;
                        _list.SetHits(hits, snippets);
                        string count = total > QuickContentLimit
                            ? L10n.T($"{hits.Count}/{total:N0} 篇", $"{hits.Count}/{total:N0} docs")
                            : L10n.T($"{hits.Count} 篇文档", $"{hits.Count} documents");
                        SetStatus($"{count} · {elapsed:0.#} ms");
                    }
                }
            }
        });
    }
}

internal sealed class FloatingSearchModeButton : Button
{
    private bool _hover;
    private bool _open;
    public bool ContentMode { get; set; }
    public bool MenuOpen
    {
        get => _open;
        set { _open = value; Invalidate(); }
    }

    public FloatingSearchModeButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.ButtonDropDown;
        TabIndex = 0;
    }

    private int Px(int n) => LogicalToDeviceUnits(n);

    public override Size GetPreferredSize(Size proposedSize) =>
        new(TextMetrics.Width(Text, Font, noPadding: true) + Px(66), Px(32));

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        var box = Rectangle.Inflate(ClientRectangle, -1, -1);
        using var fill = new SolidBrush(_hover || _open ? theme.PrimarySubtleStrong : theme.PrimarySubtle);
        Theme.FillRoundedRectangle(g, fill, box, Px(6));
        if (Focused && ShowFocusCues)
        {
            using var stroke = new Pen(theme.BorderFocus);
            Theme.DrawRoundedRectangle(g, stroke, Rectangle.Inflate(box, -1, -1), Px(5));
        }

        Color ink = theme.PrimaryHover;
        int gutter = Px(8);
        int side = Px(16);
        int y = (Height - side) / 2;
        Icons.Draw(g, ContentMode ? AppIcon.Doc : AppIcon.File, new Rectangle(gutter, y, side, side), ink);
        int arrowLeft = Width - gutter - side;
        var state = g.Save();
        if (_open)
        {
            g.TranslateTransform(2f * (arrowLeft + side / 2f), Height);
            g.RotateTransform(180);
        }
        Icons.Draw(g, AppIcon.ChevronDown, new Rectangle(arrowLeft, y, side, side), ink);
        g.Restore(state);

        int left = gutter + side + Px(5);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Math.Max(1, arrowLeft - left - Px(5)), Height), ink,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class FloatingTextSnippet
{
    private readonly (int Offset, int Length)[] _matches;
    public string Text { get; }

    public FloatingTextSnippet(string snippet, IReadOnlyList<string> terms)
    {
        int First(string term) => term.Length == 0 ? -1 : snippet.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        int centre = terms.Select(First).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = Math.Max(0, centre - 14);
        if (start > 0 && char.IsLowSurrogate(snippet[start])) start--;
        Text = start > 0 ? "…" + snippet[start..] : snippet;
        var matches = new List<(int Offset, int Length)>();
        foreach (var term in terms)
        {
            if (term.Length == 0) continue;
            int offset = 0;
            while ((offset = Text.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                matches.Add((offset, term.Length));
                offset += term.Length;
            }
        }
        _matches = matches.OrderBy(m => m.Offset).ThenByDescending(m => m.Length).ToArray();
    }

    public void Paint(Graphics g, Theme theme, Rectangle bounds)
    {
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        var font = theme.FontCaption;
        using var highlight = new SolidBrush(theme.HighlightBack);
        int pos = 0, x = bounds.Left;
        foreach (var (offset, len) in _matches)
        {
            if (offset < pos || x >= bounds.Right) continue;
            if (!DrawSegment(pos, offset - pos, false) || !DrawSegment(offset, len, true)) return;
            pos = offset + len;
        }
        if (pos < Text.Length && x < bounds.Right)
        {
            TextRenderer.DrawText(g, Text[pos..], font,
                new Rectangle(x, bounds.Top, bounds.Right - x, bounds.Height),
                theme.TextSecondary, flags | TextFormatFlags.EndEllipsis);
        }
        return;

        bool DrawSegment(int offset, int length, bool accent)
        {
            if (length == 0) return true;
            string run = Text.Substring(offset, length);
            int width = TextMetrics.Width(run, font, noPadding: true);
            int visibleWidth = Math.Max(0, Math.Min(bounds.Right - x, width));
            if (visibleWidth == 0) return false;
            Rectangle box = new(x, bounds.Top, visibleWidth, bounds.Height);
            if (accent) g.FillRectangle(highlight, Rectangle.Inflate(box, 0, -1));
            TextRenderer.DrawText(g, run, font, box, accent ? theme.HighlightText : theme.TextSecondary,
                flags | (width > visibleWidth ? TextFormatFlags.EndEllipsis : 0));
            x += width;
            return x < bounds.Right;
        }
    }
}
