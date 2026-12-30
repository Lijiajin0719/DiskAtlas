using System.Drawing.Drawing2D;
using DiskAtlas.Core;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class FullTextPage : UserControl
{
    private readonly AppShell _shell;
    private readonly int _uiThread = Environment.CurrentManagedThreadId;
    private readonly FluentSearchBox _searchBox;
    private readonly Command _go = new() { Primary = true }, _advanced = new();
    private readonly ThemedComboBox _scope = new() { AutoFit = false, MaxDropDownItems = 9 };
    private readonly ThemedComboBox _type = new() { AutoFit = false, MaxDropDownItems = 9, ExtensionChoices = true };
    private readonly ThemedCheckBox _toggleColumns = new() { AutoFit = false };
    private readonly Command _sort = new() { Arrow = true };
    private readonly EditFrame _nameFrame = new() { Outlined = true }, _findFrame = new();
    private TextBox _nameBox => _nameFrame.Editor;
    private TextBox _findBox => _findFrame.Editor;
    private readonly ThemedCheckBox _reverse = new() { AutoFit = false }, _mixed = new() { AutoFit = false },
        _regex = new() { AutoFit = false }, _fuzzy = new() { AutoFit = false };
    private readonly BufferedGrid _grid = new() { ClipRoundedCorners = false };
    private readonly Surface _searchCard = new() { Card = true }, _gridCard = new() { Card = true, Header = true, ClipHostedChildren = true },
        _previewCard = new() { Card = true, ClipHostedChildren = true }, _indexChip = new() { Card = true, Status = true };
    private readonly Surface _separator = new(), _tabsBar = new(), _badge = new();
    private readonly Surface _workHost = new() { ClipHostedChildren = true };
    private readonly DetailsSplitter _splitter = new() { ResizeLeftPane = true, Dock = DockStyle.None };
    private readonly DetailsSplitter _previewSplitter = new() { Horizontal = true, Dock = DockStyle.None };
    private ContextMenuStrip? _hitMenu;
    private ToolStripMenuItem? _compareMenuItem;
    private ContentHit? _menuHit;
    private readonly PageHeader _header = new();
    private string _headerCaption = string.Empty;
    private readonly Label _footLabel = Caption(),
        _resultCount = Caption(), _selection = Caption(), _previewPath = Caption(), _metadata = Caption(),
        _matchCount = Caption();
    private readonly Label[] _colTitles = new Label[5];
    private readonly EditFrame[] _filters = new EditFrame[5];
    private readonly TextBox[] _colFilterBoxes = new TextBox[5];
    private readonly Command _tools = new() { Ghost = true, More = true };
    private readonly Command _floatButton = new(), _syncBtn = new() { Ghost = true }, _rebuildBtn = new() { Ghost = true };
    private readonly Command _exportBtn = new() { Ghost = true }, _bmBtn = new() { Ghost = true }, _histBtn = new() { Ghost = true };
    private readonly Command _footExport = new() { Ghost = true }, _footBookmarks = new() { Ghost = true }, _footHistory = new() { Ghost = true };
    private readonly Command _detach = new() { Ghost = true, Glyph = PreviewGlyph.Float }, _open = new() { Ghost = true, Glyph = PreviewGlyph.Open },
        _more = new() { Ghost = true, More = true }, _pagePrev = new() { Ghost = true }, _pageNext = new() { Ghost = true };
    private readonly Label _pageLabel = Caption();
    private readonly ThemedToolTip _tips = new();
    private bool _columnsVisible, _layoutReady, _layingOut, _cancelled, _floating, _updatingMatches;
    private double? _preferredWidth, _beforeDrag;
    private double? _preferredFindHeight, _beforeFindDrag;
    private bool _findDragCancelled;
    private ContentHit? _selected;
    private ContentQuery? _lastQuery;
    private bool _capped, _countPending;
    private int _job;
    private Font _small = null!, _smallBold = null!, _tinyBold = null!, _tiny = null!;
    private readonly Label _previewTitle = Caption(), _matchHeader = Caption(), _findCount = Caption(),
        _status = Caption(), _indexStatus = Caption();
    private readonly IndexingDetailButton _detailBtn = new();
    private IndexingDetailsPopup? _detailPopup;
    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 1000 };
    private readonly FullTextStatusText _statusLine = new();
    private string _progressText = string.Empty;
    private bool _progressActive;
    private int _statusUpdateQueued;
    private string[]? _typeChoices;
    private readonly LiveListBox _matches = new();
    private readonly FullTextPreviewView _preview = new();
    private readonly Command _findPrev = new(), _findNext = new();

    private sealed class SingleLineLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var align = TextAlign switch
            {
                ContentAlignment.MiddleRight => TextFormatFlags.Right,
                ContentAlignment.MiddleCenter => TextFormatFlags.HorizontalCenter,
                _ => TextFormatFlags.Left
            };
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, Line | align);
        }
    }

    private static Label Caption() => new SingleLineLabel()
    {
        AutoSize = false, AutoEllipsis = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
    };

    private readonly List<ContentHit> _hits = new();
    private List<string> _terms = new();
    private readonly List<(int Start, int Length)> _matchesInContent = new();
    private string _content = string.Empty;
    private int _currentMatch = -1;
    private CancellationTokenSource? _searchCts;
    private bool _shownOnce;
    private bool _syncing;
    private bool _updating;
    private readonly ContentTabStrip _tabs = new();
    private readonly List<TabState> _tabStates = new() { new TabState() };
    private int _curTab;
    private readonly ContentLibrary _library = new();
    private FullTextFloatingPreview? _floatForm;
    private int _lastTotal;
    private double _lastElapsed;

    private sealed class TabState
    {
        public string Title = L10n.T("开始", "New search");
        public ContentQuery? LastQuery;
        public bool Capped;
        public int Sort;
        public List<string> Terms = new();
        public string Query = string.Empty;
        public bool Regex, Fuzzy, Reverse, Mixed;
        public int Scope;
        public string Type = string.Empty;
        public string NameText = string.Empty, Folder = string.Empty;
        public string[] ColFilters = new string[5];
        public List<ContentHit> Hits = new();
        public int Total;
        public double Elapsed;
        public string StatusText = string.Empty;
    }

    public FullTextPage(AppShell shell)
    {
        _shell = shell;
        _columnsVisible = shell.Config.FullTextColumnFiltersVisible;
        DoubleBuffered = true;
        _searchBox = new FluentSearchBox(shell) { FullTextHero = true };
        if (shell.Config.FullTextPreviewWidth is > 0 and not 420) _preferredWidth = shell.Config.FullTextPreviewWidth;
        if (shell.Config.FullTextFindHeight > 0) _preferredFindHeight = shell.Config.FullTextFindHeight;
        BuildLayout();
        PopulateFilters();
        ApplyTheme();
        _shell.Service.Content.StatusChanged += OnIndexStatusChanged;
        _shell.Service.Content.Changed += OnIndexChanged;
        ShowPreview(null);
        FullTextFocus.Attach(this);
    }

    private void OnIndexChanged()
    {
        if (!IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed) return;
                UpdateIndexStatus();
                SyncColumnFilters();
            }));
        }
        catch { }
    }

    private List<ContentHit> SelectedHits()
    {
        var list = new List<ContentHit>();
        foreach (DataGridViewRow row in _grid.SelectedRows)
            if (row.Index >= 0 && row.Index < _hits.Count) list.Add(_hits[row.Index]);
        return list.OrderBy(h => h.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async void CompareSelected()
    {
        var sel = SelectedHits();
        if (sel.Count != 2)
        {
            _status.Text = L10n.T("请恰好选择两条结果再进行文件比对。", "Select exactly two results to compare.");
            return;
        }
        try
        {
            var (ca,cb) = await Task.Run(() => (sel[0].Content,sel[1].Content));
            if (IsDisposed || !Visible) return;
            using var dlg = new ContentCompareDialog(_shell, sel[0], sel[1], ca, cb);
            dlg.ShowDialog(FindForm());
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _status.Text = ex.Message;
        }
    }

    private void SetFloating(bool show)
    {
        _floating = _floatButton.Active = _detach.Active = show;
        _detach.Invalidate();
        _floatButton.Invalidate();
        if (show)
        {
            if (_floatForm is null)
            {
                _floatForm = new FullTextFloatingPreview(_shell);
                _floatForm.FormClosing += (_, e) =>
                {
                    if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; SetFloating(false); }
                };
            }
            _floatForm.SetDocument(_selected, FloatingPreviewText(_content));
            if (!_floatForm.Visible)
            {
                var form = FindForm();
                if (form is null) _floatForm.Show(); else _floatForm.Show(form);
            }
        }
        else
        {
            _floatForm?.Hide();
        }
    }

    private void AddTab()
    {
        SaveTab();
        _tabStates.Add(new TabState());
        _curTab = _tabStates.Count - 1;
        RestoreTab(_tabStates[_curTab]);
        FocusSearch();
    }

    private void SaveTab()
    {
        if (_curTab < 0 || _curTab >= _tabStates.Count) return;
        var t = _tabStates[_curTab];
        t.Query = _searchBox.TextValue;
        t.Regex = _regex.Checked; t.Fuzzy = _fuzzy.Checked; t.Reverse = _reverse.Checked; t.Mixed = _mixed.Checked;
        t.Scope = 0; t.Folder = SelectedFolder; t.Type = SelectedType;
        t.NameText = _nameBox.Text;
        for (int i = 0; i < 5; i++) t.ColFilters[i] = _colFilterBoxes[i]?.Text ?? string.Empty;
        t.Sort = _sort.SelectedIndex;
        t.Title = string.IsNullOrWhiteSpace(t.Query) ? L10n.T("开始", "New Search") : t.Query.Trim();
        if (_countPending) return;
        t.Hits = _hits.ToList();
        t.LastQuery = _lastQuery; t.Capped = _capped; t.Terms = _terms;
        t.Total = _lastTotal; t.Elapsed = _lastElapsed; t.StatusText = _statusLine.LastResult;
    }

    private void RestoreTab(TabState t)
    {
        ++_job;
        _searchCts?.Cancel();
        _searchBox.TextValue = t.Query;
        _sort.SelectedIndex = t.Sort;
        UpdateColumnFilterHint();
        _lastQuery = t.LastQuery;
        _countPending = false;
        _capped = t.Capped;
        _terms = t.Terms;
        _regex.Checked = t.Regex; _fuzzy.Checked = t.Fuzzy; _reverse.Checked = t.Reverse; _mixed.Checked = t.Mixed;
        RestoreScope(t.Scope,t.Folder);
        SelectType(t.Type);
        _nameBox.Text = t.NameText;
        for (int i = 0; i < 5; i++) if (_colFilterBoxes[i] is not null) _colFilterBoxes[i].Text = t.ColFilters[i] ?? string.Empty;
        UpdateColumnFilterHint();
        _hits.Clear();
        _hits.AddRange(t.Hits);
        _statusLine.RestoreResult(t.StatusText);
        RefreshProgress();
        _lastTotal = t.Total; _lastElapsed = t.Elapsed;
        _tabs.Current = _curTab;
        _tabs.Titles = _tabStates.Select(item => item.Title).ToList();
        _tabs.Invalidate();
        BindHits();
    }

    private void SwitchTab(int index)
    {
        if (index < 0 || index >= _tabStates.Count || index == _curTab) return;
        SaveTab();
        _curTab = index;
        RestoreTab(_tabStates[_curTab]);
        _tabs.Invalidate();
    }

    private void CloseTab(int index)
    {
        if (_tabStates.Count <= 1) return;
        if (index != _curTab) SaveTab();
        _tabStates.RemoveAt(index);
        if (index < _curTab) _curTab--;
        if (_curTab >= _tabStates.Count) _curTab = _tabStates.Count - 1;
        _tabs.Titles = _tabStates.Select(t => t.Title).ToList();
        _tabs.Current = _curTab;
        _tabs.Invalidate();
        RestoreTab(_tabStates[_curTab]);
    }

    private void ShowTabMenu(int index, Point screen)
    {
        var menu = ThemedMenus.Apply(new ContextMenuStrip());
        menu.Items.Add(new ToolStripMenuItem(L10n.T("复制标签页", "Duplicate tab"), null, (_, _) =>
        {
            SaveTab();
            var src = _tabStates[index];
            var copy = new TabState
            {
                Title = src.Title + L10n.T(" 副本", " copy"), Query = src.Query, Regex = src.Regex, Fuzzy = src.Fuzzy,
                Reverse = src.Reverse, Mixed = src.Mixed, Scope = src.Scope, Type = src.Type, NameText = src.NameText, Folder = src.Folder,
                ColFilters = (string[])src.ColFilters.Clone(), Hits = src.Hits.ToList(), Total = src.Total,
                LastQuery = src.LastQuery, Capped = src.Capped, Terms = src.Terms, Sort = src.Sort,
                Elapsed = src.Elapsed, StatusText = src.StatusText,
            };
            _tabStates.Add(copy);
            _tabs.Titles = _tabStates.Select(t => t.Title).ToList();
            _curTab = _tabStates.Count - 1;
            _tabs.Current = _curTab;
            _tabs.Invalidate();
            RestoreTab(copy);
        }));
        menu.Items.Add(new ToolStripMenuItem(L10n.T("关闭所有标签", "Close all tabs"), null, (_, _) =>
        {
            _tabStates.Clear(); _tabStates.Add(new TabState()); _curTab = 0;
            _tabs.Titles = _tabStates.Select(t => t.Title).ToList(); _tabs.Current = 0; _tabs.Invalidate();
            RestoreTab(_tabStates[0]);
        }));
        var others = new ToolStripMenuItem(L10n.T("关闭除此之外的所有标签", "Close all other tabs"), null, (_, _) =>
        {
            if (index < 0 || index >= _tabStates.Count) return;
            SaveTab();
            var keep = _tabStates[index];
            _tabStates.Clear(); _tabStates.Add(keep); _curTab = 0;
            _tabs.Titles = _tabStates.Select(t => t.Title).ToList(); _tabs.Current = 0; _tabs.Invalidate();
            RestoreTab(keep);
        });
        others.Enabled = _tabStates.Count > 1;
        menu.Items.Add(others);
        DisposePopupAfterClose(this, menu);
        menu.Show(screen);
    }

    public void OnShown()
    {
        PopulateFilters();
        UpdateIndexStatus();
        if (!_shownOnce)
        {
            _shownOnce = true;
            _searchBox.FocusInput();
        }
        _shell.Service.TriggerContentAutoSync();
        SyncColumnFilters();
    }

    public void OnFileIndexCompleted()
    {
        if (!IsHandleCreated || IsDisposed) return;
        UpdateIndexStatus();
        PopulateFilters();
        _shell.Service.TriggerContentAutoSync();
    }

    public void RefreshIfVisible()
    {
        if (!Visible) return;
        UpdateIndexStatus();
        PopulateFilters();
        SyncColumnFilters();
    }

    private readonly List<char> _letters = new();
    private string _folder = "";
    private string SelectedFolder => _scope.SelectedIndex > _letters.Count ? _folder :
        _scope.SelectedIndex > 0 ? $"{_letters[_scope.SelectedIndex-1]}:\\" : "";

    private void RestoreScope(int selected, string folder)
    {
        if (_scope.Items.Count == 0) return;
        if (_scope.Items.Count > _letters.Count+1) _scope.Items.RemoveAt(_scope.Items.Count-1);
        _folder = folder;
        int driveIndex = folder.Length == 3 && folder[1] == ':' && folder[2] is '\\' or '/'
            ? _letters.IndexOf(char.ToUpperInvariant(folder[0])) : -1;
        if (driveIndex >= 0) _scope.SelectedIndex = driveIndex+1;
        else if (folder.Length == 0) _scope.SelectedIndex = Math.Clamp(selected,0,_letters.Count);
        else
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            _scope.Items.Add(string.IsNullOrEmpty(name) ? folder : name);
            _scope.SelectedIndex = _scope.Items.Count-1;
        }
        _tips.SetToolTip(_scope,SelectedFolder);
    }

    private void ChooseFolder()
    {
        using var browse = new FolderBrowserDialog
        {
            Description = L10n.T("仅搜索此目录下已索引的文档", "Search indexed documents in this folder"),
            ShowNewFolderButton = false, UseDescriptionForTitle = true, SelectedPath = SelectedFolder
        };
        if (browse.ShowDialog(FindForm()) == DialogResult.OK) RestoreScope(0,browse.SelectedPath);
    }

    // The Windows drive mask is cheap and does not open any directory, including
    // a mapped drive that is slow to respond. Refresh on entry, device changes and popup open.
    // Selecting a location never adds it to the index.
    internal void RefreshDriveScope()
    {
        var letters = new List<char>(26);
        foreach (string root in Environment.GetLogicalDrives())
        {
            if (root.Length < 2 || root[1] != ':') continue;
            var drive = new DriveInfo(root);
            if (drive.DriveType is DriveType.Unknown or DriveType.NoRootDirectory) continue;
            letters.Add(char.ToUpperInvariant(root[0]));
        }
        letters.Sort();
        if (_scope.Items.Count > 0 && _letters.SequenceEqual(letters)) return;
        string folder = SelectedFolder;
        _letters.Clear();
        _letters.AddRange(letters);
        _scope.Items.Clear();
        _scope.Items.Add(L10n.T("全部", "All"));
        foreach (char c in letters) _scope.Items.Add($"{c}:");
        RestoreScope(0, folder);
    }

    private string SelectedType => _type.SelectedIndex <= 0 ? string.Empty : (string)_type.SelectedItem!;

    private void SelectType(string extension)
    {
        _type.SelectedIndex = extension.Length != 0 ? Math.Max(0, _type.Items.IndexOf(extension)) : 0;
    }

    private void PopulateFilters()
    {
        RefreshDriveScope();
        RefreshTypeChoices();
    }

    internal void RefreshTypeChoices()
    {
        string[] array = _shell.Service.Content.GetSelectableExtensions().ToArray();
        if (_typeChoices != null && _typeChoices.SequenceEqual(array, StringComparer.OrdinalIgnoreCase)) return;
        var allowed = new HashSet<string>(array, StringComparer.OrdinalIgnoreCase);
        bool removed = _typeChoices?.Any(e => !allowed.Contains(e)) ?? false;
        _typeChoices = array;
        string selectedType = SelectedType;
        _type.BeginUpdate();
        try
        {
            _type.Items.Clear();
            _type.Items.Add(L10n.T("全部", "All"));
            _type.Items.AddRange(array.Select(e => (object)("." + e)).ToArray());
            SelectType(selectedType);
        }
        finally { _type.EndUpdate(); }
        foreach (var tab in _tabStates)
        {
            bool staleType = tab.Type.Length != 0 && !_type.Items.Contains(tab.Type);
            if (staleType || (removed && tab.Type.Length == 0 && tab.LastQuery != null))
            {
                if (staleType) tab.Type = string.Empty;
                tab.LastQuery = null;
                tab.Terms = new List<string>();
                tab.Hits = new List<ContentHit>();
                tab.Total = 0;
                tab.Elapsed = 0;
                tab.Capped = false;
                tab.StatusText = string.Empty;
            }
        }
        if ((selectedType.Length != 0 && _type.SelectedIndex == 0) ||
            (removed && selectedType.Length == 0 && (_lastQuery != null || _searchCts != null)))
        {
            _job++;
            _searchCts?.Cancel();
            _lastQuery = null;
            _terms = new List<string>();
            _countPending = _capped = false;
            _lastTotal = 0;
            _lastElapsed = 0;
            _hits.Clear();
            _statusLine.RestoreResult(string.Empty);
            RefreshProgress();
            BindHits();
        }
    }

    private void UpdateColumnFilterHint() => _tips.SetToolTip(_toggleColumns, !_columnsVisible && _colFilterBoxes.Any(b => b?.TextLength > 0)
        ? L10n.T("列过滤已隐藏，已填写的过滤条件仍生效。", "Column filters are hidden; entered filters are still applied.")
        : L10n.T("显示或隐藏各结果列的过滤输入框。", "Show or hide the result-column filter fields."));

    private Task StartSyncAsync(bool rebuild) =>
        ContentIndexService.RunPageSyncAsync(
            _shell.Service, this, _indexStatus, _syncBtn, _rebuildBtn,
            _shell.Config.ContentIndexEnabled, rebuild);

    private void OnIndexStatusChanged(string text)
    {
        if (!IsHandleCreated || IsDisposed || Interlocked.Exchange(ref _statusUpdateQueued, 1) != 0) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                Interlocked.Exchange(ref _statusUpdateQueued, 0);
                if (!IsDisposed && !Disposing && _progressActive != IndexingNow(out _))
                {
                    RefreshProgress();
                    UpdateIndexStatus();
                }
            }));
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _statusUpdateQueued, 0);
        }
    }

    private void UpdateIndexStatus(ContentSyncReport? report = null)
    {
        var svc = _shell.Service.Content;
        _indexChip.Dot = (svc.IsBusy || svc.OpeningSavedIndex || svc.StorageNotice != null || svc.PendingOcr > 0 || svc.InvalidOcr > 0)
            ? _shell.Theme.Warning : svc.IndexedDocs > 0 ? _shell.Theme.Success : _shell.Theme.TextMuted;
        _indexChip.Invalidate();
        _syncBtn.Enabled = _rebuildBtn.Enabled = !svc.IsBusy && !svc.OpeningSavedIndex && _shell.Config.ContentIndexEnabled;
        if (!_shell.Config.ContentIndexEnabled)
            _indexStatus.Text = L10n.T("文字索引已停用", "Content index disabled");
        else if (svc.OpeningSavedIndex)
            _indexStatus.Text = L10n.T("正在打开已保存的文字索引…", "Opening the saved text index…");
        else if (svc.StorageNotice is { } notice)
            _indexStatus.Text = notice;
        else if (svc.IsBusy)
            _indexStatus.Text = L10n.T("文字索引：建立中…", "Text index: building…");
        else if (svc.PendingOcr > 0)
            _indexStatus.Text = L10n.T($"已索引 {svc.IndexedDocs:N0} · 待识别 {svc.PendingOcr:N0}",
                $"{svc.IndexedDocs:N0} indexed · {svc.PendingOcr:N0} pending OCR");
        else if (svc.InvalidOcr > 0)
            _indexStatus.Text = L10n.T($"已索引 {svc.IndexedDocs:N0} · {svc.InvalidOcr:N0} 个文件未能完整识别",
                $"{svc.IndexedDocs:N0} indexed · {svc.InvalidOcr:N0} files not fully recognized");
        else if (svc.IndexedDocs > 0 || svc.HasIndex)
            _indexStatus.Text = L10n.T($"文字索引：{svc.IndexedDocs:N0} 个文档 · {Ui.FormatSize(svc.IndexedBytes)}",
                $"Text index: {svc.IndexedDocs:N0} docs · {Ui.FormatSize(svc.IndexedBytes)}");
        else
            _indexStatus.Text = L10n.T("文字索引：尚未建立", "Text index: not built");
        ContentIndexService.RefreshPageActions(_shell.Service, _indexStatus, _syncBtn, _rebuildBtn, _status, _shell.Config.ContentIndexEnabled);
    }

    private ContentQuery BuildQuery()
    {
        var q = new ContentQuery
        {
            Text = _searchBox.TextValue.Trim(),
            Mode = _regex.Checked ? 2 : (_fuzzy.Checked ? 1 : 0),
            Reverse = _reverse.Checked,
            MixedZh = _mixed.Checked,
            NameFilter = _nameBox.Text.Trim(),
            Folder = SelectedFolder,
            NameExpr = _colFilterBoxes[0].Text.Trim(),
            MtimeExpr = _colFilterBoxes[1].Text.Trim(),
            DirExpr = _colFilterBoxes[2].Text.Trim(),
            TypeExpr = _colFilterBoxes[3].Text.Trim(),
            SizeExpr = _colFilterBoxes[4].Text.Trim(),
            Sort = Math.Max(0,_sort.SelectedIndex),
            Page = 0,
            PageSize = 200,
        };
        // Path scoping includes manually scanned entries (stored under the virtual "~" volume)
        // on exFAT or any other drive, as well as entries found by native NTFS indexers.
        if (_type.SelectedIndex > 0) q.Exts = [_type.Text.TrimStart('.').ToLowerInvariant()];
        return q;
    }

    public void FocusSearch() => _searchBox.FocusInputFromUser();
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.K)) { FocusSearch(); return true; }
        if (keyData == (Keys.Control | Keys.F)) { _findBox.Focus(); _findBox.SelectAll(); return true; }
        return base.ProcessCmdKey(ref msg,keyData);
    }

    public void SearchFromFloating(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { FocusSearch(); return; }
        PopulateFilters();
        if (_searchBox.TextValue.Length > 0 || _lastQuery != null || _scope.SelectedIndex > 0 || _type.SelectedIndex > 0 ||
            _nameBox.Text.Length != 0 || _colFilterBoxes.Any(b => b.TextLength != 0) ||
            _regex.Checked || _fuzzy.Checked || _reverse.Checked || _mixed.Checked || _sort.SelectedIndex != 0)
            AddTab();
        _searchBox.TextValue = text;
        RunSearch();
    }

    private void RunSearch() => _ = SearchAsync(BuildQuery());

    private void RequestPage(int page, bool? reverse = null)
    {
        if (_lastQuery == null || page < 0 || (_countPending && page > 0)) return;
        var old = _lastQuery;
        var q = new ContentQuery
        {
            Text = old.Text, Mode = old.Mode, CaseSensitive = old.CaseSensitive,
            Exts = old.Exts, Volume = old.Volume, Folder = old.Folder, NameFilter = old.NameFilter,
            NameExpr = old.NameExpr, DirExpr = old.DirExpr, TypeExpr = old.TypeExpr,
            SizeExpr = old.SizeExpr, MtimeExpr = old.MtimeExpr, Reverse = reverse ?? old.Reverse,
            MixedZh = old.MixedZh, Advanced = old.Advanced, Sort = _sort.SelectedIndex,
            PageSize = old.PageSize, Page = page
        };
        _ = SearchAsync(q);
    }

    private Task OnPageUiAsync(Action action) => Ui.OnOwnerThreadAsync(this, _uiThread, action);

    private readonly SemaphoreSlim _searchGate = new(2,2);
    private async Task SearchAsync(ContentQuery q)
    {
        _searchCts?.Cancel();
        int job = ++_job;
        if (!_shell.Config.ContentIndexEnabled)
        {
            DropPendingPage();
            ShowStatusNotice(L10n.T("文字索引已在设置中停用。", "Content index is disabled in Settings."));
            return;
        }
        if (q.Text.Length == 0)
        {
            DropPendingPage();
            ShowStatusNotice(L10n.T("请输入搜索关键字。", "Enter search keywords."));
            return;
        }
        using var cts = _searchCts = new CancellationTokenSource();
        var token = cts.Token;
        _statusLine.StartQuery(L10n.T("搜索中…", "Searching…"));
        RefreshProgress();
        double firstMs = 0;
        void ShowFirstPage(ContentResult first)
        {
            _ = OnPageUiAsync(() =>
            {
                if (IsDisposed || job != _job || token.IsCancellationRequested) return;
                firstMs = first.ElapsedMs;
                _countPending = true;
                _lastTotal = 0;
                _capped = false;
                _lastQuery = q;
                SetSearchTerms(q);
                _hits.Clear();
                _hits.AddRange(first.Hits);
                string firstText = L10n.T($"首屏 {firstMs:0.##} ms · 正在统计全部结果", $"First page {firstMs:0.##} ms · Counting all results");
                _statusLine.ShowPending(first.PartialIndex ? FormatPartialStatus(firstText) : firstText);
                RefreshProgress();
                BindHits();
            });
        }
        try
        {
            ContentResult result;
            await _searchGate.WaitAsync(token);
            try
            {
                await _shell.Service.Content.WaitForStartupAsync(token).ConfigureAwait(false);
                result = await Task.Run(() => _shell.Service.Content.Search(q, _shell.Service.Engine, _shell.Service.Search,
                    token, ShowFirstPage), token);
            }
            finally { _searchGate.Release(); }
            await OnPageUiAsync(() =>
            {
                if (IsDisposed || job != _job || token.IsCancellationRequested) return;
                bool keepSelection = firstMs > 0 && _countPending &&
                    _hits.Select(h => (h.DocId, h.Path)).SequenceEqual(result.Hits.Select(h => (h.DocId, h.Path)));
                _countPending = false;
                SetSearchTerms(q);
                _hits.Clear();
                _hits.AddRange(result.Hits);
                _lastQuery = q;
                _lastTotal = result.Total;
                _lastElapsed = result.ElapsedMs;
                _capped = result.Capped;
                string summary = result.Error.Length != 0 ? result.Error : firstMs > 0
                    ? L10n.T($"{result.Total} 个结果 · 首屏 {firstMs:0.##} ms · 全部统计 {result.ElapsedMs:0.##} ms",
                        $"{result.Total} results · First page {firstMs:0.##} ms · Total {result.ElapsedMs:0.##} ms")
                    : L10n.T($"返回 {result.Total} 个结果，耗时 {result.ElapsedMs:0.##} ms", $"Found {result.Total} results in {result.ElapsedMs:0.##} ms");
                if (result.PartialIndex && result.Error.Length == 0) summary = FormatPartialStatus(summary);
                _statusLine.AcceptResult(summary, _progressActive, Environment.TickCount64);
                RefreshProgress();
                if (keepSelection) UpdateSummary();
                else BindHits();
                UpdateIndexStatus();
                SaveTab();
                _tabs.Titles = _tabStates.Select(t => t.Title).ToList();
                _tabs.Invalidate();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await OnPageUiAsync(() =>
            {
                if (job != _job) return;
                DropPendingPage();
                ShowStatusNotice(L10n.T("搜索失败：", "Search failed: ") + ex.Message);
            });
        }
        finally
        {
            await OnPageUiAsync(() => { if (ReferenceEquals(_searchCts,cts)) _searchCts = null; });
        }
    }

    private void SetSearchTerms(ContentQuery q)
    {
        _terms = q.Advanced is { } adv ? adv.IncludeAll.Concat(adv.IncludeAny).ToList()
            : ContentText.ExtractTerms(ContentText.ParseQuery(q.Text));
        if (_terms.Count == 0) _terms.Add(q.Text);
    }

    private void DropPendingPage()
    {
        if (!_countPending) return;
        _countPending = false;
        var saved = _tabStates[_curTab];
        _lastQuery = saved.LastQuery;
        _terms = saved.Terms;
        _capped = saved.Capped;
        _lastTotal = saved.Total;
        _lastElapsed = saved.Elapsed;
        _hits.Clear();
        _hits.AddRange(saved.Hits);
        BindHits();
    }

    private void BindHits()
    {
        _grid.EmptyTitle = _lastQuery == null
            ? L10n.T("还没有搜索结果", "No results yet")
            : L10n.T("没有匹配结果", "No matching results");
        _grid.EmptySubtitle = _lastQuery == null
            ? L10n.T("在上方输入正文中的文字并回车。", "Type a query above and press Enter.")
            : L10n.T("试试其他关键词，或减少筛选条件。", "Try different keywords or fewer filters.");
        _updating = true;
        try
        {
            if (_grid.RowCount > _hits.Count) _grid.Rows.Clear();
            _grid.RowCount = _hits.Count;
            _grid.ClearSelection();
            if (_hits.Count > 0)
            {
                _grid.CurrentCell = _grid.Rows[0].Cells[0];
                _grid.Rows[0].Selected = true;
                _grid.FirstDisplayedScrollingRowIndex = 0;
            }
            _grid.Invalidate();
        }
        finally { _updating = false; }
        UpdateSummary();
        LayoutWorkspace();
        ShowPreview(_hits.FirstOrDefault());
    }

    private void UpdateSummary()
    {
        if (!_layoutReady) return;
        int n = _grid.Rows.GetRowCount(DataGridViewElementStates.Selected);
        string extra = _capped ? "+" : "";
        _resultCount.Text = _countPending ? L10n.T("正在统计总数…", "Counting results…")
            : L10n.T($"{_lastTotal}{extra} 个结果", $"{_lastTotal}{extra} results");
        _selection.Text = _lastQuery == null ? "" : L10n.T($"「{_lastQuery.Text}」· 已选 {n} 项", $"“{_lastQuery.Text}” · {n} selected");
        string name = n==1 ? _grid.SelectedRows.OfType<DataGridViewRow>().Select(r => _hits.ElementAtOrDefault(r.Index)?.Name).FirstOrDefault() ?? "" : "";
        _footLabel.Text = _countPending ? L10n.T("首屏已显示，正在统计全部结果", "First page shown; counting results")
            : _lastQuery == null ? L10n.T("双击打开文件", "Double-click to open") :
            L10n.T($"共 {_lastTotal}{extra} 个结果 · 已选择 " + (n==1 ? $"「{name}」" : $"{n} 项"),
                  $"{_lastTotal}{extra} results · " + (n==1 ? $"“{name}”" : $"{n} selected"));
        LayoutSummary();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ++_job;
            var search = _searchCts;
            _searchCts = null;
            search?.Cancel();
            _shell.Service.Content.Changed -= OnIndexChanged;
            _shell.Service.Content.StatusChanged -= OnIndexStatusChanged;
            _mainResizeFrame?.Dispose();
            _findResizeFrame?.Dispose();
            _hitMenu?.Dispose();
            _tips.Dispose();
            _detailPopup?.ClosePermanently();
            _detailPopup = null;
            _floatForm?.Dispose();
            foreach (var font in _faces.Values) font.Dispose();
        }
        base.Dispose(disposing);
    }

    private void ToggleIndexingDetails()
    {
        if (IsDisposed || Disposing) return;
        if (_detailPopup == null || _detailPopup.IsDisposed)
        {
            _detailPopup = new IndexingDetailsPopup(_shell, ShowStatusNotice, open =>
            {
                if (!IsDisposed) _detailBtn.PopupOpen = open;
            });
        }
        _detailPopup.ToggleNear(_detailBtn);
    }

    private void OpenAdvanced()
    {
        using var dlg = new FullTextAdvancedDialog(_shell, _searchBox.TextValue.Trim());
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        var adv = dlg.Result;
        if (adv is null) return;
        string joined = string.Join(" ", adv.IncludeAll.Count > 0 ? adv.IncludeAll : adv.IncludeAny);
        if (joined.Length == 0)
        {
            _status.Text = L10n.T("请至少填写必须包含的词或包含其中一个词。", "Enter at least one required or optional word.");
            return;
        }
        _searchBox.TextValue = joined;
        var q = BuildQuery();
        q.Advanced = adv;
        _ = SearchAsync(q);
    }

    private void OnGridCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _hits.Count) { e.Value = string.Empty; return; }
        var hit = _hits[e.RowIndex];
        e.Value = e.ColumnIndex switch
        {
            0 => hit.Name,
            1 => hit.ModifiedFileTime is > 0 and <= 2650467743999999999L ? DateTime.FromFileTimeUtc(hit.ModifiedFileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "",
            2 => hit.Dir,
            3 => TypeLabel(hit.Ext),
            4 => Ui.FormatSize(hit.Size),
            _ => string.Empty,
        };
    }

    private static string TypeLabel(string ext)
    {
        return ext switch
        {
            "doc" or "docx" or "docm" or "dotx" or "odt" or "wps" or "rtf" => L10n.T("Word 文档", "Word document"),
            "xls" or "xlsx" or "xlsm" or "xltx" or "ods" or "csv" or "tsv" => L10n.T("电子表格", "Spreadsheet"),
            "ppt" or "pptx" or "pptm" or "potx" or "odp" or "pps" => L10n.T("幻灯片", "Presentation"),
            "pdf" => L10n.T("PDF / 版式文档", "PDF / Fixed layout"),
            "md" or "markdown" => "Markdown",
            "txt" or "log" => L10n.T("文本文档", "Plain text"),
            "html" or "htm" or "xml" => L10n.T("网页与模板", "Web / markup"),
            "json" or "jsonl" or "yaml" or "yml" or "toml" or "ini" => L10n.T("数据与查询", "Data"),
            _ => ext.ToUpperInvariant(),
        };
    }

    // Closing a ToolStripDropDown is re-entrant. Disposing from Closed destroys its
    // handle while ToolStripManager is still changing activation/visibility.
    internal static void DisposePopupAfterClose(Control owner, ContextMenuStrip menu)
    {
        void Release(object? sender, EventArgs e)
        {
            owner.Disposed -= Release;
            menu.Dispose();
        }
        owner.Disposed += Release;
        menu.Closed += (_, _) =>
        {
            if (!owner.IsHandleCreated || owner.IsDisposed) return;
            try { owner.BeginInvoke((Action)(() => Release(null, EventArgs.Empty))); }
            catch (InvalidOperationException) { /* Owner teardown releases the menu. */ }
        };
    }

    private void QueueHitAction(Action action)
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        // Leave the button or drop-down's input/activation stack before invoking the Windows shell.
        BeginInvoke((Action)(() =>
        {
            if (IsDisposed || Disposing) return;
            try { action(); }
            catch (Exception ex) { _status.Text = ex.Message; }
        }));
    }

    private void ReportFileAction(OpResult result)
    {
        if (!result.Success) _status.Text = result.Message;
        else if (!string.IsNullOrWhiteSpace(result.Message)) _status.Text = result.Message;
    }

    private void OpenHit(ContentHit hit) => QueueHitAction(() => ReportFileAction(FileOps.Open(hit.Path)));

    private void ShowHitMenu(ContentHit hit, Control owner, Point location)
    {
        if (!owner.IsHandleCreated || !owner.Visible || IsDisposed || Disposing) return;
        _menuHit = hit;
        var menu = _hitMenu ??= BuildHitMenu();
        _compareMenuItem!.Enabled = _grid.Rows.GetRowCount(DataGridViewElementStates.Selected) == 2;
        menu.Show(owner, location);
    }

    private ContextMenuStrip BuildHitMenu()
    {
        var menu = ThemedMenus.Apply(new ContextMenuStrip());
        ToolStripMenuItem Add(string text, AppIcon icon, Action<ContentHit> action)
        {
            var item = new TintedMenuItem(text) { Glyph = icon };
            item.Click += (_, _) =>
            {
                if (_menuHit is { } hit) QueueHitAction(() => action(hit));
            };
            menu.Items.Add(item);
            return item;
        }
        Add(L10n.T("打开文件", "Open file"), AppIcon.Open, hit => ReportFileAction(FileOps.Open(hit.Path)));
        Add(L10n.T("打开所在目录", "Open folder"), AppIcon.Folder, hit => ReportFileAction(FileOps.OpenLocation(hit.Path)));
        menu.Items.Add(new ToolStripSeparator());
        Add(L10n.T("复制完整路径", "Copy full path"), AppIcon.Copy, hit => ReportFileAction(FileOps.CopyText(this, hit.Path)));
        Add(L10n.T("复制文件名", "Copy file name"), AppIcon.Copy, hit => ReportFileAction(FileOps.CopyText(this, hit.Name)));
        Add(L10n.T("复制所在目录", "Copy folder"), AppIcon.Copy, hit => ReportFileAction(FileOps.CopyText(this, hit.Dir)));
        menu.Items.Add(new ToolStripSeparator());
        Add(L10n.T("添加到书签", "Add bookmark"), AppIcon.Star, hit =>
        {
            _library.AddBookmark(hit.Path, hit.Name, hit.Dir);
            _status.Text = L10n.T("已添加到书签", "Added to bookmarks");
        });
        _compareMenuItem = Add(L10n.T("文件比对…", "Compare files…"), AppIcon.Doc, _ => CompareSelected());
        return menu;
    }

    private void ShowSelectedPreview()
    {
        if (_updating || _grid.CurrentCell == null) return;
        int row = _grid.CurrentCell.RowIndex;
        if (row >= 0 && row < _hits.Count && _selected != _hits[row]) ShowPreview(_hits[row]);
    }

    private readonly SemaphoreSlim _previewGate = new(1,1);
    private int _previewJob;
    private Task _pendingPreview = Task.CompletedTask;
    private void ShowPreview(ContentHit? hit) => _pendingPreview = LoadPreviewAsync(hit);

    private async Task LoadPreviewAsync(ContentHit? hit)
    {
        int job = ++_previewJob;
        _selected = hit;
        _previewTitle.Text = hit?.Name ?? L10n.T("文档预览", "Document preview");
        _previewPath.Text = hit?.Path ?? "";
        _tips.SetToolTip(_previewPath, _previewPath.Text);
        _detach.Enabled = _open.Enabled = _more.Enabled = hit != null;
        var modified = hit is { ModifiedFileTime: > 0 and <= 2650467743999999999L }
            ? DateTime.FromFileTimeUtc(hit.ModifiedFileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
        _metadata.Text = hit == null ? "" : modified.Length == 0 ? Ui.FormatSize(hit.Size)
            : $"{Ui.FormatSize(hit.Size)}  ·  {L10n.T("修改于", "Modified")} {modified}";
        _badge.Invalidate();
        _updating = true;
        _findBox.Clear();
        _updating = false;
        _currentMatch = -1;
        string raw = "";
        _content = "";
        if (hit != null)
        {
            _preview.Clear();
            _floatForm?.SetDocument(hit, "");
            _matches.Items.Clear();
            _matchesInContent.Clear();
            _findCount.Text = _matchCount.Text = "";
            _findPrev.Enabled = _findNext.Enabled = false;
            await _previewGate.WaitAsync();
            try
            {
                if (IsDisposed || job != _previewJob) return;
                raw = await Task.Run(() => hit.Content.ReplaceLineEndings("\n").Replace('\0', ' '));
            }
            catch (Exception ex)
            {
                await OnPageUiAsync(() => { if (job == _previewJob) _status.Text = ex.Message; });
                return;
            }
            finally { _previewGate.Release(); }
            if (IsDisposed || job != _previewJob) return;
        }
        await OnPageUiAsync(() =>
        {
            if (job != _previewJob) return;
            // The main virtual viewport only paints visible rows. Do not hide valid
            // matches on later OCR pages by clipping the indexed body before searching it.
            _content = raw;
            HighlightPreview();
            _floatForm?.SetDocument(hit, FloatingPreviewText(raw));
            if (hit != null)
            {
                try { _library.AddHistory(hit.Path, hit.Name, hit.Dir); }
                catch (Exception ex) { _status.Text = ex.Message; }
            }
        });
    }

    private static string FloatingPreviewText(string content)
    {
        const int limit = 250_000;
        if (content.Length <= limit) return content;
        int end = char.IsHighSurrogate(content[limit-1]) ? limit-1 : limit;
        return content[..end] + "\n" + L10n.T("（浮动预览已截断，可在主窗口中查看后续内容）",
            "(floating preview truncated; use the main window for the rest)");
    }

    private void HighlightPreview()
    {
        _matchesInContent.Clear();
        string find = _findBox.Text.Trim();
        if (find.Length == 0 && _lastQuery?.Regex == true)
        {
            try
            {
                var pattern = new System.Text.RegularExpressions.Regex(_lastQuery.Text,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
                foreach (var m in pattern.EnumerateMatches(_content.AsSpan()))
                {
                    if (m.Length != 0) _matchesInContent.Add((m.Index, m.Length));
                    if (_matchesInContent.Count >= 2000) break;
                }
            }
            catch (ArgumentException) { }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { }
        }
        else
        {
            IEnumerable<string> terms = find.Length > 0 ? [find] : _terms;
            foreach (string term in terms.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (term.Length == 0) continue;
                int from = 0;
                while (_matchesInContent.Count < 2000)
                {
                    int i = _content.IndexOf(term,from,StringComparison.OrdinalIgnoreCase);
                    if (i < 0) break;
                    _matchesInContent.Add((i,term.Length));
                    from = i + term.Length;
                }
            }
            _matchesInContent.Sort((a,b) => a.Start.CompareTo(b.Start));
        }

        int count = _matchesInContent.Count;
        _currentMatch = count == 0 ? -1 : Math.Clamp(_currentMatch,0,count-1);
        _findPrev.Enabled = _findNext.Enabled = count > 0;
        _matchCount.Text = L10n.T($"{count} 处", count.ToString());
        _findCount.Text = $"{_currentMatch+1} / {count}";
        _updatingMatches = true;
        _matches.BeginUpdate();
        try
        {
            _matches.Items.Clear();
            for (int i=0; i<count; i++)
            {
                var (start,len) = _matchesInContent[i];
                int a = Math.Max(0,start-34);
                int b = Math.Min(_content.Length,start+Math.Min(128,len)+44);
                int newline = _content.LastIndexOf('\n',start,start-a+1);
                if (newline >= 0) a = newline+1;
                int end = _content.IndexOf('\n',start,b-start);
                if (end >= 0) b = end;
                if (b <= a) { a = start; b = Math.Min(start+44,_content.Length); }
                _matches.Items.Add(_content[a..b].Replace('\t',' ').Replace('\n',' '));
            }
            _matches.SelectedIndex = _currentMatch;
        }
        finally { _matches.EndUpdate(); _updatingMatches = false; }

        if (_preview.Text != _content) _preview.Text = _content;
        _preview.SetMatches(_matchesInContent,_currentMatch);
        if (_currentMatch >= 0) JumpToMatch(_currentMatch);
        LayoutPreview(_previewCard.Width,_previewCard.Height);
    }

    private void StepMatch(int delta)
    {
        int n = _matchesInContent.Count;
        if (n != 0) JumpToMatch((_currentMatch + delta + n) % n, true);
    }

    private void JumpToMatch(int i, bool selectList = false)
    {
        if (i < 0 || i >= _matchesInContent.Count) return;
        _currentMatch = i;
        _preview.Reveal(i);
        _findCount.Text = $"{i+1} / {_matchesInContent.Count}";
        if (selectList && _matches.SelectedIndex != i)
        {
            _updatingMatches = true;
            try { _matches.SelectedIndex = i; }
            finally { _updatingMatches = false; }
        }
    }
}

