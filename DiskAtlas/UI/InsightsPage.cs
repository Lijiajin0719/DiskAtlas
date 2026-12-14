using DiskAtlas.Core;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Read-only Insights page: never scans the disk (except health sampling), never mutates the index or files.</summary>
public sealed class InsightsPage : UserControl
{
    private enum InsightTab
    {
        Coverage,
        Growth,
        Versions,
        Clans,
        History,
        Workspaces,
        Health,
        Heatmap,
        Watches,
        Digest,
        Diff,
    }

    private readonly AppShell _shell;
    private readonly IndexService _service;
    private readonly AppConfig _config;

    private readonly PageHeader _header = new();
    private readonly FlowLayoutPanel _tabs = new();
    private readonly FlowLayoutPanel _actions = new();
    /// <summary>Extra controls for the active tab, mounted on the action bar.</summary>
    private readonly List<Control> _extraBarControls = new();
    private readonly CardPanel _card = new();

    /// <summary>Dock=Fill controls ignore Margin; the card host uses Padding to align with other pages.</summary>
    private readonly Panel _cardHost = new();
    private readonly BufferedGrid _grid = new();
    private readonly Label _hint = new();
    private readonly PageStatusLabel _status = new();
    internal PageStatusLabel PageSummary => _status;

    // Summary bar height is adaptive; a fixed 30px clipped the second line in narrow windows.
    private readonly Panel _statusBar = new();
    private Ui.FollowToolTip? _statusTip;

    // Heat view content: N6 alert bar + heatmap, mutually exclusive with the grid.
    private readonly Panel _chartHost = new();
    private readonly AnomalyAlertBar _anomalyBar = new();
    private readonly ActivityHeatmapControl _heatmap = new();
    private readonly FluentButton _heatDirs = new();
    private readonly FluentButton _heatAnomalyDetail = new();

    /// <summary>AutoScroll host so content taller than the viewport (alert bar + heatmap) stays reachable.</summary>
    private readonly Panel _chartScroll = new();
    private bool _updatingHeatSize;
    private bool _heatNeedsScroll;

    /// <summary>Last heatmap payload; shared by the top-dirs report and export.</summary>
    private HeatmapData? _heatmapData;

    private List<AnomalyAlert> _alerts = new();

    /// <summary>Weekly digest Markdown; "export current view" saves it instead of CSV.</summary>
    private string _digestMarkdown = string.Empty;

    private string _digestWeekLabel = string.Empty;

    /// <summary>"Generate now" flag: the next Reload forces this week's digest.</summary>
    private bool _forceDigestGenerate;
    private bool _awaitingInitialIndex;

    private CancellationTokenSource? _drillCts;
    private int _drillGeneration;

    // Health report export: background aggregation, cancellable.
    private CancellationTokenSource? _healthCts;
    private bool _healthBusy;

    private readonly ThemedComboBox _diffMode = new(){AccessibleName=L10n.T("对比方式", "Comparison mode")};
    private readonly ThemedTextBox _diffA = new();
    private readonly ThemedTextBox _diffB = new();
    private readonly ThemedTextBox _diffAsOf = new();
    private readonly FluentButton _diffBrowseA = new();
    private readonly FluentButton _diffBrowseB = new();
    private readonly FluentButton _diffRun = new();
    private readonly FluentButton _diffCancel = new();

    private readonly FluentButton _watchAdd = new();
    private readonly FluentButton _watchRemove = new();

    private readonly FluentButton _digestGenerate = new();
    private readonly FluentButton _digestCancel = new();

    private string _diffAPath = string.Empty;
    private string _diffBPath = string.Empty;
    private string _diffAsOfText = string.Empty;
    private int _diffModeIndex;
    private float _tabScale = 1f;

    private readonly Dictionary<InsightTab, FluentButton> _tabButtons = new();
    private readonly List<(string A, string B, string C, string D)> _rows = new();

    private InsightTab _active = InsightTab.Coverage;
    private ContextMenuStrip? _rowMenu;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _busy;

    /// <summary>Loading band floating over the card's content.</summary>
    private SearchProgressBand? _band;

    /// <summary>Stable band owner: the page's busy state is one flag, so repeated Begin/End never stacks.</summary>
    private readonly object _bandOwner = new();

    private readonly Action<string>? _openQuery;

    public InsightsPage(AppShell shell, Action<string>? openQuery = null)
    {
        _openQuery = openQuery;
        _shell = shell;
        _service = shell.Service;
        _config = shell.Config;

        BackColor = shell.Theme.Background;
        DoubleBuffered = true;
        BuildLayout();
        ApplyTheme();

        // Structure-diff folder inputs accept dropped folders.
        Ui.AcceptDirectoryDrop(_diffA, directory => _diffA.Text = directory);
        Ui.AcceptDirectoryDrop(_diffB, directory => _diffB.Text = directory);

        VisibleChanged += (_, _) =>
        {
            if (_awaitingInitialIndex && Visible && IsHandleCreated && _service.IndexLoaded) EnsureLoaded();
        };
        HandleDestroyed += (_, _) =>
        {
            if (Disposing || IsDisposed) return;
            if (_busy) CancelAnalysis();
        };
        _tabButtons[_active].Toggled = true;
        SyncExtraBar();
        SetHeaders(_active);
    }


    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("索引洞察", "Index insights");
        _header.Subtitle = L10n.T("看清楚索引了什么、空间长在哪、有哪些旧版本；全部只读，不改动任何文件", "Review coverage, growth and older versions without modifying files.");
        // Page-wide 18/16/16 margins match the other pages at any DPI.
        _header.Padding = new Padding(18, 12, 18, 6);

        _tabs.Dock = DockStyle.Top;
        _tabs.AutoSize = true;
        _tabs.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _tabs.WrapContents = true;
        _tabs.Padding = new Padding(16, 6, 16, 8);

        AddTab(_tabs, L10n.T("索引范围", "Coverage"), InsightTab.Coverage);
        AddTab(_tabs, L10n.T("空间增长", "Growth"), InsightTab.Growth);
        AddTab(_tabs, L10n.T("文件版本", "Versions"), InsightTab.Versions);
        AddTab(_tabs, L10n.T("同名文件", "Same name"), InsightTab.Clans);
        AddTab(_tabs, L10n.T("变更记录", "Changes"), InsightTab.History);
        AddTab(_tabs, L10n.T("已存查找", "Saved searches"), InsightTab.Workspaces);
        AddTab(_tabs, L10n.T("索引自检", "Index check"), InsightTab.Health);
        AddTab(_tabs, L10n.T("活动热力", "Activity"), InsightTab.Heatmap);
        AddTab(_tabs, L10n.T("目录监控", "Watchlist"), InsightTab.Watches);
        AddTab(_tabs, L10n.T("磁盘周报", "Weekly report"), InsightTab.Digest);
        AddTab(_tabs, L10n.T("结构对比", "Compare"), InsightTab.Diff);

        // Tab strip wraps in narrow windows; sizes come from ApplyTabMetrics at S = DeviceDpi/96.
        BuildExtraBar();

        _actions.Dock = DockStyle.Top;
        _actions.AutoSize = true;
        _actions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _actions.WrapContents = true;
        _actions.Padding = new Padding(16, 0, 16, 8);

        var refresh = new FluentButton
        {
            Text = L10n.T("重新分析", "Refresh"),
            CommandRole = NightCommandRole.Primary,
            Height = 30,
            Width = 108,
            Tone = FluentButton.ButtonTone.Primary,
            Margin = new Padding(0, 0, 8, 0),
        };
        // Only "re-analyze" forces recompute; tab switches use the 90 s cache.
        refresh.Click += (_, _) => Reload(force: true);
        _actions.Controls.Add(refresh);

        var export = new FluentButton
        {
            Text = L10n.T("导出当前视图…", "Export view…"),
            CommandRole = NightCommandRole.Utility,
            Height = 30,
            Width = 132,
            Margin = new Padding(0, 0, 8, 0),
        };
        export.Click += (_, _) => ExportCurrent();
        _actions.Controls.Add(export);

        // Aggregates health, coverage, growth, anomalies, memory and digest into one Markdown report (cancellable).
        var healthReport = new FluentButton
        {
            Text = L10n.T("健康报告…", "Health report…"),
            CommandRole = NightCommandRole.Utility,
            Height = 30,
            Width = 112,
            Margin = new Padding(0, 0, 8, 0),
        };
        healthReport.Click += (_, _) => ExportHealthReport(healthReport);
        _actions.Controls.Add(healthReport);

        _hint.AutoSize = true;
        _hint.Font = _shell.Theme.FontCaption;
        _hint.ForeColor = _shell.Theme.TextSecondary;
        _hint.Margin = new Padding(16, 7, 0, 0);
        _actions.Controls.Add(_hint);

        _cardHost.Dock = DockStyle.Fill;
        _cardHost.Padding = new Padding(16, 0, 16, 6);
        _cardHost.BackColor = _shell.Theme.Background;
        _card.Dock = DockStyle.Fill;
        _card.Margin = new Padding(0);
        _card.Padding = new Padding(1);

        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "", FillWeight = 380 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "", FillWeight = 150 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "c", HeaderText = "", FillWeight = 130 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "d", HeaderText = "", FillWeight = 130 });

        _grid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
            {
                e.Value = string.Empty;
                return;
            }

            var row = _rows[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => row.A,
                1 => row.B,
                2 => row.C,
                3 => row.D,
                _ => string.Empty,
            };
        };

        // Let the grid raise its own context menu; CellMouseDown e.Location is the cell origin, not the cursor.
        _grid.CellContextMenuStripNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
            {
                e.ContextMenuStrip = null;
                return;
            }

            e.ContextMenuStrip = BuildRowMenu(e.RowIndex);
        };
        _grid.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right)
            {
                return;
            }

            var info = _grid.HitTest(e.X, e.Y);
            if (info.RowIndex < 0 || info.RowIndex >= _rows.Count)
            {
                return;
            }

            if (!_grid.Rows[info.RowIndex].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[info.RowIndex].Selected = true;
            }
        };

        // Double-click copies the path; Insights never opens or deletes.
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
            {
                return;
            }

            if (_active == InsightTab.Workspaces && _openQuery is not null)
            {
                var snapshots = WorkspaceStore.Load();
                if (e.RowIndex < snapshots.Count)
                {
                    _openQuery(snapshots[e.RowIndex].QueryText);
                    _status.Text = L10n.T("已恢复查找：", "Search restored: ") + snapshots[e.RowIndex].Name;
                }

                return;
            }

            string value = _rows[e.RowIndex].A;
            try
            {
                Clipboard.SetText(value);
                _status.Text = L10n.T("已复制：", "Copied: ") + value;
            }
            catch
            {
                _status.Text = L10n.T("复制失败（剪贴板被其他程序占用）", "Clipboard busy. Copy failed.");
            }
        };

        _card.Controls.Add(_grid);

        _chartScroll.Dock = DockStyle.Fill;
        _chartScroll.AutoScroll = true;
        _chartScroll.BackColor = _shell.Theme.Surface;
        _chartScroll.Resize += (_, _) => UpdateHeatContentSize();

        _chartHost.Dock = DockStyle.None;
        _chartHost.BackColor = _shell.Theme.Surface;
        _chartHost.Height = 480;

        _anomalyBar.Dock = DockStyle.Top;
        _anomalyBar.ApplyTheme(_shell.Theme);

        _heatmap.Dock = DockStyle.Fill;
        _heatmap.DayClicked += cell => ShowHeatDrillDown(cell.Day, null, null);
        _heatmap.HourClicked += (dow, hour) => ShowHeatDrillDown(null, dow, hour);

        _chartHost.Controls.Add(_heatmap);
        _chartHost.Controls.Add(_anomalyBar);
        _chartScroll.Controls.Add(_chartHost);
        // _chartScroll is swapped in and out of _card: overlapping Fill siblings break DrawToBitmap z-order,
        // and re-showing a hidden chart host once produced a parentless top-level HWND.

        var bottom = _statusBar;
        bottom.Dock = DockStyle.Bottom;
        bottom.Height = 30;
        bottom.BackColor = _shell.Theme.Background;
        bottom.Padding = new Padding(18, 0, 18, 0);

        _status.Dock = DockStyle.Fill;
        _status.AutoSize = false;
        // No AutoEllipsis: it forces the single-line heuristic; this label must wrap and grow.
        _status.AutoEllipsis = false;
        _status.Font = _shell.Theme.FontCaption;
        _status.ForeColor = _shell.Theme.TextMuted;
        _status.BackColor = _shell.Theme.Background;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Text = L10n.T("选择上方的视图开始分析。", "Select a view above to begin.");
        // Status text can wrap; the full string stays in Tag for the tooltip.
        _status.TextChanged += (_, _) =>
        {
            _status.Tag = _status.Text;
            UpdateStatusHeight();
        };
        _statusTip = Ui.UseFollowTip(_status, () => _status.Tag as string);
        bottom.Controls.Add(_status);

        _cardHost.Controls.Add(_card);

        Controls.Add(_cardHost);
        Controls.Add(bottom);
        Controls.Add(_actions);
        Controls.Add(_tabs);
        Controls.Add(_header);
        NightPageCards.Install(this,_header,_tabs,_actions).Body(_cardHost);

        ResumeLayout(false);
    }

    private void AddTab(Control parent, string text, InsightTab tab)
    {
        var button = new FluentButton
        {
            Text = text,
            CommandRole = NightCommandRole.Filter,
            Height = 30,
            Margin = new Padding(0, 0, 8, 0),
            Tone = FluentButton.ButtonTone.Neutral,
        };
        button.Width = Math.Max(88, button.Width);
        button.Click += (_, _) => SwitchTo(tab);
        _tabButtons[tab] = button;
        parent.Controls.Add(button);
    }

    /// <summary>Tab metrics for 11 tabs; all sizes scale by S = DeviceDpi/96.</summary>
    private void ApplyTabMetrics()
    {
        _tabScale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int h = Math.Max(32, (int)Math.Round(30 * _tabScale));
        var margin = new Padding(0, 0, (int)Math.Round(8 * _tabScale), (int)Math.Round(6 * _tabScale));
        foreach (Control control in _tabs.Controls)
        {
            if (control is FluentButton button)
            {
                button.Font = _shell.Theme.FontBodyMedium;
                button.Height = h;
                button.Margin = margin;
                button.FitToContent();
            }
        }

        // Horizontal padding stays 16px at every DPI, matching the grid host; only vertical gaps scale.
        _tabs.Padding = new Padding(16, (int)Math.Round(6 * _tabScale),
            16, (int)Math.Round(4 * _tabScale));
        _actions.Padding = new Padding(16, (int)Math.Round(10 * _tabScale), 16, (int)Math.Round(8 * _tabScale));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTabMetrics();
        UpdateStatusHeight();
        // Chart children create handles only when swapped into _card, so the parent chain is already valid.
        BeginInvoke(() =>
        {
            if (_active == InsightTab.Heatmap)
            {
                UpdateHeatContentSize();
            }
        });
    }

    /// <summary>Per-tab extra controls, created once and mounted on the action bar (see SyncExtraBar).</summary>
    private void BuildExtraBar()
    {
        _diffMode.Height = 30;
        _diffMode.Margin = new Padding(0, 0, 8, 0);
        _diffMode.DropDownStyle = ComboBoxStyle.DropDownList;
        _diffMode.Items.AddRange(new object[] { L10n.T("目录 vs 目录", "Two folders"), L10n.T("目录 vs 时间点", "Folder vs. date") });
        _diffMode.SelectedIndex = 0;
        _diffMode.FitToContent();
        _diffMode.SelectedIndexChanged += (_, _) =>
        {
            _diffModeIndex = _diffMode.SelectedIndex;
            SyncDiffBarVisibility();
        };

        _diffA.PlaceholderText = L10n.T("目录 A 路径…", "Folder A path…");
        // 160 not 260: eleven tabs plus inputs, browse and run/cancel must fit one row at 1024/1280.
        _diffA.Size = new Size(160, 30);
        _diffA.Margin = new Padding(0, 0, 8, 0);
        _diffB.PlaceholderText = L10n.T("目录 B 路径…", "Folder B path…");
        _diffB.Size = new Size(160, 30);
        _diffB.Margin = new Padding(0, 0, 8, 0);
        _diffAsOf.PlaceholderText = L10n.T("时间点 yyyy-MM-dd（如 2026-10-13）", "Date: yyyy-MM-dd");
        _diffAsOf.Size = new Size(220, 30);
        _diffAsOf.Margin = new Padding(0, 0, 8, 0);

        _diffBrowseA.Text = L10n.T("浏览", "Browse");
        _diffBrowseA.Height = 30;
        _diffBrowseA.Margin = new Padding(0, 0, 8, 0);
        _diffBrowseA.Click += (_, _) => BrowseInto(_diffA);
        _diffBrowseB.Text = L10n.T("浏览", "Browse");
        _diffBrowseB.Height = 30;
        _diffBrowseB.Margin = new Padding(0, 0, 8, 0);
        _diffBrowseB.Click += (_, _) => BrowseInto(_diffB);

        _diffRun.Text = L10n.T("运行对比", "Compare");
        _diffRun.Height = 30;
        _diffRun.CommandRole = NightCommandRole.Utility;
        _diffRun.Margin = new Padding(0, 0, 8, 0);
        _diffRun.Click += (_, _) =>
        {
            // Snapshot inputs on the UI thread; the background Compute only reads fields.
            _diffAPath = _diffA.Text.Trim();
            _diffBPath = _diffB.Text.Trim();
            _diffAsOfText = _diffAsOf.Text.Trim();
            // "Run diff" must bypass the cache; the cache only serves tab switches.
            Reload(force: true);
        };

        _diffCancel.Text = L10n.T("取消", "Cancel");
        _diffCancel.Height = 30;
        _diffCancel.Margin = new Padding(0, 0, 8, 0);
        _diffCancel.Enabled = false;
        _diffCancel.Click += (_, _) => CancelAnalysis();

        _watchAdd.Text = L10n.T("添加监控…", "Add watch…");
        _watchAdd.Height = 30;
        _watchAdd.CommandRole = NightCommandRole.Utility;
        _watchAdd.Margin = new Padding(0, 0, 8, 0);
        _watchAdd.Click += (_, _) => OnWatchAdd();

        _watchRemove.Text = L10n.T("移除所选", "Remove selected");
        _watchRemove.Height = 30;
        _watchRemove.Tone = FluentButton.ButtonTone.Danger;
        _watchRemove.Margin = new Padding(0, 0, 8, 0);
        _watchRemove.Click += (_, _) => OnWatchRemove();

        _digestGenerate.Text = L10n.T("立即生成", "Generate");
        _digestGenerate.Height = 30;
        _digestGenerate.CommandRole = NightCommandRole.Utility;
        _digestGenerate.Margin = new Padding(0, 0, 8, 0);
        _digestGenerate.Click += (_, _) => OnDigestGenerate();

        _digestCancel.Text = L10n.T("取消生成", "Stop");
        _digestCancel.Height = 30;
        _digestCancel.Margin = new Padding(0, 0, 8, 0);
        _digestCancel.Enabled = false;
        _digestCancel.Click += (_, _) => CancelAnalysis();

        _heatDirs.Text = L10n.T("活跃目录…", "Top folders…");
        _heatDirs.Height = 30;
        _heatDirs.Margin = new Padding(0, 0, 8, 0);
        _heatDirs.Click += (_, _) => ShowTopDirsReport();

        _heatAnomalyDetail.Text = L10n.T("异常详情…", "Alerts…");
        _heatAnomalyDetail.Height = 30;
        _heatAnomalyDetail.Margin = new Padding(0, 0, 8, 0);
        _heatAnomalyDetail.Click += (_, _) => ShowAnomalyReport();
    }

    private void BrowseInto(ThemedTextBox target)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = L10n.T("选择目录", "Select a folder"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        string typed = target.Text.Trim();
        if (typed.Length > 0 && Directory.Exists(typed))
        {
            dialog.SelectedPath = typed;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            target.Text = dialog.SelectedPath ?? string.Empty;
        }
    }

    /// <summary>Moves the active tab's extra controls onto the single action bar; it wraps when full.</summary>
    private void SyncExtraBar()
    {
        _actions.SuspendLayout();
        foreach (Control control in _extraBarControls)
        {
            _actions.Controls.Remove(control);
        }

        _extraBarControls.Clear();
        void Add(Control control)
        {
            _actions.Controls.Add(control);
            _extraBarControls.Add(control);
        }

        switch (_active)
        {
            case InsightTab.Diff:
                Add(_diffMode);
                Add(_diffA);
                Add(_diffBrowseA);
                Add(_diffB);
                Add(_diffBrowseB);
                Add(_diffAsOf);
                Add(_diffRun);
                Add(_diffCancel);
                SyncDiffBarVisibility();
                break;
            case InsightTab.Watches:
                Add(_watchAdd);
                Add(_watchRemove);
                break;
            case InsightTab.Digest:
                Add(_digestGenerate);
                Add(_digestCancel);
                break;
            case InsightTab.Heatmap:
                Add(_heatDirs);
                Add(_heatAnomalyDetail);
                break;
        }

        // Late-added controls must match the action bar row height; NormalizeTools only runs the fixed rows.
        int rowHeight = NightCommandChrome.RowHeight(LogicalToDeviceUnits(34), LogicalToDeviceUnits(10), Theme.Current);
        foreach (Control control in _extraBarControls)
        {
            if (control is ThemedComboBox combo)
            {
                combo.SetCommandHeight(rowHeight);
            }
            else if (control.Height != rowHeight)
            {
                control.Height = rowHeight;
            }

            var margin = control.Margin;
            var aligned = new Padding(margin.Left, 0, margin.Right, LogicalToDeviceUnits(4));
            if (margin != aligned)
            {
                control.Margin = aligned;
            }
        }

        _actions.ResumeLayout(true);
    }

    /// <summary>Mode two (folder vs as-of) hides folder B and shows the time input; mode one is the reverse.</summary>
    private void SyncDiffBarVisibility()
    {
        bool timeMode = _diffModeIndex == 1;
        _diffB.Visible = !timeMode;
        _diffBrowseB.Visible = !timeMode;
        _diffAsOf.Visible = timeMode;
    }

    /// <summary>Switches to a view by key, for the main window and commands.</summary>
    public void ShowTab(string key) => SwitchTo(key switch
    {
        "growth" => InsightTab.Growth,
        "versions" => InsightTab.Versions,
        "clans" => InsightTab.Clans,
        "history" => InsightTab.History,
        "workspaces" => InsightTab.Workspaces,
        "health" => InsightTab.Health,
        "heat" => InsightTab.Heatmap,
        "watches" => InsightTab.Watches,
        "digest" => InsightTab.Digest,
        "diff" => InsightTab.Diff,
        _ => InsightTab.Coverage,
    });

    private void SwitchTo(InsightTab tab)
    {
        if (_active == tab && _busy) return;
        if (_active != tab)
        {
            ++_generation;
            _cts?.Cancel();
            _cts = null;
            _awaitingInitialIndex = false;
        }
        _active = tab;
        foreach (var pair in _tabButtons)
        {
            pair.Value.Toggled = pair.Key == tab;
        }

        SyncExtraBar();
        // No forced refresh: the same view reuses its result within the TTL; "re-analyze" or a node-count
        // change recomputes.
        if (IsHandleCreated) Reload();
        else SetHeaders(tab);
    }

    /// <summary>View cache TTL: 90 s, so tab switches do not rescan or flash a loader.</summary>
    private const int ViewCacheSeconds = 90;

    /// <summary>Heat cache lives longer: its source is the change log, not the index, so node-count changes
    /// must not invalidate it.</summary>
    private const int HeatmapCacheSeconds = 300;

    private readonly Dictionary<InsightTab, (DateTime At, long Nodes, Payload Data)> _viewCache = new();


    /// <summary>View switch: cached results are shown immediately and silently recomputed if stale; only
    /// unseen views or "re-analyze" enter the loading state.</summary>
    private void Reload(bool force = false)
    {
        bool hasCache = _viewCache.TryGetValue(_active, out var cached) && cached.Data is not null;
        if (!force && hasCache)
        {
            _rows.Clear();
            Apply(cached.Data!);
            SetBusy(false, null);

            if (IsCacheFresh(_active, cached))
            {
                return;
            }

            // Stale: keep the content on screen and recompute silently.
            StartCompute(silent: true);
            return;
        }

        StartCompute(silent: false);
    }

    /// <summary>Cache validity by age and index size; heat depends only on age.</summary>
    private bool IsCacheFresh(InsightTab tab, (DateTime At, long Nodes, Payload Data) cached)
    {
        int ttl = tab == InsightTab.Heatmap ? HeatmapCacheSeconds : ViewCacheSeconds;
        if ((DateTime.UtcNow - cached.At).TotalSeconds >= ttl)
        {
            return false;
        }

        // Heat data comes from the change log, so index size is irrelevant.
        return tab == InsightTab.Heatmap || cached.Nodes == _service.Engine.TotalNodes;
    }

    private static bool UsesIndex(InsightTab tab) => tab is InsightTab.Coverage or InsightTab.Growth or
        InsightTab.Versions or InsightTab.Clans or InsightTab.Health or InsightTab.Diff;

    internal void OnIndexChanged()
    {
        if (IsDisposed || Disposing) return;
        foreach (var tab in _viewCache.Keys.Where(UsesIndex).ToArray()) _viewCache.Remove(tab);
        if (!_awaitingInitialIndex || !Visible || !IsHandleCreated || !UsesIndex(_active)) return;
        Reload(force: true);
    }

    private void StartCompute(bool silent)
    {
        _cts?.Cancel();
        var tab = _active;
        int generation = ++_generation;
        long nodes = _service.Engine.TotalNodes;
        _awaitingInitialIndex = UsesIndex(tab) && _service.IsBusy && !_service.IndexLoaded;
        if (_awaitingInitialIndex && nodes == 0)
        {
            _cts = null;
            _rows.Clear();
            Ui.SetRowCount(_grid, 0);
            SetHeaders(tab);
            SetBusy(false, null);
            _status.Text = L10n.T("索引载入后自动分析", "Analysis starts when the index is loaded.");
            _grid.EmptyTitle = _status.Text;
            _grid.EmptySubtitle = string.Empty;
            _grid.Invalidate();
            return;
        }

        var request = _cts = new CancellationTokenSource();
        var token = request.Token;
        bool forceDigest = tab == InsightTab.Digest && _forceDigestGenerate;
        _forceDigestGenerate = false;
        SetBusy(true, forceDigest ? L10n.T("正在生成本周周报…", "Generating this week’s report…") : DescribeLoading(tab), keepContent: silent);

        _ = Task.Run(() =>
        {
            Payload? payload = null;
            Exception? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var scan = !silent && (UsesIndex(tab) || tab == InsightTab.Heatmap)
                    ? _shell.Searches.Begin() : null;
                payload = Compute(tab, token, forceDigest);
            }
            catch (Exception ex) { error = ex; }

            void Back()
            {
                request.Dispose();
                if (_cts != request || generation != _generation || tab != _active || IsDisposed || Disposing) return;
                _cts = null;
                try
                {
                    if (error != null || payload == null || token.IsCancellationRequested)
                    {
                        if (silent)
                        {
                            _status.Text = L10n.T("后台刷新失败，当前显示的是上次结果：", "Refresh failed. Showing the previous results: ") + error?.Message;
                            return;
                        }
                        _rows.Clear();
                        Ui.SetRowCount(_grid, 0);
                        _status.Text = error is OperationCanceledException || token.IsCancellationRequested
                            ? L10n.T("分析已取消", "Analysis stopped") : L10n.T("分析失败：", "Analysis failed: ") + error?.Message;
                        _hint.Text = string.Empty;
                        _grid.EmptyTitle = _status.Text;
                        _grid.EmptySubtitle = string.Empty;
                        _grid.Invalidate();
                        _viewCache.Remove(tab);
                        return;
                    }

                    Apply(payload);
                    _viewCache[tab] = (DateTime.UtcNow, nodes, payload);
                }
                finally
                {
                    if (generation == _generation) SetBusy(false, null);
                }
            }

            try { BeginInvoke(Back); }
            catch (InvalidOperationException) { if (token.IsCancellationRequested) request.Dispose(); }
        });
    }

    private static string DescribeLoading(InsightTab tab) => tab switch
    {
        InsightTab.Coverage => L10n.T("正在汇总索引覆盖范围…", "Checking index coverage…"),
        InsightTab.Growth => L10n.T("正在统计最近 7 天的目录增量…", "Calculating folder growth over the last 7 days…"),
        InsightTab.Versions => L10n.T("正在识别版本组…", "Finding version groups…"),
        InsightTab.Clans => L10n.T("正在归并同名文件…", "Grouping matching names…"),
        InsightTab.History => L10n.T("正在读取变更历史…", "Reading change history…"),
        InsightTab.Workspaces => L10n.T("正在加载工作现场…", "Loading saved searches…"),
        InsightTab.Health => L10n.T("正在抽样核对索引与磁盘…", "Comparing samples against the disk…"),
        InsightTab.Heatmap => L10n.T("正在聚合活动热力…", "Building the activity map…"),
        InsightTab.Watches => L10n.T("正在加载目录监控…", "Loading folder watches…"),
        InsightTab.Digest => L10n.T("正在读取磁盘周报…", "Reading weekly report…"),
        InsightTab.Diff => L10n.T("正在对比目录结构…", "Comparing folder trees…"),
        _ => L10n.T("正在分析…", "Analyzing…"),
    };

    private void SetHeaders(InsightTab tab)
    {
        string[] headers = tab switch
        {
            InsightTab.Coverage => [L10n.T("目录", "Folder"), L10n.T("状态", "Status"), L10n.T("对象数", "Items")],
            InsightTab.Growth => [L10n.T("目录", "Folder"), L10n.T("近 7 天新增", "Added in 7 days"), L10n.T("新增项数", "Added"), L10n.T("净增", "Net gain")],
            InsightTab.Versions => [L10n.T("名称主干", "Base name"), L10n.T("版本数", "Versions"), L10n.T("中间版本", "Older versions"), L10n.T("占用", "Size")],
            InsightTab.Clans => [L10n.T("文件名", "File name"), L10n.T("副本数", "Copies"), L10n.T("合计大小", "Total size"), L10n.T("最新一份", "Latest")],
            InsightTab.History => [L10n.T("时间", "Time"), L10n.T("类型", "Type"), L10n.T("名称", "Name"), L10n.T("卷", "Drive")],
            InsightTab.Workspaces => [L10n.T("名称", "Name"), L10n.T("查询", "Query"), L10n.T("保存时间", "Saved"), L10n.T("选中项", "Selected")],
            InsightTab.Health => [L10n.T("检查项", "Check"), L10n.T("结果", "Result"), L10n.T("说明", "Notes")],
            InsightTab.Heatmap => [L10n.T("日期", "Date"), L10n.T("新建", "Created"), L10n.T("删除", "Deleted"), L10n.T("修改/改名", "Edit / rename")],
            InsightTab.Watches => [L10n.T("监控目录", "Watched folder"), L10n.T("事件类型", "Event"), L10n.T("命中次数", "Hits"), L10n.T("添加时间", "Added")],
            InsightTab.Digest => [L10n.T("指标", "Metric"), L10n.T("本周", "This week"), L10n.T("说明", "Notes")],
            InsightTab.Diff => [L10n.T("相对路径", "Relative path"), L10n.T("目录 A", "Folder A"), L10n.T("目录 B", "Folder B"), L10n.T("差异", "Difference")],
            _ => throw new ArgumentOutOfRangeException(nameof(tab)),
        };
        for (int i = 0; i < _grid.Columns.Count; ++i)
        {
            var column = _grid.Columns[i];
            column.HeaderText = i < headers.Length ? headers[i] : string.Empty;
            column.Visible = i < headers.Length;
        }
    }

    private sealed class Payload
    {
        public List<(string A, string B, string C, string D)> Rows = new();
        public string Hint = string.Empty;
        public string Status = string.Empty;

        /// <summary>Heatmap payload (daily, week-hour, top dirs, window and truncation flags).</summary>
        public HeatmapData? Heatmap;

        /// <summary>N6 anomaly alerts; an empty list means none found.</summary>
        public List<AnomalyAlert>? Alerts;

        /// <summary>Offline hits reported by CatchUp on entry; >0 surfaces as one toast.</summary>
        public int CatchUpHits;

        public string DigestMarkdown = string.Empty;

        public string DigestWeekLabel = string.Empty;

        /// <summary>Overrides the empty-state title/subtitle (e.g. structure diff errors).</summary>
        public string EmptyTitle = string.Empty;
        public string EmptySubtitle = string.Empty;
    }

    private Payload Compute(InsightTab tab, CancellationToken token, bool forceDigest)
    {
        var payload = new Payload();

        switch (tab)
        {
            case InsightTab.Coverage:
                BuildCoveragePayload(payload, token);
                break;
            case InsightTab.Growth:
                BuildGrowthPayload(payload, token);
                break;
            case InsightTab.Versions:
                BuildVersionPayload(payload, token);
                break;
            case InsightTab.Clans:
                BuildClanPayload(payload, token);
                break;
            case InsightTab.History:
                BuildHistoryPayload(payload);
                break;
            case InsightTab.Workspaces:
                BuildWorkspacePayload(payload);
                break;
            case InsightTab.Health:
                BuildHealthPayload(payload, token);
                break;
            case InsightTab.Heatmap:
                BuildHeatmapPayload(payload, token);
                break;
            case InsightTab.Watches:
                BuildWatchesPayload(payload, token);
                break;
            case InsightTab.Digest:
                BuildDigestPayload(payload, token, forceDigest);
                break;
            case InsightTab.Diff:
                BuildDiffPayload(payload, token);
                break;
        }

        return payload;
    }

    private void BuildCoveragePayload(Payload payload, CancellationToken token)
    {
        var rows = IndexInsights.BuildCoverage(_service.Engine, _config, _config.IgnorePaths, token);
        if (rows.Count == 0)
        {
            payload.Status = L10n.T("没有可展示的覆盖项：索引里还没有卷，或排除列表为空。", "No coverage data. The index may have no volumes or no excluded folders.");
            payload.Hint = L10n.T("覆盖地图来自当前配置与索引实况，不触发重扫。", "Shows the current settings and index. No rescan is needed.");
            return;
        }

        foreach (var entry in rows)
        {
            var (label, warning) = IndexInsights.DescribeCoverage(entry);
            payload.Rows.Add((
                entry.Directory,
                warning ? "⚠ " + label : label,
                entry.ObjectEstimate.ToString("N0"),
                string.Empty));
        }

        int excluded = rows.Count(r => r.State == CoverageState.ExcludedByRule);
        int indexed = rows.Count(r => r.State == CoverageState.Indexed);
        int missing = rows.Count(r => r.State is CoverageState.NotScanned or CoverageState.ReadError);

        payload.Status = (L10n.IsEnglish ? $"{rows.Count} entries: {indexed} indexed, {excluded} excluded, {missing} not indexed." : $"共 {rows.Count} 条：{indexed} 条已索引，{excluded} 条被规则排除，{missing} 条未进索引。");
        payload.Hint = L10n.T("被排除的目录不会出现在检索结果里 —— 搜不到文件时先看这里。", "Excluded folders never appear in search results. Check here for missing files.");
    }

    private void BuildGrowthPayload(Payload payload, CancellationToken token)
    {
        var rows = IndexInsights.GrowthLedger(_service.Engine, 7, token);
        if (rows.Count == 0)
        {
            payload.Status = L10n.T("最近 7 天没有任何目录出现新增文件，或索引尚未加载。", "No files were added in the last 7 days, or the index is not ready.");
            payload.Hint = L10n.T("只统计索引里已存在的文件，不扫描磁盘。", "Counts indexed files only. This does not scan the disk.");
            return;
        }

        foreach (var entry in rows)
        {
            payload.Rows.Add((
                entry.Directory,
                InsightFormat.Bytes(entry.AddedBytes),
                entry.AddedCount.ToString("N0"),
                entry.NetBytes >= 0 ? "+" + InsightFormat.Bytes(entry.NetBytes) : "-" + InsightFormat.Bytes(-entry.NetBytes)));
        }

        long total = rows.Sum(r => r.AddedBytes);
        payload.Status = (L10n.IsEnglish ? $"{InsightFormat.Bytes(total)} added across {rows.Count} folders in the last 7 days." : $"近 7 天新增合计 {InsightFormat.Bytes(total)}，分布在 {rows.Count} 个目录。");
        payload.Hint = L10n.T("按增量排序而不是总大小 —— 这里能看出谁在偷偷长胖。", "Sorted by growth, not total size.");
    }

    private void BuildVersionPayload(Payload payload, CancellationToken token)
    {
        var hits = SampleRecentFiles(30, 60_000, token);
        if (hits.Count == 0)
        {
            payload.Status = L10n.T("最近 30 天没有可分析的文件。", "No files from the last 30 days to analyze.");
            payload.Hint = L10n.T("版本识别只在这批样本内进行，不会扫描全盘。", "Version detection uses this sample only.");
            return;
        }

        var groups = SearchInsights.BuildVersionGroups(hits);
        if (groups.Count == 0)
        {
            payload.Status = (L10n.IsEnglish ? $"No version groups in {hits.Count:N0} files from the last 30 days." : $"在最近 30 天的 {hits.Count:N0} 个文件里没有发现版本组。");
            payload.Hint = L10n.T("命名里带 v1/v2/final/副本/(1) 等后缀的文件会被识别为同一版本组。", "Suffixes like v1, v2, final, copy and (1) help identify related files.");
            return;
        }

        foreach (var group in groups)
        {
            var intermediates = group.Intermediates;
            long bytes = intermediates.Sum(v => v.Size);

            payload.Rows.Add((
                group.Stem + group.Extension,
                group.Versions.Count.ToString(),
                intermediates.Count == 0
                    ? "—"
                    : string.Join("、", intermediates.Select(v =>
                        v.Label.Length > 0 ? v.Label : v.Modified.ToString("MM-dd"))),
                InsightFormat.Bytes(bytes)));
        }

        payload.Status = (L10n.IsEnglish ? $"{groups.Count} version groups in {hits.Count:N0} files. " : $"在 {hits.Count:N0} 个文件中识别出 {groups.Count} 组版本，") +
                         (L10n.IsEnglish ? $"Intermediate versions total {InsightFormat.Bytes(groups.Sum(g => g.Intermediates.Sum(v => v.Size)))}." : $"中间版本合计 {InsightFormat.Bytes(groups.Sum(g => g.Intermediates.Sum(v => v.Size)))}。");
        payload.Hint = L10n.T("默认保留时间最新的一版；中间版本需要你自行确认后再清理。", "The latest copy is kept by default. Review older versions before cleanup.");
    }

    private void BuildClanPayload(Payload payload, CancellationToken token)
    {
        var hits = SampleRecentFiles(90, 80_000, token);
        if (hits.Count == 0)
        {
            payload.Status = L10n.T("最近 90 天没有可分析的文件。", "No files from the last 90 days to analyze.");
            payload.Hint = L10n.T("同名族只在这批样本内归并，不会扫描全盘。", "Name matching uses this sample only.");
            return;
        }

        var clans = SearchInsights.BuildNameClans(hits);
        if (clans.Count == 0)
        {
            payload.Status = (L10n.IsEnglish ? $"No repeated names across {hits.Count:N0} files." : $"在 {hits.Count:N0} 个文件里没有同名副本。");
            payload.Hint = L10n.T("同名且散落在不同目录的文件才会被归入同一族。", "Groups files with the same name across different folders.");
            return;
        }

        foreach (var clan in clans)
        {
            var newest = clan.Newest;
            payload.Rows.Add((
                clan.Name,
                clan.Members.Count.ToString(),
                InsightFormat.Bytes(clan.TotalSize),
                newest is null ? "—" : $"{newest.Modified:yyyy-MM-dd}　{Shorten(newest.Path)}"));
        }

        payload.Status = (L10n.IsEnglish ? $"{clans.Count} groups of matching names across {hits.Count:N0} files." : $"在 {hits.Count:N0} 个文件中发现 {clans.Count} 族同名文件。");
        payload.Hint = L10n.T("双击任意行可复制路径；列只做归并，不会改动文件。", "Double-click a row to copy its path. Grouping leaves files unchanged.");
    }

    /// <summary>Change history: USN events in reverse time order, not per-instant snapshots.</summary>
    private void BuildHistoryPayload(Payload payload)
    {
        var log = TimeTravelLog.Current;
        var events = log.Query(null, DateTime.Now.AddDays(-7), 5000);

        if (events.Count == 0)
        {
            payload.Status = log.Enabled
                ? L10n.T("还没有记录到变更。增量同步开启后，新建/改名/删除会被记下来。", "No changes yet. Incremental sync logs creations, renames and deletions.")
                : L10n.T("变更记录已关闭（在「索引与设置」里重新打开）。", "Change history is off. Turn it back on in Settings.");
            payload.Hint = L10n.T("只保留最近 7 天，且体积很小（单条约 40 字节）。", "Events are retained for 7 days and use about 40 bytes each.");
            return;
        }

        foreach (var change in events.OrderByDescending(e => e.Time).Take(2000))
        {
            string kind = change.Kind switch
            {
                ChangeKind.Created => L10n.T("新建", "Created"),
                ChangeKind.Deleted => L10n.T("删除", "Deleted"),
                ChangeKind.Renamed => L10n.T("改名", "Renamed"),
                _ => L10n.T("内容变更", "Modified"),
            };

            payload.Rows.Add((
                change.Time.ToString("MM-dd HH:mm:ss"),
                kind,
                change.Name,
                change.Volume + ":"));
        }

        payload.Status = (L10n.IsEnglish ? $"{events.Count:N0} changes in 7 days. Showing the latest 2,000." : $"最近 7 天共记录 {events.Count:N0} 条变更（显示最新 2,000 条）。");
        payload.Hint = L10n.T("双击任意行可复制文件名；右键行可打开 / 定位该文件。", "Double-click to copy a name. Right-click to open or locate the file.");
    }

    /// <summary>Workspaces: saved query plus selection; double-click restores the query.</summary>
    private void BuildWorkspacePayload(Payload payload)
    {
        var snapshots = WorkspaceStore.Load();
        if (snapshots.Count == 0)
        {
            payload.Status = L10n.T("还没有保存过查找。在结果区右键 →「保存这次查找…」即可创建。", "No saved searches yet. Right-click a result and choose Save search.");
            payload.Hint = L10n.T("保存的是查询与选中的路径，不含文件内容。", "Only queries and selected paths are saved, never file contents.");
            return;
        }

        foreach (var snapshot in snapshots)
        {
            payload.Rows.Add((
                snapshot.Name,
                string.IsNullOrWhiteSpace(snapshot.QueryText) ? L10n.T("(空查询)", "(Empty query)") : snapshot.QueryText,
                snapshot.SavedAt.ToString("yyyy-MM-dd HH:mm"),
                snapshot.SelectedPaths.Count.ToString()));
        }

        payload.Status = (L10n.IsEnglish ? $"{snapshots.Count} saved searches. Double-click one to restore it." : $"共 {snapshots.Count} 条已存查找，双击任意行可回到检索页并恢复。");
        payload.Hint = L10n.T("路径可能随时间失效；恢复后如找不到文件，索引会给出提示。", "Some paths may have changed. Search will flag missing files.");
    }

    private void BuildHealthPayload(Payload payload, CancellationToken token)
    {
        var report = IndexInsights.CheckHealth(_service.Engine, _config, token);

        payload.Rows.Add((L10n.T("抽样节点", "Sample size"), report.SampledNodes.ToString("N0"), L10n.T("随机抽取的索引条目", "Randomly sampled index entries"), ""));
        payload.Rows.Add((L10n.T("已不在磁盘", "Missing from disk"), report.MissingOnDisk.ToString("N0"), L10n.T("疑似过期项", "Possibly outdated entries"), ""));
        payload.Rows.Add((L10n.T("偏差率", "Mismatch rate"), $"{report.DriftRatio * 100:0.0}%", L10n.T("低于 3% 属正常范围", "Below 3% is typical"), ""));
        payload.Rows.Add((L10n.T("抽查目录", "Folders checked"), report.SampledDirectories.ToString("N0"), L10n.T("用于检查漏索引", "Used to find missing entries"), ""));
        payload.Rows.Add((L10n.T("未入索引文件", "Missing from index"), report.UnindexedFiles.ToString("N0"), L10n.T("磁盘有、索引没有", "On disk but not indexed"), ""));

        foreach (string sample in report.Samples)
        {
            payload.Rows.Add((L10n.T("过期项样本", "Stale samples"), Shorten(sample), sample, ""));
        }

        payload.Status = report.Summary;
        payload.Hint = L10n.T("体检只做只读抽样，单次约 0.1 秒；不会修改索引。", "This read-only sample usually takes about 0.1 s. It does not update the index.");
    }

    // N-group views are read-only and computed in Reload's background thread: heat (N2 + N6), watches
    // (N3), weekly digest (N5) and structure diff (N7).

    /// <summary>Heat view: N2 aggregate plus N6 alerts; the grid holds per-day rows for CSV export.</summary>
    private void BuildHeatmapPayload(Payload payload, CancellationToken token)
    {
        var data = ActivityHeatmap.Build(_service.Engine, null, ActivityHeatmap.MaxWindow, token);
        token.ThrowIfCancellationRequested();

        List<AnomalyAlert> alerts;
        string? alertError = null;
        try
        {
            alerts = AnomalyDetector.Scan(_service.Engine, AnomalyDetector.DefaultThresholdFiles, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            alerts = new List<AnomalyAlert>();
            alertError = L10n.T("异常检测失败：", "Anomaly check failed: ") + ex.Message;
        }

        payload.Heatmap = data;
        payload.Alerts = alerts;

        foreach (var day in data.Daily)
        {
            payload.Rows.Add((
                day.Day.ToString("yyyy-MM-dd ddd"),
                day.Created.ToString("N0"),
                day.Deleted.ToString("N0"),
                (day.Modified + day.Renamed).ToString("N0")));
        }

        if (data.TotalEvents == 0)
        {
            payload.Status = L10n.T("最近 7 天的变更日志里还没有事件：索引增量同步开启后，这里会按日/按小时画出活动热力。", "No events in the last 7 days. Enable incremental sync to track activity by day and hour.");
            payload.Hint = L10n.T("热力图数据来自变更日志（保留 7 天），不扫描磁盘；没有历史记录时不会用当前索引冒充。", "The heatmap uses the 7-day change log, not a disk scan or a current-index estimate.");
            return;
        }

        string topDir = data.TopDirs.Count > 0
            ? (L10n.IsEnglish ? $"Most active: {Shorten(data.TopDirs[0].Dir, 64)} ({data.TopDirs[0].Count:N0} events)" : $"事件最集中：{Shorten(data.TopDirs[0].Dir, 64)}（{data.TopDirs[0].Count:N0} 次）")
            : L10n.T("目录归属不可用（索引未加载）", "Folder unknown (index not loaded)");
        // Day count comes from the data: a 7-day window can span 8 calendar days after midnight.
        payload.Status = (L10n.IsEnglish ? $"{data.TotalEvents:N0} changes in {data.Daily.Count} days · {topDir}" : $"近 {data.Daily.Count} 天共 {data.TotalEvents:N0} 条变更（四类合计）· {topDir}") +
                         (alerts.Count > 0 ? (L10n.IsEnglish ? $" · {alerts.Count} alerts" : $" · 异常告警 {alerts.Count} 条") : L10n.T(" · 无异常告警", " · No alerts"));
        payload.Hint = (L10n.IsEnglish ? $"Window: {data.WindowStart:yyyy-MM-dd HH:mm} → {data.WindowEnd:yyyy-MM-dd HH:mm}" : $"窗口 {data.WindowStart:yyyy-MM-dd HH:mm} → {data.WindowEnd:yyyy-MM-dd HH:mm}") +
                       (data.WindowClamped ? L10n.T("（请求窗口超过日志保留期，已按 7 天截短）", " (limited to 7 days by log retention)") : string.Empty) +
                       L10n.T("；「修改/改名」为两类合计；点击格子可下钻该日/该时段的变更记录。", ". Edits and renames are combined. Click a cell for details.") +
                       (alertError is null ? string.Empty : L10n.T("；", "; ") + alertError);
    }

    private void ApplyHeatmap(Payload payload)
    {
        _heatmapData = payload.Heatmap;
        _alerts = payload.Alerts ?? new List<AnomalyAlert>();

        if (payload.Heatmap is null)
        {
            _heatmap.SetData(null, null, 0);
        }
        else
        {
            var cells = new List<ActivityHeatmapControl.DayCell>(payload.Heatmap.Daily.Count);
            foreach (var day in payload.Heatmap.Daily)
            {
                // DayCell has three kinds; renames fold into modifications and the hint says so.
                cells.Add(new ActivityHeatmapControl.DayCell(
                    day.Day, day.Created, day.Deleted, day.Modified + day.Renamed));
            }

            _heatmap.SetData(cells, payload.Heatmap.WeekHour, payload.Heatmap.TotalEvents);
        }

        _anomalyBar.SetAlerts(_alerts);
        _heatDirs.Enabled = payload.Heatmap is { TopDirs.Count: > 0 };
        _heatAnomalyDetail.Enabled = _alerts.Count > 0;
        UpdateHeatContentSize();
    }

    /// <summary>Adjusts the scroll content to viewport and required height; scrollbars appear only when
    /// content is taller.</summary>
    private void UpdateHeatContentSize()
    {
        if (_updatingHeatSize || _chartScroll.IsDisposed || !_chartScroll.IsHandleCreated)
        {
            return;
        }

        _updatingHeatSize = true;
        try
        {
            int scrollbar = SystemInformation.VerticalScrollBarWidth;
            int viewportW = Math.Max(200, _chartScroll.ClientSize.Width);
            int viewportH = Math.Max(0, _chartScroll.ClientSize.Height);

            int required = _anomalyBar.Height + _heatmap.RequiredContentHeightForWidth(viewportW);
            bool needScroll = required > viewportH;
            int contentW = needScroll ? Math.Max(160, viewportW - scrollbar) : viewportW;
            if (needScroll)
            {
                // With a scrollbar the usable width shrinks; measure again at the narrower width.
                required = _anomalyBar.Height + _heatmap.RequiredContentHeightForWidth(contentW);
            }

            int contentH = Math.Max(required, viewportH);
            _heatNeedsScroll = required > viewportH;
            _chartScroll.AutoScrollMinSize = new Size(0, _heatNeedsScroll ? contentH : 0);
            _chartHost.SetBounds(0, 0, contentW, contentH);
            _heatmap.Invalidate();

            // A vertical scrollbar appears after the first measure and narrows the client area, which
            // could add a horizontal bar; re-measure once layout settles.
            if (_heatNeedsScroll && _chartScroll.ClientSize.Width != viewportW)
            {
                BeginInvoke(UpdateHeatContentSize);
            }
        }
        finally
        {
            _updatingHeatSize = false;
        }
    }

    /// <summary>Heat cell click: reads events for that day or hour and shows a read-only report. BeginInvoke
    /// instead of async because probe hosts have no synchronization context.</summary>
    private void ShowHeatDrillDown(DateTime? day, int? dow, int? hour)
    {
        _drillCts?.Cancel();
        var cts = new CancellationTokenSource();
        _drillCts = cts;
        int generation = ++_drillGeneration;

        DateTime since = DateTime.Now - ActivityHeatmap.MaxWindow;
        string[] dowNames = { L10n.T("周一", "Mon"), L10n.T("周二", "Tue"), L10n.T("周三", "Wed"), L10n.T("周四", "Thu"), L10n.T("周五", "Fri"), L10n.T("周六", "Sat"), L10n.T("周日", "Sun") };
        string title = day.HasValue
            ? (L10n.IsEnglish ? $"Changes on {day.Value:yyyy-MM-dd}" : $"该日变更记录 · {day.Value:yyyy-MM-dd（ddd）}")
            : (L10n.IsEnglish ? $"Changes · {dowNames[Math.Clamp(dow ?? 0, 0, 6)]} {(hour ?? 0):00}:00–{(hour ?? 0):00}:59" : $"该时段变更记录 · {dowNames[Math.Clamp(dow ?? 0, 0, 6)]} {(hour ?? 0):00}:00–{(hour ?? 0):00}:59");
        string scope = day.HasValue
            ? L10n.T("只统计该本地日 00:00–23:59 的变更事件。", "Only local events between 00:00 and 23:59 on this day.")
            : L10n.T("按星期几 + 小时聚合最近 7 天的事件（同一个热力格跨越多天）。", "Grouped by weekday and hour over the last 7 days.");

        // Window first, data later: reading seven days of logs takes hundreds of ms; clearing first made
        // the page flash.
        var form = new InsightReportForm(_shell, title, L10n.T("正在读取该时段的变更记录…", "Reading changes…"),
            new[] { L10n.T("正在读取该时段的变更记录…", "Reading changes…") });

        _ = Task.Run(() =>
        {
            var events = new List<ChangeEvent>();
            List<string> lines = new();
            string? error = null;
            try
            {
                var all = TimeTravelLog.Current.Query(null, since, 400_000);
                foreach (var e in all)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (day.HasValue)
                    {
                        if (e.Time.Date != day.Value.Date)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        int d = ((int)e.Time.DayOfWeek + 6) % 7;
                        if (d != (dow ?? 0) || e.Time.Hour != (hour ?? 0))
                        {
                            continue;
                        }
                    }

                    events.Add(e);
                }

                events.Sort((a, b) => a.Time.CompareTo(b.Time));
                lines = BuildEventReportLines(events, scope);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Back()
            {
                if (generation != _drillGeneration || IsDisposed || form.IsDisposed)
                {
                    return;
                }

                if (error is not null)
                {
                    form.SetContent(L10n.T("读取失败", "Read failed"), new[] { L10n.T("读取该时段变更失败：", "Could not read changes: ") + error });
                    return;
                }

                if (events.Count == 0)
                {
                    form.SetContent(
                        day.HasValue
                            ? (L10n.IsEnglish ? $"No changes on {day.Value:yyyy-MM-dd}" : $"{day.Value:yyyy-MM-dd} 没有记录到变更事件")
                            : L10n.T("该星期×小时格在最近 7 天没有事件", "No changes in this slot over the last 7 days"),
                        new[]
                        {
                            day.HasValue
                                ? L10n.T("这一天没有记录到变更事件。", "No changes recorded that day.")
                                : L10n.T("该星期 × 小时格在最近 7 天没有事件。", "No changes recorded for this time slot in the last 7 days."),
                            string.Empty,
                            L10n.T("提示：变更记录只保留最近 7 天；关闭「后台自动增量同步」后也不会再记录新事件。", "Only the last 7 days are retained. New events are not logged when background sync is off."),
                        });
                    return;
                }

                string summary = day.HasValue
                    ? (L10n.IsEnglish ? $"{day.Value:yyyy-MM-dd} · {events.Count:N0} changes" : $"{day.Value:yyyy-MM-dd} · 共 {events.Count:N0} 条变更")
                    : (L10n.IsEnglish ? $"{dowNames[Math.Clamp(dow ?? 0, 0, 6)]} {(hour ?? 0):00}:00–{(hour ?? 0):00}:59 · {events.Count:N0} changes" : $"{dowNames[Math.Clamp(dow ?? 0, 0, 6)]} {(hour ?? 0):00}:00–{(hour ?? 0):00}:59 · 共 {events.Count:N0} 条变更");
                form.SetContent(summary, lines);
            }

            try
            {
                if (InvokeRequired || !IsHandleCreated)
                {
                    BeginInvoke(Back);
                }
                else
                {
                    Back();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });

        try
        {
            form.ShowDialog(FindForm());
        }
        finally
        {
            form.Dispose();
        }
    }

    private List<string> BuildEventReportLines(List<ChangeEvent> events, string scope)
    {
        static string KindLabel(ChangeKind kind) => kind switch
        {
            ChangeKind.Created => L10n.T("新建", "Created"),
            ChangeKind.Deleted => L10n.T("删除", "Deleted"),
            ChangeKind.Renamed => L10n.T("改名", "Renamed"),
            ChangeKind.Modified => L10n.T("修改", "Modified"),
            _ => L10n.T("事件", "Events"),
        };

        int created = events.Count(e => e.Kind == ChangeKind.Created);
        int deleted = events.Count(e => e.Kind == ChangeKind.Deleted);
        int renamed = events.Count(e => e.Kind == ChangeKind.Renamed);
        int modified = events.Count(e => e.Kind == ChangeKind.Modified);

        var lines = new List<string>
        {
            L10n.T("范围：", "Scope: ") + scope,
            (L10n.IsEnglish ? $"{events.Count:N0} events · {created:N0} created · {deleted:N0} deleted · {renamed:N0} renamed · {modified:N0} modified" : $"共 {events.Count:N0} 条：新建 {created:N0} · 删除 {deleted:N0} · 改名 {renamed:N0} · 修改 {modified:N0}"),
            L10n.T("来源：本机变更日志（保留最近 7 天；改名在日志里成对记录，旧名/新名各一条）。", "Source: local 7-day log. Old and new names are counted as separate rename events."),
        };

        if (events.Count == 0)
        {
            lines.Add(string.Empty);
            lines.Add(L10n.T("该时段没有记录到变更。", "No changes recorded during this period."));
            return lines;
        }

        const int ListLimit = 2_000;
        int listed = Math.Min(events.Count, ListLimit);
        lines.Add((L10n.IsEnglish ? $"Timeline (up to {ListLimit:N0} entries):" : $"时间线（最多列 {ListLimit:N0} 条）："));
        lines.Add(string.Empty);

        for (int i = 0; i < listed; i++)
        {
            var e = events[i];
            string? directory = ResolveEventDirectory(e);
            lines.Add($"  {e.Time:yyyy-MM-dd HH:mm:ss}  {KindLabel(e.Kind)}    {e.Name}（{e.Volume}:）");
            lines.Add((L10n.IsEnglish ? $"      Folder: {directory ?? "Unknown (parent missing or not indexed)"}" : $"      目录：{directory ?? "目录归属不可知（父目录已被删除或不在索引中）"}"));
        }

        if (events.Count > listed)
        {
            lines.Add(string.Empty);
            lines.Add((L10n.IsEnglish ? $"{events.Count - listed:N0} more omitted. This report shows the first {ListLimit:N0} events. Narrow the range or use search." : $"…… 另有 {events.Count - listed:N0} 条未列出（报告只列前 {ListLimit:N0} 条；请缩小范围或用检索定位）。"));
        }

        return lines;
    }

    /// <summary>Resolves a parent FRN to a folder path; null when unknown (never guesses).</summary>
    private string? ResolveEventDirectory(ChangeEvent change)
    {
        var volume = _service.Engine.GetVolume(change.Volume);
        if (volume is null || !volume.TryGetIndex(change.ParentFrn, out int index))
        {
            return null;
        }

        var node = volume.Nodes[index];
        if (node.Frn == 0 || !node.IsDirectory)
        {
            return null;
        }

        string directory = volume.GetPath(index);
        return directory.Length == 0 ? null : directory;
    }

    /// <summary>Top dirs by event count (max 200) for the report window.</summary>
    private void ShowTopDirsReport()
    {
        var data = _heatmapData;
        if (data is null || data.TopDirs.Count == 0)
        {
            _shell.ShowToast(L10n.T("没有可展示的活跃目录", "No active folders to show"), L10n.T("当前窗口内没有事件，或索引未加载导致目录归属无法解析。", "No events in this window, or the index is unavailable."),
                null, null, ToastWindow.ToastAccent.Primary, AppIcon.Info);
            return;
        }

        var lines = new List<string>
        {
            (L10n.IsEnglish ? $"Window: {data.WindowStart:yyyy-MM-dd HH:mm} → {data.WindowEnd:yyyy-MM-dd HH:mm}" : $"窗口：{data.WindowStart:yyyy-MM-dd HH:mm} → {data.WindowEnd:yyyy-MM-dd HH:mm}"),
            (L10n.IsEnglish ? $"Events: {data.TotalEvents:N0} (renames count once per old and new name)" : $"事件总数：{data.TotalEvents:N0}（四类合计；改名 OLD/NEW 各记一条）"),
            (L10n.IsEnglish ? $"Folders: {data.TopDirs.Count:N0}" : $"目录数：{data.TopDirs.Count:N0}") +
            (data.TopDirsApproximate ? L10n.T("（不同目录过多，计数为近似值）", " (approximate due to the number of folders)") : string.Empty),
            string.Empty,
            L10n.T("── 事件最集中的目录（按事件数降序） ──", "── Most active folders by event count ──"),
        };

        int rank = 0;
        foreach (var (directory, count) in data.TopDirs)
        {
            rank++;
            lines.Add((L10n.IsEnglish ? $"{rank,4}. {count,9:N0} events  {directory}" : $"{rank,4}. {count,9:N0} 次  {directory}"));
        }

        lines.Add(string.Empty);
        lines.Add(L10n.T("说明：目录归属来自事件父 FRN 在当前索引里的路径；整树被删除或旧记录解析不到时不计入（不猜）。", "Folder paths come from the current index and parent file ID. Unresolved or deleted folders are omitted."));

        using var form = new InsightReportForm(_shell, L10n.T("活跃目录 Top200", "Top 200 active folders"),
            (L10n.IsEnglish ? $"Most active folders in 7 days: {data.TopDirs.Count:N0} folders, {data.TotalEvents:N0} events" : $"近 7 天事件最集中的目录（共 {data.TopDirs.Count:N0} 个，合计 {data.TotalEvents:N0} 次事件）"), lines);
        form.ShowDialog(FindForm());
    }

    /// <summary>Anomaly details: summary and samples; wording lists possible causes only.</summary>
    private void ShowAnomalyReport()
    {
        if (_alerts.Count == 0)
        {
            _shell.ShowToast(L10n.T("异常检测", "Anomaly detection"), L10n.T("最近 7 天没有发现批量改写迹象。", "No signs of bulk changes in the last 7 days."), null, null,
                ToastWindow.ToastAccent.Success, AppIcon.Check);
            return;
        }

        var lines = new List<string>
        {
            L10n.T("检测方法：把索引里最近 7 天的文件修改时间（mtime）按「小时桶」聚合，", "Indexed modification times over the last 7 days are grouped by hour. "),
            (L10n.IsEnglish ? $"        Hours with at least {AnomalyDetector.DefaultThresholdFiles:N0} modified files appear here." : $"        某小时内被改写的文件数 ≥ {AnomalyDetector.DefaultThresholdFiles:N0} 就列出。"),
            L10n.T("已知局限：mtime 只是「最后修改时间」，且索引里只有仍然存在的文件（批量删除不在统计内）。", "Modification times reflect the last update to files that still exist. Bulk deletions are not counted."),
            string.Empty,
            (L10n.IsEnglish ? $"{_alerts.Count:N0} time slots with possible bulk edits:" : $"共发现 {_alerts.Count:N0} 个疑似批量改写时段："),
        };

        foreach (var alert in _alerts)
        {
            lines.Add(string.Empty);
            lines.Add((L10n.IsEnglish ? $"[{InsightLabels.Severity(alert.Severity)}] {alert.HourBucket:yyyy-MM-dd HH:mm} · " : $"[{alert.Severity}] {alert.HourBucket:yyyy-MM-dd HH:mm} 这一小时 · ") +
                      (L10n.IsEnglish ? $"{alert.AffectedFiles:N0} files · mostly {DiskAtlas.Core.Stats.FileClassifier.DisplayLabel(alert.TopCategory)}" : $"{alert.AffectedFiles:N0} 个文件 · 以{alert.TopCategory}为主") +
                      (alert.TopDirectory.Length > 0 ? (L10n.IsEnglish ? $" · concentrated in {alert.TopDirectory}" : $" · 集中在 {alert.TopDirectory}") : string.Empty));
            lines.Add("  " + alert.Summary);
            if (alert.Samples.Count > 0)
            {
                lines.Add(L10n.T("  样本文件：", "  Sample files:"));
                foreach (string sample in alert.Samples)
                {
                    lines.Add("    " + sample);
                }
            }
        }

        lines.Add(string.Empty);
        lines.Add(L10n.T("提示：以上只是「哪些文件的修改时间落在同一小时」的聚合提示，不等于确认异常；", "Shared modification times do not prove anything unusual happened. "));
        lines.Add(L10n.T("      请先核对当时是否在跑备份/编译/同步/杀毒，再抽查上方样本。阈值可在 索引与设置 中评估。", "      Check for backups, builds, synchronization or antivirus scans, then review the samples. See Settings for the threshold."));

        using var form = new InsightReportForm(_shell, L10n.T("异常批量改写提示", "Possible bulk changes"),
            (L10n.IsEnglish ? $"{_alerts.Count:N0} flagged hours · Peak: {_alerts[0].AffectedFiles:N0} files/hour" : $"疑似批量改写 {_alerts.Count:N0} 个时段（最高的 {_alerts[0].AffectedFiles:N0} 个文件/小时）"), lines);
        form.ShowDialog(FindForm());
    }


    /// <summary>Directory watches: reads subscriptions, counts event kinds and runs CatchUp on entry
    /// (blocking, ~400 ms, on the Compute thread); reported as one toast.</summary>
    private void BuildWatchesPayload(Payload payload, CancellationToken token)
    {
        int caughtUp = 0;
        string? catchUpError = null;
        try
        {
            caughtUp = WatchService.Current.CatchUp(token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            catchUpError = L10n.T("离线补报失败：", "Could not catch up on offline changes: ") + ex.Message;
        }

        payload.CatchUpHits = caughtUp;

        var subscriptions = WatchService.Current.List();
        if (subscriptions.Count == 0)
        {
            payload.Status = L10n.T("还没有监控目录。点上方「添加监控…」选择目录，或在检索结果里对任意目录行右键「监控这个目录」。", "Add a folder above or right-click a folder in search results and choose Watch this folder.");
            payload.Hint = L10n.T("监控消费索引的 USN 增量：新建/删除/改名/修改会累计命中并弹 Toast（同一目录 60 秒合并一条）；", "Index updates track creations, deletions, renames and edits. Alerts are grouped for 60 seconds per folder. ") +
                           L10n.T("软件关闭期间的命中会在下次进入本页时补报汇总。", "Reopen this page to see a summary of events while the app was closed.");
            payload.EmptyTitle = L10n.T("还没有监控目录", "No folders watched yet");
            payload.EmptySubtitle = L10n.T("点上方「添加监控…」选择目录；目录内文件变动会累计命中并以 Toast 通知。", "Choose Add watch to track changes and receive grouped notifications.");
            if (catchUpError is not null)
            {
                payload.Hint = catchUpError;
            }

            return;
        }

        foreach (var subscription in subscriptions)
        {
            payload.Rows.Add((
                subscription.Path,
                DescribeWatchKinds(subscription.Kinds),
                subscription.Hits.ToString("N0"),
                subscription.AddedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        }

        payload.Status = (L10n.IsEnglish ? $"{subscriptions.Count:N0} watched folders" : $"共 {subscriptions.Count:N0} 个监控目录") +
                         (caughtUp > 0 ? (L10n.IsEnglish ? $" · {caughtUp:N0} offline events in this summary" : $"；本次进入页面补报离线期间 {caughtUp:N0} 条命中（只汇总，不逐条通知）") : string.Empty) +
                         "。";
        payload.Hint = L10n.T("命中通知与索引同步同源；同目录 60 秒内只弹一条合并 Toast。右键行可移除监控或调整事件类型。", "Alerts follow index updates, grouped by folder every 60 seconds. Right-click to edit or remove a watch.") +
                       (catchUpError is null ? string.Empty : L10n.T("；", "; ") + catchUpError);
    }

    private static string DescribeWatchKinds(WatchKinds kinds)
    {
        if (kinds == WatchKinds.All)
        {
            return L10n.T("全部", "All");
        }

        var parts = new List<string>(4);
        if ((kinds & WatchKinds.Created) != 0) parts.Add(L10n.T("新建", "Created"));
        if ((kinds & WatchKinds.Deleted) != 0) parts.Add(L10n.T("删除", "Deleted"));
        if ((kinds & WatchKinds.Renamed) != 0) parts.Add(L10n.T("改名", "Renamed"));
        if ((kinds & WatchKinds.Modified) != 0) parts.Add(L10n.T("修改", "Modified"));
        return parts.Count == 0 ? L10n.T("静默（不通知）", "Silent") : string.Join("·", parts);
    }

    private void OnWatchAdd()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = L10n.T("选择要监控的目录（包含子目录；可随时在本页移除）", "Choose a folder to watch, including subfolders"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };

        // If the current row is a watched folder, start browsing there.
        int index = SelectedRowIndex();
        if (index >= 0 && Directory.Exists(_rows[index].A))
        {
            dialog.SelectedPath = _rows[index].A;
        }

        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }

        var subscription = WatchService.Current.Add(dialog.SelectedPath);
        if (subscription is null)
        {
            _shell.ShowToast(L10n.T("无法添加监控", "Could not add watch"),
                L10n.T("路径无效，或已达 100 个订阅上限。请先移除不用的监控再添加。", "Invalid path or 100-watch limit reached. Remove unused watches first."),
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        _shell.ShowToast(L10n.T("已添加目录监控", "Watching folder"),
            (L10n.IsEnglish ? $"{subscription.Path}: alerts for additions, deletions, renames and edits are grouped every 60 seconds." : $"{subscription.Path}：新建/删除/改名/修改会累计命中并通知（同一目录 60 秒合并一条）。"),
            null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        Reload();
    }

    private void OnWatchRemove()
    {
        int index = SelectedRowIndex();
        if (index < 0)
        {
            _status.Text = L10n.T("先在列表里选中一个监控目录，再点「移除所选」。", "Select a watched folder before removing it.");
            return;
        }

        RemoveWatchByPath(_rows[index].A);
    }

    private int SelectedRowIndex()
    {
        int index = _grid.CurrentCell?.RowIndex ?? -1;
        if (index < 0 && _grid.SelectedRows.Count > 0)
        {
            index = _grid.SelectedRows[0].Index;
        }

        return index >= 0 && index < _rows.Count ? index : -1;
    }


    /// <summary>Weekly digest: shows the latest file by default; "generate now" forces a recompute (~2 s,
    /// cancellable).</summary>
    private void BuildDigestPayload(Payload payload, CancellationToken token, bool force)
    {
        DigestModel? model;
        try
        {
            model = force
                ? WeeklyDigest.Generate(_service.Engine, _config, force: true, ct: token)
                : WeeklyDigest.LoadLatest();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            payload.Status = L10n.T("读取/生成周报失败：", "Could not read or generate the report: ") + ex.Message;
            payload.Hint = L10n.T("周报聚合是只读的；失败不会影响检索与索引。", "The report is read-only. Search and indexing are unaffected.");
            return;
        }

        if (model is null)
        {
            payload.Status = L10n.T("还没有周报。点上方「立即生成」聚合本周数据（约 2 秒，可取消）。", "Choose Generate to prepare this week’s report. This usually takes about 2 seconds and can be stopped.");
            payload.Hint = L10n.T("周报只读：聚合变更日志的新增/删除、增长榜、异常时段与活跃目录，不扫描磁盘、不联网；", "Summarizes changes, growth, unusual activity and top folders without scanning the disk or using the network. ") +
                           L10n.T("生成后「导出当前视图…」可保存 Markdown 原文。", "Use Export view to save the Markdown text.");
            payload.EmptyTitle = L10n.T("还没有周报", "No weekly reports yet");
            payload.EmptySubtitle = L10n.T("周报聚合本周新增/删除、增长 Top 与异常时段；点上方「立即生成」产出一期。", "Choose Generate to review additions, deletions, growing folders and unusual activity.");
            return;
        }

        payload.DigestMarkdown = model.Markdown;
        payload.DigestWeekLabel = model.WeekLabel;

        payload.Rows.Add((L10n.T("周期", "Period"), $"{model.WeekStart:MM-dd} – {model.WeekEnd:MM-dd}", model.WeekLabel, string.Empty));
        payload.Rows.Add((L10n.T("新增", "Added"), model.CreatedCount.ToString("N0"), L10n.T("项", "items"), string.Empty));
        payload.Rows.Add((L10n.T("删除", "Deleted"), model.DeletedCount.ToString("N0"), L10n.T("项（仅计数：USN 删除事件不携带文件大小）", "items (USN deletion events do not include sizes)"), string.Empty));
        payload.Rows.Add((L10n.T("生成", "Generated"), model.GeneratedAt.ToString("yyyy-MM-dd HH:mm"),
            model.FromCache ? L10n.T("读取本周已生成报告", "Saved report for this week") : L10n.T("本次生成", "New report"), string.Empty));

        if (model.TopGrowth.Count > 0)
        {
            payload.Rows.Add((L10n.T("── 增长 Top（新增最多的目录）──", "── Fastest-growing folders ──"), string.Empty, string.Empty, string.Empty));
            foreach (var growth in model.TopGrowth.Take(15))
            {
                payload.Rows.Add((
                    growth.Directory,
                    InsightFormat.Bytes(growth.AddedBytes),
                    growth.AddedCount.ToString("N0") + L10n.T(" 项", " items"),
                    string.Empty));
            }
        }

        if (model.AnomalyHours.Count > 0)
        {
            payload.Rows.Add((L10n.T("── 异常时段（1 小时内集中改写）──", "── Hours with unusually high activity ──"), string.Empty, string.Empty, string.Empty));
            foreach (var (hour, count) in model.AnomalyHours.Take(10))
            {
                payload.Rows.Add((hour.ToString("MM-dd HH:mm"), count.ToString("N0"), L10n.T("项", "items"), string.Empty));
            }
        }

        if (model.TopActiveDirs.Count > 0)
        {
            payload.Rows.Add((L10n.T("── 活跃目录（事件最多）──", "── Most active folders ──"), string.Empty, string.Empty, string.Empty));
            foreach (var (directory, count) in model.TopActiveDirs.Take(12))
            {
                payload.Rows.Add((directory, count.ToString("N0") + L10n.T(" 次", " events"), string.Empty, string.Empty));
            }
        }

        payload.Status = (L10n.IsEnglish ? $"Week {model.WeekLabel} ({model.WeekStart:MM-dd} – {model.WeekEnd:MM-dd}): " : $"周报 {model.WeekLabel}（{model.WeekStart:MM-dd} – {model.WeekEnd:MM-dd}）：") +
                         (L10n.IsEnglish ? $"{model.CreatedCount:N0} added · {model.DeletedCount:N0} deleted · " : $"新增 {model.CreatedCount:N0} 项 · 删除 {model.DeletedCount:N0} 项 · ") +
                         (L10n.IsEnglish ? $"{model.TopGrowth.Count:N0} growing folders · {model.AnomalyHours.Count:N0} flagged hours." : $"增长 Top {model.TopGrowth.Count:N0} 个目录 · 异常时段 {model.AnomalyHours.Count:N0} 个。") +
                         (model.FromCache ? L10n.T("（读取已生成报告）", " (saved report)") : L10n.T("（本次生成）", " (new report)"));
        payload.Hint = (L10n.IsEnglish ? $"Generated {model.GeneratedAt:yyyy-MM-dd HH:mm}. Use Export view to save the Markdown, " : $"生成于 {model.GeneratedAt:yyyy-MM-dd HH:mm}；「导出当前视图…」保存 Markdown 原文，") +
                       (L10n.IsEnglish ? $"or open weekly-*.md in the digests folder." : $"也可在数据目录 digests 子目录找到 weekly-*.md。");
    }

    private void OnDigestGenerate()
    {
        if (_busy)
        {
            return;
        }

        if (_service.Engine.VolumeCount == 0)
        {
            _shell.ShowToast(L10n.T("无法生成周报", "Cannot generate report"), L10n.T("索引尚未加载，没有可聚合的数据。", "The index is not ready yet."), null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
            return;
        }

        _forceDigestGenerate = true;
        Reload(force: true);
    }

    /// <summary>Structure diff: folder vs folder or folder vs time point; only differing rows are listed.</summary>
    private void BuildDiffPayload(Payload payload, CancellationToken token)
    {
        bool timeMode = _diffModeIndex == 1;
        string warning = string.Empty;

        if (_diffAPath.Length == 0)
        {
            payload.Status = timeMode
                ? L10n.T("结构对比需要一个目录：请填写目录 A（或点「浏览」选择），再给出时间点。", "Enter folder A or browse to select it, then enter a date.")
                : L10n.T("结构对比需要两个目录：请填写目录 A 与目录 B（或点「浏览」选择）。", "Enter folders A and B or use Browse.");
            payload.Hint = L10n.T("目录可以是任意本地/网络路径；只比对索引里已存在的条目，不扫描磁盘。", "Local or network paths are supported. Only indexed entries are compared.");
            return;
        }

        if (!Directory.Exists(_diffAPath))
        {
            warning = L10n.T("目录 A 在磁盘上不存在：仍会按索引里的条目对比，结果可能一侧全为 Only。", "Folder A is missing from disk. The comparison uses the index, so all entries may appear on one side.");
        }

        DateTime asOf = default;
        if (timeMode)
        {
            if (_diffAsOfText.Length == 0 || !TryParseAsOf(_diffAsOfText, out asOf))
            {
                payload.Status = L10n.T("模式二需要时间点：格式 yyyy-MM-dd 或 yyyy-MM-ddTHH:mm（如 2026-10-13），与检索框 asof: 同口径。", "Enter a date as yyyy-MM-dd or yyyy-MM-ddTHH:mm, as in an asof: query.");
                payload.Hint = L10n.T("时间点早于变更日志可回溯下限时会给出明确错误（由 TimeMachine 判定，不抛异常）。", "Dates outside the change log’s retention window return a clear error.");
                return;
            }
        }
        else
        {
            if (_diffBPath.Length == 0)
            {
                payload.Status = L10n.T("结构对比需要两个目录：请填写目录 A 与目录 B（或点「浏览」选择）。", "Enter folders A and B or use Browse.");
                payload.Hint = L10n.T("模式一比较两棵目录树的相对路径：只在一侧存在的与两侧大小/时间不一致的都会列出来。", "Compare two folder trees by relative path, size and modification time.");
                return;
            }

            if (!Directory.Exists(_diffBPath))
            {
                warning = (warning.Length > 0 ? warning + " " : string.Empty) +
                          L10n.T("目录 B 在磁盘上不存在：仍会按索引里的条目对比。", "Folder B is missing from disk. The comparison uses the index.");
            }
        }

        DiffReport report;
        try
        {
            report = timeMode
                ? StructureDiff.DiffAgainstTime(_service.Engine, _diffAPath, asOf, token)
                : StructureDiff.DiffFolders(_service.Engine, _diffAPath, _diffBPath, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            payload.Status = L10n.T("结构对比失败：", "Comparison failed: ") + ex.Message;
            payload.Hint = L10n.T("对比是只读的；失败不会改动任何文件或索引。", "Read-only comparison. Files and the index are unchanged.");
            payload.EmptyTitle = L10n.T("结构对比失败", "Comparison failed");
            payload.EmptySubtitle = ex.Message;
            return;
        }

        if (report.Error.Length > 0)
        {
            payload.Status = L10n.T("无法完成结构对比：", "Could not compare folders: ") + report.Error;
            payload.Hint = L10n.T("按提示调整路径/时间点后点「运行对比」重试。", "Check the paths and date, then select Compare to try again.");
            payload.EmptyTitle = L10n.T("无法完成结构对比", "Could not compare folders");
            payload.EmptySubtitle = report.Error;
            return;
        }

        if (report.Rows.Count == 0)
        {
            payload.Status = timeMode
                ? (L10n.IsEnglish ? $"Folder A matches the snapshot from {asOf:yyyy-MM-dd HH:mm} ({report.ScannedA:N0} / {report.ScannedB:N0} items)." : $"两侧没有差异：目录 A 与 {asOf:yyyy-MM-dd HH:mm} 的历史快照内容一致（{report.ScannedA:N0} / {report.ScannedB:N0} 项）。")
                : (L10n.IsEnglish ? $"Relative paths, sizes and modification times match ({report.ScannedA:N0} / {report.ScannedB:N0} items)." : $"两侧没有差异：目录 A 与目录 B 的相对路径、大小、修改时间都一致（{report.ScannedA:N0} / {report.ScannedB:N0} 项）。");
            payload.Hint = L10n.T("没有差异的条目、两侧都存在的目录不输出 —— 这里只列「有差异」的部分。", "Only differences are shown. Shared folders and identical entries are omitted.") +
                           (warning.Length > 0 ? " " + warning : string.Empty);
            payload.EmptyTitle = L10n.T("两侧没有差异", "No differences found");
            payload.EmptySubtitle = L10n.T("相对路径、大小与修改时间完全一致；换一对目录或时间点再试。", "Paths, sizes and modification times match. Try other folders or another date.");
            return;
        }

        AppendDiffSection(payload, L10n.T("只在 A 侧", "Only in A"), report.Rows.Where(r => r.Kind == DiffKind.OnlyA).ToList(),
            report.OnlyA, report.BytesOnlyA);
        AppendDiffSection(payload, L10n.T("只在 B 侧", "Only in B"), report.Rows.Where(r => r.Kind == DiffKind.OnlyB).ToList(),
            report.OnlyB, report.BytesOnlyB);
        AppendDiffSection(payload, L10n.T("两侧不一致", "Changed"), report.Rows.Where(r => r.Kind == DiffKind.Differ).ToList(),
            report.Differ, 0);

        payload.Status = (L10n.IsEnglish ? $"{report.Rows.Count:N0} differences: " : $"差异 {report.Rows.Count:N0} 条：") +
                         (L10n.IsEnglish ? $"{report.OnlyA:N0} only in A" : $"只在 A {report.OnlyA:N0} 项") +
                         (report.BytesOnlyA > 0 ? $"（{InsightFormat.Bytes(report.BytesOnlyA)}）" : string.Empty) +
                         (L10n.IsEnglish ? $" · {report.OnlyB:N0} only in B" : $" · 只在 B {report.OnlyB:N0} 项") +
                         (report.BytesOnlyB > 0 ? $"（{InsightFormat.Bytes(report.BytesOnlyB)}）" : string.Empty) +
                         (L10n.IsEnglish ? $" · {report.Differ:N0} changed · A: {report.ScannedA:N0} / B: {report.ScannedB:N0} scanned" : $" · 不一致 {report.Differ:N0} 项 · 扫描 A {report.ScannedA:N0} / B {report.ScannedB:N0} 项") +
                         (report.Truncated ? L10n.T("（已达单侧 5 万条上限，结果被截断）", " (truncated at 50,000 entries per side)") : string.Empty);
        payload.Hint = (timeMode
                           ? L10n.T("A = 当前目录，B = asOf 时刻的历史快照（反向回放变更日志得到）：只在 B = asOf 之后被删除，只在 A = 之后新增。", "A is the current folder; B is the snapshot reconstructed from the change log. Only in B means deleted since then. Only in A means added.")
                           : L10n.T("两侧完全相同的条目不会出现；两侧都存在的目录也不算差异。目录大小无意义，不参与比较。", "Identical entries and shared directories are omitted. Directory sizes are not compared.")) +
                       (warning.Length > 0 ? " " + warning : string.Empty);
    }

    private static void AppendDiffSection(
        Payload payload, string label, List<DiffRow> rows, int count, long bytes)
    {
        if (rows.Count == 0)
        {
            return;
        }

        string header = (L10n.IsEnglish ? $"── {label} · {count:N0} items" : $"── {label} · {count:N0} 项");
        if (bytes > 0)
        {
            header += " · " + InsightFormat.Bytes(bytes);
        }

        payload.Rows.Add((header + " ──", string.Empty, string.Empty, string.Empty));

        foreach (var row in rows)
        {
            payload.Rows.Add((
                row.RelativePath,
                DescribeDiffSide(row.SizeA, row.SizeUnknownA, row.IsDirectory),
                DescribeDiffSide(row.SizeB, row.SizeUnknownB, row.IsDirectory),
                DescribeDiffRow(row)));
        }
    }

    private static string DescribeDiffSide(long? size, bool unknown, bool isDirectory)
    {
        if (isDirectory)
        {
            return L10n.T("（目录）", "(folder)");
        }

        if (unknown)
        {
            return L10n.T("大小未知", "Unknown size");
        }

        return size.HasValue ? InsightFormat.Bytes(size.Value) : "—";
    }

    private static string DescribeDiffRow(DiffRow row)
    {
        if (row.Kind == DiffKind.OnlyA)
        {
            return row.IsDirectory ? L10n.T("只在 A（目录）", "Only in A (folder)") : L10n.T("只在 A", "Only in A");
        }

        if (row.Kind == DiffKind.OnlyB)
        {
            return row.IsDirectory ? L10n.T("只在 B（目录）", "Only in B (folder)") : L10n.T("只在 B", "Only in B");
        }

        if (row.IsDirectory)
        {
            return L10n.T("类型不同（一侧文件一侧目录）", "File vs. folder");
        }

        var parts = new List<string>(2);
        if (row.SizeA.HasValue && row.SizeB.HasValue && row.SizeA.Value != row.SizeB.Value)
        {
            parts.Add((L10n.IsEnglish ? $"Size changed ({InsightFormat.Bytes(row.SizeA.Value)} → {InsightFormat.Bytes(row.SizeB.Value)})" : $"大小不同（{InsightFormat.Bytes(row.SizeA.Value)} → {InsightFormat.Bytes(row.SizeB.Value)}）"));
        }

        if (row.ModA.HasValue && row.ModB.HasValue && row.ModA.Value != row.ModB.Value)
        {
            parts.Add((L10n.IsEnglish ? $"Modified time changed ({row.ModA:yyyy-MM-dd HH:mm} → {row.ModB:yyyy-MM-dd HH:mm})" : $"修改时间不同（{row.ModA:yyyy-MM-dd HH:mm} → {row.ModB:yyyy-MM-dd HH:mm}）"));
        }

        if (parts.Count == 0)
        {
            parts.Add(row.SizeUnknownA || row.SizeUnknownB ? L10n.T("差异不可完全判定（有大小未知项）", "Inconclusive: one or more sizes unknown") : L10n.T("内容不同", "Different"));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Parses the as-of time through the engine QueryParser, same as the search box.</summary>
    private static bool TryParseAsOf(string text, out DateTime value)
    {
        value = default;
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        try
        {
            var query = QueryParser.Parse("asof:" + trimmed);
            if (query.AsOf.HasValue)
            {
                value = query.AsOf.Value;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    // Swaps content controls in and out of the card. Overlapping Fill siblings break DrawToBitmap
    // z-order, and re-showing a hidden one once produced a parentless top-level HWND.
    private void EnsureActiveContent(bool heatView)
    {
        Control desired = heatView ? _chartScroll : _grid;
        Control other = heatView ? _grid : _chartScroll;
        other.Visible = false;
        // The card may still hold the loading band; the target is the content, not the band.
        if (_card.Controls.Contains(desired))
        {
            desired.Visible = true;
            if (heatView)
            {
                UpdateHeatContentSize();
            }

            return;
        }

        _card.SuspendLayout();
        try
        {
            _card.Controls.Clear();
            desired.Dock = DockStyle.Fill;
            desired.Visible = true;
            _card.Controls.Add(desired);
            desired.BringToFront();
            // The band was removed by Clear; put it back over the content.
            if (_band is { IsDisposed: false })
            {
                _card.Controls.Add(_band);
                _band.BringToFront();
            }
        }
        finally
        {
            _card.ResumeLayout(true);
        }

        desired.Invalidate();
        if (heatView)
        {
            UpdateHeatContentSize();
        }
    }
    private void ApplyEmptyState(Payload payload)
    {
        switch (_active)
        {
            case InsightTab.Heatmap:
                _grid.EmptyIcon = AppIcon.Calendar;
                _grid.EmptyTitle = L10n.T("还没有活动热力", "No activity yet");
                _grid.EmptySubtitle = L10n.T("变更日志启用后这里展示年历格与星期×小时热力格；点击格子可下钻该时段变更记录。", "Enable the change log to see daily and hourly heatmaps. Select a cell for details.");
                break;
            case InsightTab.Watches:
                _grid.EmptyIcon = AppIcon.Target;
                _grid.EmptyTitle = L10n.T("还没有监控目录", "No folders watched yet");
                _grid.EmptySubtitle = L10n.T("点上方「添加监控…」选择目录；目录内文件变动会累计命中并以 Toast 通知。", "Choose Add watch to track changes and receive grouped notifications.");
                break;
            case InsightTab.Digest:
                _grid.EmptyIcon = AppIcon.Doc;
                _grid.EmptyTitle = L10n.T("还没有周报", "No weekly reports yet");
                _grid.EmptySubtitle = L10n.T("周报聚合本周新增/删除、增长 Top 与异常时段；点上方「立即生成」产出一期。", "Choose Generate to review additions, deletions, growing folders and unusual activity.");
                break;
            case InsightTab.Diff:
                _grid.EmptyIcon = AppIcon.Copy;
                _grid.EmptyTitle = L10n.T("还没有对比结果", "No comparison results yet");
                _grid.EmptySubtitle = L10n.T("选择两个目录（或一个目录 + 一个时间点）后点「运行对比」。", "Choose two folders, or a folder and date, then select Compare.");
                break;
            default:
                // Empty content is a complete view state, not a patch to the previous tab's labels.
                (_grid.EmptyIcon, _grid.EmptyTitle, _grid.EmptySubtitle) = _active switch
                {
                    InsightTab.Clans => (AppIcon.Copy, L10n.T("没有找到同名副本", "No repeated names"), L10n.T("当前样本中，没有同名且分布在不同目录的文件。", "No matching file names across folders in this sample.")),
                    InsightTab.Versions => (AppIcon.Doc, L10n.T("没有找到文件版本", "No file versions found"), L10n.T("当前样本中没有识别到可归为一组的文件版本。", "No related versions were identified in this sample.")),
                    InsightTab.Growth => (AppIcon.Chart, L10n.T("暂无空间增长数据", "No growth data yet"), L10n.T("有可比较的数据后，这里会列出增长的目录。", "Growing folders will appear when enough data is available.")),
                    InsightTab.History => (AppIcon.Clock, L10n.T("没有变更记录", "No changes recorded"), L10n.T("收集到文件变更后，这里会列出最近的记录。", "Recent changes will appear here as they are recorded.")),
                    InsightTab.Workspaces => (AppIcon.Star, L10n.T("还没有已存查找", "No saved searches yet"), L10n.T("在搜索页保存一次查找后，可从这里恢复。", "Save a search to restore it from this page.")),
                    InsightTab.Health => (AppIcon.Check, L10n.T("暂无自检结果", "No results yet"), L10n.T("点「重新分析」可再次检查。", "Choose Refresh to check again.")),
                    _ => (AppIcon.Database, L10n.T("暂无索引范围数据", "No coverage data yet"), L10n.T("有索引数据后，这里会列出可用的范围。", "Available locations will appear once indexed.")),
                };
                break;
        }

        if (payload.EmptyTitle.Length > 0)
        {
            _grid.EmptyTitle = payload.EmptyTitle;
        }

        if (payload.EmptySubtitle.Length > 0)
        {
            _grid.EmptySubtitle = payload.EmptySubtitle;
        }
    }

    /// <summary>Sample = files modified in the last N days, queried through the engine so filters and
    /// limits are reused.</summary>
    private List<SearchHit> SampleRecentFiles(int days, int limit, CancellationToken token)
    {
        try
        {
            var query = QueryParser.Parse($"date:>{days}d type:file");
            var result = _service.Search.Run(query, limit, token);
            return result.Hits;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<SearchHit>();
        }
    }

    /// <summary>Only the first line goes in the subtitle; full reasons stay in the status line and tooltip.</summary>
    private static string FirstLine(string text)
    {
        int cut = text.IndexOfAny(new[] { '\r', '\n' });
        string first = cut >= 0 ? text[..cut] : text;
        return first.Length <= 110 ? first : first[..110] + "…";
    }

    private static string Shorten(string path, int max = 70)
    {
        if (path.Length <= max)
        {
            return path;
        }

        string name = Path.GetFileName(path);
        string directory = Path.GetDirectoryName(path) ?? string.Empty;

        if (directory.Length + name.Length + 4 <= max)
        {
            return directory + @"\…\" + name;
        }

        return "…" + path[^Math.Max(10, max - 1)..];
    }


    private void Apply(Payload payload)
    {
        // Heat content replaces the grid; export still uses the grid rows.
        bool heatView = _active == InsightTab.Heatmap;
        EnsureActiveContent(heatView);
        if (heatView)
        {
            ApplyHeatmap(payload);
        }

        _rows.Clear();
        _rows.AddRange(payload.Rows);

        SetHeaders(_active);
        Ui.SetRowCount(_grid, _rows.Count);
        _grid.Invalidate();
        ApplyEmptyState(payload);

        _status.Text = payload.Status;
        UpdateStatusHeight();
        SetHint(string.Empty);
        if (heatView && _heatNeedsScroll)
        {
            SetHint(L10n.T("窗口偏矮：热力内容可滚动查看完整图表（滚轮/右侧滚动条）。", "Scroll to view the full heatmap."));
        }

        if (payload.CatchUpHits > 0)
        {
            _shell.ShowToast(L10n.T("目录监控补报", "Watchlist update"),
                (L10n.IsEnglish ? $"{payload.CatchUpHits:N0} offline events, grouped into one notification." : $"离线期间有 {payload.CatchUpHits:N0} 条命中；只做汇总通知，不逐条弹出。"),
                null, null, ToastWindow.ToastAccent.Primary, AppIcon.Target);
        }

        if (_active == InsightTab.Digest)
        {
            _digestMarkdown = payload.DigestMarkdown;
            _digestWeekLabel = payload.DigestWeekLabel;
        }
    }

    /// <summary>Loading band: same SearchProgressBand as other pages, floating over the card's content;
    /// created lazily.</summary>
    private SearchProgressBand Band
    {
        get
        {
            if (_band is null)
            {
                _band = new SearchProgressBand { OverlayTarget = _grid };
                _band.StopRequested += CancelAnalysis;
                _grid.ColumnHeadersHeightChanged += (_, _) => _band.Align();
                _grid.SizeChanged += (_, _) => _band.Align();
            }

            if (!ReferenceEquals(_band.Parent, _card))
            {
                _card.Controls.Add(_band);
                _band.BringToFront();
            }

            return _band;
        }
    }

    private void CancelAnalysis()
    {
        if (!_busy) return;
        ++_generation;
        _cts?.Cancel();
        _cts = null;
        _awaitingInitialIndex = false;
        _drillCts?.Cancel();
        _status.Text = L10n.T("分析已取消", "Analysis stopped");
        if (_rows.Count == 0)
        {
            _grid.EmptyTitle = _status.Text;
            _grid.EmptySubtitle = string.Empty;
            _grid.Invalidate();
        }
        SetBusy(false, null);
    }

    private void SetBusy(bool busy, string? message) => SetBusy(busy, message, keepContent: false);

    /// <param name="keepContent">True for a silent refresh: status line only, no clearing or band.</param>
    private void SetBusy(bool busy, string? message, bool keepContent)
    {
        _busy = busy;
        _grid.Enabled = !busy;
        _chartHost.Enabled = !busy;

        _diffRun.Enabled = !busy;
        _diffCancel.Enabled = busy && _active == InsightTab.Diff;
        _watchAdd.Enabled = !busy;
        _watchRemove.Enabled = !busy;
        _digestGenerate.Enabled = !busy;
        _digestCancel.Enabled = busy && _active == InsightTab.Digest;
        _heatDirs.Enabled = !busy && _heatmapData is { TopDirs.Count: > 0 };
        _heatAnomalyDetail.Enabled = !busy && _alerts.Count > 0;

        if (busy && message is not null)
        {
            _status.Text = message;
            if (keepContent)
            {
                // Silent refresh keeps the last result; showing the band would push the content down.
                return;
            }

            _rows.Clear();
            Ui.SetRowCount(_grid, 0);
            _grid.EmptyTitle = _grid.EmptySubtitle = string.Empty;
            SetHeaders(_active);
            EnsureActiveContent(heatView: false);
            Band.Begin(_bandOwner, message);
            Band.Align();
            _grid.Invalidate();
            return;
        }

        if (!busy)
        {
            // Use _band, not Band: creating the control during teardown would resurrect it.
            _band?.End(_bandOwner);
            // Content controls are restored on success, failure and empty results alike.
            EnsureActiveContent(_active == InsightTab.Heatmap);
        }
    }

    /// <summary>Exports the index health report: aggregates in the background, then prompts for a save
    /// path; a second click cancels the previous run.</summary>
    private void ExportHealthReport(FluentButton trigger)
    {
        if (_healthBusy)
        {
            _healthCts?.Cancel();
            HealthHint(L10n.T("健康报告生成已取消。", "Health report canceled."));
            return;
        }

        if (_service.Engine.VolumeCount == 0)
        {
            HealthHint(L10n.T("索引为空：先重建索引，才能生成健康报告。", "The index is empty. Rebuild it before generating a report."));
            return;
        }

        _healthBusy = true;
        _healthCts?.Dispose();
        _healthCts = new CancellationTokenSource();
        var token = _healthCts.Token;
        trigger.Text = L10n.T("取消生成", "Stop");
        HealthHint(L10n.T("正在后台聚合体检 / 覆盖 / 增长 / 异常 / 内存构成 / 周报（只读，约 2~4 秒）…", "Checking index health, coverage, growth, anomalies and memory use…"));
        var engine = _service.Engine;
        var config = _config;
        var ignored = _config.IgnorePaths;

        _ = Task.Run(() =>
        {
            string? markdown = null;
            string? error = null;
            try
            {
                markdown = HealthReportExporter.Build(engine, config, ignored, token);
            }
            catch (OperationCanceledException)
            {
                error = "cancelled";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                _healthBusy = false;
                if (!trigger.IsDisposed)
                {
                    trigger.Text = L10n.T("健康报告…", "Health report…");
                }

                if (error is not null)
                {
                    HealthHint(error == "cancelled" ? L10n.T("健康报告生成已取消。", "Health report canceled.") : L10n.T("健康报告生成失败：", "Health report failed: ") + error);
                    return;
                }

                if (markdown is null)
                {
                    HealthHint(L10n.T("健康报告没有内容（索引可能刚被清空）。", "The report is empty. The index may have been cleared."));
                    return;
                }

                SaveHealthReport(markdown);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void SaveHealthReport(string markdown)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("Markdown 文件|*.md|所有文件|*.*", "Markdown files|*.md|All files|*.*"),
            FileName = (L10n.IsEnglish ? $"diskatlas-index-health-{DateTime.Now:yyyyMMdd-HHmmss}.md" : $"diskatlas-索引健康报告-{DateTime.Now:yyyyMMdd-HHmmss}.md"),
            InitialDirectory = DiskAtlas.Infra.Paths.DataDir,
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            HealthHint(L10n.T("报告已生成但未保存（保存框已取消）。", "Report generated but not saved."));
            return;
        }

        try
        {
            System.IO.File.WriteAllText(dialog.FileName, markdown, System.Text.Encoding.UTF8);
            HealthHint((L10n.IsEnglish ? $"Health report exported to {dialog.FileName}" : $"健康报告已导出：{dialog.FileName}"));
            _shell.ShowToast(L10n.T("健康报告已导出", "Health report exported"), dialog.FileName, L10n.T("打开位置", "Show in folder"),
                () => FileOps.OpenLocation(dialog.FileName),
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            HealthHint(L10n.T("导出失败：", "Export failed: ") + ex.Message);
        }
    }

    /// <summary>Writes the health report hint into the same line the analysis payload uses.</summary>
    private void HealthHint(string text)
    {
        SetHint(text);
    }

    /// <summary>Hint row is shared; an empty string collapses it in the flow layout.</summary>
    private void SetHint(string text)
    {
        if (_hint.Text != text)
        {
            _hint.Text = text;
        }

        bool visible = text.Length > 0;
        if (_hint.Visible != visible)
        {
            _hint.Visible = visible;
            _hint.Parent?.PerformLayout();
        }

        _hint.Invalidate();
    }

    private void ExportCurrent()
    {
        // The digest exports the engine's Markdown as-is.
        if (_active == InsightTab.Digest)
        {
            ExportDigestMarkdown();
            return;
        }

        if (_rows.Count == 0)
        {
            _status.Text = L10n.T("当前视图没有数据可导出。", "Nothing to export in this view.");
            return;
        }

        try
        {
            // Use a save dialog like the other pages; default folder is the data directory.
            Directory.CreateDirectory(Paths.DataDir);
            using var dialog = new SaveFileDialog
            {
                Filter = L10n.T("CSV 文件|*.csv|所有文件|*.*", "CSV files|*.csv|All files|*.*"),
                FileName = $"insight-{_active.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                InitialDirectory = Paths.DataDir,
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            var builder = new System.Text.StringBuilder();
            builder.AppendLine(string.Join(",", _grid.Columns.Cast<DataGridViewColumn>()
                .Where(c => c.Visible).Select(c => Csv(c.HeaderText))));

            foreach (var row in _rows)
            {
                builder.AppendLine(string.Join(",", Csv(row.A), Csv(row.B), Csv(row.C), Csv(row.D)));
            }

            File.WriteAllText(dialog.FileName, builder.ToString(), System.Text.Encoding.UTF8);
            _status.Text = L10n.T("已导出：", "Exported: ") + dialog.FileName;
        }
        catch (Exception ex)
        {
            _status.Text = L10n.T("导出失败：", "Export failed: ") + ex.Message;
        }
    }

    /// <summary>Saves the digest Markdown verbatim; the file wins if it differs from the UI.</summary>
    private void ExportDigestMarkdown()
    {
        if (_digestMarkdown.Length == 0)
        {
            _status.Text = L10n.T("周报内容为空：请先点「立即生成」产出一期。", "Choose Generate to create a weekly report first.");
            return;
        }

        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            using var dialog = new SaveFileDialog
            {
                Filter = L10n.T("Markdown 文件|*.md|所有文件|*.*", "Markdown files|*.md|All files|*.*"),
                FileName = $"weekly-{(_digestWeekLabel.Length > 0 ? _digestWeekLabel : DateTime.Now.ToString("yyyy-MM-dd"))}.md",
                InitialDirectory = Paths.DataDir,
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            File.WriteAllText(dialog.FileName, _digestMarkdown, System.Text.Encoding.UTF8);
            _status.Text = L10n.T("已导出周报 Markdown：", "Weekly report exported to: ") + dialog.FileName;
        }
        catch (Exception ex)
        {
            _status.Text = L10n.T("导出失败：", "Export failed: ") + ex.Message;
        }
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }


    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        _header.FitToTheme();
        // These HWNDs cache explicit colors, so invalidation alone cannot follow a palette switch
        // (including while the chart is detached).
        _cardHost.BackColor = theme.Background;
        _card.BackColor = theme.Surface;
        _statusBar.BackColor = theme.Background;
        _status.BackColor = theme.Background;
        _status.Font = theme.FontCaption;
        _hint.BackColor = theme.Background;
        if (_band != null)
        {
            _band.BackColor = theme.Surface;
            _band.Invalidate();
        }

        _tabs.BackColor = theme.Background;
        _actions.BackColor = theme.Background;
        _hint.ForeColor = theme.TextSecondary;
        _status.ForeColor = theme.TextMuted;

        foreach (Control control in _tabs.Controls)
        {
            if (control is FluentButton button)
            {
                button.BackColor = theme.Background;
            }
        }

        ApplyTabMetrics();
        _diffMode.BackColor = theme.Surface;
        _diffMode.ForeColor = theme.TextPrimary;
        _diffA.ApplyTheme();
        _diffB.ApplyTheme();
        _diffAsOf.ApplyTheme();

        _chartHost.BackColor = theme.Surface;
        _chartScroll.BackColor = theme.Surface;
        _anomalyBar.ApplyTheme(theme);
        _heatmap.Invalidate();
        if (_active == InsightTab.Heatmap)
        {
            UpdateHeatContentSize();
        }

        Ui.StyleGrid(_grid, theme);
        NightPageCards.RefreshOn(this);
    }

    private ContextMenuStrip RowMenu => _rowMenu ??= ThemedMenus.Apply(new ContextMenuStrip());

    /// <summary>Row menu per view; never offers delete since Insights is read-only. The same
    /// ContextMenuStrip is rebuilt per open and returned for the grid to show.</summary>
    private ContextMenuStrip? BuildRowMenu(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rows.Count)
        {
            return null;
        }

        var menu = RowMenu;
        menu.Items.Clear();

        string first = _rows[rowIndex].A;

        switch (_active)
        {
            // Directory rows get open / search in this folder / copy path; non-root rows only get copy.
            case InsightTab.Coverage:
            case InsightTab.Growth:
                if (Path.IsPathRooted(first))
                {
                    menu.Items.Add(Item(L10n.T("打开这个目录", "Open folder"), () =>
                    {
                        var result = FileOps.Open(first);
                        _status.Text = result.Success ? L10n.T("已打开：", "Opened: ") + first : result.Message;
                    }));
                    menu.Items.Add(Item(L10n.T("只看这个目录里的文件", "Show only files in this folder"), () =>
                    {
                        // Use a path: filter instead of the folder name as a keyword, which matched unrelated paths.
                        _openQuery?.Invoke("path:\"" + first + "\" *");
                    }));
                    menu.Items.Add(new ToolStripSeparator());
                }
                menu.Items.Add(Item(L10n.T("复制路径", "Copy path"), () => CopyText(first)));
                break;

            case InsightTab.Versions:
                menu.Items.Add(Item(L10n.T("回到检索页看这组文件", "Find files in this group"), () => _openQuery?.Invoke(first)));
                menu.Items.Add(Item(L10n.T("复制名称主干", "Copy base name"), () => CopyText(first)));
                break;

            case InsightTab.Clans:
                menu.Items.Add(Item(L10n.T("回到检索页看同名文件", "Find files with this name"), () => _openQuery?.Invoke(first)));
                menu.Items.Add(Item(L10n.T("复制文件名", "Copy file name"), () => CopyText(first)));
                break;

            case InsightTab.History:
                menu.Items.Add(Item(L10n.T("复制文件名", "Copy file name"), () => CopyText(_rows[rowIndex].C)));
                break;

            case InsightTab.Workspaces:
                menu.Items.Add(Item(L10n.T("恢复这次查找", "Restore search"), () =>
                {
                    if (_openQuery is not null)
                    {
                        _openQuery(_rows[rowIndex].B);
                        _status.Text = L10n.T("已恢复查找：", "Search restored: ") + first;
                    }
                }));
                menu.Items.Add(Item(L10n.T("删除这条记录", "Delete entry"), () =>
                {
                    WorkspaceStore.Delete(first);
                    Reload();
                }));
                break;

            case InsightTab.Watches:
                menu.Items.Add(Item(L10n.T("打开这个目录", "Open folder"), () =>
                {
                    var result = FileOps.Open(first);
                    _status.Text = result.Success ? L10n.T("已打开：", "Opened: ") + first : result.Message;
                }));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item(L10n.T("只报新建", "Creations only"), () => SetWatchKinds(first, WatchKinds.Created)));
                menu.Items.Add(Item(L10n.T("只报删除", "Deletions only"), () => SetWatchKinds(first, WatchKinds.Deleted)));
                menu.Items.Add(Item(L10n.T("报改名与修改", "Renames and edits"), () => SetWatchKinds(first, WatchKinds.Renamed | WatchKinds.Modified)));
                menu.Items.Add(Item(L10n.T("恢复全部事件", "All events"), () => SetWatchKinds(first, WatchKinds.All)));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item(L10n.T("移除监控", "Remove watch"), () => RemoveWatchByPath(first)));
                break;

            case InsightTab.Digest:
                menu.Items.Add(Item(L10n.T("导出 Markdown 原文…", "Export Markdown…"), ExportDigestMarkdown));
                menu.Items.Add(Item(L10n.T("打开周报数据目录", "Open report folder"), () =>
                {
                    try
                    {
                        Directory.CreateDirectory(WeeklyDigest.Directory);
                        var result = FileOps.Open(WeeklyDigest.Directory);
                        _status.Text = result.Success ? L10n.T("已打开：", "Opened: ") + WeeklyDigest.Directory : result.Message;
                    }
                    catch (Exception ex)
                    {
                        _status.Text = L10n.T("打开失败：", "Could not open: ") + ex.Message;
                    }
                }));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item(L10n.T("复制这一行", "Copy row"), () =>
                    CopyText($"{first}\t{_rows[rowIndex].B}\t{_rows[rowIndex].C}")));
                break;

            case InsightTab.Diff:
            {
                string relative = first;
                bool section = relative.StartsWith("──", StringComparison.Ordinal);
                if (section)
                {
                    menu.Items.Add(Item(L10n.T("复制这一段标题", "Copy heading"), () => CopyText(relative)));
                    break;
                }

                string sideA = Path.Combine(_diffAPath, relative);
                menu.Items.Add(Item(L10n.T("复制相对路径", "Copy relative path"), () => CopyText(relative)));
                menu.Items.Add(Item(L10n.T("复制 A 侧完整路径", "Copy full path in A"), () => CopyText(sideA)));
                if (_diffModeIndex == 0 && _diffBPath.Length > 0)
                {
                    string sideB = Path.Combine(_diffBPath, relative);
                    menu.Items.Add(Item(L10n.T("复制 B 侧完整路径", "Copy full path in B"), () => CopyText(sideB)));
                }

                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item(L10n.T("在资源管理器中打开 A 侧", "Show A in Explorer"), () =>
                {
                    var result = FileOps.OpenLocation(sideA);
                    _status.Text = result.Success
                        ? (result.Message.Length > 0 ? result.Message : L10n.T("已打开：", "Opened: ") + sideA)
                        : result.Message;
                }));
                break;
            }

            default:
                menu.Items.Add(Item(L10n.T("复制路径", "Copy path"), () => CopyText(first)));
                break;
        }

        return menu.Items.Count == 0 ? null : menu;
    }

    private static ToolStripMenuItem Item(string text, Action action)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    private void CopyText(string value)
    {
        try
        {
            Clipboard.SetText(value);
            _status.Text = L10n.T("已复制：", "Copied: ") + value;
        }
        catch
        {
            _status.Text = L10n.T("复制失败（剪贴板被其他程序占用）", "Clipboard busy. Copy failed.");
        }
    }

    private void SetWatchKinds(string path, WatchKinds kinds)
    {
        if (!WatchService.Current.SetKinds(path, kinds))
        {
            _status.Text = L10n.T("该监控目录已不存在：本页数据可能过期，点「重新分析」刷新。", "This watched folder no longer exists. Choose Refresh to update the list.");
            return;
        }

        _shell.ShowToast(L10n.T("已更新监控事件类型", "Watch updated"),
            $"{path}：{DescribeWatchKinds(kinds)}",
            null, null, ToastWindow.ToastAccent.Primary, AppIcon.Target);
        Reload();
    }

    private void RemoveWatchByPath(string path)
    {
        if (Ui.Confirm(this, L10n.T("移除监控", "Remove watch"), (L10n.IsEnglish ? $"Stop watching this folder?\n\n{path}\n\nPast event counts will be kept." : $"不再监控这个目录？\n\n{path}\n\n已累计的命中次数会保留。")) != DialogResult.Yes)
        {
            return;
        }

        bool removed = WatchService.Current.Remove(path);
        _shell.ShowToast(removed ? L10n.T("已移除监控", "Watch removed") : L10n.T("移除失败", "Could not remove watch"),
            removed ? path : L10n.T("该目录已不在监控列表里（可能已被其他窗口移除）。", "This folder is no longer on the watchlist."),
            null, null,
            removed ? ToastWindow.ToastAccent.Success : ToastWindow.ToastAccent.Warning,
            removed ? AppIcon.Check : AppIcon.Warning);
        Reload();
    }

    /// <summary>Summary height measured at the current width; one line keeps the 30*S design value and
    /// wrapped text grows without a cap.</summary>
    private void UpdateStatusHeight()
    {
        if (_statusBar.IsDisposed || _status.IsDisposed)
        {
            return;
        }

        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int min = (int)Math.Round(30 * scale);
        int width = Math.Max(0, _statusBar.ClientSize.Width - _statusBar.Padding.Horizontal);
        if (width < 80)
        {
            return; // layout not ready (constructor); measure on Resize/HandleCreated/Apply
        }

        int wrapped = TextMetrics.WrappedHeight(_status.Text ?? string.Empty, _status.Font, width);
        int singleLineMax = (int)Math.Round(24 * scale);
        int target = wrapped <= singleLineMax
            ? min
            : Math.Max(min, wrapped + (int)Math.Round(2 * scale));

        if (_statusBar.Height != target)
        {
            _statusBar.Height = target;
            PerformLayout();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateStatusHeight();
    }

    /// <summary>Loads on the first switch: at construction the engine may still have no data (0 rows).</summary>
    internal void EnsureLoaded()
    {
        if (_busy || !IsHandleCreated)
        {
            return;
        }

        if (_awaitingInitialIndex || _rows.Count == 0 || _active == InsightTab.Heatmap && _heatmapData is null ||
            _active == InsightTab.Watches || !_viewCache.TryGetValue(_active, out var cached) ||
            !IsCacheFresh(_active, cached))
        {
            Reload();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _healthCts?.Cancel();
            _drillCts?.Cancel();
            _rowMenu?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>N6 alert bar above the heat view: severity color, up to three hour buckets, and a calm
/// message when clear.</summary>
internal sealed class AnomalyAlertBar : Control
{
    private List<AnomalyAlert> _alerts = new();
    private bool _hover;

    public AnomalyAlertBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = false; Invalidate(); };
    }

    public event Action? Clicked;

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left)
        {
            Clicked?.Invoke();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RecalcHeight();
    }

    public void ApplyTheme(Theme theme)
    {
        BackColor = theme.Surface;
        RecalcHeight();
        Invalidate();
    }

    public void SetAlerts(List<AnomalyAlert>? alerts)
    {
        _alerts = alerts ?? new List<AnomalyAlert>();
        RecalcHeight();
        Invalidate();
    }

    private void RecalcHeight()
    {
        var theme = Theme.Current;
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int pad = Math.Max(6, (int)Math.Round(8 * s));
        int titleH = Ui.MeasureHeight(theme.FontCaption);
        int rows = _alerts.Count == 0 ? 0 : Math.Min(3, _alerts.Count);
        int rowH = Ui.MeasureHeight(theme.FontMicro);
        int height = pad * 2 + titleH + rows * rowH + (rows > 0 ? (int)Math.Round(3 * s) : 0);
        if (Height != height)
        {
            Height = height;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int pad = Math.Max(6, (int)Math.Round(8 * s));
        int radius = Math.Max(6, (int)Math.Round(8 * s));

        g.Clear(BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        bool hasAlerts = _alerts.Count > 0;
        Color accent = hasAlerts ? SeverityColor(_alerts[0].Severity, theme) : theme.Success;
        Color surface = hasAlerts
            ? Theme.Blend(theme.Surface, accent, theme.IsDark ? 0.14 : 0.08)
            : theme.Surface;

        var card = new Rectangle(pad, 2, Math.Max(10, Width - pad * 2), Math.Max(10, Height - 4));
        using (var brush = new SolidBrush(_hover ? Theme.Blend(surface, accent, 0.06) : surface))
        {
            Theme.FillRoundedRectangle(g, brush, card, radius);
        }

        using (var pen = new Pen(Theme.Alpha(accent, _hover ? 190 : 120), 1f))
        {
            Theme.DrawRoundedRectangle(g, pen, card, radius);
        }

        if (hasAlerts)
        {
            using var bar = new SolidBrush(accent);
            Theme.FillRoundedRectangle(g, bar, new Rectangle(card.X + 1, card.Y + 5, Math.Max(2, (int)Math.Round(3 * s)), card.Height - 10), 2);
        }

        int textLeft = card.X + pad + (hasAlerts ? (int)Math.Round(8 * s) : 0);
        int titleH = Ui.MeasureHeight(theme.FontCaption);
        int rowH = Ui.MeasureHeight(theme.FontMicro);

        string title = hasAlerts
            ? (L10n.IsEnglish ? $"{_alerts.Count:N0} hours with possible bulk changes · Peak: {_alerts[0].AffectedFiles:N0} files/hour" : $"批量改写监测：发现 {_alerts.Count:N0} 个疑似批量改写时段（最高 {_alerts[0].AffectedFiles:N0} 个文件/小时）")
            : L10n.T("批量改写监测：最近 7 天没有发现异常批量改写", "No unusual bulk changes in the last 7 days");
        TextRenderer.DrawText(g, title, theme.FontCaption,
            new Rectangle(textLeft, card.Y + pad - 2, card.Width - (textLeft - card.X) - pad, titleH),
            hasAlerts ? accent : theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int y = card.Y + pad + titleH;
        for (int i = 0; i < Math.Min(3, _alerts.Count); i++)
        {
            var alert = _alerts[i];
            string line = (L10n.IsEnglish ? $"[{InsightLabels.Severity(alert.Severity)}] {alert.HourBucket:MM-dd HH:mm} · {alert.AffectedFiles:N0} files · mostly {DiskAtlas.Core.Stats.FileClassifier.DisplayLabel(alert.TopCategory)}" : $"[{alert.Severity}] {alert.HourBucket:MM-dd HH:mm} 这一小时 · {alert.AffectedFiles:N0} 个文件 · 以{alert.TopCategory}为主") +
                          (alert.TopDirectory.Length > 0 ? " · " + alert.TopDirectory : string.Empty);
            TextRenderer.DrawText(g, line, theme.FontMicro,
                new Rectangle(textLeft, y + i * rowH, card.Width - (textLeft - card.X) - pad, rowH),
                theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        string action = hasAlerts ? L10n.T("点击查看详情与样本 →", "Details and samples →") : L10n.T("查看判定口径 →", "How it works →");
        int actionW = Ui.MeasureWidth(action, theme.FontMicro) + 4;
        if (card.Width > actionW + 140)
        {
            TextRenderer.DrawText(g, action, theme.FontMicro,
                new Rectangle(card.Right - actionW - pad, card.Y + pad - 2, actionW, titleH),
                theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
        }
    }

    private static Color SeverityColor(string severity, Theme theme) => severity switch
    {
        "高" => theme.Danger,
        "中" => theme.Warning,
        _ => theme.Warning,
    };
}
