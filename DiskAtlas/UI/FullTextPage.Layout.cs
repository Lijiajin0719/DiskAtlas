using System.Drawing.Drawing2D;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class FullTextPage
{
    private LiveSplitFrame? _mainResizeFrame, _findResizeFrame;

    private int D(int n) => (int)Math.Round(n * Math.Max(96, DeviceDpi) / 96d);
    private static int Measure(Control c) => TextMetrics.Width(c.Text, c.Font);
    private int PlaceRight(Control item, int right, int y, int h, int width, int gap)
    {
        item.SetBounds(right - width, y, width, h);
        return right - width - gap;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        LayoutPage();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (_layoutReady) ApplyTheme();
    }

    private bool Tight => Height < D(408);
    private bool Short => Height < D(620);
    private void LayoutPage()
    {
        if (!_layoutReady || _layingOut || IsDisposed || Width < D(360) || Height < D(240)) return;
        _layingOut = true;
        try
        {
            int margin = D(Width < D(820) ? 10 : 18);
            int end = Width - margin;
            int w = end - margin;
            bool wide = w >= D(890);
            var pad = new Padding(margin, D(Tight ? 1 : 12), margin, D(Tight ? 2 : 6));
            if (_header.Padding != pad) _header.Padding = pad;
            string caption = Tight ? string.Empty : _headerCaption;
            if (_header.Subtitle != caption) _header.Subtitle = caption;
            _header.SetBounds(0, 0, Width, _header.PreferredHeight);
            int titleH = Ui.MeasureHeight(_shell.Theme.FontTitle);
            int titleW = Ui.MeasureWidth(_header.Title, _shell.Theme.FontTitle);
            int syncW = Measure(_syncBtn) + D(20);
            int rebuildW = Measure(_rebuildBtn) + D(20);
            bool wrapActions = w < titleW + syncW + rebuildW + D(34);
            int chipH = Math.Min(D(28), titleH + 4);
            int chipY = wrapActions ? _header.Bottom : pad.Top + Math.Max(0, (titleH + 2 - chipH) / 2);
            int x = PlaceRight(_rebuildBtn, end, chipY, chipH, rebuildW, D(8));
            x = PlaceRight(_syncBtn, x, chipY, chipH, syncW, D(8));
            int reserve = wrapActions ? 0 : titleW + D(12);
            int pill = Math.Min(Math.Max(0, x - margin - reserve), Math.Min(w / 3, Measure(_indexStatus) + D(37)));
            _indexChip.SetBounds(x - pill, chipY, pill, chipH);
            _indexStatus.SetBounds(D(24), 2, Math.Max(0, pill - D(32)), chipH - 4);
            int tabsY = Math.Max(_header.Bottom, chipY + chipH) + D(Tight ? 1 : 2);
            _tabsBar.SetBounds(margin, tabsY, w, Math.Max(_tabsBar.Height, D(23)));
            LayoutTabs();
            int inset = D(wide ? 17 : 11);
            int left = inset, right = w - inset;
            int rowTop = D(Tight ? 6 : Short ? 9 : 15);
            int hero = D(Tight ? 32 : Short ? 38 : 44);
            int sub = rowTop + hero + D(Tight ? 4 : Short ? 6 : 11);
            int filterW = _toggleColumns.MeasureContentWidth() + D(3);
            int scopeW = D(152), typeW = scopeW;
            int checkW = _regex.MeasureContentWidth() + _reverse.MeasureContentWidth()
                + _mixed.MeasureContentWidth() + _fuzzy.MeasureContentWidth() + D(9);
            int open = right-left-scopeW-typeW-D(16)-checkW-filterW-D(39);
            bool wrap = open < D(142);
            int checkY = sub + (wrap ? D(Tight ? 25 : Short ? 29 : 36) : 0);
            int h = checkY + D(Tight ? 30 : Short ? 35 : 43);
            _searchCard.SetBounds(margin, _tabsBar.Bottom + D(Short ? 4 : 8), w, h);
            x = PlaceRight(_advanced, right, rowTop, hero, Math.Max(D(93), Measure(_advanced)+D(28)), D(9));
            x = PlaceRight(_go, x, rowTop, hero, Math.Max(D(81), Measure(_go)+D(42)), D(9));
            _searchBox.SetBounds(left, rowTop, Math.Max(1,x-left), hero);
            int rowH = D(Tight ? 24 : Short ? 26 : 30);
            _scope.SetCommandHeight(rowH);
            _scope.SetBounds(left, sub, scopeW, rowH);
            _type.SetCommandHeight(rowH);
            _type.SetBounds(_scope.Right+D(8), sub, typeW, rowH);
            int nameX = _type.Right+D(8);
            _nameFrame.SetBounds(nameX, sub, Math.Max(1, wrap ? right-nameX : Math.Min(D(248),open)), rowH);
            _separator.Visible = !wrap;
            _separator.SetBounds(_nameFrame.Right+D(10), sub+(rowH-D(18))/2, 1, D(18));
            int checkX = wrap ? left : _separator.Right+D(12);
            foreach (var c in new[] { _regex, _reverse, _mixed, _fuzzy })
            {
                c.SetBounds(checkX, checkY, c.MeasureContentWidth(), rowH);
                checkX = c.Right+D(3);
            }
            PlaceRight(_toggleColumns, right, checkY, Math.Min(D(28),rowH), filterW, 0);
            LayoutSummary();
            int y = _floatButton.Bottom + D(Tight ? 3 : Short ? 5 : 10);
            _workHost.SetBounds(margin, y, w, Math.Max(0, Height - y - D(Short ? 6 : 10)));
            LayoutWorkspace();
        }
        finally { _layingOut = false; }
    }

    private void LayoutTabs()
    {
        if (!_layoutReady) return;
        int w = _tabsBar.Width;
        int rowH = D(Tight ? 23 : Short ? 29 : 34);
        int pad = D(2);
        int innerW = Math.Max(1, w - 2 * pad);
        bool sideBySide = innerW >= D(760);
        int tabW = sideBySide ? Math.Min(D(240), innerW / 3) : innerW;
        _tabs.SetBounds(pad, 0, tabW, rowH);
        int statusX = sideBySide ? _tabs.Right + D(8) : pad;
        int statusY = sideBySide ? 0 : rowH + D(2);
        int btnSz = D(Tight ? 22 : 26);
        int btnGap = D(8);
        int statusW = Math.Max(1, w - statusX - pad - btnSz - btnGap);
        int minH = sideBySide ? rowH : D(21);
        int statusH = WrappedHeight(_status.Text, statusW, minH);
        if (_progressActive)
        {
            statusH = Math.Max(statusH, WrappedHeight(_progressText, statusW, minH));
            statusH = Math.Max(statusH, WrappedHeight(_statusLine.LastResult, statusW, minH));
        }
        _status.SetBounds(statusX, statusY, statusW, statusH);
        int btnY = statusY + Math.Max(0, (statusH - btnSz) / 2);
        _detailBtn.SetBounds(w - pad - btnSz, btnY, btnSz, btnSz);
        int barH = Math.Max(rowH, Math.Max(_status.Bottom, _detailBtn.Bottom));
        if (_tabsBar.Height != barH) _tabsBar.Height = barH;
        _tabsBar.Dividers = [barH - 1];
    }

    private int WrappedHeight(string text, int width, int minimum)
    {
        if (string.IsNullOrEmpty(text)) return minimum;
        return Math.Max(minimum, TextRenderer.MeasureText(text, _status.Font,
            new Size(Math.Max(1, width), int.MaxValue),
            TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl | TextFormatFlags.WordBreak).Height + D(3));
    }

    private void LayoutSummary()
    {
        if (!_layoutReady) return;
        int y = _searchCard.Bottom + D(Tight ? 3 : Short ? 5 : 10), h = D(Tight ? 26 : 28), left = _searchCard.Left + D(2);
        int x = PlaceRight(_floatButton, _searchCard.Right-D(2), y, h, Measure(_floatButton)+D(22), D(8));
        bool small = _searchCard.Width < D(L10n.IsEnglish ? 670 : 548);
        _tools.Visible = small;
        if (small) x = PlaceRight(_tools, x, y, h, D(32), D(8));
        foreach (var b in new[] { _histBtn, _bmBtn, _exportBtn })
        {
            b.Visible = !small;
            if (!small) x = PlaceRight(b, x, y, h, Measure(b)+D(22), D(8));
        }
        int sw = Measure(_sort)+TextMetrics.Width(_sort.Caption,_sort.Font)+D(44);
        _resultCount.SetBounds(left, y, Math.Min(Measure(_resultCount)+D(2), Math.Max(0,x-sw-left-D(12))), h);
        int info = Math.Max(0, Math.Min(Math.Min(Measure(_selection)+D(2), D(312)), x-sw-_resultCount.Right-D(14)));
        _selection.SetBounds(_resultCount.Right+D(6), y, info, h);
        _sort.SetBounds(_selection.Right+D(8), y+(h-D(26))/2, sw, D(26));
    }

    private void HookSplitter()
    {
        _splitter.AccessibleName = L10n.T("调整结果与预览宽度", "Resize results and preview");
        _splitter.GetWidth = () => _gridCard.Width;
        _splitter.DragStateChanged += dragging =>
        {
            if (dragging)
            {
                _beforeDrag = _preferredWidth;
                _cancelled = false;
                _mainResizeFrame?.Dispose();
                _mainResizeFrame = new LiveSplitFrame(_workHost);
            }
            else
            {
                _mainResizeFrame?.Dispose();
                _mainResizeFrame = null;
                if (!_cancelled) SavePreviewSize();
            }
        };
        _splitter.DragCancelled += () => { _cancelled = true; ResizePreview(_beforeDrag); };
        _splitter.WidthChanged += width => ResizePreview(WidthForLeft(width));
        _splitter.KeyboardWidthRequested += width => { ResizePreview(WidthForLeft(width)); SavePreviewSize(); };
        _splitter.ResetRequested += () => { ResizePreview(null); SavePreviewSize(); };

        _previewSplitter.AccessibleName = L10n.T("调整文档预览与查找区域高度", "Resize document preview and find area");
        _previewSplitter.GetWidth = () => _previewSplitter.Top;
        _previewSplitter.WidthChanged += MovePreviewDivider;
        _previewSplitter.KeyboardWidthRequested += y => { MovePreviewDivider(y); SavePreviewSize(); };
        _previewSplitter.ResetRequested += () => { LayoutFindHeight(null); SavePreviewSize(); };
        _previewSplitter.DragStateChanged += dragging =>
        {
            if (dragging)
            {
                _beforeFindDrag = _preferredFindHeight;
                _findDragCancelled = false;
                _findResizeFrame?.Dispose();
                _findResizeFrame = new LiveSplitFrame(_previewCard);
            }
            else
            {
                _findResizeFrame?.Dispose();
                _findResizeFrame = null;
                if (!_findDragCancelled) SavePreviewSize();
            }
        };
        _previewSplitter.DragCancelled += () =>
        {
            _findDragCancelled = true;
            LayoutFindHeight(_beforeFindDrag);
        };
    }

    private int RightPane(int? requested = null)
    {
        int space = Math.Max(0, _workHost.Width-D(12));
        int min = Math.Min(D(220), space * 34 / 100);
        int max = space - Math.Min(D(270), space * 44 / 100);
        int preferred = requested ?? (_preferredWidth.HasValue
            ? (int)Math.Round(_preferredWidth.Value * DeviceDpi / 96d) : (int)Math.Round(space / 2.55));
        return Math.Clamp(preferred, min, max);
    }

    private double WidthForLeft(int left) => RightPane(_workHost.Width-D(12)-left)*96d/DeviceDpi;
    private void SavePreviewSize()
    {
        if (IsDisposed || Disposing) return;
        int width = (int)Math.Round(_preferredWidth ?? 420);
        int height = (int)Math.Round(_preferredFindHeight ?? 0);
        if (_shell.Config.FullTextPreviewWidth == width && _shell.Config.FullTextFindHeight == height) return;
        _shell.Config.FullTextPreviewWidth = width;
        _shell.Config.FullTextFindHeight = height;
        try { _shell.Config.Save(Paths.ConfigFile); }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void ResizePreview(double? width)
    {
        _preferredWidth = width;
        if (RightPane() == _previewCard.Width) return;
        if (_mainResizeFrame is { } frame)
            frame.Commit(_workHost.ClientRectangle, LayoutWorkspace);
        else
            LayoutWorkspace();
    }

    private void LayoutWorkspace()
    {
        if (!_layoutReady || _workHost.Width <= D(12) || _workHost.Height <= 0) return;
        int w = _workHost.Width, h = _workHost.Height;
        int right = RightPane(), left = w-right-D(12);
        _gridCard.SuspendLayout();
        _previewCard.SuspendLayout();
        try
        {
            _gridCard.SetBounds(0, 0, left, h);
            _splitter.SetBounds(left, 0, D(12), h);
            _previewCard.SetBounds(w - right, 0, right, h);
            LayoutResultPane(left, h);
            LayoutPreview(right, h);
        }
        finally
        {
            _previewCard.ResumeLayout(false);
            _gridCard.ResumeLayout(false);
        }
    }

    private void LayoutResultPane(int left, int h)
    {
        int title = D(Tight ? 25 : 34), filters = _columnsVisible ? D(Tight ? 30 : 38) : 0;
        _gridCard.HeaderHeight = title;
        int foot = D(Tight ? 28 : 34), end = h - foot;
        int start = title + filters + 1;
        _grid.SetBounds(1, start, Math.Max(0,left-2), Math.Max(0,end-start));
        if (!_gridCard.Dividers.AsSpan().SequenceEqual([title, start - 1, end]))
        {
            _gridCard.Dividers = [title, start - 1, end];
            _gridCard.Invalidate();
        }
        SyncColumnFilters();
        int x = left-D(12);
        bool pages = _lastQuery != null && _lastTotal > _lastQuery.PageSize;
        bool showTools = left >= D(L10n.IsEnglish ? 400 : 300) && (!pages || left >= D(480));
        _footHistory.Visible = _footBookmarks.Visible = _footExport.Visible = showTools;
        if (showTools)
        {
            x = PlaceRight(_footHistory, x, end + D(3), foot-D(6), Measure(_footHistory)+D(22), D(4));
            x = PlaceRight(_footBookmarks, x, end + D(3), foot-D(6), Measure(_footBookmarks)+D(22), D(4));
            x = PlaceRight(_footExport, x, end + D(3), foot-D(6), Measure(_footExport)+D(22), D(4));
        }
        _pagePrev.Visible = _pageNext.Visible = _pageLabel.Visible = pages;
        if (pages)
        {
            int page = _lastQuery!.Page, count = (_lastTotal - 1) / _lastQuery.PageSize + 1;
            _pageLabel.Text = $"{page+1} / {count}";
            _pagePrev.Enabled = page > 0;
            _pageNext.Enabled = page+1 < count;
            x = PlaceRight(_pageNext, x, end+D(3), foot-D(6), D(26), 0);
            x = PlaceRight(_pageLabel, x, end+D(3), foot-D(6), Measure(_pageLabel)+D(6), 0);
            x = PlaceRight(_pagePrev, x, end+D(3), foot-D(6), D(26), D(6));
        }
        _footLabel.SetBounds(D(12), end+1, Math.Max(0,x-D(12)), foot-3);
    }

    private void SyncColumnFilters()
    {
        if (!_layoutReady || _grid.ClientSize.Width < 50) return;
        int w = _grid.ClientSize.Width;
        foreach (Control c in _grid.Controls)
            if (c is VScrollBar && c.Visible) w -= c.Width;
        if (w < 50) return;
        ReadOnlySpan<int> stops = [30,50,72,84,100];
        int x = 0;
        for (int i=0; i<5; i++)
        {
            int next = w * stops[i] / 100;
            int col = next-x;
            if (_grid.Columns[i].Width != col) _grid.Columns[i].Width = col;
            int pad = Math.Min(D(9), Math.Max(D(3), (col-Measure(_colTitles[i]))/2));
            _colTitles[i].SetBounds(1+x+pad, 1, Math.Max(1,col-pad-D(i == 4 ? 12 : 2)), _gridCard.HeaderHeight-1);
            int inset = D(w < D(440) ? 3 : 6);
            _filters[i].SetBounds(1+x+inset, _gridCard.HeaderHeight+D(Tight ? 3 : 5), Math.Max(1,col-inset*2), D(Tight ? 24 : 28));
            x = next;
        }
    }

    private readonly record struct FindLayout(int Head, int Gap, int Grip, int Find, int Match,
        int PaddedBottom, int MinimumDivider, int MaximumDivider, bool Compact, bool Tiny);

    private FindLayout FindMetrics(int h)
    {
        bool compact = h < D(350);
        bool tiny = h < D(225);
        int head = D(tiny ? 35 : compact ? 50 : 88);
        int gap = D(tiny ? 4 : compact ? 6 : 12);
        int grip = D(10), find = D(compact ? 36 : 43), match = D(compact ? 26 : 34);
        int paddedBottom = h - D(7);
        int last = Math.Max(0, paddedBottom - grip - find);
        // Prefer one complete match row and a legible preview. On the smallest window
        // the document and its find field take priority over the optional result list.
        int first = Math.Min(last, head + gap * 2 + D(tiny ? 22 : compact ? 34 : 46));
        int withRow = last - match - _matches.ItemHeight;
        if (withRow - first >= D(16)) last = withRow;
        return new FindLayout(head, gap, grip, find, match, paddedBottom, first, last, compact, tiny);
    }

    private int DividerY(FindLayout m)
    {
        int bottom = _preferredFindHeight is { } logical
            ? (int)Math.Round(logical * Math.Max(96, DeviceDpi) / 96d)
            : m.Find + m.Match + _matches.ItemHeight * Math.Clamp(_matchesInContent.Count, 1, 4);
        int ideal = m.PaddedBottom - m.Grip - bottom;
        int min = _preferredFindHeight.HasValue ? m.MinimumDivider
            : m.MinimumDivider + Math.Min(D(28), (m.MaximumDivider - m.MinimumDivider) / 2);
        return FullTextFocus.LimitDivider(ideal, min, m.MaximumDivider, _preview);
    }

    private void MovePreviewDivider(int y)
    {
        var metrics = FindMetrics(_previewCard.Height);
        int top = Math.Clamp(y, metrics.MinimumDivider, metrics.MaximumDivider);
        if (top == _previewSplitter.Top) return;
        LayoutFindHeight((metrics.PaddedBottom - metrics.Grip - top) * 96d / Math.Max(96, DeviceDpi));
    }

    private void LayoutFindHeight(double? height)
    {
        _preferredFindHeight = height;
        if (_previewCard.Height <= 0 || _previewSplitter.Top == DividerY(FindMetrics(_previewCard.Height))) return;
        var metrics = FindMetrics(_previewCard.Height);
        void MoveBody()
        {
            _previewCard.SuspendLayout();
            try { LayoutPreviewBody(_previewCard.Width, metrics); }
            finally { _previewCard.ResumeLayout(false); }
        }
        if (_findResizeFrame is { } frame)
            frame.Commit(Rectangle.FromLTRB(0, metrics.Head, _previewCard.Width, _previewCard.Height), MoveBody);
        else
            MoveBody();
    }

    private void LayoutPreview(int w, int h)
    {
        var m = FindMetrics(h);
        int pad = D(m.Compact ? 9 : 14), top = D(m.Compact ? 3 : 12);
        int x = PlaceRight(_more, w-pad, top, D(28), D(28), D(10));
        x = PlaceRight(_open, x, top, D(28), D(28), D(10));
        x = PlaceRight(_detach, x, top, D(28), D(28), D(10));
        _previewTitle.SetBounds(pad,D(m.Compact ? 5 : 12),Math.Max(1,x-pad),D(20));
        _previewPath.Visible = !m.Tiny;
        _previewPath.SetBounds(pad,D(m.Compact ? 27 : 33),Math.Max(1,x-pad),D(18));
        _badge.Visible = _metadata.Visible = !m.Compact;
        _badge.SetBounds(pad,D(59),D(32),D(19));
        _metadata.SetBounds(_badge.Right+D(8),D(59),Math.Max(1,w-_badge.Right-pad-D(8)),D(19));
        LayoutPreviewBody(w, m);
    }

    private void LayoutPreviewBody(int w, FindLayout m)
    {
        int pad = D(m.Compact ? 9 : 14);
        int divider = DividerY(m);
        _previewSplitter.SetBounds(1, divider, Math.Max(0, w - 2), m.Grip);
        _previewSplitter.Visible = m.MaximumDivider > m.MinimumDivider;
        int findTop = divider + m.Grip;
        int matchTop = findTop + m.Find;
        int y = findTop + (m.Find-D(30))/2;
        bool small = w < D(266);
        _findPrev.Text = small ? "‹" : L10n.T("上一个", "Prev");
        _findNext.Text = small ? "›" : L10n.T("下一个", "Next");
        int fw = D(small ? 28 : w < D(320) ? 52 : 58);
        int x = PlaceRight(_findNext, w-D(12), y, D(30), fw, D(6));
        x = PlaceRight(_findPrev, x, y, D(30), fw, D(6));
        _findFrame.SetBounds(D(12),y,Math.Max(1,x-D(12)),D(30));
        int listHeight = Math.Max(0, m.PaddedBottom - matchTop - m.Match);
        bool showMatches = listHeight >= _matches.ItemHeight;
        _matchHeader.Visible = _matchCount.Visible = _matches.Visible = showMatches;
        _matchHeader.SetBounds(pad, matchTop+1, Measure(_matchHeader)+D(2), m.Match-2);
        _matchCount.SetBounds(_matchHeader.Right+D(7),matchTop+1, Math.Max(1,w-_matchHeader.Right-pad-D(7)),m.Match-2);
        _matches.SetBounds(D(10),matchTop+m.Match, Math.Max(1,w-D(20)),listHeight);
        ReadOnlySpan<int> dividers = showMatches ? [m.Head, matchTop] : [m.Head];
        if (!_previewCard.Dividers.AsSpan().SequenceEqual(dividers))
        {
            _previewCard.Dividers = dividers.ToArray();
            _previewCard.Invalidate();
        }
        FullTextFocus.SetPreviewBounds(_preview, pad, m.Head+m.Gap, Math.Max(1,w-pad*2), Math.Max(0,divider-m.Head-m.Gap*2));
    }
}
