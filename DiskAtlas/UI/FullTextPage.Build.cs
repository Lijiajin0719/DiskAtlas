using System.Drawing.Drawing2D;
using DiskAtlas.Core;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class FullTextPage
{
    private void BuildLayout()
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        BackColor = _shell.Theme.Background;
        _header.Title = L10n.T("全文搜索", "Full-text search");
        _headerCaption = L10n.T("在已索引文档的正文中搜索文字；文件名、路径和修改时间实时取自文件检索索引",
            "Search document contents. File names, paths and dates come from the file index.");
        _indexStatus.Text = L10n.T("文字索引：尚未建立", "Text index: not built");
        _indexChip.Controls.Add(_indexStatus);
        _syncBtn.Text = L10n.T("更新文字索引", "Update text index");
        _rebuildBtn.Text = L10n.T("重建", "Rebuild");
        _syncBtn.Click += async (_, _) => await StartSyncAsync(false);
        _rebuildBtn.Click += async (_, _) => await StartSyncAsync(true);
        _indexStatus.TextChanged += (_, _) => { _tips.SetToolTip(_indexChip, _indexStatus.Text); LayoutPage(); };
        _tabs.Titles = _tabStates.Select(t => t.Title).ToList();
        _tabs.Selected += SwitchTab;
        _tabs.CloseRequested += CloseTab;
        _tabs.AddRequested += AddTab;
        _tabs.ContextRequested += ShowTabMenu;
        _status.TextAlign = ContentAlignment.MiddleRight;
        _status.Text = IdlePrompt;
        _status.AccessibleRole = AccessibleRole.StaticText;
        _tips.SetToolTip(_status, _status.Text);
        _status.TextChanged += (_, _) => { _tips.SetToolTip(_status, _status.Text); LayoutPage(); };
        _detailBtn.Click += (_, _) => ToggleIndexingDetails();
        _tips.SetToolTip(_detailBtn, L10n.T("查看正在建立、已建立与未建立索引的实时文件清单", "Open live indexing details window"));
        _tabsBar.Controls.AddRange([_tabs, _status, _detailBtn]);

        _searchBox.PlaceholderText = L10n.T("输入任意文字，搜索文档正文…", "Search document contents…");
        _searchBox.Controls[0].AccessibleName = _header.Title;
        _searchBox.SearchKeyDown += Submit;
        _go.Text = L10n.T("搜索", "Search");
        _go.Click += (_, _) => RunSearch();
        _advanced.Text = L10n.T("高级搜索…", "Advanced…");
        _advanced.Click += (_, _) => OpenAdvanced();
        _scope.Caption = L10n.T("指定目录", "Folder");
        _scope.AccessibleName = _scope.Caption;
        _scope.DropDown += (_,_) => RefreshDriveScope();
        _scope.SelectedIndexChanged += (_,_) => _tips.SetToolTip(_scope, SelectedFolder);
        _scope.DropDownActionText = L10n.T("选择文件夹…", "Choose folder…");
        _scope.DropDownAction = ChooseFolder;
        _type.Caption = L10n.T("指定类型", "Type");
        _type.AccessibleName = _type.Caption;
        _type.DropDown += (_, _) => RefreshTypeChoices();
        _type.SelectedIndexChanged += (_, _) => LayoutPage();
        _nameFrame.Caption = L10n.T("指定名称", "Name");
        _nameBox.PlaceholderText = "report | slides";
        _nameBox.AccessibleName = _nameFrame.Caption;
        _nameBox.KeyDown += Submit;
        _regex.Text = L10n.T("正则", "Regex");
        _reverse.Text = L10n.T("反向结果", "Reverse");
        _mixed.Text = L10n.T("繁简混合", "Chinese variants");
        _fuzzy.Text = L10n.T("模糊", "Fuzzy");
        _regex.CheckedChanged += (_, _) => { if (_regex.Checked) _fuzzy.Checked = false; };
        _fuzzy.CheckedChanged += (_, _) => { if (_fuzzy.Checked) _regex.Checked = false; };
        _toggleColumns.Text = L10n.T("显示列筛选", "Show column filters");
        _toggleColumns.AccessibleName = _toggleColumns.Text;
        _toggleColumns.Checked = _columnsVisible;
        _toggleColumns.CheckedChanged += (_, _) =>
        {
            _columnsVisible = _toggleColumns.Checked;
            foreach (var f in _filters) f.Visible = _columnsVisible;
            UpdateColumnFilterHint();
            LayoutWorkspace();
            _shell.Config.FullTextColumnFiltersVisible = _columnsVisible;
            try { _shell.Config.Save(Paths.ConfigFile); }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        _searchCard.Controls.AddRange([_searchBox, _go, _advanced, _scope, _type, _nameFrame,
            _separator, _regex, _reverse, _mixed, _fuzzy, _toggleColumns]);
        _sort.Caption = L10n.T("排序", "Sort");
        _sort.Items.AddRange(L10n.IsEnglish
            ? ["Relevance","Newest","Oldest","Name","Largest","Smallest","Type","Folder"]
            : ["相关性","最新修改","最早修改","名称","最大优先","最小优先","类型","目录"]);
        _sort.SelectedIndex = 0;
        _sort.SelectionChanged = () =>
        {
            LayoutSummary();
            if (_lastQuery != null) RequestPage(0,_reverse.Checked);
            else if (_searchBox.TextValue.Length > 0) RunSearch();
        };
        _floatButton.Text = L10n.T("浮动预览", "Float preview");
        _floatButton.Click += (_, _) => SetFloating(!_floating);
        _exportBtn.Text = _footExport.Text = L10n.T("导出", "Export");
        _bmBtn.Text = _footBookmarks.Text = L10n.T("书签", "Bookmarks");
        _histBtn.Text = _footHistory.Text = L10n.T("历史", "History");
        void Export(object? sender, EventArgs e) { using var d = new FullTextExportDialog(_shell, _hits.ToList()); d.ShowDialog(FindForm()); }
        void Bookmarks(object? sender, EventArgs e) { using var d = new ContentLibraryDialog(_shell, _library, true); d.ShowDialog(FindForm()); }
        void History(object? sender, EventArgs e) { using var d = new ContentLibraryDialog(_shell, _library, false); d.ShowDialog(FindForm()); }
        _exportBtn.Click += Export;
        _bmBtn.Click += Bookmarks;
        _histBtn.Click += History;
        _footExport.Click += Export;
        _footBookmarks.Click += Bookmarks;
        _footHistory.Click += History;
        _tools.AccessibleName = L10n.T("结果工具", "Result tools");
        _tools.Click += (_, _) =>
        {
            var menu = ThemedMenus.Apply(new ContextMenuStrip());
            menu.Items.Add(_exportBtn.Text, null, Export);
            menu.Items.Add(_bmBtn.Text, null, Bookmarks);
            menu.Items.Add(_histBtn.Text, null, History);
            DisposePopupAfterClose(_tools, menu);
            menu.Show(_tools, 0, _tools.Height);
        };
        _pagePrev.Text = "‹";
        _pageNext.Text = "›";
        _pagePrev.AccessibleName = L10n.T("上一页", "Previous page");
        _pageNext.AccessibleName = L10n.T("下一页", "Next page");
        _pageLabel.TextAlign = ContentAlignment.MiddleCenter;
        _pagePrev.Click += (_, _) => RequestPage((_lastQuery?.Page ?? 0) - 1);
        _pageNext.Click += (_, _) => RequestPage((_lastQuery?.Page ?? 0) + 1);

        string[] titles = L10n.IsEnglish ? ["Name","Modified","Folder","Type","Size"] : ["名称","修改日期","目录","类型","大小"];
        string[] examples = ["report & (annual | summary) !draft", L10n.T("2026 或 >2026-12", "2026 or >2026-12"), "work & !temp", ".md | .txt", ">1MB"];
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeColumns = _grid.AllowUserToResizeRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = _grid.ColumnHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = true;
        _grid.ScrollBars = ScrollBars.Vertical;
        string[] names = ["name", "mtime", "dir", "type", "size"];
        for (int i = 0; i < titles.Length; i++)
        {
            var title = _colTitles[i] = Caption();
            title.Text = titles[i];
            title.Cursor = Cursors.Hand;
            _tips.SetToolTip(title, L10n.T($"按{titles[i]}排序", $"Sort by {titles[i].ToLowerInvariant()}"));
            int column = i;
            title.Click += (_, _) => SortColumn(column);
            var f = _filters[i] = new EditFrame { Compact = true };
            _colFilterBoxes[i] = f.Editor;
            f.Editor.AccessibleName = titles[i] + L10n.T("过滤", " filter");
            f.Editor.PlaceholderText = examples[i];
            f.Editor.KeyDown += Submit;
            f.Visible = _columnsVisible;
            f.Editor.TextChanged += (_, _) => UpdateColumnFilterHint();
            _tips.SetToolTip(f.Editor, examples[i]);
            _gridCard.Controls.AddRange([title, f]);
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = names[i], HeaderText = titles[i],
                SortMode = DataGridViewColumnSortMode.NotSortable, MinimumWidth = 10 });
        }
        _grid.CellValueNeeded += OnGridCellValueNeeded;
        _grid.RowPrePaint += PaintGridSelection;
        _grid.CellPainting += PaintResultCell;
        _grid.GotFocus += (_, _) => _grid.Invalidate();
        _grid.LostFocus += (_, _) => _grid.Invalidate();
        _grid.SelectionChanged += (_, _) => { if (!_updating) UpdateSummary(); };
        _grid.CurrentCellChanged += (_, _) => ShowSelectedPreview();
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Modifiers != Keys.None || _selected is not { } hit) return;
            e.SuppressKeyPress = true;
            OpenHit(hit);
        };
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && e.RowIndex < _hits.Count) OpenHit(_hits[e.RowIndex]); };
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && e.RowIndex < _hits.Count && !_grid.Rows[e.RowIndex].Selected)
                _grid.CurrentCell = _grid.Rows[e.RowIndex].Cells[0];
        };
        _grid.CellMouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.RowIndex >= _hits.Count) return;
            var r = _grid.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
            ShowHitMenu(_hits[e.RowIndex], _grid, new Point(r.X + e.X, r.Y + e.Y));
        };
        _grid.EmptyIcon = AppIcon.Search;
        _grid.EmptyTitle = L10n.T("还没有搜索结果", "No results yet");
        _grid.EmptySubtitle = L10n.T("在上方输入正文中的文字并回车。", "Type a query above and press Enter.");
        _grid.HandleCreated += (_, _) => SyncColumnFilters();
        _gridCard.Controls.AddRange([_grid, _footLabel, _pagePrev, _pageLabel, _pageNext, _footExport, _footBookmarks, _footHistory]);
        _previewTitle.Text = L10n.T("文档预览", "Document preview");
        _badge.Paint += (_, e) => { if (_selected != null) PaintBadge(e.Graphics, _badge.ClientRectangle, _selected.Ext); };
        _findFrame.Counter = _findCount;
        _findFrame.Controls.Add(_findCount);
        _findCount.TextAlign = ContentAlignment.MiddleRight;
        _findCount.TextChanged += (_, _) => _findFrame.PerformLayout();
        _findBox.PlaceholderText = L10n.T("在文档中查找", "Find in document");
        _findBox.AccessibleName = _findBox.PlaceholderText;
        _findBox.TextChanged += (_, _) => { if (!_updating) { _currentMatch = -1; HighlightPreview(); } };
        _findBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; StepMatch(e.Shift ? -1 : 1); } };
        _findPrev.Text = L10n.T("上一个", "Prev");
        _findNext.Text = L10n.T("下一个", "Next");
        _findPrev.Click += (_, _) => StepMatch(-1);
        _findNext.Click += (_, _) => StepMatch(1);
        _matches.IntegralHeight = false;
        _matches.BorderStyle = BorderStyle.None;
        _matches.DrawMode = DrawMode.OwnerDrawFixed;
        _matches.DrawItem += PaintMatch;
        _matches.SelectedIndexChanged += (_, _) => { if (!_updatingMatches && _matches.SelectedIndex >= 0) JumpToMatch(_matches.SelectedIndex); };
        _matchHeader.Text = L10n.T("匹配结果", "Matches");
        _detach.AccessibleName = _floatButton.Text;
        _open.AccessibleName = L10n.T("打开文件", "Open file");
        _more.AccessibleName = L10n.T("更多操作", "More actions");
        foreach (var b in new[] { _detach, _open, _more }) _tips.SetToolTip(b, b.AccessibleName);
        _detach.Click += (_, _) => SetFloating(!_floating);
        _open.Click += (_, _) => { if (_selected != null) OpenHit(_selected); };
        _more.Click += (_, _) =>
        {
            if (_selected is { } hit) ShowHitMenu(hit, _more, new Point(0, _more.Height));
        };
        _previewCard.Controls.AddRange([_previewTitle, _previewPath, _detach, _open, _more, _badge, _metadata, _preview, _previewSplitter,
            _findFrame, _findPrev, _findNext, _matchHeader, _matchCount, _matches]);
        _workHost.Controls.AddRange([_gridCard, _splitter, _previewCard]);
        ConfigureProgress();
        Controls.AddRange([_indexChip, _syncBtn, _rebuildBtn, _header, _tabsBar, _searchCard, _resultCount,
            _selection, _sort, _tools, _exportBtn, _bmBtn, _histBtn, _floatButton, _workHost]);
        HookSplitter();
        ResumeLayout(false);
    }

    private static string FormatPartialStatus(string detail) =>
        L10n.T("仅已发布的索引（尚不完整） · ", "Published index only (incomplete) · ") + detail;

    private void ConfigureProgress()
    {
        _progressTimer.Tick += (_, _) => RefreshProgress();
        VisibleChanged += (_, _) =>
        {
            if (Visible && IsHandleCreated) { RefreshProgress(); _progressTimer.Start(); }
            else _progressTimer.Stop();
        };
        HandleCreated += (_, _) => { if (Visible) { RefreshProgress(); _progressTimer.Start(); } };
        HandleDestroyed += (_, _) => _progressTimer.Stop();
    }

    private void RefreshProgress()
    {
        if (IsDisposed || Disposing) return;
        var service = _shell.Service;
        var content = service.Content;
        if (!IndexingNow(out bool filesFirst))
        {
            bool wasActive = _progressActive;
            _progressActive = false;
            _detailBtn.LiveRunning = false;
            if (wasActive) UpdateIndexStatus();
            RefreshStatusLine(wasActive);
            ContentIndexService.RefreshPageActions(service, _indexStatus, _syncBtn, _rebuildBtn, _status, _shell.Config.ContentIndexEnabled);
            return;
        }
        _detailBtn.LiveRunning = true;
        if (!filesFirst && content.ProgressEstimate is { } est)
        {
            RenderProgress(est.Done, est.Total, est.ItemsPerSecond, est.Remaining);
            ContentIndexService.RefreshPageActions(service, _indexStatus, _syncBtn, _rebuildBtn, _status, _shell.Config.ContentIndexEnabled);
            return;
        }
        var activity = filesFirst ? service.Activity : IndexActivity.None;
        RenderProgress(activity.Done, activity.Total, activity.ItemsPerSecond, activity.Remaining);
        ContentIndexService.RefreshPageActions(service, _indexStatus, _syncBtn, _rebuildBtn, _status, _shell.Config.ContentIndexEnabled);
    }

    private bool IndexingNow(out bool filesFirst)
    {
        var service = _shell.Service;
        var content = service.Content;
        var rebuild = service.ActiveRebuild;
        bool textBusy = content.IsBusy || content.OcrBusy;
        filesFirst = !textBusy && rebuild is { Kind: RebuildKind.Files } &&
                     _shell.Config.ContentIndexAutoSync && _shell.Config.ContentIndexEnabled;
        return textBusy || rebuild is { Kind: RebuildKind.Text } || filesFirst;
    }

    private void ShowStatusNotice(string text)
    {
        _statusLine.Flash(text, Environment.TickCount64);
        RefreshProgress();
    }

    private void RefreshStatusLine(bool forceLayout = false)
    {
        if (IsDisposed || Disposing) return;
        long now = Environment.TickCount64;
        int interval = _statusLine.RefreshIn(now);
        if (_progressTimer.Interval != interval) _progressTimer.Interval = interval;
        string visible = _statusLine.VisibleText(_progressActive, _progressText, IdlePrompt, now);
        if (_status.Text != visible) _status.Text = visible;
        else if (forceLayout) LayoutPage();
    }

    private void RenderProgress(long done, long total, double rate, TimeSpan? remaining)
    {
        long items = Math.Max(0L, done);
        string count = total > 0
            ? L10n.T($"已处理 {items:N0} / {total:N0} 项", $"Processed {items:N0} / {total:N0} items")
            : L10n.T($"已处理 {items:N0} / 统计中", $"Processed {items:N0} / counting");
        double speed = double.IsFinite(rate) ? Math.Max(0.0, rate) : 0.0;
        string speedText = L10n.T($"速度 {speed:N1} 项/秒", $"Rate {speed:N1} items/s");
        string etaText = remaining.HasValue
            ? IndexActivityFormat.Duration(TimeSpan.FromSeconds(Math.Clamp(remaining.Value.TotalSeconds, 1.0, 31_536_000.0)))
            : L10n.T("计算中", "calculating");
        string stageEta = L10n.T("本阶段预计剩余 ", "Stage time left: ") + etaText;
        string text = string.Join("\u3000", count, speedText, stageEta);
        bool forceLayout = !_progressActive;
        _progressActive = true;
        _progressText = text;
        RefreshStatusLine(forceLayout);
    }

    private void SortColumn(int column)
    {
        int order = column switch { 0 => 3, 1 => 1, 2 => 7, 3 => 6, _ => 4 };
        _reverse.Checked = _sort.SelectedIndex == order && !_reverse.Checked;
        _sort.SelectedIndex = order;
        if (_lastQuery == null)
        {
            _sort.SelectionChanged?.Invoke();
            return;
        }
        LayoutSummary();
        RequestPage(0, _reverse.Checked);
    }

    private static string IdlePrompt => L10n.T("输入文字后按回车开始搜索", "Type text and press Enter to search");
    private void Submit(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter) return;
        e.SuppressKeyPress = true;
        RunSearch();
    }
}
