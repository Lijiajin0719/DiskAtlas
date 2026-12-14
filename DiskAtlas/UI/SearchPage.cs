using DiskAtlas.Core;
using DiskAtlas.Core.Search;
using DiskAtlas.Core.Insights;

namespace DiskAtlas.UI;

/// <summary>Main search page: command input, filter chips, result grid, detail pane and status line.</summary>
public sealed class SearchPage : ResultGridPage
{
    private readonly FluentSearchBox _searchBox;
    private readonly FilterChipBar _filterChips;
    private DetailPreviewPanel _previewPanel = null!;
    private DetailsPanelHost? _details;
    private readonly CardPanel _resultsCard = new();

    /// <summary>Detail pane divider shared by all pages: arrow toggles, drag resizes, double-click resets.</summary>

    private readonly NightUtilityButton _caseToggleBtn = new(null);
    private readonly NightUtilityButton _benchBtn = new(AppIcon.Star);
    private readonly NightSearchButton _submit = new() { Text = "搜索", AccessibleName = "搜索（回车）", TabStop = true };
    private readonly NightUtilityButton _refreshResults = new(AppIcon.Refresh) { Name = "ResultsRefresh", Text = "刷新结果", AccessibleName = "刷新当前检索结果，不重建索引", TabStop = true };
    private readonly DetailPaneButton _detailsToggle = new() { Name = "SearchDetailsToggle", TabStop = true };
    private readonly Panel _toolsButtons = new() { Name = "SearchTools", AccessibleName = "搜索工具", BackColor = Color.Transparent };
    private readonly FluentButton _relax = new() { Text = "移除快捷筛选", TabStop = true };
    private readonly Panel _commandHost = new(), _searchRow = new(), _toolsRow = new(), _chipHost = new();
    private readonly CardPanel _commandCard = new();
    private readonly Panel _cardHost = new();
    private readonly Label _commandTitle = new(), _commandCaption = new();
    private const string CommandCaption = "LOCAL  FILE  FINDER";
    private bool _layoutReady, _settingGeometry, _previewConsidered;
    private SearchHit? _previewSelection;
    private SearchBenchSnapshot? _benchBaseline;
    private readonly List<string> _benchBasket = new();
    private SearchResult? _benchFinal;
    private string _benchExpression = string.Empty;
    private string _benchRawText = string.Empty;
    private readonly Label _hint = new();
    private readonly Ui.FollowToolTip _hintTip;

    private readonly SuggestionLayer _suggest = new();
    private readonly SuggestionPopup _suggestPopup;
    private readonly System.Windows.Forms.Timer _suggestTimer = new() { Interval = 120 };

    /// <summary>Polls every 90ms whether the pointer is still over the box or the dropdown. MouseLeave
    /// from the parent is unreliable when the pointer moves into the inner TextBox.</summary>
    private readonly System.Windows.Forms.Timer _suggestWatch = new() { Interval = 90 };

    private int _suggestGeneration;
    private bool _suppressSuggestSchedule;
    private List<string>? _pendingWorkspaceSelection;
    private string _pendingWorkspaceName = string.Empty;

    private bool _matchCase;
    private string _currentFilterQuery = string.Empty;

    private readonly FluentButton _diagnoseBtn = new();
    private bool _diagnoseRunning;

    // Operation banner plus its own CTS, separate from the query CTS.
    private readonly OperationBanner _operationBanner;
    private QueryOperation? _operation;
    private CancellationTokenSource? _operationCts;
    private bool _operationRunning;
    private object? _operationOwner;
    private bool _indexRefresh;
    private bool _indexRefreshPending;
    private bool _refreshPaused;

    public SearchPage(AppShell shell)
        : base(shell)
    {
        _searchBox = new FluentSearchBox(shell);
        _filterChips = new FilterChipBar(shell, OnChipSelected);
        _operationBanner = new OperationBanner(shell);
        BuildLayout();
        BuildColumns();

        // Full hint text goes to Tag for the follow tooltip.
        _hintTip = Ui.UseFollowTip(_hint, () => _hint.Tag as string);

        _suggestPopup = new SuggestionPopup(_suggest);
        _suggestPopup.RepositionRequested += PositionSuggestions;
        _suggestPopup.DismissRequested += HideSuggestions;
        _suggest.Activated += ActivateSuggestion;
        _suggest.ApplyTheme(Shell.Theme);
        _suggestTimer.Tick += (_, _) =>
        {
            _suggestTimer.Stop();
            RequestSuggestions();
        };
        _searchBox.SearchFocusChanged += (focused, byUser) =>
        {
            if (focused)
            {
                // Only an explicit focus (click or typing) expands the history dropdown.
                if (byUser && _searchBox.TextValue.Length == 0)
                {
                    ScheduleSuggestions();
                }

                return;
            }

            HideSuggestions();
        };

        _suggest.DeleteRequested += DeleteSuggestion;
        _suggest.ClearHistoryRequested += ClearSuggestionHistory;

        _searchBox.InputHovered += () =>
        {
            if (_searchBox.TextValue.Length == 0 && !_suggest.Visible)
            {
                ScheduleSuggestions();
            }
        };
        _suggestWatch.Tick += (_, _) =>
        {
            if (!_suggest.Visible)
            {
                _suggestWatch.Stop();
                return;
            }

            var point = System.Windows.Forms.Cursor.Position;
            bool insideBox = _searchBox.IsPointerInside;
            bool insideLayer = _suggest.IsHandleCreated &&
                               _suggest.RectangleToScreen(_suggest.ClientRectangle).Contains(point);
            if (!insideBox && !insideLayer)
            {
                HideSuggestions();
            }
        };

        _operationBanner.PreviewRequested += ShowOperationPreview;
        _operationBanner.ExecuteRequested += ExecuteOperation;

        SelectedHitChanged += hit =>
        {
            _previewSelection = hit;
            _previewPanel.ShowHit(hit);
            _previewPanel.SetTags(hit is null ? null : TagBridge.ForPath(hit.Path));
        };
        _previewPanel.TagChipClicked += name => SetQueryText($"tag:\"{name}\"");
        TagProvider = index => index >= 0 && index < Results.Count
            ? TagBridge.ForPath(Results[index].Path)
            : Array.Empty<TagInfo>();

        // Restore the saved sort; ApplyQuerySort decides whether the smart sort takes over.
        SortColumn = string.IsNullOrWhiteSpace(Config.SortColumn) ? "name" : Config.SortColumn;
        SortDescending = Config.SortDescending;
        UpdateSortGlyphs();
    }

    /// <summary>Sort precedence: an explicit sort: in the query, then the user's header choice, then
    /// relevance (or name for an empty query). Only the order changes, never the hit set.</summary>
    private void ApplyQuerySort(Query query)
    {
        if (!string.IsNullOrEmpty(query.SortKey))
        {
            SortColumn = query.SortKey;
            SortDescending = query.SortDescending;
            return;
        }

        if (!Config.SmartRanking || Config.SortModeExplicit)
        {
            return;
        }

        if (query.IsEmpty)
        {
            if (string.Equals(SortColumn, "relevance", StringComparison.OrdinalIgnoreCase))
            {
                SortColumn = "name";
                SortDescending = false;
            }
            return;
        }

        SortColumn = "relevance";
        SortDescending = true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        (_detailsToggle?.TryShortcut(keyData) ?? false) || base.ProcessCmdKey(ref msg,keyData);

    private void BuildLayout()
    {
        SuspendLayout();
        BackColor = Shell.Theme.Background;

        // Command card: native input and suggestions remain intact. Only the
        // explicitly labelled submit button is the primary action.
        _commandHost.Dock = DockStyle.Top;
        _commandCard.Dock = DockStyle.Fill;
        _commandCard.Radius = Px(Theme.RadiusCard);
        _commandCard.ShowBorder = true;
        _commandHost.Controls.Add(_commandCard);

        _commandTitle.Name = "SearchPageTitle";
        _commandTitle.Text = "文件检索";
        _commandTitle.TextAlign = ContentAlignment.MiddleLeft;
        _commandTitle.AutoEllipsis = true;
        _commandCaption.Text = CommandCaption;
        _commandCaption.TextAlign = ContentAlignment.MiddleRight;

        _submit.Click += (_, _) => SubmitSearch();
        _benchBtn.Name = "SearchCompareCollection";
        _benchBtn.Text = "对照与收藏";
        _benchBtn.AccessibleName = "对照与收藏（Ctrl+Shift+L）";
        _benchBtn.TabStop = true;
        _benchBtn.Click += (_, _) => ShowSearchBench();
        _caseToggleBtn.Name = "SearchCaseToggle";
        _caseToggleBtn.Text = "大小写";
        _caseToggleBtn.AccessibleName = "区分大小写";
        _caseToggleBtn.TabStop = true;
        _caseToggleBtn.MinimumSize = Size.Empty;
        _caseToggleBtn.Click += (_, _) =>
        {
            _matchCase = !_matchCase;
            _caseToggleBtn.Toggled = _matchCase;
            SubmitSearch();
        };
        _searchBox.Dock = DockStyle.None;
        _searchBox.SearchTextChanged += (_, _) =>
        {
            _benchFinal = null;
            var text = _searchBox.TextValue;
            bool simple = text.Length >= 3 && text.IndexOfAny([':', '*', '?', '|', ' ']) < 0;
            ExecuteQueryDebounced(simple && Config.DebounceMs == 120 ? 75 : Config.DebounceMs);

            // Programmatic text changes must not reopen the suggestion layer.
            if (!_suppressSuggestSchedule)
            {
                ScheduleSuggestions();
            }
        };
        _searchBox.SearchKeyDown += OnSearchKeyDown;

        _searchRow.Controls.AddRange(new Control[] { _searchBox, _submit });
        _filterChips.Dock = DockStyle.Top;
        _chipHost.Controls.Add(_filterChips);
        _refreshResults.MinimumSize = Size.Empty;
        _refreshResults.Click += (_, _) => SubmitSearch();
        _toolsButtons.Controls.AddRange(new Control[] { _caseToggleBtn, _refreshResults, _benchBtn });
        _toolsRow.Controls.Add(_chipHost);
        _commandCard.Controls.AddRange(new Control[] { _commandTitle, _commandCaption, _searchRow, _toolsRow, _toolsButtons });

        _detailsToggle.MinimumSize = Size.Empty;
        _detailsToggle.Click += (_, _) => _details?.Toggle();

        // A single painted line clips without an ellipsis; fixed height wraps to 2-3 lines instead.
        _hint.Dock = DockStyle.Top;
        _hint.AutoSize = false;
        _hint.Padding = new Padding(14, 4, 14, 4);
        _hint.ForeColor = Shell.Theme.Warning;
        _hint.BackColor = Shell.Theme.Background;
        _hint.Font = Shell.Theme.FontCaption;
        _hint.Visible = false;
        _hint.Height = Ui.MeasureHeight(Shell.Theme.FontCaption) + 8;

        Summary.Dock = DockStyle.Bottom;
        Summary.AutoSize = false;
        Summary.Padding = new Padding(14, 5, 14, 5);
        Summary.Height = Ui.LineHeight(Shell.Theme.FontCaption, 12);
        Summary.Font = Shell.Theme.FontCaption;
        Summary.ForeColor = Shell.Theme.TextSecondary;
        _commandCard.Controls.Add(_detailsToggle);

        _resultsCard.Dock = DockStyle.Fill;
        _resultsCard.Margin = new Padding(0);
        _resultsCard.Padding = new Padding(1);
        _resultsCard.BackColor = Shell.Theme.Surface;
        _resultsCard.ShowBorder = true;

        _cardHost.Dock = DockStyle.Fill;
        _cardHost.BackColor = Shell.Theme.Background;

        Grid.KeepSearchIdentityReadable = true;
        BuildGrid();
        Grid.Dock = DockStyle.Fill;
        Grid.EmptyIcon = AppIcon.Search;
        Grid.EmptyTitle = "开始检索";
        Grid.EmptySubtitle = "输入关键词即可毫秒级搜索整台电脑；支持 ext: / size: / date: / path: / tag: / attr: / content: / asof: 等语法";

        _resultsCard.Controls.Add(Grid);
        _details = new DetailsPanelHost(Shell, _resultsCard, () => null, available: false);
        _previewPanel = _details.Panel;
        _details.SetSearchActions(ShowRelatedResults, CollectPreviewPath, ShowSearchCoverage);
        _details.UseHeaderToggle((available, open) =>
        {
            _detailsToggle.SetPaneState(available, open);
        });
        _cardHost.Controls.Add(_resultsCard);

        Controls.Add(_cardHost);
        Controls.Add(_operationBanner);
        Controls.Add(_hint);
        Controls.Add(_commandHost);
        Controls.Add(Summary);

        _diagnoseBtn.Text = "诊断一个路径…";
        _diagnoseBtn.Tone = FluentButton.ButtonTone.Neutral;
        _diagnoseBtn.Height = 32;
        _diagnoseBtn.Visible = false;
        _diagnoseBtn.Click += (_, _) => ShowPathDiagnose();
        Controls.Add(_diagnoseBtn);
        _diagnoseBtn.BringToFront();
        _relax.Visible = false;
        _relax.Click += (_, _) =>
        {
            if (_currentFilterQuery.Length == 0 || Query.HasOperation) return;
            _filterChips.Reset();
            _currentFilterQuery = string.Empty;
            SubmitSearch();
        };
        Controls.Add(_relax);
        _layoutReady = true;
        _filterChips.SizeChanged += (_, _) => PositionCommand();
        _commandHost.SizeChanged += (_, _) => PositionCommand();
        UpdateSearchColors();
        PositionCommand();
        UpdateSortGlyphs();
        ResumeLayout(true);
    }


    private int Px(int value) => Math.Max(1, LogicalToDeviceUnits(value));

    private void PositionCommand()
    {
        if (!_layoutReady || _settingGeometry || _commandHost.Width < 1) return;
        _settingGeometry = true;
        try
        {
            int edge = Px(_commandHost.Width < Px(580) ? 9 : 12), gap = Px(6), headGap = Px(12), pad = Px(14);
            _commandHost.Padding = new Padding(edge, Px(12), edge, Px(10));
            _cardHost.Padding = new Padding(edge, 0, edge, Px(12));
            int w = Math.Max(1, _commandHost.ClientSize.Width - _commandHost.Padding.Horizontal - 2 * pad);
            int captionH = Math.Max(Px(28), Ui.MeasureHeight(Shell.Theme.FontSubtitle) + Px(4));
            int inputH = Math.Max(Px(38), Ui.MeasureHeight(Shell.Theme.FontBody) + Px(13));
            int actionH = Math.Max(Px(30), Ui.MeasureHeight(Shell.Theme.FontCaption) + Px(9));
            int smallGap = Px(4);
            int aaW = _caseToggleBtn.IdealWidth, refreshW = _refreshResults.IdealWidth, benchW = _benchBtn.IdealWidth;
            int blockW = aaW + refreshW + benchW + 2 * smallGap, blockH = actionH;
            int titleText = Ui.MeasureWidth(_commandTitle.Text, _commandTitle.Font);
            // At normal widths all three utilities stay on the upper right. If they cannot
            // coexist with the title, wrap them above (never below) the search field.
            bool separateUtilities = w < titleText + headGap * 2 + blockW;
            int titleY = Px(14);
            int bandH = Math.Max(captionH, blockH + Px(4));
            int titleW = separateUtilities ? w : Math.Max(1, w - blockW - headGap * 2);
            _commandTitle.SetBounds(pad, titleY, titleW, bandH);
            int capW = Ui.MeasureWidth(CommandCaption, _commandCaption.Font) + headGap;
            _commandCaption.Visible = titleW >= titleText + capW + 2 * headGap;
            _commandCaption.SetBounds(pad + titleText + headGap, titleY, capW, bandH);
            int utilY = separateUtilities ? titleY + bandH + Px(2) : titleY + (bandH - blockH) / 2;
            int barY = Math.Max(titleY + bandH, utilY + blockH) + Px(10);
            int submitW = Math.Max(Px(85), Ui.MeasureWidth(_submit.Text, Shell.Theme.FontBodyMedium) + Px(27));
            _searchRow.SetBounds(pad, barY, w, inputH);
            _searchBox.SetBounds(0, 0, Math.Max(1, w - submitW - gap), inputH);
            _submit.SetBounds(Math.Max(0, w - submitW), 0, submitW, inputH);

            _toolsButtons.SetBounds(pad + Math.Max(0, w - blockW), utilY, Math.Min(blockW, w), blockH);
            _caseToggleBtn.SetBounds(0, 0, aaW, actionH);
            _refreshResults.SetBounds(aaW + smallGap, 0, refreshW, actionH);
            _benchBtn.SetBounds(aaW + refreshW + 2 * smallGap, 0, benchW, actionH);

            int toggleSide=_detailsToggle.CommandSide;
            int chipW = Math.Max(1,w-toggleSide-Px(10));
            _chipHost.Width = chipW;
            _chipHost.PerformLayout();
            int chipsH = Math.Max(_filterChips.Height, Math.Max(actionH,toggleSide));
            _toolsRow.SetBounds(pad, _searchRow.Bottom + Px(10), chipW, chipsH);
            _chipHost.SetBounds(0, 0, chipW, chipsH);
            _detailsToggle.SetBounds(pad+w-toggleSide,_toolsRow.Top+Math.Clamp(_filterChips.Top+_filterChips.LastChipRowCenter-toggleSide/2,0,chipsH-toggleSide),toggleSide,toggleSide);
            int height = _toolsRow.Bottom + Px(14) + _commandHost.Padding.Vertical;
            if (_commandHost.Height != height) _commandHost.Height = height;
        }
        finally { _settingGeometry = false; }
    }


    private void UpdateSearchColors()
    {
        var t = Shell.Theme;
        _commandHost.BackColor = t.Background;
        Color card = t.Surface;
        foreach (Control c in new Control[] { _commandCard, _searchRow, _toolsRow, _toolsButtons, _chipHost, _commandTitle, _commandCaption })
            c.BackColor = card;
        _commandTitle.Font = t.FontTitle; _commandTitle.ForeColor = t.TextPrimary;
        _commandCaption.Font = t.FontMicro; _commandCaption.ForeColor = t.TextSecondary;
        _toolsButtons.BackColor = Color.Transparent; _cardHost.BackColor = t.Background;
        _detailsToggle.Font = t.FontBodyMedium;
        _submit.Font = t.FontBodyMedium;
        _benchBtn.Font = _caseToggleBtn.Font = _refreshResults.Font = t.FontCaption;
        _diagnoseBtn.CornerBackdrop = _relax.CornerBackdrop = Grid.BackgroundColor;
        _relax.Font = t.FontBody;
        _hint.BackColor = t.Background; _hint.ForeColor = t.Warning;
    }

    private void SubmitSearch()
    {
        _suggestTimer.Stop();
        HideSuggestions();
        ExecuteQueryNow();
    }

    // Virtual rows can keep the same index when the current result list is
    // replaced or sorted. Never use an old file as the target of a new action.
    private bool SyncPreviewSelection()
    {
        var rows = Grid.SelectedRows;
        int index = rows.Count > 0 ? rows[0].Index : -1;
        var hit = index >= 0 && index < Results.Count ? Results[index] : null;
        bool samePath = string.Equals(hit?.Path, _previewSelection?.Path, StringComparison.Ordinal);
        if (!ReferenceEquals(_previewSelection, hit))
        {
            _previewSelection = hit;
            _previewPanel.ShowHit(hit);
            _previewPanel.SetTags(hit is null ? null : TagBridge.ForPath(hit.Path));
        }
        return samePath && hit is not null;
    }

    private bool CurrentPreviewReady() => _benchFinal is { } result &&
        ReferenceEquals(result.Query, Query) && !ResultsAreHistorical && !Query.HasOperation &&
        string.Equals(_benchRawText, _searchBox.TextValue.Trim(), StringComparison.Ordinal) &&
        SyncPreviewSelection();

    private void ShowRelatedResults()
    {
        if (!CurrentPreviewReady()) { SetHint("请先选中已完成的当前检索结果，再查看同批线索。"); return; }
        SearchTrailDialog.Show(FindForm(), Shell.Theme, _previewSelection!, Results, folder =>
        {
            if (string.IsNullOrWhiteSpace(folder) || folder.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0) return;
            _filterChips.Reset(); _currentFilterQuery = string.Empty;
            _matchCase = false; _caseToggleBtn.Toggled = false;
            SetQueryText("path:\"" + folder.TrimEnd('\\', '/') + "\\\"");
        });
    }

    private void CollectPreviewPath()
    {
        if (!CurrentPreviewReady()) { SetHint("请先选中已完成的当前检索结果，再收藏路径。"); return; }
        string path = _previewSelection!.Path;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_benchBasket.Contains(path, StringComparer.Ordinal)) { SetHint("这条路径已在收藏中。"); return; }
        if (_benchBasket.Count >= 512) { SetHint("已达到 512 条路径上限，可在「对照与收藏」中整理。"); return; }
        _benchBasket.Add(path);
        Ui.SetSummary(Summary, $"已收藏路径 · {_benchBasket.Count:N0} 条（本次会话）；没有移动或复制文件。");
    }

    private static string ResultCoverage(SearchResult result)
    {
        string coverage = string.Empty;
        if (result.Truncated) coverage = SearchBenchSnapshot.AddCoverage(coverage, "结果触及检索上限");
        if (result.ContentCapped) coverage = SearchBenchSnapshot.AddCoverage(coverage, "内容检索触及预算");
        if (result.ContentSkipped > 0) coverage = SearchBenchSnapshot.AddCoverage(coverage, "部分文件内容未读取");
        if (result.ExtendedAttributesUncollected) coverage = SearchBenchSnapshot.AddCoverage(coverage, "旧索引缺少扩展属性");
        return coverage;
    }

    private void ShowSearchCoverage()
    {
        string scope;
        if (ResultsAreHistorical) scope = "当前是历史近似快照，不能作为磁盘现况。";
        else if (LastResult is { } failed && ReferenceEquals(failed.Query, Query) && failed.Error.Length > 0 &&
            string.Equals(_benchRawText, _searchBox.TextValue.Trim(), StringComparison.Ordinal))
            scope = "结果不完整：" + failed.Error;
        else if (_benchFinal is not { } result || !ReferenceEquals(result.Query, Query)) scope = "本轮检索尚无可核对的最终结果。";
        else
        {
            scope = $"本轮扫描 {result.Scanned:N0} 个索引节点，返回 {Results.Count:N0} 项。未索引的文件不在此范围。";
            string limitations = ResultCoverage(result);
            if (limitations.Length > 0) scope += " " + limitations + "。";
        }
        if (Service.RestrictedMode) scope += " 当前使用受限索引。";
        if (Service.Phase != IndexPhase.Idle) scope += " 索引正在更新。";
        Shell.ShowToast("检索覆盖范围", scope, null, null, ToastWindow.ToastAccent.Primary, AppIcon.Info);
    }

    private void OnChipSelected(string chipQuery)
    {
        _currentFilterQuery = chipQuery;
        ExecuteQuery(CancellationToken.None);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        // A composing IME owns Enter, arrows and Escape until its candidate is committed.
        if (e.KeyCode == Keys.ProcessKey || (sender is Control input &&
            (e.KeyCode is Keys.Enter or Keys.Up or Keys.Down or Keys.Escape or Keys.Tab) &&
            NightSearchInput.IsComposing(input))) return;
        if (e.Control && e.Shift && e.KeyCode == Keys.L)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            ShowSearchBench();
            return;
        }

        if (HandleSuggestionKey(e))
        {
            return;
        }

        if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            // Enter means requery now: close the suggestions and cancel the debounce.
            e.SuppressKeyPress = true;
            SubmitSearch();
        }
        else if (e.KeyCode == Keys.Down)
        {
            e.Handled = true;
            Grid.Focus();
            if (Grid.RowCount > 0 && Grid.SelectedRows.Count == 0)
            {
                Grid.Rows[0].Selected = true;
            }
        }
        else if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            TryClearInput();
        }
    }

    /// <summary>Clears the text and chips and requeries; true when something was cleared.</summary>
    public bool TryClearInput()
    {
        if (_searchBox.TextValue.Length == 0 && _currentFilterQuery.Length == 0)
        {
            return false;
        }

        _suppressSuggestSchedule = true;
        try
        {
            _searchBox.ClearText();
        }
        finally
        {
            _suppressSuggestSchedule = false;
        }

        // Esc must not reopen the history dropdown.
        HideSuggestions();
        _filterChips.Reset();
        _currentFilterQuery = string.Empty;
        ExecuteQueryNow();
        return true;
    }

    public void FocusSearch() => _searchBox.FocusInput();

    public void FocusSearchFromUser() => _searchBox.FocusInputFromUser();

    public string CurrentQueryText => _searchBox.TextValue;

    public void SetQueryText(string query)
    {
        _suppressSuggestSchedule = true;
        HideSuggestions();
        try
        {
            _searchBox.TextValue = query;
        }
        finally
        {
            _suppressSuggestSchedule = false;
        }

        ExecuteQueryNow();
    }

    internal void RefreshAfterIndexChange()
    {
        if (_refreshPaused || _operationRunning || IsDisposed || !Visible) return;
        if (QueryInProgress)
        {
            _indexRefreshPending = true;
            return;
        }

        _indexRefresh = true;
        try { ExecuteQuery(CancellationToken.None); }
        finally { _indexRefresh = false; }
    }

    protected override void OnQueryEnded(bool stopped)
    {
        _refreshPaused = stopped;
        if (_indexRefreshPending && !stopped) RefreshAfterIndexChange();
        _indexRefreshPending = false;
    }

    protected override void ExecuteQuery(CancellationToken ct)
    {
        _refreshPaused = false;
        _indexRefreshPending = false;
        _benchFinal = null;
        string rawText = _searchBox.TextValue.Trim();
        Shell.LastQueryText = rawText;

        // Natural-language hints apply only with two or more type/time/size rules; the hint bar
        // states what was understood.
        var nl = NlQuery.Compile(rawText);
        string effectiveText = nl.Applied ? nl.Compiled : rawText;
        string combined = effectiveText;

        if (!string.IsNullOrEmpty(_currentFilterQuery))
        {
            combined = string.IsNullOrEmpty(combined) ? _currentFilterQuery : $"{combined} {_currentFilterQuery}";
        }

        if (_matchCase && !combined.Contains("case:", StringComparison.OrdinalIgnoreCase))
        {
            combined += " case:on";
        }

        Query query;
        try
        {
            query = QueryParser.Parse(combined);
        }
        catch (Exception ex)
        {
            SetHint("查询解析异常：" + ex.Message);
            return;
        }

        if (query.Errors.Count > 0)
        {
            SetHint(string.Join("；", query.Errors));
        }
        else if (nl.Applied)
        {
            SetHint($"已按自然语言理解：{nl.Explanation}　→　{nl.Compiled}");
        }
        else
        {
            SetHint(null);
        }

        Query = query;

        _operation = QueryOperation.FromQuery(query);
        UpdateOperationBanner();

        if (!_indexRefresh && !string.IsNullOrWhiteSpace(combined))
        {
            QueryHistoryStore.Record(combined);
        }

        ApplyQuerySort(query);

        string format = query.IsEmpty
            ? "已列出 {0:N0} 个文件与文件夹（耗时 {1} ms）"
            : "找到 {0:N0} 项匹配结果（耗时 {1} ms）";
        string shortFormat = query.IsEmpty ? "已列出 {0:N0} 项 · {1} ms" : "找到 {0:N0} 项 · {1} ms";
        _benchExpression = combined.Trim();
        _benchRawText = rawText;
        StartQuery(query, format, shortFormat, background: _indexRefresh);
    }

    /// <summary>Empty-state text follows the context; only the wording changes.</summary>
    protected override void OnResultsUpdated()
    {
        if (!ResultsAreHistorical && LastResult is { } complete &&
            ReferenceEquals(complete.Query, Query) && complete.Error.Length == 0 &&
            string.Equals(_benchRawText, _searchBox.TextValue.Trim(), StringComparison.Ordinal) &&
            Query.Errors.Count == 0 && !Query.HasOperation)
        {
            _benchFinal = complete;
        }
        // Expand once on a wide window, then respect manual toggling.
        _details?.SetAvailable(Results.Count > 0);
        if (!_previewConsidered && Results.Count > 0 && Visible && ClientSize.Width > 0)
        {
            _previewConsidered = true;
            if (ClientSize.Width >= Px(890))
                _details?.Open();
        }
        UpdateSortGlyphs();

        // The detail pane needs this to mark size and time as approximate.
        _previewPanel.SetHistoricalSnapshot(ResultsAreHistorical);

        SyncPreviewSelection();

        ApplyPendingWorkspaceSelection();

        PositionDiagnoseButton();

        UpdateOperationBanner();

        // Errors use the empty state, whose subtitle fits two lines; the full text goes to the hint bar.
        if (ResultsAreHistorical)
        {
            if (HistoryError.Length > 0)
            {
                SetHint("历史快照：" + HistoryError.Replace("\r\n", " / ").Replace("\n", " / "));
            }

            if (Results.Count > 0)
            {
                Grid.Invalidate();
                return;
            }

            Grid.EmptyIcon = HistoryError.Length > 0 ? AppIcon.Clock : AppIcon.Search;
            if (HistoryError.Length > 0)
            {
                string firstLine = HistoryError.Split('\n')[0].TrimEnd('\r');
                Grid.EmptyTitle = "无法重建该时间点的历史快照";
                Grid.EmptySubtitle = firstLine.Length <= 110 ? firstLine : firstLine[..110] + "…";
            }
            else
            {
                Grid.EmptyTitle = "历史快照里没有匹配项";
                Grid.EmptySubtitle =
                    $"asOf {HistoryAsOf:yyyy-MM-dd HH:mm} 的近似快照里没有满足条件的项；" +
                    "换一个关键词，或把 asof 时间点挪近一些再试。";
            }

            Grid.Invalidate();
            return;
        }

        if (Results.Count > 0)
        {
            return;
        }

        Grid.EmptyIcon = Query.IsEmpty ? AppIcon.Database : AppIcon.Search;
        if (Service.Engine.TotalNodes == 0)
        {
            Grid.EmptyTitle = "索引还在建立";
            Grid.EmptySubtitle = "正在读取磁盘索引，完成后这里会自动列出全盘文件；也可以先输入关键词。";
        }
        else if (LastResult is { } current && ReferenceEquals(current.Query, Query) &&
                 Query.HasContentFilter && (current.ContentCapped || current.ContentSkipped > 0))
        {
            Grid.EmptyTitle = "内容检索未覆盖全部候选";
            Grid.EmptySubtitle = current.ContentCapped
                ? "已达到读取预算，已检查的文件中没有匹配项。请缩小 path: 或 ext: 范围后再试。"
                : "部分文件无法读取或不是文本。请检查文件是否存在、是否可访问，或缩小搜索范围。";
        }
        else if (Query.IsEmpty)
        {
            Grid.EmptyTitle = "索引里还没有可显示的对象";
            Grid.EmptySubtitle = "试试在“索引与设置”里重建索引，或检查当前是否为受限模式（仅索引用户目录）。";
        }
        else
        {
            Grid.EmptyTitle = "没有匹配项";
            Grid.EmptySubtitle = "换一个关键词，或用 ext:log、size:>10MB、date:week、path:C:\\、tag:重要、content:关键词 这样的语法精确描述。";
        }

        Grid.Invalidate();
    }

    /// <summary>Fixed-height hint bar wrapped to 2-3 lines with an ellipsis; Tag keeps the full text.</summary>
    private void ShowSearchBench()
    {
        HideSuggestions();
        SearchBenchSnapshot? current = null;
        if (_benchFinal is { } result && ReferenceEquals(result.Query, Query) &&
            string.Equals(_benchRawText, _searchBox.TextValue.Trim(), StringComparison.Ordinal))
        {
            string coverage = ResultCoverage(result);
            if (Service.RestrictedMode) coverage = SearchBenchSnapshot.AddCoverage(coverage, "受限索引");
            if (Service.Phase != IndexPhase.Idle) coverage = SearchBenchSnapshot.AddCoverage(coverage, "索引正在更新");
            current = SearchBenchSnapshot.Capture(_benchExpression, Results.Select(hit => hit.Path),
                Results.Count, coverage);
        }
        var selectedPaths = current is null
            ? Array.Empty<string>()
            : SelectedHits().Select(hit => hit.Path).Take(512).ToArray();
        using var bench = new SearchBenchDialog(Shell.Theme, _searchBox.TextValue, _benchBaseline,
            current, _benchBasket, selectedPaths, Shell);
        var resultCode = bench.ShowDialog(FindForm());
        if (bench.PinCurrent) _benchBaseline = current;
        if (bench.ClearBaseline) _benchBaseline = null;
        _benchBtn.Toggled = _benchBaseline is not null;
        if (resultCode == DialogResult.OK && bench.QueryToApply is { } query)
        {
            _filterChips.Reset();
            _currentFilterQuery = string.Empty;
            _matchCase = false;
            _caseToggleBtn.Toggled = false;
            SetQueryText(query);
            FocusSearch();
        }
    }

    private void SetHint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            _hint.Visible = false;
            _hint.Tag = null;
            return;
        }

        string full = text!;
        _hint.Tag = full;
        _hint.Text = full;
        _hint.Visible = true;
        UpdateHintHeight();
    }

    /// <summary>Wraps to at most three lines, truncating with a visible ellipsis; Tag keeps the full text.</summary>
    private void UpdateHintHeight()
    {
        if (!_hint.Visible || _hint.Font is null)
        {
            return;
        }

        string full = _hint.Tag as string ?? _hint.Text;
        if (full.Length == 0)
        {
            return;
        }

        int width = Math.Max(240, ClientSize.Width - _hint.Padding.Horizontal - 8);
        int lineH = Ui.MeasureHeight(_hint.Font);
        int cap = lineH * 3 + _hint.Padding.Vertical;

        string shown = full;
        int measured = TextMetrics.WrappedHeight(shown, _hint.Font, width) + _hint.Padding.Vertical;
        if (measured > cap)
        {
            const string tail = "…（完整原因见悬停提示）";
            int length = full.Length;
            while (length > 32 && measured > cap)
            {
                length = Math.Max(32, length - 24);
                shown = full[..length] + tail;
                measured = TextMetrics.WrappedHeight(shown, _hint.Font, width) + _hint.Padding.Vertical;
            }
        }

        if (!string.Equals(_hint.Text, shown, StringComparison.Ordinal))
        {
            _hint.Text = shown;
        }

        _hint.Height = Math.Min(cap, Math.Max(lineH + _hint.Padding.Vertical, measured));
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateHintHeight();
        if (_suggest.Visible)
        {
            PositionSuggestions();
        }

        PositionDiagnoseButton();
    }


    private void UpdateOperationBanner()
    {
        long bytes = 0;
        foreach (var hit in Results)
        {
            long size = hit.Node.Size;
            if (size > 0)
            {
                bytes += size;
            }
        }

        _operationBanner.SetOperation(_operation, Results.Count, bytes);

        // Never call BringToFront: Dock assigns space in reverse z-order, so a raised banner would
        // land after the Fill card and overlap it.
        if (IsHandleCreated)
        {
            PerformLayout();
            _resultsCard.Parent?.PerformLayout();
        }
    }

    /// <summary>Preview only: shows the impact without changing anything.</summary>
    private void ShowOperationPreview()
    {
        if (_operation is null)
        {
            return;
        }

        var hits = Results.Select(h => (h.Path, h.Node.Size)).ToList();
        string action = _operation.Kind == QueryOperationKind.Delete ? "删除" : "移动";
        var plan = QueryAction.Preview(hits, action);

        var lines = new List<string>
        {
            "操作：" + _operation.Describe(),
            "命中：" + plan.Count.ToString("N0") + " 项 · 合计 " + Core.Insights.InsightFormat.Bytes(plan.TotalBytes),
            "其中目录：" + plan.DirectoryCount.ToString("N0") + " 项",
            "不可逆候选：" + plan.IrreversibleCount.ToString("N0") + " 项（系统保护路径/卷根不会被操作，执行时会逐项跳过）",
            string.Empty,
            "影响面：" + plan.Summary,
        };

        if (plan.TopFolders.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("按目录统计（前 10）：");
            foreach (var folder in plan.TopFolders.Take(10))
            {
                lines.Add($"  · {folder.Directory}：{folder.Count:N0} 项 / {Core.Insights.InsightFormat.Bytes(folder.Bytes)}");
            }
        }

        lines.Add(string.Empty);
        lines.Add("这是预演，没有改动任何文件。确认后点「执行…」并完成确认词。");

        using var form = new InsightReportForm(Shell, "操作预演", _operation.Describe(), lines);
        form.ShowDialog(FindForm());
    }

    private void ExecuteOperation()
    {
        if (_operation is null || _operationRunning)
        {
            return;
        }

        if (Results.Count == 0)
        {
            Shell.ShowToast("没有可执行的对象", "当前查询没有命中任何对象，请先调整查询。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        long bytes = Results.Sum(h => h.Node.Size);
        using var confirm = new OperationConfirmDialog(Shell, _operation, Results.Count, bytes);
        if (confirm.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        var operation = _operation;
        var hits = Results.ToList();
        _operationRunning = true;
        _operationCts = new CancellationTokenSource();
        var token = _operationCts.Token;

        object owner = _operationOwner = new object();
        Band.ShowStop = true;
        Band.StopRequested += CancelOperation;
        Band.Begin(owner, operation.Kind == QueryOperationKind.Delete
            ? "正在移入回收站…"
            : "正在移动…");

        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (IsDisposed || Disposing) return;
            if (p.Total > 0)
            {
                Band.SetProgress(owner, (double)p.Done / p.Total);
            }

            Band.SetHits(owner, p.Done);
        });

        _ = Task.Run(() =>
        {
            BatchResult? result = null;
            string? error = null;
            try
            {
                result = BatchOperation.Execute(Service.Engine, Config, hits, operation, progress, token, Service.Rules);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                Band.End(owner);
                Band.StopRequested -= CancelOperation;
                _operationOwner = null;
                _operationRunning = false;
                _operationCts?.Dispose();
                _operationCts = null;

                if (error is not null || result is null)
                {
                    Shell.ShowToast("操作失败", error ?? "未知错误（可能有一半项目已执行，请到日志页操作事务区核对）",
                        null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    RefreshNow();
                    return;
                }

                ShowBatchResult(result, operation);
                RefreshNow();
            }

            PostToUi(() =>
            {
                if (!IsDisposed && !Disposing) Done();
            });
        });
    }

    private void CancelOperation()
    {
        if (_operationOwner != null && Band.IsForeground(_operationOwner) && _operationCts is { IsCancellationRequested: false })
        {
            _operationCts.Cancel();
            Ui.SetSummary(Summary, "正在取消操作…", "已请求取消：已执行的部分会保留事务，可撤销。");
        }
    }

    private void ShowBatchResult(BatchResult result, QueryOperation operation)
    {
        bool delete = operation.Kind == QueryOperationKind.Delete;
        string action = delete ? "移入回收站" : "移动";

        if (result.Rejected)
        {
            Shell.ShowToast("操作未执行", result.RejectReason, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
            using var rejected = new InsightReportForm(Shell, "操作未执行", result.RejectReason,
                new List<string>
                {
                    "操作：" + operation.Describe(),
                    "结果：整批被安全闸拒绝，一项都没有执行（磁盘没有任何改动）。",
                    string.Empty,
                    "原因：" + result.RejectReason,
                });
            rejected.ShowDialog(FindForm());
            return;
        }

        var lines = new List<string>
        {
            "操作：" + operation.Describe(),
            "成功" + action + "：" + result.Executed.ToString("N0") + " 项",
            "失败：" + result.FailedCount.ToString("N0") + " 项",
        };

        if (result.Cancelled)
        {
            lines.Add("状态：已取消（已执行的部分仍然记录事务，可撤销）。");
        }

        if (result.TransactionId is not null)
        {
            lines.Add("事务：" + result.TransactionId);
        }

        if (result.ManifestPath is not null)
        {
            lines.Add("删除清单：" + result.ManifestPath);
        }

        if (result.FailedCount > 0)
        {
            lines.Add(string.Empty);
            lines.Add("逐项失败原因：");
            foreach (var (path, reason) in result.Failed)
            {
                lines.Add("  · " + path + "  —  " + reason);
            }
        }

        lines.Add(string.Empty);
        lines.Add("说明：删除只进回收站；本次操作可在 Toast「撤销」或「运行日志 → 操作事务」中撤销。");

        if (result.Cancelled)
        {
            Shell.ShowToast("操作已取消",
                $"已{action} {result.Executed:N0} 项" + (result.TransactionId is null ? "。" : "，已执行部分可撤销。"),
                result.TransactionId is null ? null : "撤销",
                result.TransactionId is null ? null : () => UndoTransaction(result.TransactionId),
                ToastWindow.ToastAccent.Warning, AppIcon.Info);
        }
        else
        {
            Shell.ShowToast("操作完成",
                $"已{action} {result.Executed:N0} 项" + (result.FailedCount > 0 ? $"，{result.FailedCount:N0} 项失败（见报告）" : "。"),
                result.TransactionId is null ? null : "撤销",
                result.TransactionId is null ? null : () => UndoTransaction(result.TransactionId),
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        }

        using var form = new InsightReportForm(Shell,
            result.Cancelled ? "操作已取消（部分执行）" : "操作结果",
            $"成功 {result.Executed:N0} 项 · 失败 {result.FailedCount:N0} 项", lines);
        form.ShowDialog(FindForm());
    }

    /// <summary>Undo through OperationTransactionStore; failures are listed.</summary>
    private void UndoTransaction(string transactionId)
    {
        object owner = new object();
        Band.ShowStop = false;
        Band.Begin(owner, "正在撤销操作…");
        _ = Task.Run(() =>
        {
            UndoResult? result = null;
            string? error = null;
            try
            {
                result = OperationTransactionStore.Undo(transactionId);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                Band.End(owner);
                if (error is not null || result is null)
                {
                    Shell.ShowToast("撤销失败", error ?? "未知错误", null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    return;
                }

                var lines = new List<string>
                {
                    "事务：" + transactionId,
                    "恢复：" + result.Restored.ToString("N0") + " 项",
                    "失败：" + result.Failed.Count.ToString("N0") + " 项",
                    "跳过：" + result.Skipped.ToString("N0") + " 项",
                    string.Empty,
                    "说明：" + result.Message,
                };
                if (result.ManifestPath is not null)
                {
                    lines.Add("清单：" + result.ManifestPath);
                }

                if (result.Failed.Count > 0)
                {
                    lines.Add(string.Empty);
                    lines.Add("失败明细：");
                    foreach (var (path, reason) in result.Failed)
                    {
                        lines.Add("  · " + path + "  —  " + reason);
                    }
                }

                Shell.ShowToast(result.Failed.Count > 0 ? "撤销部分完成" : "撤销完成",
                    result.Message + (result.Failed.Count > 0 ? $"（{result.Failed.Count:N0} 项失败）" : string.Empty),
                    null, null,
                    result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                    result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);
                using var form = new InsightReportForm(Shell, "撤销结果",
                    $"恢复 {result.Restored:N0} 项 · 失败 {result.Failed.Count:N0} 项 · 跳过 {result.Skipped:N0} 项", lines);
                form.ShowDialog(FindForm());
                RefreshNow();
            }

            PostToUi(() =>
            {
                if (!IsDisposed && !Disposing) Done();
            });
        });
    }

    /// <summary>Dropped paths become path: queries: a directory keeps its own path, a file keeps its
    /// parent; extra directories are noted in the hint bar instead of prompting.</summary>
    protected override void ApplyDroppedPaths(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return;
        }

        var directories = new List<string>();
        string? firstName = null;
        int fileCount = 0;
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                directories.Add(path);
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            fileCount++;
            firstName ??= Path.GetFileName(path);
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                directories.Add(parent);
            }
        }

        var distinct = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0)
        {
            SetHint("拖入的内容既不是目录也不是文件，未执行检索。");
            return;
        }

        string root = distinct[0];
        string note = distinct.Count > 1
            ? $"拖入项来自 {distinct.Count:N0} 个目录，已按第一个目录过滤：{root}"
            : $"已按拖入目录过滤：{root}";

        string query;
        if (fileCount == 0)
        {
            query = $"path:\"{root}\"";
        }
        else if (fileCount == 1 && firstName is not null)
        {
            query = $"path:\"{root}\" \"{firstName}\"";
            note += " · 文件名已作为附加关键词";
        }
        else
        {
            query = $"path:\"{root}\"";
            note += " · 多文件只按共同目录过滤";
        }

        SetQueryText(query);
        SetHint(note);
    }


    /// <summary>Places the diagnose button under the empty-state text.</summary>
    private void PositionDiagnoseButton()
    {
        bool show = IsHandleCreated && Grid.Visible && Results.Count == 0 && Grid.RowCount == 0;
        if (_diagnoseBtn.Visible != show)
        {
            _diagnoseBtn.Visible = show;
        }

        bool mayRelax = show && _currentFilterQuery.Length > 0 && !Query.HasOperation &&
            _benchFinal is { } done && ReferenceEquals(done.Query, Query) && !done.Truncated &&
            !done.ContentCapped && !done.ExtendedAttributesUncollected && done.ContentSkipped == 0 &&
            Grid.ClientSize.Width >= Px(370) && Service.Phase == IndexPhase.Idle;
        _relax.Visible = mayRelax;
        if (!show)
        {
            return;
        }

        float s = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        int width = Math.Max((int)Math.Round(150 * s),
            Ui.MeasureWidth("诊断一个路径…", Shell.Theme.FontBody) + (int)Math.Round(40 * s));
        int height = Math.Max(30, (int)Math.Round(32 * s));
        _diagnoseBtn.Size = new Size(width, height);

        var gridTopLeft = PointToClient(Grid.PointToScreen(Point.Empty));
        int header = Grid.ColumnHeadersVisible ? Grid.ColumnHeadersHeight : 0;
        int bodyTop = gridTopLeft.Y + header;
        int bodyHeight = Math.Max(1, Grid.ClientSize.Height - header);

        // The empty state centers a ring; the button sits below its subtitle.
        int y = bodyTop + bodyHeight / 2 - (int)Math.Round(46 * s) + (int)Math.Round(120 * s);
        y = Math.Min(y, gridTopLeft.Y + Grid.ClientSize.Height - height - (int)Math.Round(12 * s));
        int extra = mayRelax ? Math.Max(Px(116), Ui.MeasureWidth(_relax.Text, Shell.Theme.FontBody) + Px(22)) : 0;
        int x = gridTopLeft.X + Math.Max(0, (Grid.ClientSize.Width - width - (mayRelax ? extra + Px(8) : 0)) / 2);
        if (mayRelax)
        {
            _relax.SetBounds(x + width + Px(8), y, extra, height);
            _relax.BringToFront();
        }
        _diagnoseBtn.Location = new Point(Math.Max(0, x), Math.Max(0, y));
        _diagnoseBtn.BringToFront();
    }

    private void ShowPathDiagnose()
    {
        if (_diagnoseRunning)
        {
            return;
        }

        using var dialog = new PathDiagnoseDialog(Shell);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        string path = dialog.PathText;
        if (path.Length == 0)
        {
            return;
        }

        _diagnoseRunning = true;
        object owner = new object();
        Band.ShowStop = false;
        Band.Begin(owner, "正在诊断路径…");
        _ = Task.Run(() =>
        {
            DiagnosisResult? result = null;
            string? error = null;
            try
            {
                result = PathDiagnosis.Diagnose(Service.Engine, Config, path);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                Band.End(owner);
                _diagnoseRunning = false;
                if (error is not null || result is null)
                {
                    Ui.ShowError(FindForm() ?? (IWin32Window)this, "路径诊断失败：" + (error ?? "未知错误"));
                    return;
                }

                ShowDiagnosisReport(result);
            }

            PostToUi(() =>
            {
                if (!IsDisposed && !Disposing) Done();
            });
        });
    }

    private void ShowDiagnosisReport(DiagnosisResult result)
    {
        string status = DiagnosisStatusLabel(result.Status);
        var lines = new List<string>
        {
            "路径：" + result.Path,
            "状态：" + status,
            "磁盘上存在：" + (result.ExistsOnDisk ? "是" : "否"),
            "在索引内：" + (result.InIndex ? "是" : "否"),
            "卷已索引：" + (result.VolumeIndexed ? "是" : "否") +
            (result.VolumeMode.Length > 0 ? "（" + result.VolumeMode + "）" : string.Empty),
            "命中排除规则：" + (result.MatchedExclusionRule.Length > 0 ? result.MatchedExclusionRule : "无"),
            "在全局忽略列表：" + (result.InIgnoreList ? "是" : "否"),
            "在手动索引目录：" + (result.InManualDir ? "是" : "否"),
            string.Empty,
            "说明：" + (result.Message.Length > 0 ? result.Message : "（无）"),
        };

        if (result.Suggestions.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("建议动作：");
            foreach (string suggestion in result.Suggestions)
            {
                lines.Add("  · " + suggestion);
            }
        }

        lines.Add(string.Empty);
        lines.Add("提示：诊断是只读的，不会修改任何文件或索引。");
        lines.Add("      「不在索引」不等于文件不存在：可能被排除规则/忽略列表跳过、卷未扫描，或没有读取权限。");

        using var form = new InsightReportForm(Shell, "路径诊断",
            $"{System.IO.Path.GetFileName(result.Path)} · {status}", lines);
        form.ShowDialog(FindForm());
    }

    private static string DiagnosisStatusLabel(DiagnosisStatus status) => status switch
    {
        DiagnosisStatus.Indexed => "已在索引内",
        DiagnosisStatus.Excluded => "被排除规则排除",
        DiagnosisStatus.NotScanned => "卷/目录未被扫描",
        DiagnosisStatus.PermissionOrError => "权限或读取错误",
        DiagnosisStatus.NotExist => "磁盘上不存在",
        _ => status.ToString(),
    };


    protected override Action<IReadOnlyList<IRowTarget>>? TagRequestHandler => RequestTags;

    protected override Action<IReadOnlyList<IRowTarget>>? TagClearHandler => ClearTags;

    protected override Action<IReadOnlyList<IRowTarget>>? BatchRenameHandler => RequestBatchRename;

    private void RequestBatchRename(IReadOnlyList<IRowTarget> targets)
    {
        // Rename needs node info and a stable order, so use the SearchHits and drop missing rows.
        var hits = SelectedHits().Where(hit => System.IO.File.Exists(hit.Path) || System.IO.Directory.Exists(hit.Path)).ToList();
        if (hits.Count < 2)
        {
            Shell.ShowToast("批量重命名需要至少 2 个对象",
                "选中多行后再右键「批量重命名…」；单行改名请用「重命名…」。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        using var dialog = new BatchRenameDialog(Shell, hits);
        if (dialog.ShowDialog(FindForm()) == DialogResult.OK && dialog.RenamedCount > 0)
        {
            // Rerun the query so ordering reflects the new names; the index updates via USN.
            ExecuteQuery(CancellationToken.None);
        }
    }

    private void RequestTags(IReadOnlyList<IRowTarget> targets)
    {
        var paths = TagPaths(targets);
        if (paths.Count == 0)
        {
            return;
        }

        var applied = TagBridge.ForPath(paths[0]).Select(t => t.Name).ToList();
        string title = paths.Count > 1 ? $"打标签（{paths.Count:N0} 项）" : "打标签";
        using var dialog = new TagEditDialog(Shell, title, TagBridge.All(), applied);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        if (dialog.Result.ClearAll)
        {
            ClearTags(targets);
            return;
        }

        // An empty selection is not a clear; pressing Enter must not drop existing tags.
        if (dialog.Result.Selected.Count == 0 && string.IsNullOrWhiteSpace(dialog.Result.NewName))
        {
            Shell.ShowToast("未改动标签", "没有勾选标签，也没有输入新标签名。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        int affected = TagBridge.Apply(paths, dialog.Result.Selected,
            dialog.Result.NewName, dialog.Result.NewColorIndex);
        if (affected < 0)
        {
            Shell.ShowToast("标签保存失败", "标签库写入被拒绝（数据目录不可写或条目已达上限）。",
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        RefreshTagViews();
        string names = dialog.Result.Selected.Count == 0
            ? dialog.Result.NewName.Trim()
            : string.Join("、", dialog.Result.Selected);
        Shell.ShowToast("标签已保存",
            $"{affected:N0} 项已标记为「{names}」；用 tag:\"{dialog.Result.Selected.FirstOrDefault() ?? dialog.Result.NewName.Trim()}\" 可只列出它们。",
            "只看这些", () => SetQueryText($"tag:\"{(dialog.Result.Selected.FirstOrDefault() ?? dialog.Result.NewName.Trim())}\""),
            ToastWindow.ToastAccent.Success, AppIcon.Check);
    }

    private void ClearTags(IReadOnlyList<IRowTarget> targets)
    {
        var paths = TagPaths(targets);
        if (paths.Count == 0)
        {
            return;
        }

        int affected = TagBridge.Clear(paths);
        if (affected < 0)
        {
            Shell.ShowToast("清除标签失败", "标签库写入被拒绝（数据目录不可写）。",
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        RefreshTagViews();
        Shell.ShowToast("标签已清除", $"已清除 {affected:N0} 项的标签。",
            null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
    }

    /// <summary>Distinct paths in selection order; empty paths are skipped.</summary>
    private static List<string> TagPaths(IReadOnlyList<IRowTarget> targets) =>
        targets.Select(t => t.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Refreshes the tag dots without requerying.</summary>
    private void RefreshTagViews()
    {
        Grid.Invalidate();
        var hit = SelectedHits().FirstOrDefault();
        _previewPanel.SetTags(hit is null ? null : TagBridge.ForPath(hit.Path));
    }


    private void ScheduleSuggestions()
    {
        _suggestTimer.Stop();
        _suggestTimer.Start();
    }

    /// <summary>Anchor is live when the box has focus or the pointer is over the box or dropdown: focus
    /// alone hides the list on hover, hover alone loses keyboard users.</summary>
    private bool SuggestionAnchorActive =>
        _searchBox.IsInputFocused || _searchBox.IsPointerInside ||
        (_suggest.IsHandleCreated &&
         _suggest.RectangleToScreen(_suggest.ClientRectangle).Contains(System.Windows.Forms.Cursor.Position));

    /// <summary>requireAnchor = false when the user acted inside the dropdown (deleted an entry): the
    /// pointer may have left the box, but the list must not close under them.</summary>
    private void RequestSuggestions(bool requireAnchor = true)
    {
        string text = _searchBox.TextValue;
        if (text.Length == 0 && requireAnchor && !SuggestionAnchorActive)
        {
            HideSuggestions();
            return;
        }


        int generation = ++_suggestGeneration;
        _ = Task.Run(() =>
        {
            List<Suggestion> items;
            try
            {
                items = SuggestionEngine.Suggest(Service.Engine, Config, text, SuggestionEngine.DefaultMax);
            }
            catch
            {
                items = new List<Suggestion>();
            }

            void Apply()
            {
                if (generation != _suggestGeneration || IsDisposed)
                {
                    return;
                }

                if (!string.Equals(text, _searchBox.TextValue, StringComparison.Ordinal))
                {
                    return;
                }

                ShowSuggestions(items, requireAnchor);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Apply);
                else Apply();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void ShowSuggestions(List<Suggestion> items, bool requireAnchor = true)
    {
        if (items.Count == 0 || (requireAnchor && !SuggestionAnchorActive))
        {
            HideSuggestions();
            return;
        }

        _suggest.AnchorDpi = _searchBox.DeviceDpi;
        _suggest.SetItems(items);
        PositionSuggestions();
        _suggestWatch.Start();
    }

    internal void HideSuggestions()
    {
        _suggestGeneration++;
        _suggestTimer.Stop();
        _suggestWatch.Stop();
        _suggestPopup.Dismiss();
        _suggest.ClearSelection();
    }

    private void PositionSuggestions()
    {
        if (_searchBox.Parent is null || FindForm() is not { } owner)
        {
            return;
        }

        Rectangle box = _searchBox.RectangleToScreen(_searchBox.ClientRectangle);
        _suggest.AnchorDpi = _searchBox.DeviceDpi;
        int D(int n) => Math.Max(1, _searchBox.LogicalToDeviceUnits(n));
        var page = Rectangle.Intersect(RectangleToScreen(ClientRectangle), Screen.FromRectangle(box).WorkingArea);
        int edge = D(8), gap = D(6);
        int width = Math.Min(Math.Max(D(200), _searchBox.Width), page.Width - 2 * edge);
        int below = page.Bottom - edge - box.Bottom - gap;
        int above = box.Top - gap - page.Top - edge;
        bool flip = below < _suggest.RowHeight + D(12) && above > below;
        int available = flip ? above : below;
        if (width <= 0 || available < _suggest.RowHeight)
        {
            _suggestPopup.Dismiss();
            return;
        }
        _suggest.TrimToFit(available);
        int height = Math.Min(_suggest.PreferredHeightFor(_suggest.Count), available);
        int x = Math.Clamp(box.Left, page.Left + edge, page.Right - width - edge);
        int top = flip ? box.Top - gap - height : box.Bottom + gap;
        _suggestPopup.Present(owner, new Rectangle(x, top, width, height));
    }

    private bool HandleSuggestionKey(KeyEventArgs e)
    {
        if (!_suggest.Visible || _suggest.Count == 0)
        {
            return false;
        }

        switch (e.KeyCode)
        {
            case Keys.Down:
                _suggest.MoveSelection(1);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return true;
            case Keys.Up:
                _suggest.MoveSelection(-1);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return true;
            case Keys.Tab:
            case Keys.Enter:
                if (_suggest.SelectedIndex >= 0)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    ActivateSuggestion();
                    return true;
                }

                return false;
            case Keys.Escape:
                e.Handled = true;
                e.SuppressKeyPress = true;
                HideSuggestions();
                return true;
            case Keys.Delete:
                // Delete on a highlighted history row takes the same path as the x button.
                if (_suggest.SelectedIndex >= 0 && _suggest.IsDeletable(_suggest.SelectedIndex))
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    var target = _suggest.Selected;
                    if (target is not null)
                    {
                        DeleteSuggestion(target);
                    }

                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>Removes one history entry; no files are touched.</summary>
    private void DeleteSuggestion(Suggestion suggestion)
    {
        QueryHistoryStore.Remove(suggestion.Text);
        _searchBox.RestoreFocusQuietly();
        RequestSuggestions(requireAnchor: false);
    }

    /// <summary>Clears the dropdown's history source only; saved workspaces are untouched.</summary>
    private void ClearSuggestionHistory()
    {
        QueryHistoryStore.Clear();
        _searchBox.RestoreFocusQuietly();
        RequestSuggestions(requireAnchor: false);
    }

    private void ActivateSuggestion()
    {
        var suggestion = _suggest.Selected;
        if (suggestion is null)
        {
            return;
        }

        HideSuggestions();
        switch (suggestion.Kind)
        {
            case SuggestionKind.History:
            case SuggestionKind.Command:
                SetQueryText(suggestion.Text);
                break;

            case SuggestionKind.Directory:
            {
                string directory = (suggestion.Target ?? suggestion.Text).Trim().TrimEnd('\\');
                if (directory.Length > 0)
                {
                    SetQueryText($"path:\"{directory}\"");
                }

                break;
            }

            case SuggestionKind.Opened:
            {
                string path = suggestion.Target ?? suggestion.Text;
                string name = Path.GetFileName(path);
                SetQueryText(name.Length > 0 ? name : suggestion.Text);
                break;
            }

            case SuggestionKind.Workspace:
            {
                string name = suggestion.Target ?? suggestion.Text;
                var snapshot = WorkspaceStore.Load().FirstOrDefault(w =>
                    string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase));
                if (snapshot is null)
                {
                    Shell.ShowToast("现场已不存在", $"「{name}」可能已被删除，可进「索引洞察 → 已存查找」查看。",
                        null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
                    return;
                }

                SortColumn = string.IsNullOrWhiteSpace(snapshot.SortKey) ? "name" : snapshot.SortKey;
                SortDescending = snapshot.SortDescending;
                Config.SortColumn = SortColumn;
                Config.SortDescending = SortDescending;
                UpdateSortGlyphs();
                _pendingWorkspaceSelection = snapshot.SelectedPaths.ToList();
                _pendingWorkspaceName = snapshot.Name;
                if (snapshot.QueryText.Length > 0)
                {
                    SetQueryText(snapshot.QueryText);
                }
                else
                {
                    ExecuteQueryNow();
                }

                break;
            }
        }
    }

    /// <summary>Reselects the saved paths by exact match.</summary>
    private void ApplyPendingWorkspaceSelection()
    {
        if (_pendingWorkspaceSelection is null)
        {
            return;
        }

        var wanted = _pendingWorkspaceSelection;
        string name = _pendingWorkspaceName;
        _pendingWorkspaceSelection = null;

        int selected = 0;
        try
        {
            var map = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
            int limit = Math.Min(Grid.RowCount, Results.Count);
            Grid.ClearSelection();
            for (int i = 0; i < limit; i++)
            {
                if (!map.Contains(Results[i].Path))
                {
                    continue;
                }

                Grid.Rows[i].Selected = true;
                if (selected == 0 && i < Grid.RowCount)
                {
                    Grid.FirstDisplayedScrollingRowIndex = i;
                }

                selected++;
            }
        }
        catch
        {
        }

        if (selected > 0)
        {
            Ui.SetSummary(Summary, $"已恢复现场「{name}」 · 选中 {selected:N0} 项（共 {Results.Count:N0} 项结果）",
                $"已恢复现场「{name}」：查询、排序与 {selected:N0} 个选中路径均已还原。");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _suggestTimer.Dispose();
            _suggestWatch.Dispose();
            _suggestPopup.Dispose();
            _suggest.Dispose();
        }

        base.Dispose(disposing);
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        var theme = Shell.Theme;
        BackColor = theme.Background;

        Summary.ForeColor = theme.TextSecondary;
        // The status pill was built with the old palette; recolor now instead of on the next query.
        if (ResultsAreHistorical)
        {
            Summary.ForeColor = HistoryError.Length > 0 ? theme.Warning : theme.Primary;
        }

        Summary.Font = theme.FontCaption;

        UpdateSearchColors();
        PositionCommand();
        _benchBtn.Invalidate();
        _searchBox.ApplyTheme();
        _filterChips.ApplyTheme();
        _previewPanel.ApplyTheme();
        _suggest.ApplyTheme(theme);
        _operationBanner.ApplyTheme(theme);
        if (_suggest.Visible)
        {
            PositionSuggestions();
            PopupChrome.Refresh(_suggestPopup);
        }
        _resultsCard.BackColor = theme.Surface;
        _resultsCard.Invalidate();
        _details?.ApplyTheme();

        Ui.StyleGrid(Grid, theme);
        _diagnoseBtn.CornerBackdrop = _relax.CornerBackdrop = Grid.BackgroundColor;
        Grid.Invalidate();
        PositionDiagnoseButton();
    }
}
