using DiskAtlas.Core;
using DiskAtlas.Core.Export;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Search;
using DiskAtlas.Core.Stats;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Base for result pages: virtual grid, sorting, context menu and file actions.</summary>
public abstract class ResultGridPage : UserControl
{
    protected readonly AppShell Shell;
    protected readonly IndexService Service;
    protected readonly AppConfig Config;

    protected BufferedGrid Grid = new();
    protected Label Summary = new PageStatusLabel();
    internal PageStatusLabel PageSummary => (PageStatusLabel)Summary;
    protected List<SearchHit> Results = new();
    protected Query Query = Query.Empty;

    /// <summary>Last full result set; the status line reports its Error and degradation notes.</summary>
    protected Core.Search.SearchResult? LastResult { get; private set; }

    protected string SortColumn = "name";
    protected bool SortDescending;
    protected string SecondarySort = "modified";
    protected bool SecondarySortDescending = true;

    public event Action<SearchHit?>? SelectedHitChanged;

    public int LastAssistHits { get; private set; }

    public string LastAssistReason { get; private set; } = string.Empty;

    private CancellationTokenSource? _cts;
    private readonly SynchronizationContext _ui =
        SynchronizationContext.Current as WindowsFormsSynchronizationContext ?? new WindowsFormsSynchronizationContext();
    protected bool QueryInProgress => _queryOwner != null;

    private readonly record struct ResultOrder(string Column, bool Descending, string Secondary, bool SecondaryDescending);
    private ResultOrder CurrentOrder => new(SortColumn, SortDescending, SecondarySort, SecondarySortDescending);

    protected void PostToUi(Action action)
    {
        try { _ui.Post(static state => ((Action)state!).Invoke(), action); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.InvalidAsynchronousStateException) { }
    }

    /// <summary>Guards against subscribing the stop button twice.</summary>
    private bool _bandStopHooked;
    private bool _restoringViewport;
    private bool _extendPending;

    private RowActionMenu? _rowMenu;
    private SearchProgressBand? _band;

    /// <summary>Token held by the loading strip; returned before a new query starts.</summary>
    private object? _queryOwner;

    /// <summary>Query generation; stale callbacks are dropped so an old result cannot overwrite a new one.</summary>
    private int _queryGeneration;

    /// <summary>True when the results come from an asof: snapshot; drives the status line and row actions.</summary>
    protected bool ResultsAreHistorical { get; private set; }

    /// <summary>asOf of the historical snapshot, valid when results are historical.</summary>
    protected DateTime HistoryAsOf { get; private set; }

    /// <summary>Failure or degradation note; empty means none.</summary>
    protected string HistoryError { get; private set; } = string.Empty;

    /// <summary>Earliest replayable time; MaxValue means the volume has no replay records.</summary>
    protected DateTime HistoryOldestReplayable { get; private set; } = DateTime.MaxValue;

    /// <summary>A future asof was treated as now.</summary>
    protected bool HistoryAsOfClamped { get; private set; }

    /// <summary>Shared debounce timer; one instance, restarted on every keystroke.</summary>
    private readonly System.Windows.Forms.Timer _debounce = new();
    private bool _debounceConfigured;

    /// <summary>Held by the page; a local tooltip would be collected.</summary>
    private readonly Ui.FollowToolTip _summaryTip;

    /// <summary>Cell tooltip in the popup chrome; the grid's own tooltip cannot follow the theme.</summary>
    private readonly ThemedToolTip _cellTip = new() { AutoPopDelay = 8000 };

    private readonly System.Windows.Forms.Timer _cellTipDelay = new() { Interval = 500 };

    private string _cellTipText = string.Empty;

    /// <summary>One menu instance for the page; per-click instances were never disposed.</summary>
    protected RowActionMenu RowMenu => _rowMenu ??= new RowActionMenu(
        this, Shell, SelectedRowsAsTargets, CopyRowsAsText, RefreshNow, text => Summary.Text = text,
        overlayProvider: () => Band, tagRequest: TagRequestHandler, tagClear: TagClearHandler,
        batchRename: BatchRenameHandler,
        exportAll: () => ExportResults(Results, L10n.T("全部结果", "All results")),
        exportSelected: targets => ExportResults(SelectedHits(), L10n.T("选中项", "Selection")),
        showIndexCommands: false);

    /// <summary>Null on pages that do not offer tag actions.</summary>
    protected virtual Action<IReadOnlyList<IRowTarget>>? TagRequestHandler => null;

    protected virtual Action<IReadOnlyList<IRowTarget>>? TagClearHandler => null;

    /// <summary>Null on pages that do not offer batch rename.</summary>
    protected virtual Action<IReadOnlyList<IRowTarget>>? BatchRenameHandler => null;

    /// <summary>Tag dots for the name column, injected by SearchPage.</summary>
    internal Func<int, IReadOnlyList<TagInfo>>? TagProvider { get; set; }

    protected ResultGridPage(AppShell shell)
    {
        Shell = shell;
        Service = shell.Service;
        Config = shell.Config;

        Summary.AutoEllipsis = true;
        _summaryTip = Ui.UseFollowTip(Summary, () => Summary.Tag as string);

        // Persist user widths after the drag ends; ColumnWidthChanged fires per pixel.
        _widthSaveTimer.Tick += (_, _) => SaveUserColumnWidths();
        _cellTipDelay.Tick += (_, _) => ShowCellTip();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _debounce.Dispose();
            CancelCurrentQuery();
            CancelSort();
            _columnMenu?.Dispose();
            _widthSaveTimer.Dispose();
            _cellTipDelay.Dispose();
            _cellTip.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Explain, tags, snippet and the full value of a cell the column is too narrow to show.</summary>
    private string BuildCellTip(int rowIndex, int columnIndex)
    {
        if (rowIndex < 0 || rowIndex >= Results.Count)
        {
            return string.Empty;
        }

        try
        {
            var reason = InsightServices.Explain(Query, Results[rowIndex]);
            var tags = TagProvider?.Invoke(rowIndex);
            if (tags is { Count: > 0 })
            {
                reason = (string.IsNullOrEmpty(reason) ? string.Empty : reason + "\n") +
                         L10n.T("标签：", "Tags: ") + string.Join(L10n.T("、", ", "), tags.Select(t => t.Name));
            }

            string snippet = Results[rowIndex].ContentSnippet ?? string.Empty;
            if (snippet.Length > 0)
            {
                reason = (string.IsNullOrEmpty(reason) ? string.Empty : reason + "\n") + L10n.T("内容命中：", "Content match: ") + snippet;
            }

            if (columnIndex >= 0 && columnIndex < Grid.Columns.Count)
            {
                var column = Grid.Columns[columnIndex];
                var hit = Results[rowIndex];
                string? full = null;
                string columnName = column.Name ?? string.Empty;
                if (columnName.Contains("Name", StringComparison.OrdinalIgnoreCase))
                {
                    full = hit.Name;
                }
                else if (columnName.Contains("Path", StringComparison.OrdinalIgnoreCase))
                {
                    full = hit.Path;
                }

                if (!string.IsNullOrEmpty(full))
                {
                    int textWidth = Ui.MeasureWidth(full, Shell.Theme.FontBody);
                    if (textWidth > column.Width - 18)   // cell padding
                    {
                        reason = (string.IsNullOrEmpty(reason) ? string.Empty : reason + "\n") +
                                 (full == hit.Path ? L10n.T("完整路径：", "Full path: ") : L10n.T("完整名称：", "Full name: ")) + full;
                    }
                }
            }

            return reason;
        }
        catch
        {
            return string.Empty;
        }
    }

    private void CancelCellTip()
    {
        _cellTipDelay.Stop();
        _cellTip.Hide(Grid);
    }

    /// <summary>Hides a hovering cell tip, e.g. when its page is covered by another one.</summary>
    internal void DismissCellTip() => CancelCellTip();

    private void ShowCellTip()
    {
        _cellTipDelay.Stop();
        if (_cellTipText.Length == 0 || !Grid.IsHandleCreated)
        {
            return;
        }

        _cellTip.ShowNear(_cellTipText, Grid, Grid.PointToClient(Cursor.Position), _cellTip.AutoPopDelay);
    }

    protected void BuildGrid()
    {
        Grid.Dock = DockStyle.Fill;
        Grid.BorderStyle = BorderStyle.None;
        Grid.VirtualMode = true;
        Grid.AllowUserToAddRows = false;
        Grid.AllowUserToDeleteRows = false;
        Grid.AllowUserToOrderColumns = false;
        Grid.ReadOnly = true;
        Grid.RowHeadersVisible = false;
        Grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        Grid.MultiSelect = true;
        Grid.CellValueNeeded += OnCellValueNeeded;
        Grid.CellPainting += OnCellPainting;
        Grid.CellDoubleClick += (_, e) =>
        {
            if ((Control.ModifierKeys & Keys.Control) != 0)
            {
                RowMenu.OpenLocationsDefault();
            }
            else
            {
                RowMenu.OpenDefault();
            }
        };
        Grid.KeyDown += OnGridKeyDown;

        bool fileDropAvailable = true;
        try
        {
            // Drops go to the subclass, which turns them into a query; no modal.
            Grid.AllowDrop = true;
        }
        catch (Exception)
        {
            // OLE drag-drop needs an STA thread with a message loop; unit tests skip it.
            fileDropAvailable = false;
        }

        if (fileDropAvailable)
        {
            Grid.DragEnter += (_, e) =>
            {
                e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            };
            Grid.DragDrop += (_, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
                {
                    e.Effect = DragDropEffects.Copy;
                    ApplyDroppedPaths(paths);
                }
            };
            // Drag out uses CF_HDROP. Only a press inside a data cell starts it: recording every
            // MouseDown made header-divider drags fire DoDragDrop instead of resizing.
            Grid.MouseDown += (_, e) =>
            {
                _gridDragStart = e.Button == MouseButtons.Left && HitTestIsCell(e.Location)
                    ? e.Location
                    : null;
            };
            Grid.MouseMove += (_, e) =>
            {
                if (e.Button != MouseButtons.Left || _gridDragStart is not Point start)
                {
                    return;
                }

                var dragSize = SystemInformation.DragSize;
                if (Math.Abs(e.X - start.X) < dragSize.Width && Math.Abs(e.Y - start.Y) < dragSize.Height)
                {
                    return;
                }

                // Over a header or scrollbar the user is dragging, not picking files.
                if (!HitTestIsCell(e.Location))
                {
                    _gridDragStart = null;
                    return;
                }

                _gridDragStart = null;
                StartGridDrag();
            };
            Grid.MouseUp += (_, _) =>
            {
                _gridDragStart = null;
            };
        }

        Grid.ShowCellToolTips = false;
        Grid.CellMouseEnter += (_, e) =>
        {
            _cellTipText = e.RowIndex < 0 ? string.Empty : BuildCellTip(e.RowIndex, e.ColumnIndex);
            _cellTipDelay.Stop();
            _cellTip.Hide(Grid);
            if (_cellTipText.Length > 0)
            {
                _cellTipDelay.Start();
            }
        };
        Grid.CellMouseLeave += (_, _) => CancelCellTip();
        Grid.MouseLeave += (_, _) => CancelCellTip();
        Grid.MouseDown += (_, _) => CancelCellTip();
        Grid.MouseWheel += (_, _) => CancelCellTip();
        Grid.Scroll += (_, e) =>
        {
            CancelCellTip();
            if (e.ScrollOrientation != ScrollOrientation.VerticalScroll || Grid.RowCount >= Results.Count ||
                e.NewValue < Grid.RowCount-128 || _extendPending || !Grid.IsHandleCreated) return;
            _extendPending=true;
            Grid.BeginInvoke(() =>
            {
                _extendPending=false;
                if (!Grid.IsDisposed && Grid.RowCount<Results.Count)
                    Ui.SetRowCount(Grid,Math.Min(Results.Count,Grid.RowCount+Ui.MaxDisplayRows));
            });
        };
        Grid.SelectionChanged += (_, _) =>
        {
            if (_restoringViewport) return;
            var hits = SelectedHits();
            SelectedHitChanged?.Invoke(hits.Count > 0 ? hits[0] : null);
        };
        Grid.ColumnHeaderMouseClick += OnColumnHeaderClick;
        Grid.CellContextMenuStripNeeded += (_, e) => e.ContextMenuStrip = RowMenu.Menu;
        Grid.MouseDown += (s, e) =>
        {
            if (e.Button != MouseButtons.Right)
            {
                return;
            }

            var info = Grid.HitTest(e.X, e.Y);
            if (info.RowIndex < 0)
            {
                return;
            }

            if (!Grid.Rows[info.RowIndex].Selected)
            {
                Grid.ClearSelection();
                Grid.Rows[info.RowIndex].Selected = true;
            }
        };
    }

    public DataGridView GridControl => Grid;

    private Point? _gridDragStart;

    /// <summary>True only inside a data cell, not on headers, dividers, scrollbars or empty space.</summary>
    private bool HitTestIsCell(Point location)
    {
        var info = Grid.HitTest(location.X, location.Y);
        return info.Type == DataGridViewHitTestType.Cell && info.RowIndex >= 0 && info.ColumnIndex >= 0;
    }

    /// <summary>Default drop behaviour is a no-op; SearchPage turns the path into a query.</summary>
    protected virtual void ApplyDroppedPaths(IReadOnlyList<string> paths)
    {
    }

    /// <summary>Starts a CF_HDROP drag for existing files and directories only.</summary>
    private void StartGridDrag()
    {
        if (Grid.SelectedRows.Count == 0)
        {
            return;
        }

        var paths = new List<string>();
        foreach (DataGridViewRow row in Grid.SelectedRows)
        {
            if (row.Index < 0 || row.Index >= Results.Count)
            {
                continue;
            }

            string path = Results[row.Index].Path;
            if (File.Exists(path) || Directory.Exists(path))
            {
                paths.Add(path);
            }
        }

        if (paths.Count == 0)
        {
            Ui.SetSummary(Summary, L10n.T("无法拖出：选中项在本机不存在（历史/已删除项）", "Cannot drag a deleted or historical item that no longer exists."));
            return;
        }

        if (paths.Count > 500)
        {
            Ui.SetSummary(Summary, L10n.T("拖出失败：一次最多拖出 500 项，请缩小选择范围", "Select no more than 500 items to drag at once."),
                (L10n.IsEnglish ? $"You selected {paths.Count:N0} items. The 500-item limit prevents accidentally dragging a whole result set." : $"当前选中 {paths.Count:N0} 项，超过 500 项上限（防止误拖整个结果集造成长时间系统操作）。"));
            return;
        }

        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, paths.ToArray());
        try
        {
            Grid.DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            Ui.SetSummary(Summary, L10n.T("拖出不可用：", "Cannot drag: ") + ex.Message);
            return;
        }

        Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Dragged {paths.Count:N0} items. Explorer moves within one drive and copies between drives by default." : $"已拖出 {paths.Count:N0} 项（目标位置由资源管理器处理：同盘移动、跨盘复制）"));
    }

    /// <summary>Overlay used for progress while searching; the cursor never turns into a wait spinner.</summary>
    protected SearchProgressBand Band => _band ??= Ui.AttachProgressBand(Grid.Parent ?? this, Grid);

    public void RefreshNow() => ExecuteQuery(CancellationToken.None);

    protected void BuildColumns()
    {
        // Reset the row count before rebuilding columns; otherwise every row is updated one by one.
        int preservedRowCount = Grid.RowCount;
        Grid.SuspendLayout();
        Grid.RowCount = 0;
        Grid.Columns.Clear();

        // User column order wins; columns missing from it keep the design order.
        var layouts = Config.Columns.Where(c => c.Visible).ToList();
        if (Config.ColumnOrder is { Count: > 0 } preferred)
        {
            layouts = layouts
                .OrderBy(c =>
                {
                    int index = preferred.FindIndex(n => string.Equals(n, c.Name, StringComparison.OrdinalIgnoreCase));
                    return index < 0 ? int.MaxValue : index;
                })
                .ThenBy(c => c.Order)
                .ToList();
        }
        else
        {
            layouts = layouts.OrderBy(c => c.Order).ToList();
        }

        foreach (var layout in layouts)
        {
            var column = new DataGridViewTextBoxColumn
            {
                Name = layout.Name,
                HeaderText = layout.DisplayTitle,
                FillWeight = layout.Width > 0 ? layout.Width : 120,
                MinimumWidth = 60,
                SortMode = DataGridViewColumnSortMode.Programmatic,
        // Keep the design width in Tag: reading column.Width in Fill mode returns the allocated result.
                Tag = layout.Width > 0 ? layout.Width : 120,
            };
            Grid.Columns.Add(column);
            try
            {
                column.Width = layout.Width > 0 ? layout.Width : 120;
            }
            catch
            {
            }
        }

        // Fill mode is required, or columns keep their configured pixel widths and a narrow window
        // scrolls sideways; MinimumWidth from FitColumns keeps headers readable.
        Grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

        // Dragging a divider pins that column to a fixed width while the rest keep filling by weight,
        // so manual widths survive and narrow windows still avoid a scrollbar.
        Grid.AllowUserToResizeColumns = true;
        if (!_columnResizeWired)
        {
            _columnResizeWired = true;
            Grid.UserColumnWidthCommitted += () =>{
                _widthSaveTimer.Stop();_widthSaveTimer.Start();
            };
        }
        ApplyUserColumnWidths();

        Ui.StyleGrid(Grid, Shell.Theme);
        foreach (DataGridViewColumn column in Grid.Columns)
        {
            if (column.Name is "size")
            {
                column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            }
        }

        Ui.SetRowCount(Grid, Results.Count > 0 ? Math.Min(Results.Count, Ui.MaxDisplayRows) : preservedRowCount);
        UpdateSortGlyphs();
        Grid.ResumeLayout();
    }

    protected void UpdateSortGlyphs()
    {
        foreach (DataGridViewColumn column in Grid.Columns)
        {
            column.HeaderCell.SortGlyphDirection =
                string.Equals(column.Name, SortColumn, StringComparison.OrdinalIgnoreCase)
                    ? (SortDescending ? SortOrder.Descending : SortOrder.Ascending)
                    : SortOrder.None;
        }
    }

    protected abstract void ExecuteQuery(CancellationToken ct);

    /// <summary>Restarts one shared timer, so typing runs a single query after the last keystroke.</summary>
    protected void ExecuteQueryDebounced(int delayMs)
    {
        if (!_debounceConfigured)
        {
            _debounce.Tick += (_, _) =>
            {
                if (ContainsFocus && FromHandle(Native.Win32.GetFocus()) is TextBox input &&
                    NightSearchInput.IsComposing(input)) return;
                _debounce.Stop();
                ExecuteQuery(CancellationToken.None);
            };
            _debounceConfigured = true;
        }

        _debounce.Interval = Math.Max(10, delayMs);
        _debounce.Stop();
        _debounce.Start();
    }

    /// <summary>Cancels the debounce and the in-flight query, then requeries immediately.</summary>
    protected void ExecuteQueryNow()
    {
        _debounce.Stop();
        ExecuteQuery(CancellationToken.None);
    }

    protected void StartQuery(Query query, string summaryFormat, string? shortFormat = null, bool background = false)
    {
        Query = query;
        Service.Touch();
        CancelCurrentQuery();
        CancelSort();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var order = CurrentOrder;
        bool quiet = background && Results.Count != 0;
        int maxResults = Config.EffectiveMaxResults;
        int generation = ++_queryGeneration;

        // Reset the historical snapshot state per query; the status color reverts too.
        bool wasHistory = ResultsAreHistorical;
        ResultsAreHistorical = query.AsOf.HasValue;
        HistoryAsOf = query.AsOf.GetValueOrDefault();
        HistoryAsOfClamped = false;
        HistoryError = string.Empty;
        HistoryOldestReplayable = DateTime.MaxValue;
        if (!ResultsAreHistorical && wasHistory)
        {
            Summary.ForeColor = Shell.Theme.TextSecondary;
        }

        object owner = new object();
        _queryOwner = owner;
        var band = Band;
        if (!quiet)
        {
            if (!_bandStopHooked)
            {
                _bandStopHooked = true;
                band.StopRequested += OnBandStopRequested;
            }

            band.ShowStop = true;
            band.Begin(owner, query.AsOf.HasValue
                ? L10n.T("正在回放变更日志（历史快照）…", "Replaying change history…")
                : query.IsEmpty ? L10n.T("正在列出全盘对象…", "Listing indexed items…") : L10n.T("正在检索…", "Searching…"));
            Ui.SetSummary(Summary, query.AsOf.HasValue ? L10n.T("正在生成历史快照…", "Building snapshot…")
                : query.HasContentFilter ? L10n.T("第一步：按文件名索引缩小范围…", "Narrowing by indexed name…") : L10n.T("正在检索…", "Searching…"));
        }

        bool Current() => !IsDisposed && !Disposing && ReferenceEquals(_queryOwner, owner) && !token.IsCancellationRequested;
        var progress = quiet ? null : new Progress<double>(p =>
        {
            if (Current()) band.SetProgress(owner, p);
        });

        _ = Task.Run(() =>
        {
            List<SearchHit>? finalHits = null;
            Action? completion = null;
            Exception? failure = null;
            int completed = 0;
            EnterLowLatency();

            void Publish(List<SearchHit> hits, bool final, Action? afterFinal = null)
            {
                if (!final && quiet) return;
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(order.Column))
                {
                    if (!final || query.SortKey != order.Column || query.SortDescending != order.Descending ||
                        !string.IsNullOrEmpty(order.Secondary))
                        SearchEngine.Sort(hits, order.Column, order.Descending, order.Secondary, order.SecondaryDescending, token);
                }
                else if (final && hits.Count is > 1 and <= 5000)
                {
                    hits = InsightServices.ApplyMemoryBoost(hits, query.Raw, userSorted: false);
                }

                if (final)
                {
                    finalHits = hits;
                    completion = afterFinal;
                    return;
                }

                PostToUi(() =>
                {
                    if (Volatile.Read(ref completed) != 0 || !Current()) return;
                    ApplyCore(hits);
                    if (!Current()) return;
                    string label = query.HasContentFilter ? L10n.T("正在核对文件内容…", "Checking file contents…") : L10n.T("正在整理其余结果…", "Preparing remaining results…");
                    band.SetLabel(owner, label);
                    Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Showing {hits.Count:N0} items · {label}" : $"已显示 {hits.Count:N0} 项 · {label}"));
                });
            }

            // Commit results and retire their owner on the UI thread, even across handle recreation.
            void Complete()
            {
                if (!Current()) return;
                try
                {
                    if (failure != null)
                        Ui.SetSummary(Summary, L10n.T("查询失败", "Search failed"), L10n.T("查询失败：", "Search failed: ") + failure.Message);
                    else if (finalHits == null)
                        Ui.SetSummary(Summary, L10n.T("查询已取消", "Search canceled"));
                    else
                    {
                        ApplyCore(finalHits);
                        if (Current()) completion?.Invoke();
                    }
                }
                finally
                {
                    if (Current())
                    {
                        FinishQuery();
                        if (finalHits != null && CurrentOrder != order) ApplySort();
                        OnQueryEnded(stopped: false);
                    }
                }
            }

            void ApplyCore(List<SearchHit> hits)
            {
                if (token.IsCancellationRequested || generation != _queryGeneration)
                {
                    return;
                }

                // Incremental results: the grid shows at most Ui.MaxDisplayRows rows while Results keeps
                // the full set. Always go through Ui.SetRowCount; a raw shrink removes rows one by one.
                if (!ReferenceEquals(Results, hits)) Service.NoteRetiredResults(Results);
                if (!ReferenceEquals(LastResult?.Hits, hits)) LastResult = null;
                Results = hits;
                Ui.SetRowCount(Grid, Math.Min(hits.Count, Ui.MaxDisplayRows));
                Grid.Invalidate();
                band.SetHits(owner, hits.Count);
            }

            // asof: uses the time-machine snapshot instead of the query hot path; errors go to Error.
            void RunHistoryQuery(DateTime requestedAsOf, int historyMax, CancellationToken historyToken, int historyGeneration)
            {
                // A future asof is treated as now; the replay window is empty.
                bool clamped = requestedAsOf > DateTime.Now;
                DateTime effectiveAsOf = clamped ? DateTime.Now : requestedAsOf;

                TimeMachine.HistorySearchResult history;
                try
                {
                    history = TimeMachine.SearchAsOf(Service.Engine, query, effectiveAsOf, historyMax, progress, historyToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    history = new TimeMachine.HistorySearchResult
                    {
                        Error = L10n.T("历史检索失败：", "Snapshot search failed: ") + ex.Message,
                        OldestReplayable = DateTime.MaxValue,
                    };
                }

                if (historyToken.IsCancellationRequested || historyGeneration != _queryGeneration)
                {
                    return;
                }

                Publish(history.Hits, final: true, afterFinal: () =>
                {
                    HistoryAsOf = effectiveAsOf;
                    HistoryAsOfClamped = clamped;
                    HistoryError = history.Error;
                    HistoryOldestReplayable = history.OldestReplayable;
                    ShowHistorySummary(history, historyMax);
                    OnResultsUpdated();
                });
            }

            try
            {
                token.ThrowIfCancellationRequested();
                using var scan = Shell.Searches.Begin();
                if (query.AsOf.HasValue)
                {
                    RunHistoryQuery(query.AsOf.Value, maxResults, token, generation);
                    return;
                }

                SearchResult result = Service.Search.Run(query, maxResults, token, progress, hits =>
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    Publish(hits is List<SearchHit> list ? list : hits.ToList(), final: false);
                });

                if (token.IsCancellationRequested || generation != _queryGeneration)
                {
                    return;
                }

                void UpdateSummaryAndStats()
                {
                    if (token.IsCancellationRequested || generation != _queryGeneration)
                    {
                        return;
                    }

                    LastResult = result;
                    // List the three numbers separately: listed rows, total in the index, visited nodes.
                    long indexed = Service.Engine.TotalNodes;
                    string coverage = (L10n.IsEnglish ? $"; {indexed:N0} indexed files and folders; {result.Scanned:N0} checked" : $"；索引共 {indexed:N0} 个文件与文件夹，本次遍历 {result.Scanned:N0} 项");
                    bool capped = result.Truncated;
                    string capNote = capped
                        ? (L10n.IsEnglish ? $" (reached the {maxResults:N0}-result limit. Refine the search " : $"（已达单次显示上限 {maxResults:N0} 项，索引里还有更多：请细化关键词，") +
                          L10n.T("或在“索引与设置 → 最大检索结果数”调高上限）", "or raise the result limit in Settings.)")
                        : string.Empty;
                    if (Results.Count > Ui.MaxDisplayRows)
                    {
                        capNote += (L10n.IsEnglish ? $" (scroll to load {Ui.MaxDisplayRows:N0} rows at a time. Sorting, counts and export include all {Results.Count:N0} items.)" : $"（列表每次加载 {Ui.MaxDisplayRows:N0} 行，向下滚动继续加载；排序、计数、导出仍按全部 {Results.Count:N0} 项）");
                    }

                    // Supplementary passes and post-filters must be reported, or the counts look wrong.
                    LastAssistHits = result.AssistHits;
                    LastAssistReason = result.AssistReason;
                    string assistNote = result.AssistHits > 0 && result.AssistReason.Length > 0
                        ? L10n.T("；", "; ") + result.AssistReason
                        : string.Empty;
                    string tagNote = result.TagFilterApplied
                        ? L10n.T("；已按 tag: 过滤（标签在结果集上后置过滤，若首轮已达显示上限，带标签项可能少于理论值）", "; tags are filtered after search. A capped result set may omit tagged items")
                        : string.Empty;
                    // Report how many files content: read and whether it hit the cap, or a miss reads as
                    // "not on disk".
                    bool contentIncomplete = result.ContentCapped || result.ContentSkipped > 0;
                    string contentNote = query.HasContentFilter
                        ? (L10n.IsEnglish ? $"; read {result.ContentScanned:N0} files; {result.ContentMatched:N0} content matches" : $"；内容检索读取 {result.ContentScanned:N0} 个文件，命中 {result.ContentMatched:N0} 项")
                          + (result.ContentSkipped > 0 ? (L10n.IsEnglish ? $" ({result.ContentSkipped:N0} unreadable or non-text files skipped)" : $"（{result.ContentSkipped:N0} 个读不了/非文本已跳过）") : string.Empty)
                          + (result.ContentCapped
                              ? L10n.T("；已达读取预算上限，未读的文件按未命中处理（请缩小 path:/ext: 范围再试）", "; read limit reached. Unchecked files count as nonmatches. Narrow by path: or ext:.")
                              : string.Empty)
                        : string.Empty;
                    string assistShort = result.AssistHits > 0 ? (L10n.IsEnglish ? $" · {result.AssistHits:N0} extra" : $" · 补充 {result.AssistHits:N0}") : string.Empty;

                    // attr:cloud/encrypted/sparse/notindexed require extended attributes; on a legacy index the bits
                    // are always 0 and must not be reported as absent files.
                    string attrNote = result.ExtendedAttributesUncollected
                        ? L10n.T("；本索引由 v4 及更早的索引文件加载，尚未采集加密/稀疏/云占位属性", "; this index was saved with v4 or earlier and lacks encryption, sparse file and cloud placeholder attributes. ") +
                          L10n.T("（这里的 0 项表示「没采到」而不是「不存在」）；到「索引与设置」重新索引后即可按属性筛选", "Zero means not collected, not absent. Rebuild the index in Settings to enable these filters.")
                        : string.Empty;

                    string restricted = Service.RestrictedMode ? L10n.T("；受限模式（仅用户目录）", "; limited to your user folder") : string.Empty;
                    string shortText;
                    string fullText;

                    if (query.IsEmpty)
                    {
                        shortText = (L10n.IsEnglish ? $"{Results.Count:N0} listed · {result.ElapsedMs} ms" : $"已列出 {Results.Count:N0} 项 · {result.ElapsedMs} ms");
                        fullText = (L10n.IsEnglish ? $"{indexed:N0} indexed files and folders · {Results.Count:N0} listed in {result.ElapsedMs} ms" : $"全盘索引共 {indexed:N0} 个文件与文件夹（已列出 {Results.Count:N0} 项，耗时 {result.ElapsedMs} ms）") +
                                   coverage + capNote + restricted;
                    }
                    else if (Results.Count == 0)
                    {
                        shortText = (L10n.IsEnglish ? $"No matches · {result.ElapsedMs} ms" : $"没有匹配项 · {result.ElapsedMs} ms");
                        fullText = string.Format(summaryFormat, 0, result.ElapsedMs) + coverage + capNote +
                                   L10n.T("；没有匹配项。若筛选的是「今天」，多半是索引还没同步到今天的变更，", "; no matches. Today's changes may not be indexed yet. ") +
                                   L10n.T("可在「索引与设置」点「重新索引」，或等增量同步完成", "Rebuild in Settings or wait for the next sync.") + restricted + assistNote + attrNote;
                    }
                    else
                    {
                        // Report scanned nodes so a slow query can be attributed.
                        shortText = string.Format(shortFormat ?? L10n.T("{0:N0} 项 · {1} ms", "{0:N0} items · {1} ms"), Results.Count, result.ElapsedMs) + assistShort;
                        fullText = string.Format(summaryFormat, Results.Count, result.ElapsedMs) +
                                   (L10n.IsEnglish ? $" ({result.Scanned:N0} entries scanned)" : $"（扫描 {result.Scanned:N0} 个节点）") +
                                   coverage + capNote + restricted + assistNote + tagNote + attrNote;
                    }

                    string errorNote = string.IsNullOrEmpty(result.Error)
                        ? string.Empty
                        : (L10n.IsEnglish ? $"; incomplete results: {result.Error}" : $"；本次结果不完整：{result.Error}");
                    if (errorNote.Length > 0)
                    {
                        shortText = L10n.T("结果不完整 · ", "Incomplete results · ") + shortText;
                    }
                    if (contentIncomplete)
                    {
                        if (Results.Count == 0)
                            fullText = L10n.T("已检查的文件中没有匹配项", "No matches in the files checked") + coverage + restricted;
                        shortText = Results.Count == 0
                            ? (L10n.IsEnglish ? $"Content search incomplete · {result.ElapsedMs} ms" : $"内容检索未覆盖全部候选 · {result.ElapsedMs} ms")
                            : L10n.T("内容检索不完整 · ", "Content search incomplete · ") + shortText;
                    }
                    Ui.SetSummary(Summary, shortText, fullText + contentNote + errorNote);

                    OnResultsUpdated();
                }

                Publish(result.Hits, final: true, afterFinal: UpdateSummaryAndStats);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Volatile.Write(ref completed, 1);
                PostToUi(Complete);
                Service.Touch();
                ExitLowLatency();
            }
        });
    }

    private void FinishQuery()
    {
        var owner = _queryOwner;
        _queryOwner = null;
        _cts?.Dispose();
        _cts = null;
        if (owner != null) _band?.End(owner);
    }

    protected void CancelCurrentQuery()
    {
        _cts?.Cancel();
        FinishQuery();
    }

    protected virtual void OnQueryEnded(bool stopped) { }

    private void OnBandStopRequested()
    {
        if (_queryOwner == null || !Band.IsForeground(_queryOwner)) return;
        _debounce.Stop();
        CancelCurrentQuery();
        Ui.SetSummary(Summary, L10n.T("查询已取消", "Search canceled"));
        OnQueryEnded(stopped: true);
    }

    /// <summary>Status line for a historical snapshot; the approximations go to the follow tooltip.</summary>
    protected void ShowHistorySummary(TimeMachine.HistorySearchResult history, int maxResults)
    {
        string time = HistoryAsOf.ToString("yyyy-MM-dd HH:mm");
        bool failed = !string.IsNullOrEmpty(history.Error);

        string oldest = HistoryOldestReplayable == DateTime.MaxValue
            ? L10n.T("该卷没有任何可回放的变更记录（变更历史未启用或已被清空），任何 asof 时间点都会被明确拒绝", "No change history is available for this drive. History was disabled or cleared, so asof: cannot be used.")
            : HistoryOldestReplayable.ToString("yyyy-MM-dd HH:mm") + L10n.T("（变更日志只保留最近 7 天）", " (change history covers only the last 7 days)");

        var lines = new List<string>
        {
            (L10n.IsEnglish ? $"Snapshot at {time} (approximate). Reconstructed from the current index and change journal, not a backup." : $"历史快照 @ {time}（近似）：从当前索引出发、反向回放变更日志得到的时点快照，不是磁盘备份。")
                + (HistoryAsOfClamped ? (L10n.IsEnglish ? $" The requested time is in the future. Using {DateTime.Now:yyyy-MM-dd HH:mm}." : $"请求的 asof 时间晚于现在，已按现在（{DateTime.Now:yyyy-MM-dd HH:mm}）处理。") : string.Empty),
            (L10n.IsEnglish ? $"{Results.Count:N0} items · {history.Scanned:N0} entries checked · {history.ElapsedMs:N0} ms" : $"共 {Results.Count:N0} 项 · 扫描 {history.Scanned:N0} 个节点 · 耗时 {history.ElapsedMs:N0} ms"),
            L10n.T("· Size / 修改时间为近似值：asOf 之后内容改过的项只能沿用当前值；历史补回项（现已不存在）的大小与时间不可知，列表显示 —。", "· Size and modification time are estimates. Changed files show current values. Missing historical values show as —."),
            L10n.T("· 目录归属：父目录已被删除或不在当前索引中时，路径退化为裸文件名，详情面板标注“目录归属不可知”。", "· If a parent folder is missing from the index, only the name is shown. Details marks the folder as unknown."),
            L10n.T("· 日志完整性：若系统 USN 日志在时间窗内被轮转，窗口内更早的变化可能缺失（无法廉价检测，按无变化处理）。", "· If Windows rotated the USN journal, earlier changes may be missing and are treated as unchanged."),
            L10n.T("· 可回溯下限：", "· Earliest available: ") + oldest + L10n.T("。", "."),
            L10n.T("· 历史项（asOf 之后已删除/改名）不提供打开、定位、删除等动作；复制路径/名称仍可用。", "· Deleted or renamed historical items cannot be opened, located or deleted. Their names and paths can still be copied."),
        };

        if (history.Truncated || Results.Count >= maxResults)
        {
            lines.Add((L10n.IsEnglish ? $"· Reached the {maxResults:N0}-result limit. Refine the search or raise the limit in Settings." : $"· 已达单次结果上限 {maxResults:N0} 项：请细化关键词，或在“索引与设置 → 最大检索结果数”调高上限。"));
        }

        if (failed)
        {
            lines.Add(L10n.T("· 检索失败/降级原因：", "· Search errors or limitations: ") + history.Error.Replace("\r\n", " / ").Replace("\n", " / "));
        }

        string shortText = failed && Results.Count == 0
            ? (L10n.IsEnglish ? $"Snapshot unavailable · {time}" : $"历史快照不可用 · {time}")
            : (L10n.IsEnglish ? $"● Snapshot at {time} (approx.) · {Results.Count:N0} items · {history.ElapsedMs:N0} ms" : $"● 历史快照 @ {time}（近似） · {Results.Count:N0} 项 · {history.ElapsedMs:N0} ms") +
              (failed ? L10n.T("（部分卷不可用）", " (some drives unavailable)") : string.Empty);

        Ui.SetSummary(Summary, shortText, string.Join(Environment.NewLine, lines));
        Summary.ForeColor = failed ? Shell.Theme.Warning : Shell.Theme.Primary;
    }

    /// <summary>Raised after a refresh; subclasses update derived stats.</summary>
    protected virtual void OnResultsUpdated()
    {
    }

    private CancellationTokenSource? _sortCts;

    private static int _lowLatencyUsers;
    private static System.Runtime.GCLatencyMode _latencyBefore = System.Runtime.GCLatencyMode.Interactive;

    /// <summary>Switches GC to low latency while querying; nested calls are reference counted.</summary>
    private static void EnterLowLatency()
    {
        if (Interlocked.Increment(ref _lowLatencyUsers) != 1)
        {
            return;
        }

        _latencyBefore = System.Runtime.GCSettings.LatencyMode;
        if (_latencyBefore == System.Runtime.GCLatencyMode.SustainedLowLatency)
        {
            return;
        }

        try
        {
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        }
        catch (ArgumentOutOfRangeException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void ExitLowLatency()
    {
        if (Interlocked.Decrement(ref _lowLatencyUsers) != 0)
        {
            return;
        }

        try
        {
            System.Runtime.GCSettings.LatencyMode = _latencyBefore;
        }
        catch
        {
        }
    }

    private void CancelSort()
    {
        var running = _sortCts;
        if (running == null) return;
        _sortCts = null;
        running.Cancel();
        running.Dispose();
        _band?.End(running);
    }

    protected void ApplySort()
    {
        CancelSort();
        if (string.IsNullOrEmpty(SortColumn) || QueryInProgress) return;

        var rows = Results;
        var order = CurrentOrder;
        if (rows.Count < 2000)
        {
            SearchEngine.Sort(rows, order.Column, order.Descending, order.Secondary, order.SecondaryDescending);
            Grid.Invalidate();
            return;
        }

        // Never mutate a list being read by the virtual grid or by an earlier worker.
        var sorted = new List<SearchHit>(rows);
        var request = _sortCts = new CancellationTokenSource();
        var token = request.Token;
        Band.ShowStop = false;
        Band.Begin(request, L10n.T("正在按所选列排序…", "Sorting by column…"));
        _ = Task.Run(() =>
        {
            Exception? failure = null;
            try
            {
                SearchEngine.Sort(sorted, order.Column, order.Descending, order.Secondary, order.SecondaryDescending, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { failure = ex; }

            PostToUi(() =>
            {
                if (!ReferenceEquals(request, _sortCts)) return;
                _sortCts = null;
                request.Dispose();
                try
                {
                    if (!ReferenceEquals(rows, Results) || IsDisposed) return;
                    if (failure != null)
                    {
                        Ui.SetSummary(Summary, L10n.T("排序失败", "Sort failed"), L10n.T("排序失败：", "Sort failed: ") + failure.Message);
                        return;
                    }
                    rows.Clear();
                    rows.AddRange(sorted);
                    Grid.Invalidate();
                }
                finally { _band?.End(request); }
            });
        });
    }

    private void OnColumnHeaderClick(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.ColumnIndex < 0 || e.ColumnIndex >= Grid.Columns.Count)
        {
            return;
        }

        // Right click on a header opens the column menu; left click still sorts.
        if (e.Button == MouseButtons.Right)
        {
            ShowColumnMenu(e.ColumnIndex);
            return;
        }

        string key = Grid.Columns[e.ColumnIndex].Name;
        bool descending = !(SortColumn == key && SortDescending);
        if ((Control.ModifierKeys & Keys.Control) == Keys.Control)
        {
            SecondarySort = key;
            SecondarySortDescending = descending;
            Config.SecondarySortColumn = key;
            Config.SecondarySortDescending = descending;
            Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Then by {key} ({(descending ? "descending" : "ascending")})" : $"二级排序：{key} {(descending ? "降序" : "升序")}"));
        }
        else
        {
            SortColumn = key;
            SortDescending = descending;
            Config.SortColumn = key;
            Config.SortDescending = descending;
            // An explicit header click disables the smart sort from then on, next launch included.
            Config.SortModeExplicit = true;
            Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Sort by {key} ({(descending ? "descending" : "ascending")})" : $"排序：{key} {(descending ? "降序" : "升序")}"));
        }

        ApplySort();
        UpdateSortGlyphs();
        Grid.Invalidate();
    }

    /// <summary>Sorts by SearchHit.Score, which the engine computed at match time.</summary>
    protected void SetRelevanceSort()
    {
        SortColumn = "relevance";
        SortDescending = true;
        Config.SortColumn = SortColumn;
        Config.SortDescending = true;
        Config.SortModeExplicit = true;
        Shell.SaveConfig();

        ApplySort();
        UpdateSortGlyphs();
        Grid.Invalidate();
        Ui.SetSummary(Summary, L10n.T("排序：最匹配（相关度）", "Sort by relevance"),
            L10n.T("相关度排序规则：完全同名 > 文件名前缀命中 > 词首命中 > 名称包含 > 仅路径包含；", "Ranked by exact name, name prefix, word start, name substring, then path. ") +
            L10n.T("同分时文件名更短的优先，最后按索引序稳定收尾。点任意列头可切回按列排序。", "Ties favor shorter names, then index order. Click a column header to sort by it."));
    }


    private ResultColumnMenu? _columnMenu;

    /// <summary>Header menu: show/hide, move and reset columns. Order persists to AppConfig.ColumnOrder.</summary>
    private void ShowColumnMenu(int columnIndex)
    {
        var menu = _columnMenu ??= new ResultColumnMenu();
        menu.ClearOptions();

        // Relevance is not a real column, so it gets a menu entry at the top.
        var relevance = new ToolStripMenuItem(L10n.T("按相关度排序（最匹配）", "Sort by relevance"))
        {
            Checked = string.Equals(SortColumn, "relevance", StringComparison.OrdinalIgnoreCase),
        };
        relevance.Click += (_, _) => SetRelevanceSort();
        menu.Items.Add(relevance);
        menu.Items.Add(new ToolStripSeparator());

        var displayNames = Grid.Columns.Cast<DataGridViewColumn>().Select(c => c.Name).ToList();

        foreach (string name in displayNames)
        {
            var layout = Config.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (layout is null)
            {
                continue;
            }

            var item = new ToolStripMenuItem(layout.DisplayTitle) { Checked = true, CheckOnClick = false };
            item.Click += (_, _) =>
            {
                layout.Visible = false;
                BuildColumns();
                PersistColumnOrder();
                Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Hidden: {layout.DisplayTitle}. Right-click a header to show it again." : $"已隐藏列：{layout.DisplayTitle}（表头右键列菜单可恢复）"));
            };
            menu.Items.Add(item);
        }

        foreach (var layout in Config.Columns.Where(c => !c.Visible).OrderBy(c => c.Order))
        {
            var item = new ToolStripMenuItem(layout.DisplayTitle) { Checked = false, CheckOnClick = false };
            item.Click += (_, _) =>
            {
                layout.Visible = true;
                BuildColumns();
                PersistColumnOrder();
                Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Shown: {layout.DisplayTitle}" : $"已显示列：{layout.DisplayTitle}"));
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());

        string currentName = Grid.Columns[columnIndex].Name;
        string currentTitle = Grid.Columns[columnIndex].HeaderText;
        int currentIndex = displayNames.IndexOf(currentName);
        var up = new ToolStripMenuItem((L10n.IsEnglish ? $"Move “{currentTitle}” up" : $"上移「{currentTitle}」")) { Enabled = currentIndex > 0 };
        up.Click += (_, _) => MoveColumn(currentIndex, -1);
        menu.Items.Add(up);

        var down = new ToolStripMenuItem((L10n.IsEnglish ? $"Move “{currentTitle}” down" : $"下移「{currentTitle}」"))
        {
            Enabled = currentIndex >= 0 && currentIndex < displayNames.Count - 1,
        };
        down.Click += (_, _) => MoveColumn(currentIndex, +1);
        menu.Items.Add(down);

        menu.Items.Add(new ToolStripSeparator());
        var reset = new ToolStripMenuItem(L10n.T("恢复默认列顺序", "Reset column order"));
        reset.Click += (_, _) =>
        {
            Config.ColumnOrder = null;
            BuildColumns();
            PersistColumnOrder();
            Shell.SaveConfig();
            Ui.SetSummary(Summary, L10n.T("已恢复默认列顺序", "Column order reset"));
        };
        menu.Items.Add(reset);

        // Widths get their own reset entry; merging it with the order reset would surprise.
        var resetWidths = new ToolStripMenuItem(L10n.T("恢复默认列宽（清除我拖过的宽度）", "Reset column widths"))
        {
            Enabled = Config.ColumnWidths is { Count: > 0 },
        };
        resetWidths.Click += (_, _) =>
        {
            ResetUserColumnWidths();
            Shell.SaveConfig();
            Ui.SetSummary(Summary, L10n.T("已恢复默认列宽：所有列重新按窗口宽度自动分配", "Column widths now fit the window automatically"));
        };
        menu.Items.Add(resetWidths);

        menu.Show(Cursor.Position);
    }

    /// <summary>Persists the order of the visible columns by name.</summary>
    private void PersistColumnOrder()
    {
        Config.ColumnOrder = Grid.Columns.Cast<DataGridViewColumn>()
            .Select(c => c.Name)
            .ToList();
        Shell.SaveConfig();
    }


    /// <summary>Debounces width saves; the event fires per pixel.</summary>
    private readonly System.Windows.Forms.Timer _widthSaveTimer = new() { Interval = 400 };

    private bool _columnResizeWired;
    private bool _applyingUserWidths;

    /// <summary>Applies saved fixed widths; other columns keep filling by weight.</summary>
    private void ApplyUserColumnWidths()
    {
        var saved = Config.ColumnWidths;
        if (saved is null || saved.Count == 0)
        {
            return;
        }

        _applyingUserWidths = true;
        try
        {
            // Widths are stored in logical pixels; a zero ColumnWidthsDpi means the current DPI.
            double factor = Config.ColumnWidthsDpi > 0
                ? (Grid.DeviceDpi > 0 ? Grid.DeviceDpi : 96) / (double)Config.ColumnWidthsDpi
                : 1d;
            foreach (DataGridViewColumn column in Grid.Columns)
            {
                if (!saved.TryGetValue(column.Name, out int width) || width <= 0)
                {
                    continue;
                }

                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                try
                {
                    column.Width = Math.Max(column.MinimumWidth, (int)Math.Round(width * factor));
                }
                catch
                {
                    // Keep the layout width on a minimum conflict.
                }
            }
        }
        finally
        {
            _applyingUserWidths = false;
        }
    }

    /// <summary>Saves the widths of columns pinned to None mode.</summary>
    private void SaveUserColumnWidths()
    {
        _widthSaveTimer.Stop();
        if (_applyingUserWidths)
        {
            return;
        }

        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        int dpi = Grid.DeviceDpi > 0 ? Grid.DeviceDpi : 96;
        foreach (DataGridViewColumn column in Grid.Columns)
        {
            if (column.AutoSizeMode == DataGridViewAutoSizeColumnMode.None && column.Width > 0)
            {
                map[column.Name] = (int)Math.Round(column.Width * 96d / dpi);
            }
        }

        var previous = Config.ColumnWidths;
        bool same = map.Count == (previous?.Count ?? 0) &&
            map.All(pair => previous is not null &&
                previous.TryGetValue(pair.Key, out int old) && old == pair.Value);
        if (same)
        {
            return;
        }

        Config.ColumnWidths = map.Count > 0 ? map : null;
        Config.ColumnWidthsDpi = dpi;
        Shell.SaveConfig();
    }

    /// <summary>Clears saved widths so every column fills by weight again.</summary>
    private void ResetUserColumnWidths()
    {
        Config.ColumnWidths = null;
        _applyingUserWidths = true;
        try
        {
            foreach (DataGridViewColumn column in Grid.Columns)
            {
                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            }
        }
        finally
        {
            _applyingUserWidths = false;
        }
    }

    /// <summary>Swaps with the neighbour in display order, then rebuilds and persists.</summary>
    private void MoveColumn(int index, int delta)
    {
        var order = Grid.Columns.Cast<DataGridViewColumn>().Select(c => c.Name).ToList();
        int target = index + delta;
        if (index < 0 || target < 0 || index >= order.Count || target >= order.Count)
        {
            return;
        }

        (order[index], order[target]) = (order[target], order[index]);
        Config.ColumnOrder = order;
        BuildColumns();
        Shell.SaveConfig();

        var column = Grid.Columns.Cast<DataGridViewColumn>()
            .FirstOrDefault(c => string.Equals(c.Name, order[target], StringComparison.OrdinalIgnoreCase));
        Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Moved “{column?.HeaderText}” {(delta < 0 ? "up" : "down")}. Right-click a header to adjust." : $"列顺序：已{(delta < 0 ? "上移" : "下移")}「{column?.HeaderText}」（表头右键可继续调整）"));
    }

    protected virtual void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= Results.Count)
        {
            e.Value = string.Empty;

            return;
        }

        var hit = Results[e.RowIndex];
        string key = Grid.Columns[e.ColumnIndex].Name;
        e.Value = key switch
        {
            "name" => hit.Name,
            "path" => hit.Path,
            "size" => hit.Node.IsDirectory ? string.Empty : Ui.FormatSize(hit.Node.Size),
            "modified" => Ui.FormatFileTimeShort(hit.Node.Modified),
            "created" => Ui.FormatFileTimeShort(hit.Node.Created),
            "type" => FileClassifier.DisplayLabel(FileClassifier.Classify(hit.Path, hit.Node.IsDirectory)),
            "ext" => VolumeIndex.ExtensionOf(hit.Path),
            "drive" => hit.Letter + ":",
            "attributes" => Ui.AttributesOf(hit.Node),
            "risk" => hit.Node.IsDirectory ? L10n.T("目录", "Folder") : L10n.T("文件", "File"),
            _ => string.Empty,
        };
    }

    private const int CellPadLeft = 12;
    private const int CellPadRight = 12;

    private void OnCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= Results.Count || e.ColumnIndex < 0 || e.ColumnIndex >= Grid.Columns.Count)
        {
            return;
        }

        // During a column transition the grid repaints every frame; the custom cell painter costs
        // tens of ms on 140 visible cells, so the default painter takes over until it ends.
        if (Ui.InColumnTransition)
        {
            return;
        }

        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        bool hover = !selected && Grid.HoverRow == e.RowIndex;
        string key = Grid.Columns[e.ColumnIndex].Name;

        var theme = Shell.Theme;
        var g = e.Graphics!;

        // Conditional tinting. PaintBackground must come first: the palette tints carry alpha and
        // filling an unpainted buffer blends them with black, i.e. a solid black row.
        e.PaintBackground(e.CellBounds, selected);
        int? tone = RowColoring.Tone(Config, Results[e.RowIndex]);
        if (tone is int toneIndex)
        {
            var (tint, selectedTint, _) = RowColoring.Get(theme, toneIndex);
            using var toneBrush = new SolidBrush(selected ? selectedTint : tint);
            g.FillRectangle(toneBrush, new Rectangle(e.CellBounds.X, e.CellBounds.Y,
                e.CellBounds.Width, Math.Max(1, e.CellBounds.Height)));
        }

        if (hover)
        {
            using var hoverBrush = new SolidBrush(theme.RowHover);
            g.FillRectangle(hoverBrush, new Rectangle(e.CellBounds.X, e.CellBounds.Y,
                e.CellBounds.Width, Math.Max(1, e.CellBounds.Height - 1)));
        }

        string text = e.Value as string ?? string.Empty;
        var hit = Results[e.RowIndex];

        if (key == "name")
        {
            DrawNameCell(e, hit, text);
            e.Handled = true;
            return;
        }

        if (text.Length > 0)
        {
            bool rightAlign = key is "size";
            var bounds = new Rectangle(
                e.CellBounds.X + CellPadLeft,
                e.CellBounds.Y,
                Math.Max(1, e.CellBounds.Width - CellPadLeft - CellPadRight),
                e.CellBounds.Height);

            var font = e.CellStyle?.Font ?? Font ?? SystemFonts.DefaultFont;
            Color color = key switch
            {
                "modified" or "created" => theme.TextSecondary,
                "size" => theme.TextPrimary,
                "type" or "ext" or "drive" or "attributes" or "risk" => theme.TextSecondary,
                _ => theme.TextPrimary,
            };

            var flags = (rightAlign ? TextFormatFlags.Right : TextFormatFlags.Left) |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

            TextRenderer.DrawText(g, text, font, bounds, color, flags);
        }

        e.Handled = true;
    }

    private int DrawTagDots(DataGridViewCellPaintingEventArgs e)
    {
        var tags = TagProvider?.Invoke(e.RowIndex);
        if (tags is null || tags.Count == 0 || e.Graphics is null) return 0;
        var theme = Shell.Theme;
        int dot = Math.Max(5, (int)Math.Round(6 * (DeviceDpi > 0 ? DeviceDpi / 96f : 1f)));
        int gap = Math.Max(3, dot - 2);
        int x = e.CellBounds.Right - CellPadRight - dot;
        int count = Math.Min(3, tags.Count);
        for (int i = count - 1; i >= 0; i--)
        {
            if (x < e.CellBounds.X + CellPadLeft)
            {
                break;
            }

            using var brush = new SolidBrush(TagPalette.Get(theme, tags[i].ColorIndex));
            e.Graphics.FillEllipse(brush, x, e.CellBounds.Y + (e.CellBounds.Height - dot) / 2, dot, dot);
            x -= dot + gap;
        }
        return count * (dot + gap);
    }

    private void DrawNameCell(DataGridViewCellPaintingEventArgs e, SearchHit hit, string text)
    {
        var g = e.Graphics!;
        var font = e.CellStyle?.Font ?? Font ?? SystemFonts.DefaultFont;
        var theme = Shell.Theme;

        int textHeight = TextRenderer.MeasureText(g, "Ag", font, Size.Empty, TextFormatFlags.NoPadding).Height;
        int textTop = e.CellBounds.Y + (e.CellBounds.Height - textHeight) / 2;
        int limitRight = e.CellBounds.Right - CellPadRight - DrawTagDots(e);

        var icon = hit.Node.IsDirectory ? AppIcon.Folder : Icons.ForPath(hit.Path, false);
        var iconColor = hit.Node.IsDirectory
            ? theme.Primary
            : icon switch
            {
                AppIcon.Image => Color.FromArgb(14, 160, 144),
                AppIcon.Video => Color.FromArgb(139, 108, 246),
                AppIcon.Music => Color.FromArgb(214, 132, 24),
                AppIcon.Archive => Color.FromArgb(226, 116, 45),
                AppIcon.Code => Color.FromArgb(46, 128, 214),
                AppIcon.Database => Color.FromArgb(52, 148, 120),
                _ => theme.TextMuted,
            };

        int iconSize = 16;
        Icons.Draw(g, icon,
            new Rectangle(e.CellBounds.X + CellPadLeft, e.CellBounds.Y + (e.CellBounds.Height - iconSize) / 2,
                iconSize, iconSize),
            iconColor, 1.6f);

        int x = e.CellBounds.X + CellPadLeft + iconSize + 9;
        if (x >= limitRight)
        {
            return;
        }

        var bounds = new Rectangle(x, textTop, limitRight - x, textHeight);
        string visible = FitFileName(g, text, font, bounds.Width, !hit.Node.IsDirectory, out int ellipsis);
        TextRenderer.DrawText(g, visible, font, bounds, theme.TextPrimary, NameFlags);

        // Paint the same shaped line through each highlight, never ellipsize an individual run.
        foreach (var (start, length) in MatchRanges(text))
        {
            if (ellipsis < 0)
            {
                Highlight(start, start + length);
                continue;
            }
            Highlight(start, Math.Min(ellipsis, start + length));
            int removed = text.Length - visible.Length;
            Highlight(Math.Max(ellipsis + 3, start - removed), start + length - removed);
        }

        void Highlight(int start, int end)
        {
            if (end <= start) return;
            int left = x + Measure(g, visible.AsSpan(0, start), font);
            int right = x + Measure(g, visible.AsSpan(0, end), font);
            if (right <= left) return;
            var area = Rectangle.FromLTRB(left, bounds.Top - 1, right, bounds.Bottom + 1);
            var state = g.Save();
            try
            {
                g.SetClip(area, System.Drawing.Drawing2D.CombineMode.Intersect);
                using var brush = new SolidBrush(theme.HighlightBack);
                g.FillRectangle(brush, area);
                TextRenderer.DrawText(g, visible, font, bounds, theme.HighlightText, NameFlags);
            }
            finally { g.Restore(state); }
        }
    }

    private const TextFormatFlags NameFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.PreserveGraphicsClipping;

    internal static string FitFileName(Graphics g, string text, Font font, int width, bool keepExtension, out int ellipsis)
    {
        ellipsis = -1;
        if (width <= 0 || text.Length == 0) return string.Empty;
        if (Measure(g, text, font) <= width) return text;
        const string dots = "...";
        ellipsis = 0;
        if (Measure(g, dots, font) > width) return string.Empty;
        int dot = keepExtension ? text.LastIndexOf('.') : -1;
        string tail = dot > 0 && dot < text.Length - 1 ? dots + text[(dot + 1)..] : dots;
        int[] starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        if (tail.Length > dots.Length && Measure(g, text[..(starts.Length > 1 ? starts[1] : text.Length)] + tail, font) > width)
            tail = dots;

        int lo = 0, hi = starts.Length;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) / 2;
            int end = starts[mid];
            if ((tail.Length > dots.Length && end >= dot) || Measure(g, text[..end] + tail, font) > width)
                hi = mid;
            else lo = mid;
        }
        ellipsis = starts[lo];
        return text[..ellipsis] + tail;
    }

    private List<(int Start, int Length)> MatchRanges(string text)
    {
        var ranges = new List<(int Start, int Length)>();
        if (text.Length == 0)
        {
            return ranges;
        }

        foreach (var term in HighlightTerms())
        {
            if (string.IsNullOrEmpty(term)) continue;

            int index = 0;
            while (index < text.Length)
            {
                int found = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                ranges.Add((found, term.Length));
                index = found + Math.Max(1, term.Length);
            }
        }

        if (ranges.Count == 0)
        {
            return ranges;
        }

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));

        var merged = new List<(int Start, int Length)>();
        foreach (var r in ranges)
        {
            if (merged.Count == 0)
            {
                merged.Add(r);
                continue;
            }

            var last = merged[^1];
            if (r.Start <= last.Start + last.Length)
            {
                int end = Math.Max(last.Start + last.Length, r.Start + r.Length);
                merged[^1] = (last.Start, end - last.Start);
            }
            else
            {
                merged.Add(r);
            }
        }

        return merged;
    }

    protected virtual IEnumerable<string> HighlightTerms()
    {
        foreach (var term in Query.PositiveTerms)
        {
            if (term.Text.Length > 0)
            {
                yield return term.Text;
            }
        }
    }

    private static int Measure(Graphics graphics, ReadOnlySpan<char> text, Font font) =>
        text.IsEmpty ? 0 : TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, int.MaxValue), NameFlags).Width;

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            if (e.Control)
            {
                RowMenu.OpenLocationsDefault();
            }
            else
            {
                RowMenu.OpenDefault();
            }
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Space)
        {
            // Space opens the preview without changing the selection or scroll position.
            var target = PreviewTarget();
            if (target is not null)
            {
                QuickLookOverlay.ShowFor(Shell, target.Path, Grid);
            }

            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Delete)
        {
            RowMenu.DeleteSelected();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F2)
        {
            RowMenu.RenameFirstSelected();
            e.Handled = true;
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.C)
        {
            RowMenu.CopySelectedNames();
            e.Handled = true;
        }
        else if (e.Control && e.KeyCode == Keys.C)
        {
            RowMenu.CopySelectedPaths();
            e.Handled = true;
        }
    }

    private sealed class SearchHitRow : IRowTarget
    {
        private readonly Core.Search.SearchHit _hit;

        public SearchHitRow(Core.Search.SearchHit hit) => _hit = hit;

        public string Path => _hit.Path;
        public long Size => _hit.Node.Size;
        public char Letter => _hit.Letter;
        public bool IsDirectory => _hit.Node.IsDirectory;

        /// <summary>-1 for rows restored from history that no longer exist on disk.</summary>
        public int NodeIndex => _hit.NodeIndex;

        /// <summary>FRN the biography follows.</summary>
        public long Frn => _hit.Node.Frn;

        /// <summary>Only rows that still exist can be opened, located or deleted.</summary>
        public bool Exists => _hit.NodeIndex >= 0;

        public string? UnavailableReason => _hit.NodeIndex >= 0
            ? null
            : L10n.T("该项在 asOf 之后已被删除或改名，磁盘上已不存在（列表展示的是历史快照中的名称与位置）", "This file was deleted or renamed after the snapshot. The list shows its former name and location.");
    }

    protected IReadOnlyList<IRowTarget> SelectedRowsAsTargets() =>
        DistinctSelection().Select(h => (IRowTarget)new SearchHitRow(h)).ToList();

    /// <summary>Called from ProcessCmdKey: an active IME swallows Space, so Grid.KeyDown never sees it.</summary>
    public virtual bool TryPreviewCurrent()
    {
        if (!Grid.ContainsFocus)
        {
            return false;
        }

        var target = PreviewTarget();
        if (target is null)
        {
            return false;
        }

        QuickLookOverlay.ShowFor(Shell, target.Path, Grid);
        return true;
    }

    /// <summary>Prefers the selected row, else the row under the cursor; a click only moves the cursor.
    /// Rows restored from history no longer exist, so they get a note instead of a preview.</summary>
    protected SearchHit? PreviewTarget()
    {
        var selected = SelectedHits();
        SearchHit? candidate;
        if (selected.Count > 0)
        {
            candidate = selected[0];
        }
        else
        {
            int index = Grid.CurrentCell?.RowIndex ?? Grid.CurrentRow?.Index ?? -1;
            candidate = index >= 0 && index < Results.Count ? Results[index] : null;
        }

        if (candidate is null)
        {
            return null;
        }

        if (candidate.NodeIndex < 0)
        {
            Ui.SetSummary(Summary, L10n.T("历史快照项已不存在，无法预览", "Historical item unavailable for preview"),
                L10n.T("该项在 asOf 之后已被删除或改名：列表里展示的是历史快照中的名称与位置，磁盘上已没有这个文件。", "This item was moved or deleted after the snapshot. The list shows its old name and location. ") +
                L10n.T("可以复制路径/文件名核对，或用右键「查看变更轨迹…」看它经历了什么。", "Copy the path or name to check it, or right-click and open the change history."));
            return null;
        }

        return candidate;
    }

    protected List<SearchHit> SelectedHits()
    {
        var hits = new List<SearchHit>();
        if (Grid.SelectedRows is null)
        {
            return hits;
        }

        foreach (DataGridViewRow row in Grid.SelectedRows)
        {
            int index = row.Index;
            if (index >= 0 && index < Results.Count)
            {
                hits.Add(Results[index]);
            }
        }

        return hits;
    }

    private List<SearchHit> DistinctSelection()
    {
        return SelectedHits()
            .GroupBy(h => h.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }


    private void CopyRowsAsText()
    {
        var hits = DistinctSelection();
        if (hits.Count == 0)
        {
            return;
        }

        var lines = hits.Select(h =>
            $"{h.Name}\t{h.Path}\t{(h.Node.IsDirectory ? string.Empty : Ui.FormatSize(h.Node.Size))}\t{Ui.FormatFileTime(h.Node.Modified)}");
        FileOps.CopyText(this, string.Join("\n", lines));
    }

    /// <summary>Shared entry point for Ctrl+Shift+E and the export menu item.</summary>
    public void ExportAllResults() => ExportResults(Results, L10n.T("全部结果", "All results"));

    /// <summary>Exports a snapshot of the result set (CSV, TSV, paths, JSON, EFU): the query may change
    /// while writing, and ResultExporter writes via a temp file and atomic replace.</summary>
    protected void ExportResults(IReadOnlyList<SearchHit> hits, string scope)
    {
        if (hits.Count == 0)
        {
            Ui.SetSummary(Summary, L10n.T("没有可导出的结果", "Nothing to export"), L10n.T("先执行一次检索，或调整筛选条件后再导出。", "Run a search or adjust the filters first."));
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("CSV 文件（Excel 可直接打开）|*.csv|TSV 文件|*.tsv|纯路径文本|*.txt|JSON|*.json|Everything 文件列表|*.efu|所有文件|*.*", "CSV (Excel)|*.csv|TSV|*.tsv|Paths only|*.txt|JSON|*.json|Everything file list|*.efu|All files|*.*"),
            FileName = $"DiskAtlas-{scope}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            AddExtension = true,
            DefaultExt = "csv",
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        string path = dialog.FileName;
        var format = ResultExporter.FormatFromPath(path);
        var snapshot = hits.ToList();
        var columns = Config.Columns
            .Select(c => new ColumnLayout { Name = c.Name, Title = c.DisplayTitle, Visible = c.Visible, Width = c.Width, Order = c.Order })
            .ToList();

        Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Exporting {snapshot.Count:N0} items…" : $"正在导出 {snapshot.Count:N0} 项…"), path);
        _ = Task.Run(() =>
        {
            try
            {
                ResultExporter.Export(path, snapshot, columns, format, CancellationToken.None);
                PostExportDone(() =>
                {
                    Ui.SetSummary(Summary, (L10n.IsEnglish ? $"Exported {snapshot.Count:N0} items" : $"已导出 {snapshot.Count:N0} 项"), path);
                    Shell.ShowToast(L10n.T("导出完成", "Export complete"), (L10n.IsEnglish ? $"{scope}: {snapshot.Count:N0} items → {Path.GetFileName(path)}" : $"{scope} {snapshot.Count:N0} 项 → {Path.GetFileName(path)}"),
                        L10n.T("打开位置", "Show in folder"), () => FileOps.OpenLocation(path),
                        ToastWindow.ToastAccent.Success, AppIcon.Check);
                });
            }
            catch (Exception ex)
            {
                PostExportDone(() => Ui.ShowError(this, L10n.T("导出失败：", "Export failed: ") + ex.Message));
            }
        });
    }

    private void PostExportDone(Action action)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            if (InvokeRequired)
            {
                BeginInvoke(action);
            }
            else
            {
                action();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void SaveColumnLayout()
    {
        foreach (var layout in Config.Columns)
        {
            var column = Grid.Columns.OfType<DataGridViewColumn>()
                .FirstOrDefault(c => c.Name.Equals(layout.Name, StringComparison.OrdinalIgnoreCase));
            layout.Visible = column is not null;
            if (column is not null)
            {
                // Store the design width: column.Width in Fill mode is the allocated result.
                layout.Width = column.Tag is int design && design > 0 ? design : column.Width;
            }
        }
    }

    public virtual void ApplyTheme()
    {
        Shell.Theme.Apply(this);
        // Pages recolor bars after Theme.Apply, so match the label color explicitly.
        Summary.BackColor = Summary.Parent?.BackColor ?? Shell.Theme.Background;
        // DPI and color changes leave the column schema and virtual rows intact.
        if (Grid.ColumnCount == 0) BuildColumns();
        else
        {
            Ui.StyleGrid(Grid, Shell.Theme);
            // RowTemplate only applies to newly created rows. Recreate shared rows
            // once on an actual height change, preserving the viewport.
            if (Grid.RowCount > 0 && Grid.Rows.SharedRow(0).Height != Grid.RowTemplate.Height)
            {
                int count = Grid.RowCount;
                int first = Grid.FirstDisplayedScrollingRowIndex;
                var current = Grid.CurrentCellAddress;
                var selected = Grid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.Index).ToArray();
                _restoringViewport = true;
                try
                {
                    Grid.RowCount = 0;
                    Grid.RowCount = count;
                    if (current.Y >= 0) Grid.CurrentCell = Grid[current.X, current.Y];
                    Grid.ClearSelection();
                    if (selected.Length == count) Grid.SelectAll();
                    else foreach (int row in selected) Grid.Rows[row].Selected = true;
                    if (first >= 0) Grid.FirstDisplayedScrollingRowIndex = first;
                }
                finally { _restoringViewport = false; }
            }
            if (Grid.Columns["size"] is { } size)
                size.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        }
        Grid.Invalidate();
    }

    public void ShowAllColumns()
    {
        foreach (var layout in Config.Columns)
        {
            layout.Visible = true;
        }

        BuildColumns();
        Grid.Invalidate();
    }
}
