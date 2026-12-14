using DiskAtlas.Core.Stats;
using DiskAtlas.Core;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

public sealed class StatsPage : UserControl
{
    private readonly AppShell _shell;
    private readonly IndexService _service;

    private readonly ThemedComboBox _dimension = new(){AccessibleName=L10n.T("统计维度", "Group by")};
    private readonly ThemedCheckBox _includeFolders = new();
    private readonly BufferedGrid _grid = new();
    private readonly FluentButton _export = new();
    private readonly FluentButton _refresh = new();
    private readonly FluentButton _cancel = new();
    private readonly FluentButton _dirSizes = new();
    private readonly ThemedComboBox _chartType = new(){AccessibleName=L10n.T("图表类型", "Chart type")};
    private readonly PageStatusLabel _summary = new();
    internal PageStatusLabel PageSummary => _summary;
    private Ui.FollowToolTip? _summaryTip;
    private readonly Label _chartTitle = new();

    private readonly MetricCard _cardTotalFiles = new();
    private readonly MetricCard _cardTotalSize = new();
    private readonly MetricCard _cardTodayCount = new();
    private readonly MetricCard _cardCleanableSize = new();
    private readonly PageHeader _header = new();
    private readonly CardPanel _chartCard = new();
    private readonly CardPanel _detailCard = new();

    private readonly PieChartControl _pie = new();
    private readonly BarChartControl _bar = new();
    private readonly TreeMapControl _tree = new();
    private ChartControl _chart;

    private SplitContainer? _split;
    private TableLayoutPanel? _cardsTable;
    private bool _arrangingMetrics;
    private bool _metricLayoutPending;
    private Panel? _chartPanel;

    private StatsReport? _report;
    private readonly record struct Selection(StatsDimension Dimension, bool Folders, bool DirectorySizes = false);
    private readonly Dictionary<Selection, StatsReport> _cache = new();
    private Selection _selection = new(StatsDimension.Kind, false);
    private string? _cacheStamp;
    private CancellationTokenSource? _computeCts;
    private bool _computing;
    private bool _cancelled;
    private Selection? _displayed;
    private readonly System.Windows.Forms.Timer _settle = new() { Interval = 600 };

    public StatsPage(AppShell shell)
    {
        _shell = shell;
        _service = shell.Service;
        _chart = _pie;
        BuildLayout();
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            RefreshIfStale();
        };
        Load += (_, _) => RefreshIfStale();
        VisibleChanged += (_, _) => RefreshIfStale();
        HandleDestroyed += (_, _) => StopCalculation();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopCalculation();
            _settle.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        SuspendLayout();
        BackColor = _shell.Theme.Background;

        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("分类统计", "Statistics");
        _header.Subtitle = L10n.T("按类型、扩展名、目录、磁盘、大小与时间六个维度切分整盘索引", "Explore the index by type, extension, folder, drive, size or date.");
        _header.Padding = new Padding(18, 12, 18, 6);

        // Height must include this container's vertical padding, or the cards lose their spacing.
        var cardsTable = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = MetricCardHeight + 12,
            ColumnCount = 4,
            RowCount = 1,
            Padding = new Padding(16, 4, 16, 8),
            BackColor = _shell.Theme.Background,
        };
        // ColumnCount/RowCount preset default styles; clear them or AutoSize collapses the cards.
        cardsTable.ColumnStyles.Clear();
        for (int i = 0; i < 4; i++)
        {
            cardsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
        }
        cardsTable.RowStyles.Clear();

        cardsTable.RowStyles.Add(new RowStyle(SizeType.Absolute, MetricCardHeight));

        cardsTable.Controls.Add(CreateMetricCard(L10n.T("总对象数", "Items"), _cardTotalFiles, AppIcon.Folder, L10n.T("个文件与文件夹", "Files and folders")), 0, 0);
        cardsTable.Controls.Add(CreateMetricCard(L10n.T("已索引空间", "Indexed size"), _cardTotalSize, AppIcon.Disk, L10n.T("索引内对象合计", "Sum of known sizes")), 1, 0);
        cardsTable.Controls.Add(CreateMetricCard(L10n.T("今日变动", "Changed today"), _cardTodayCount, AppIcon.Bolt, L10n.T("今日零点以来修改的文件", "Modified since midnight")), 2, 0);
        cardsTable.Controls.Add(CreateMetricCard(L10n.T("可清理预估", "Cleanup estimate"), _cardCleanableSize, AppIcon.Broom, L10n.T("扫描用途后估算", "After a cleanup scan")), 3, 0);

        _cardCleanableSize.Cursor = Cursors.Hand;
        _cardCleanableSize.Click += (_, _) => _shell.Main?.ShowPage("cleanup");

        // Wrapping flow layout; a fixed row clipped the right-hand buttons in narrow windows.
        var controlBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(16, 8, 16, 8),
            WrapContents = true,
            BackColor = _shell.Theme.Background,
        };

        var label = new Label
        {
            Text = L10n.T("统计维度：", "Group by:"),
            AutoSize = true,
            Font = _shell.Theme.FontCaption,
            ForeColor = _shell.Theme.TextSecondary,
            // Label transparency resolves to an outer container here, so match the row color explicitly.
            BackColor = _shell.Theme.Background,
            Margin = new Padding(0, 7, 4, 4),
        };

        _dimension.Margin = new Padding(0, 2, 12, 4);
        _dimension.Height = 30;
        _dimension.Items.AddRange(new object[]
        {
            L10n.T("文件类型", "File type"), L10n.T("扩展名", "Extension"), L10n.T("所在文件夹", "Folder"), L10n.T("磁盘分区", "Drive"), L10n.T("大小区间", "Size range"), L10n.T("时间维度", "Date range"),
        });
        _dimension.FitToContent();
        _dimension.SelectedIndex = 0;
        _dimension.SelectedIndexChanged += (_, _) => Compute();

        _includeFolders.Text = L10n.T("包含文件夹", "Include folders");
        _includeFolders.Height = 26;
        _includeFolders.Margin = new Padding(0, 5, 12, 4);
        _includeFolders.Font = _shell.Theme.FontCaption;
        _includeFolders.CheckedChanged += (_, _) => Compute();

        _refresh.Text = L10n.T("重新统计", "Refresh");
        _refresh.Height = 30;
        _refresh.Margin = new Padding(0, 2, 8, 4);
        _refresh.CommandRole = NightCommandRole.Primary;
        _dimension.AccessibleName = L10n.T("统计维度", "Group by");
        _chartType.AccessibleName = L10n.T("图表形态", "Chart type");
        _dimension.Cursor = _chartType.Cursor = Cursors.Hand;
        _refresh.Click += (_, _) => Compute(force: true);

        _cancel.Text = L10n.T("取消统计", "Stop");
        _cancel.Height = 30;
        _cancel.Margin = new Padding(0, 2, 8, 4);
        _cancel.CommandRole = NightCommandRole.Utility;
        _cancel.Enabled = false;
        _cancel.Click += (_, _) =>
        {
            if (!_computing)
            {
                return;
            }

            _cancelled = true;
            StopCalculation();
            Ui.SetSummary(_summary, L10n.T("统计已取消", "Analysis stopped"), L10n.T("统计已取消（后台计算会在下一个检查点停止）", "Analysis stopped. Background work will end at the next checkpoint."));
        };

        _dirSizes.Text = L10n.T("最大文件夹", "Largest folders");
        _dirSizes.Height = 30;
        _dirSizes.Margin = new Padding(0, 2, 8, 4);
        _dirSizes.CommandRole = NightCommandRole.Utility;
        _dirSizes.Click += (_, _) => ShowDirectorySizes();

        _export.Text = L10n.T("导出 CSV", "Export CSV");
        _export.Height = 30;
        _export.Margin = new Padding(0, 2, 12, 4);
        _export.CommandRole = NightCommandRole.Utility;
        _export.Click += OnExportCsv;

        _chartType.Height = 30;
        _chartType.Margin = new Padding(0, 2, 0, 4);
        _chartType.Items.AddRange(new object[] { L10n.T("环形图", "Donut"), L10n.T("柱状图", "Bars"), L10n.T("树图", "Treemap") });
        _chartType.FitToContent();
        _chartType.SelectedIndex = 0;
        _chartType.SelectedIndexChanged += (_, _) => SwitchChart(_chartType.SelectedIndex);

        var chartLabel = new Label
        {
            Text = L10n.T("图表形态：", "Chart:"),
            AutoSize = true,
            Font = _shell.Theme.FontCaption,
            ForeColor = _shell.Theme.TextSecondary,
            Margin = new Padding(4, 7, 0, 4),
        };

        controlBar.Controls.Add(label);
        controlBar.Controls.Add(_dimension);
        controlBar.Controls.Add(_includeFolders);
        controlBar.Controls.Add(_refresh);
        controlBar.Controls.Add(_cancel);
        controlBar.Controls.Add(_dirSizes);
        controlBar.Controls.Add(_export);
        controlBar.Controls.Add(chartLabel);
        controlBar.Controls.Add(_chartType);

        _summary.Parent = this;
        _summary.Dock = DockStyle.Bottom;
        _summary.Padding = new Padding(18, 5, 18, 5);
        _summary.Height = Ui.LineHeight(_shell.Theme.FontCaption, 12);
        _summary.Font = _shell.Theme.FontCaption;
        _summary.ForeColor = _shell.Theme.TextSecondary;
        _summary.AutoEllipsis = true;
        _summaryTip = Ui.UseFollowTip(_summary, () => _summary.Tag as string);

        var split = new SplitContainer
        {
            Parent = this,
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 8,
            BackColor = _shell.Theme.Background,
            // Fits the title bar plus the legend rows; 268 is the measured minimum.
            Panel1MinSize = 268,
            Panel2MinSize = 100,
        };
        _split = split;
        _cardsTable = cardsTable;
        _chartPanel = split.Panel1;

        var chartHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 0, 16, 8),
            BackColor = _shell.Theme.Background,
        };
        _chartCard.Dock = DockStyle.Fill;
        _chartCard.Padding = new Padding(1);
        _chartCard.BackColor = _shell.Theme.Surface;
        // Second floor for the chart card; BalanceChartArea is the primary constraint.
        _chartCard.MinimumSize = new Size(200, 64);
        chartHost.Controls.Add(_chartCard);
        split.Panel1.Controls.Add(chartHost);

        _chartTitle.Parent = _chartCard;
        _chartTitle.Dock = DockStyle.Top;
        _chartTitle.Padding = new Padding(16, 10, 16, 4);
        _chartTitle.Height = Ui.LineHeight(_shell.Theme.FontBodyMedium, 18);
        _chartTitle.Font = _shell.Theme.FontBodyMedium;
        _chartTitle.ForeColor = _shell.Theme.TextPrimary;
        _chartTitle.Text = L10n.T("分布环形图（悬停查看明细，点击可连接筛选）", "Donut chart · Hover for details, click to filter");

        AttachChart(_chartCard, _pie);
        AttachChart(_chartCard, _bar);
        AttachChart(_chartCard, _tree);

        // Dock order is the reverse of the Controls index: the title must be added last,
        // otherwise the Dock=Fill charts cover it.
        _chartTitle.SendToBack();

        var detailHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 0, 16, 8),
            BackColor = _shell.Theme.Background,
        };
        _detailCard.Dock = DockStyle.Fill;
        _detailCard.Padding = new Padding(1);
        _detailCard.BackColor = _shell.Theme.Surface;
        detailHost.Controls.Add(_detailCard);
        split.Panel2.Controls.Add(detailHost);

        _grid.Parent = _detailCard;
        _grid.Dock = DockStyle.Fill;
        _grid.BorderStyle = BorderStyle.None;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;
        _grid.RowTemplate.Height = 32;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.CellDoubleClick += (_, _) => DrillDown();
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "key", HeaderText = L10n.T("分组名称", "Group"), FillWeight = 260 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "count", HeaderText = L10n.T("对象数量", "Items"), FillWeight = 150 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = L10n.T("占用空间", "Size"), FillWeight = 160 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "unknown", HeaderText = L10n.T("大小未知项", "Unknown size"), FillWeight = 140 });
        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.VirtualMode = true;
        Ui.StyleGrid(_grid, _shell.Theme);

        Controls.Add(split);
        Controls.Add(controlBar);
        Controls.Add(cardsTable);
        Controls.Add(_header);
        Controls.Add(_summary);
        NightPageCards.Install(this,_header,cardsTable,controlBar).Body(chartHost,0,10).Body(detailHost);

        // The split ratio is applied on Resize; sizes are not final during construction.
        Resize += (_, _) => BalanceChartArea();
        // Toolbar wrap and card height changes resize the split without a page resize.
        split.SizeChanged += (_, _) => BalanceChartArea();

        // AttachChart hides all three charts, so switch once explicitly.
        SwitchChart(0);

        ResumeLayout(false);
    }

    private int MetricCardHeight
    {
        get
        {
            var theme = _shell.Theme;

            // 14 top, 28 icon, 8, value, 14, hint, 14 bottom.
            return 14 + 28 + 8 + Ui.MeasureHeight(theme.FontDisplay) + 14
                   + Ui.MeasureHeight(theme.FontMicro) + 14;
        }
    }

    private Control CreateMetricCard(string title, MetricCard card, AppIcon icon, string hint)
    {
        card.Dock = DockStyle.Fill;
        card.Margin = new Padding(5, 2, 5, 2);

        // Floor at the designed height; otherwise the value overlaps its hint.
        card.MinimumSize = new Size(0, MetricCardHeight);
        card.Title = title;
        card.Icon = icon;
        card.Hint = hint;
        card.Value = L10n.T("计算中…", "Calculating…");
        return card;
    }

    /// <summary>Reallocates chart and grid heights and keeps card height in step with the fonts.</summary>
    private void BalanceChartArea()
    {
        if (_split is null || !IsHandleCreated)
        {
            return;
        }

        if (_cardsTable is { } table && !_arrangingMetrics && table.Width>0)
        {
            _arrangingMetrics=true;
            try
            {
                // Four narrow tiles elide units; fit full values, wrap to two columns only if needed.
                int tileNeed=Math.Max(Ui.MeasureWidth("999.99 GB",_shell.Theme.FontDisplay),
                    Ui.MeasureWidth(L10n.T("扫描后展示", "Scan first"),_shell.Theme.FontDisplay))+54;
                int cols=(table.ClientSize.Width-table.Padding.Horizontal)/4<tileNeed?2:4, nRows=4/cols;
                var tiles=new[]{_cardTotalFiles,_cardTotalSize,_cardTodayCount,_cardCleanableSize};
                bool compact=cols==2;
                int tileH=compact?Math.Max(64,Ui.MeasureHeight(_shell.Theme.FontCaption)+Ui.MeasureHeight(_shell.Theme.FontSubtitle)+16):MetricCardHeight+4;
                foreach(var tile in tiles)
                {
                    tile.CompactSummary=compact;
                    var min=new Size(0,tileH-4);if(tile.MinimumSize!=min)tile.MinimumSize=min;
                }
                if(table.ColumnCount!=cols || table.RowCount!=nRows ||
                   table.RowStyles.Count!=nRows || table.RowStyles[0].Height!=tileH)
                {
                    table.SuspendLayout();
                    try
                    {
                        table.ColumnCount=Math.Max(table.ColumnCount,cols);table.RowCount=Math.Max(table.RowCount,nRows);
                        for(int i=0;i<tiles.Length;i++)table.SetCellPosition(tiles[i],new TableLayoutPanelCellPosition(i%cols,i/cols));
                        table.ColumnCount=cols;table.RowCount=nRows;table.ColumnStyles.Clear();table.RowStyles.Clear();
                        for(int i=0;i<cols;i++)table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/cols));
                        for(int i=0;i<nRows;i++)table.RowStyles.Add(new RowStyle(SizeType.Absolute,tileH));
                    }
                    finally{table.ResumeLayout(true);}
                }
                int wanted=tileH*nRows+table.Padding.Vertical;
                if(table.Height!=wanted)
                {
                    table.Height=wanted;
                    // May run during a parent dock pass; recommit the height once that pass completes.
                    if(!_metricLayoutPending && IsHandleCreated && !IsDisposed)
                    {
                        _metricLayoutPending=true;
                        BeginInvoke((Action)(()=>
                        {
                            _metricLayoutPending=false;
                            if(IsDisposed)return;
                            NightPageCards.RefreshOn(this);
                            PerformLayout();
                            BalanceChartArea();
                        }));
                    }
                }
            }
            finally{_arrangingMetrics=false;}
        }

        FitChartTitle();

        int total = _split.Height;
        int splitter = _split.SplitterWidth;
        if (total <= splitter + 8)
        {
            return;
        }

        // Both PanelMinSize values must fit the current height, or SplitContainer collapses both
        // panels; min1 + min2 + splitter is kept ≤ total.
        int min1 = ChartAreaMinHeight;
        int min2 = GridAreaMinHeight;
        if (min1 + min2 + splitter > total)
        {
            min2 = Math.Max(40, total - splitter - min1);
        }

        if (min1 + min2 + splitter > total)
        {
            min1 = Math.Max(64, total - splitter - min2);
        }

        if (_split.Panel1MinSize != min1)
        {
            _split.Panel1MinSize = min1;
        }

        if (_split.Panel2MinSize != min2)
        {
            _split.Panel2MinSize = min2;
        }

        bool roomy = total >= ChartAreaMinHeight + GridAreaMinHeight + splitter + 40;
        int wantedDistance = roomy ? (int)(total * 0.60) : total - min2 - splitter;
        wantedDistance = Math.Clamp(wantedDistance, min1, Math.Max(min1, total - min2 - splitter));
        if (Math.Abs(_split.SplitterDistance - wantedDistance) > 6)
        {
            _split.SplitterDistance = wantedDistance;
        }
    }

    /// <summary>Title bar plus at least four legend rows.</summary>
    private int ChartAreaMinHeight =>
        _chartTitle.Height + 12 + Math.Max(96, 4 * (Ui.MeasureHeight(_shell.Theme.FontCaption) + 2) + 24);

    /// <summary>Header plus about one row.</summary>
    private int GridAreaMinHeight =>
        Math.Max(72, Ui.MeasureHeight(_shell.Theme.FontBody) + 44);

    /// <summary>Toggles the title suffix by card width; the label has no AutoEllipsis, so it must fit.</summary>
    private void FitChartTitle()
    {
        if (_chart is null)
        {
            return;
        }

        string full = _chart.Title + L10n.T("（悬停查看明细，点击可连接筛选）", " · Hover for details, click to filter");
        int avail = Math.Max(24, _chartCard.ClientSize.Width - _chartTitle.Padding.Horizontal - 8);
        string wanted = Ui.MeasureWidth(full, _chartTitle.Font) <= avail ? full : _chart.Title;
        if (_chartTitle.Text != wanted)
        {
            _chartTitle.Text = wanted;
        }
    }

    private void AttachChart(Panel parent, ChartControl control)
    {
        control.Parent = parent;
        control.Dock = DockStyle.Fill;
        control.Visible = false;
        control.SliceClicked += OnChartSliceClicked;
        control.Margin = new Padding(0);
    }

    private void SwitchChart(int index)
    {
        _pie.Visible = index == 0;
        _bar.Visible = index == 1;
        _tree.Visible = index == 2;
        _chart = index == 0 ? _pie : index == 1 ? _bar : _tree;
        FitChartTitle();
        if (_report is not null)
        {
            _chart.Data = _report.Rows.ToList();
        }
    }

    private StatsDimension CurrentDimension() => _dimension.SelectedIndex switch
    {
        0 => StatsDimension.Kind,
        1 => StatsDimension.Extension,
        2 => StatsDimension.TopFolder,
        3 => StatsDimension.Drive,
        4 => StatsDimension.SizeBucket,
        5 => StatsDimension.TimeBucket,
        _ => StatsDimension.Kind,
    };

    public void InvalidateCache()
    {
        _cacheStamp = null;
        _cache.Clear();
        RefreshIfStale();
    }

    private bool CanRefresh => !IsDisposed && !Disposing && Parent != null && IsHandleCreated && Visible;

    public void RefreshIfStale()
    {
        if (!CanRefresh) return;
        UpdateCleanableCard();
        if (_computing || _settle.Enabled) return;
        if (_cancelled && _cacheStamp == SnapshotStamp()) return;
        Calculate(_selection, false);
    }

    private string SnapshotStamp()
    {
        var search = _service.Search;
        var stamp = new System.Text.StringBuilder(96)
            .Append(DateTime.Today.Ticks).Append('|')
            .Append(search.ShowHiddenFiles).Append(search.ShowSystemFiles).Append('|');
        foreach (char letter in _service.Engine.Letters)
        {
            var volume = _service.Engine.GetVolume(letter);
            stamp.Append(letter).Append(volume?.Generation).Append(':')
                .Append(volume?.Revision).Append(':').Append(volume?.Count).Append('|');
        }
        return stamp.AppendJoin('\0', search.IgnorePaths).ToString();
    }

    /// <summary>Reuses the cleanup page's last scan; placeholder when there is none.</summary>
    private void UpdateCleanableCard()
    {
        var snap = CleanupPage.LastScan;
        if (snap is null)
        {
            _cardCleanableSize.Value = L10n.T("扫描后展示", "Scan first");
            _cardCleanableSize.Hint = L10n.T("点击卡片去用途清理扫描", "Open cleanup scan");
            return;
        }

        _cardCleanableSize.Value = Ui.FormatSize(snap.CleanableBytes);
        _cardCleanableSize.Hint = (L10n.IsEnglish ? $"Scanned {snap.At:MM-dd HH:mm} · {snap.Count:N0} suggestions" : $"清理扫描 {snap.At:MM-dd HH:mm} · {snap.Count:N0} 条建议");
    }

    private void StopCalculation()
    {
        _settle.Stop();
        _computeCts?.Cancel();
        _computeCts?.Dispose();
        _computeCts = null;
        _computing = false;
        if (!IsDisposed && !Disposing && !_cancel.IsDisposed) _cancel.Enabled = false;
    }

    private void Compute(bool force = false) =>
        Calculate(new Selection(CurrentDimension(), _includeFolders.Checked), force);

    private void ShowDirectorySizes() =>
        Calculate(new Selection(StatsDimension.TopFolder, _includeFolders.Checked, true), false);

    private void Calculate(Selection selection, bool force, bool retry = false)
    {
        _selection = selection;
        _cancelled = false;
        if (!CanRefresh) return;
        bool replaced = _computing;
        StopCalculation();
        if (_service.IsBusy && !_service.IndexLoaded && _service.Engine.TotalNodes == 0)
        {
            Ui.SetSummary(_summary, L10n.T("正在等待索引…", "Waiting for index…"), L10n.T("索引载入后自动统计", "Analysis starts when the index is loaded."));
            return;
        }

        string stamp = SnapshotStamp();
        if (_cacheStamp != stamp)
        {
            _cache.Clear();
            _cacheStamp = stamp;
        }
        if (!force && _cache.TryGetValue(selection, out var cached))
        {
            if (replaced || !ReferenceEquals(cached, _report)) ShowReport(cached, cached.TodayFiles);
            return;
        }

        bool keepResult = !force && _displayed == selection && !replaced;
        var request = _computeCts = new CancellationTokenSource();
        var token = request.Token;
        _computing = true;
        _cancel.Enabled = true;
        if (!keepResult) Ui.SetSummary(_summary, selection.DirectorySizes ? L10n.T("正在聚合目录大小…", "Computing folder sizes…") : L10n.T("正在统计…", "Analyzing…"));

        void Finish(StatsReport? report, string? error)
        {
            if (_computeCts != request || token.IsCancellationRequested || IsDisposed || Disposing) return;
            request.Dispose();
            _computeCts = null;
            _computing = false;
            _cancel.Enabled = false;
            // Never stamp the old scan with a newer volume generation.
            if (_cacheStamp != stamp || stamp != SnapshotStamp())
            {
                if (!CanRefresh) return;
                if (!retry) Calculate(_selection, false, retry: true);
                else
                {
                    Ui.SetSummary(_summary, L10n.T("索引有变化，稍后自动刷新", "Index changed. Refreshing shortly…"));
                    _settle.Start();
                }
                return;
            }
            if (report == null)
            {
                if (CanRefresh) Ui.SetSummary(_summary, L10n.T("统计失败", "Analysis failed"), L10n.T("统计失败：", "Analysis failed: ") + error);
                return;
            }
            _cache[selection] = report;
            if (CanRefresh) ShowReport(report, report.TodayFiles);
        }

        _ = Task.Run(() =>
        {
            StatsReport? report = null;
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var scan = keepResult ? null : _shell.Searches.Begin();
                report = selection.DirectorySizes
                    ? _service.Stats.ComputeDirectoryReport(50, selection.Folders, token, _service.Search)
                    : _service.Stats.Compute(selection.Dimension, selection.Folders, token, _service.Search);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { error = ex.Message; }
            if (token.IsCancellationRequested || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(() => Finish(report, error)); }
            catch (InvalidOperationException) when (token.IsCancellationRequested || !IsHandleCreated) { }
        });
    }

    private void ShowReport(StatsReport report, long todayCount)
    {
        _report = report;
        _displayed = _selection;
        _chart.Data = report.Rows.ToList();
        if (_grid.RowCount != report.Rows.Count) _grid.RowCount = report.Rows.Count;
        _grid.Invalidate();

        _cardTotalFiles.Value = $"{report.TotalCount:N0}";
        _cardTotalSize.Value = Ui.FormatSize(report.TotalBytes);
        _cardTodayCount.Value = (L10n.IsEnglish ? $"{todayCount:N0} items" : $"{todayCount:N0} 项");
        UpdateCleanableCard();

        // Keep three key numbers in the bar; details go into the tooltip.
        Ui.SetSummary(
            _summary,
            (L10n.IsEnglish ? $"{report.DimensionLabel}: {report.TotalCount:N0} items · {Ui.FormatSize(report.TotalBytes)} · {report.ElapsedMs} ms" : $"{report.DimensionLabel}：{report.TotalCount:N0} 项 · {Ui.FormatSize(report.TotalBytes)} · {report.ElapsedMs} ms"),
            (L10n.IsEnglish ? $"{report.DimensionLabel}: {report.TotalCount:N0} items, {Ui.FormatSize(report.TotalBytes)}" : $"{report.DimensionLabel}统计：共 {report.TotalCount:N0} 项，占用 {Ui.FormatSize(report.TotalBytes)}") +
            (L10n.IsEnglish ? $" ({report.UnknownSize:N0} unknown sizes) · {report.ElapsedMs} ms" : $"（大小未知 {report.UnknownSize:N0} 项），耗时 {report.ElapsedMs} ms"));
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (_report is null || e.RowIndex < 0 || e.RowIndex >= _report.Rows.Count)
        {
            e.Value = string.Empty;
            return;
        }

        var row = _report.Rows[e.RowIndex];
        e.Value = e.ColumnIndex switch
        {
            0 => row.DisplayKey,
            1 => row.Count.ToString("N0"),
            2 => Ui.FormatSize(row.Bytes),
            3 => row.Unknown.ToString("N0"),
            _ => string.Empty,
        };
    }

    private void OnChartSliceClicked(StatsRow row) => DrillDown(row);

    private void DrillDown()
    {
        if (_report is null || _grid.CurrentRow is null) return;
        int index = _grid.CurrentRow.Index;
        if (index >= 0 && index < _report.Rows.Count)
        {
            DrillDown(_report.Rows[index]);
        }
    }

    private void DrillDown(StatsRow row)
    {
        string? query = _report?.Dimension switch
        {
            StatsDimension.Kind => QueryForKind(row.Key),
            StatsDimension.Extension => $"ext:{row.Key}",
            StatsDimension.TopFolder => $"path:\"{row.Key}\"",
            StatsDimension.Drive => $"path:{row.Key}\\",
            StatsDimension.SizeBucket => QueryForBucket(row.Key),
            StatsDimension.TimeBucket => QueryForTimeBucket(row.Key),
            _ => null,
        };

        if (string.IsNullOrEmpty(query))
        {
            Ui.SetSummary(_summary, L10n.T("这一类暂时无法连接检索", "No search filter for this group"), (L10n.IsEnglish ? $"No search filter for “{row.DisplayKey}”." : $"“{row.Key}”这一类暂时无法连接检索"));
            return;
        }

        _shell.ShowSearch((L10n.IsEnglish ? $"Statistics: {row.DisplayKey}" : $"分类统计连接：{row.Key}"), query);
    }

    private static string QueryForBucket(string key) => key switch
    {
        "0 字节" => "size:0",
        "< 1 KB" => "size:>0 size:<1KB",
        "1 KB - 1 MB" => "size:1KB..1MB",
        "1 MB - 100 MB" => "size:1MB..100MB",
        "100 MB - 1 GB" => "size:100MB..1GB",
        "> 1 GB" => "size:>1GB",
        _ => string.Empty,
    };

    private static string QueryForTimeBucket(string key) => key switch
    {
        "今天" => "date:today",
        "昨天" => "date:yesterday",
        "本周" => "date:week",
        "本月" => "date:month",
        "今年" => "date:year",
        _ => string.Empty,
    };

    /// <summary>kind: keeps the engine's own classification, including keys with no extension.</summary>
    private static string QueryForKind(string key)
    {
        if (key == "其他")
        {
            return "kind:Other";
        }

        // Kind labels contain no spaces; quoting them would parse as an invalid value.
        return DiskAtlas.Core.Search.QueryParser.TryResolveKind(key, out var kind)
            ? L10n.IsEnglish ? $"kind:{kind}" : $"kind:{key}"
            : string.Empty;
    }

    private void OnExportCsv(object? sender, EventArgs e)
    {
        if (_report is null || _report.Rows.Count == 0)
        {
            Ui.ShowInfo(this, L10n.T("当前没有可导出的统计结果", "No statistics to export."));
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("CSV 文件|*.csv|所有文件|*.*", "CSV files|*.csv|All files|*.*"),
            FileName = $"diskatlas-{_report.Dimension}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var lines = new List<string> { L10n.T("分组,数量,占用空间(字节),大小未知", "Group,Count,Bytes,Unknown size") };
            foreach (var row in _report.Rows)
            {
                lines.Add($"\"{row.DisplayKey.Replace("\"", "\"\"")}\",{row.Count},{row.Bytes},{row.Unknown}");
            }
            File.WriteAllLines(dialog.FileName, lines, System.Text.Encoding.UTF8);
            Ui.SetSummary(_summary, L10n.T("已导出", "Exported"), L10n.T("已导出：", "Exported: ") + dialog.FileName);
            _service.Operations.Record(L10n.T("导出统计", "Export statistics"), dialog.FileName, (L10n.IsEnglish ? $"{_report.Rows.Count} rows exported" : $"导出 {_report.Rows.Count} 行"));
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导出失败：", "Export failed: ") + ex.Message);
        }
    }

    public void ApplyTheme()
    {
        _shell.Theme.Apply(this);
        _header.FitToTheme();
        Ui.StyleGrid(_grid, _shell.Theme);
        _grid.Invalidate();
        _pie.Invalidate();
        _bar.Invalidate();
        _tree.Invalidate();
        _chartCard.BackColor = _shell.Theme.Surface;
        _detailCard.BackColor = _shell.Theme.Surface;
        _chartTitle.BackColor = _shell.Theme.HeaderSurface;
        _chartCard.Invalidate();
        _detailCard.Invalidate();
        // Theme and font changes require re-measuring the title and the split minimums.
        FitChartTitle();
        BalanceChartArea();
        NightPageCards.RefreshOn(this);
    }
}
