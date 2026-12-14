using DiskAtlas.Core;
using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Usage analysis and cleanup suggestions page; rows load through a virtual-mode grid.</summary>
public sealed class CleanupPage : UserControl
{
    private readonly AppShell _shell;
    private readonly IndexService _service;
    private readonly AppConfig _config;

    private readonly PageHeader _header = new();
    private readonly CardPanel _gridCard = new();

    private DetailsPanelHost? _details;
    private DetailsHeaderCommand? _detailsCommand;
    private readonly FlowLayoutPanel _topBar = new();
    private readonly FluentButton _scan = new();
    private readonly FluentButton _cancel = new();
    private readonly FluentButton _toggleSelect = new();
    private readonly ThemedComboBox _scope = new(){AccessibleName=L10n.T("文件时间范围", "File age")};
    private readonly FluentButton _delete = new();
    private readonly FluentButton _export = new();
    private readonly FluentButton _restore = new();

    private readonly ThemedComboBox _riskFilter = new(){AccessibleName=L10n.T("风险级别", "Risk level")};
    private readonly ThemedTextBox _textFilter = new();
    private readonly FluentButton _pickFolder = new();
    private readonly PageStatusLabel _summary = new();
    internal PageStatusLabel PageSummary => _summary;
    private Ui.FollowToolTip? _summaryTip;
    private readonly BufferedGrid _grid = new();
    private readonly System.Windows.Forms.Timer _filterDebounce = new();

    private List<CandidateVm> _rows = new();
    private List<CandidateVm> _allRows = new();
    private readonly object _filterOwner = new();
    private bool _waitingForIndex;
    private CancellationTokenSource? _cts;
    private bool _scannedOnce;
    private bool _selectAllBusy;
    private bool _allSelected;
    private int _selectColumnIndex = -1;
    private RowActionMenu? _rowMenu;
    private SearchProgressBand? _band;
    private readonly object _bandOwner = new();
    private int _filterGeneration;

    private NightPageCards? _commandBand;
    private readonly Panel _modeRow = new();
    private readonly CleanupModeSelector _modeSelector = new();
    private CleanupMode _mode = CleanupMode.Rules;
    private int _savedRuleScroll = -1;
    private AppIcon _ruleEmptyIcon = AppIcon.Broom;
    private string _ruleEmptyTitle = L10n.T("尚未扫描", "Not scanned yet");
    private string _ruleEmptySubtitle = L10n.T("点左上角“扫描全盘”开始分析：扫描只读，不会修改任何文件。", "Choose Scan all for a read-only scan. No files will change.");

    private Panel? _ruleHost;
    private Panel? _modesHost;
    private CleanupModesControl? _modes;

    /// <summary>Last scan result cached in-process; the stats page reads count, reclaimable bytes and time.</summary>
    public sealed record CleanupScanSnapshot(int Count, long CleanableBytes, DateTime At);

    public static CleanupScanSnapshot? LastScan { get; private set; }

    /// <summary>Loading band shown over the grid during scans.</summary>
    private SearchProgressBand Band => _band ??= CreateBand();

    private SearchProgressBand CreateBand()
    {
        var band = Ui.AttachProgressBand(_grid.Parent ?? this, _grid);
        band.ShowStop = false;
        band.StopRequested += StopScan;
        return band;
    }

    /// <summary>Shared row menu; risk levels appear only on this page.</summary>
    private RowActionMenu RowMenu => _rowMenu ??= new RowActionMenu(
        this, _shell, SelectedTargets, null, RefreshAfterMenu, text => _summary.Text = text,
        showRiskCommands: true, overlayProvider: () => Band);

    private IReadOnlyList<IRowTarget> SelectedTargets() =>
        _grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => r.Index)
            .Where(i => i >= 0 && i < _rows.Count)
            .Select(i => (IRowTarget)_rows[i])
            .ToList();

    private void RefreshAfterMenu()
    {
        _grid.Invalidate();
        UpdateSummary();
    }

    public CleanupPage(AppShell shell)
    {
        _shell = shell;
        _service = shell.Service;
        _config = shell.Config;
        DoubleBuffered = true;
        BuildLayout();
        ApplyTheme();
        VisibleChanged += (_, _) =>
        {
            if (_waitingForIndex && Visible) RefreshIfStale();
        };
        HandleDestroyed += (_, _) =>
        {
            if (Disposing || IsDisposed) return;
            StopScan();
            CancelFilter();
        };

        // Filter box accepts dropped folders; a dropped file contributes its parent folder.
        Ui.AcceptDirectoryDrop(_textFilter, directory => _textFilter.Text = directory);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        (_detailsCommand?.TryShortcut(keyData) ?? false) || base.ProcessCmdKey(ref msg,keyData);

    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("用途清理", "Cleanup");
        _header.Subtitle = L10n.T("按规则引擎识别缓存、日志、临时文件与安装包；所有删除一律进入回收站", "Find caches, logs, temporary files and installers. Removed files go to the Recycle Bin.");
        _header.Padding = new Padding(18, 12, 18, 6);

        // Mode row is always visible; the rule-mode toolbar shows only in Rules mode.
        _modeRow.Dock = DockStyle.Top;
        _modeRow.BackColor = _shell.Theme.Background;
        _modeSelector.Parent = _modeRow;
        _modeSelector.Stretch = true;
        _modeSelector.SetSelected(CleanupMode.Rules);
        _modeSelector.SelectionChanged += SwitchMode;
        _modeRow.Controls.Add(_modeSelector);
        _modeRow.Resize += (_, _) => LayoutModeSelector();
        LayoutModeSelector();

        _topBar.Dock = DockStyle.Top;
        _topBar.AutoSize = true;
        _topBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _topBar.WrapContents = true;
        _topBar.Padding = new Padding(16, 10, 16, 10);
        _topBar.BackColor = _shell.Theme.Background;

        _scan.Text = L10n.T("扫描全盘", "Scan all");
        _scan.Height = 32;
        _scan.Margin = new Padding(0, 0, 8, 6);
        _scan.Tone = FluentButton.ButtonTone.Primary;
        _scan.Cursor = Cursors.Hand;
        _scan.Click += OnScan;

        _cancel.Text = L10n.T("停止", "Stop");
        _cancel.Height = 32;
        _cancel.Margin = new Padding(0, 0, 12, 6);
        _cancel.Tone = FluentButton.ButtonTone.Neutral;
        _cancel.Enabled = false;
        _cancel.Click += (_, _) => StopScan();

        _toggleSelect.Text = L10n.T("全选", "Select all");
        _toggleSelect.Height = 32;
        _toggleSelect.Margin = new Padding(0, 0, 12, 6);
        _toggleSelect.Tone = FluentButton.ButtonTone.Neutral;
        _toggleSelect.Cursor = Cursors.Hand;
        _toggleSelect.Click += (_, _) =>
        {
            bool target = !_allSelected;
            SetSelection(_ => target);
            _allSelected = target;
            _toggleSelect.Text = target ? L10n.T("全不选", "Clear all") : L10n.T("全选", "Select all");
            _toggleSelect.Invalidate();
        };

        _scope.Height = 32;
        _scope.Margin = new Padding(0, 0, 8, 6);
        _scope.Items.AddRange(new object[] { L10n.T("全部文件", "All files"), L10n.T("近期新增（7 天内）", "Last 7 days") });
        _scope.FitToContent();
        _scope.SelectedIndex = 0;
        _scope.SelectedIndexChanged += (_, _) =>
        {
            if (_scannedOnce)
            {
                OnScan(this, EventArgs.Empty);
            }
        };

        _delete.Text = L10n.T("删除到回收站", "Move to Bin");
        _delete.Height = 32;
        _delete.Margin = new Padding(0, 0, 8, 6);
        _delete.Tone = FluentButton.ButtonTone.Danger;
        _delete.Cursor = Cursors.Hand;
        _delete.Click += OnDelete;

        _export.Text = L10n.T("导出清单", "Export");
        _export.Height = 32;
        _export.Margin = new Padding(0, 0, 8, 6);
        _export.Tone = FluentButton.ButtonTone.Neutral;
        _export.Click += OnExport;

        _restore.Text = L10n.T("从删除清单还原…", "Restore from list…");
        _restore.Height = 32;
        _restore.Margin = new Padding(0, 0, 12, 6);
        _restore.Tone = FluentButton.ButtonTone.Neutral;
        _restore.Click += (_, _) => ManifestRestoreUi.Run(_shell, FindForm());

        _riskFilter.Height = 32;
        _riskFilter.Margin = new Padding(0, 0, 8, 6);
        _riskFilter.DropDownStyle = ComboBoxStyle.DropDownList;
        _riskFilter.Items.AddRange(new object[] { L10n.T("全部风险", "All risks"), L10n.T("安全", "Safe"), L10n.T("低风险", "Low"), L10n.T("中风险", "Medium"), L10n.T("高风险", "High"), L10n.T("禁止删除", "Protected") });
        _riskFilter.FitToContent();
        _riskFilter.SelectedIndex = 0;
        _riskFilter.SelectedIndexChanged += (_, _) => ApplyFilter();

        _textFilter.Height = 32;
        _textFilter.Margin = new Padding(0, 0, 0, 6);
        _textFilter.Size = new Size(300, 32);

        _pickFolder.Text = L10n.T("浏览", "Browse");
        _pickFolder.Height = 32;
        _pickFolder.Margin = new Padding(8, 0, 0, 6);
        _pickFolder.Click += (_, _) => PickFolder();
        _textFilter.PlaceholderText = L10n.T("按路径 / 分类过滤…", "Filter by path or category…");
        _textFilter.TextChanged += (_, _) =>
        {
            // Debounce: rebuilding a 130k-row filter on every keystroke freezes the UI.
            _filterDebounce.Stop();
            _filterDebounce.Start();
        };

        _filterDebounce.Interval = 260;
        _filterDebounce.Tick += (_, _) =>
        {
            _filterDebounce.Stop();
            ApplyFilter();
        };

        _topBar.Controls.Add(_scan);
        _topBar.Controls.Add(_cancel);
        _topBar.Controls.Add(_toggleSelect);
        _topBar.Controls.Add(_delete);
        _topBar.Controls.Add(_export);
        _topBar.Controls.Add(_restore);
        _topBar.Controls.Add(_riskFilter);
        _topBar.Controls.Add(_scope);
        _topBar.Controls.Add(_textFilter);
        _topBar.Controls.Add(_pickFolder);

        _summary.Parent = this;
        _summary.Dock = DockStyle.Bottom;
        _summary.Padding = new Padding(18, 5, 18, 5);
        _summary.Height = Ui.LineHeight(_shell.Theme.FontCaption, 12);
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _summary.AutoEllipsis = true;
        Ui.SetSummary(_summary, L10n.T("点“扫描全盘”开始分析", "Choose Scan all to start"),
            L10n.T("点击“扫描全盘”开始分析磁盘用途与清理建议（基于可配置 JSON 规则引擎与系统保护目录排查）", "Scan all checks files against your JSON rules and excludes protected system locations from deletion."));
        _summaryTip = Ui.UseFollowTip(_summary, () => _summary.Tag as string);

        _grid.Parent = this;
        _grid.Dock = DockStyle.Fill;
        _grid.BorderStyle = BorderStyle.None;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.ReadOnly = false;
        _grid.RowHeadersVisible = false;
        _grid.EditMode = DataGridViewEditMode.EditOnEnter;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoGenerateColumns = false;

        var select = new DataGridViewCheckBoxColumn
        {
            CellTemplate = new CenteredCheckCell(),
            Name = "select",
            HeaderText = L10n.T("选", "Pick"),
            FillWeight = 44,
            ReadOnly = false,
        };
        _grid.Columns.Add(select);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "path", HeaderText = L10n.T("路径", "Path"), FillWeight = 400 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "category", HeaderText = L10n.T("类别", "Category"), FillWeight = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "risk", HeaderText = L10n.T("风险等级", "Risk"), FillWeight = 100 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = L10n.T("大小", "Size"), FillWeight = 100 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "modified", HeaderText = L10n.T("修改时间", "Modified"), FillWeight = 160 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "advice", HeaderText = L10n.T("清理建议", "Advice"), FillWeight = 200 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "rule", HeaderText = L10n.T("命中规则", "Rule"), FillWeight = 150 });
        _selectColumnIndex = _grid.Columns.IndexOf(select);

        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.CellValuePushed += OnCellValuePushed;
        // The editable checkbox cell commits pointer/Space edits through CellValuePushed once.
        _grid.CellParsing += OnCellParsing;
        _grid.KeyDown += OnGridKeyDown;
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty)
            {
                _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                _grid.EndEdit();
            }
        };
        _grid.CellDoubleClick += OnOpen;
        _grid.CellFormatting += OnCellFormatting;
        _grid.CellPainting += PaintRiskBadge;
        _grid.CellContextMenuStripNeeded += (_, e) => e.ContextMenuStrip = RowMenu.Menu;
        _grid.EmptyIcon = AppIcon.Broom;
        _grid.EmptyTitle = L10n.T("尚未扫描", "Not scanned yet");
        _grid.EmptySubtitle = L10n.T("点左上角“扫描全盘”开始分析：扫描只读，不会修改任何文件。", "Choose Scan all for a read-only scan. No files will change.");

        _gridCard.Dock = DockStyle.Fill;
        _gridCard.Padding = new Padding(1);
        _gridCard.BackColor = _shell.Theme.Surface;
        _gridCard.Controls.Add(_grid);

        _details = new DetailsPanelHost(_shell, _gridCard,
            () => SelectedTargets().FirstOrDefault()?.Path);
        _details.TrackRows(_grid, () => _rows.Count > 0);
        _detailsCommand = new DetailsHeaderCommand(this, "CleanupDetailsToggle");
        _detailsCommand.Bind(_details);
        _grid.SelectionChanged += (_, _) => _details.Refresh();
        _grid.CurrentCellChanged += (_, _) => _details.Refresh();

        _ruleHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 10, 16, 6),
            BackColor = _shell.Theme.Background,
        };
        _ruleHost.Controls.Add(_gridCard);

        // Mode hosts add no padding of their own; the contained controls already provide it.
        _modesHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = _shell.Theme.Background,
            Visible = false,
        };

        Controls.Add(_ruleHost);
        Controls.Add(_modesHost);
        Controls.Add(_summary);
        Controls.Add(_topBar);
        Controls.Add(_modeRow);
        Controls.Add(_header);
        _commandBand = NightPageCards.Install(this,_header,_modeRow,_topBar).Body(_ruleHost);
        ResumeLayout(false);

        _ruleEmptyIcon = _grid.EmptyIcon;
        _ruleEmptyTitle = _grid.EmptyTitle;
        _ruleEmptySubtitle = _grid.EmptySubtitle;
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            e.Value = e.ColumnIndex == _selectColumnIndex ? false : string.Empty;
            return;
        }

        var row = _rows[e.RowIndex];
        if (e.ColumnIndex == _selectColumnIndex)
        {
            e.Value = row.Selected;
            return;
        }

        e.Value = _grid.Columns[e.ColumnIndex].Name switch
        {
            "path" => row.Path,
            "category" => row.Category,
            "risk" => row.RiskLabel,
            "size" => row.Size,
            "modified" => row.Modified,
            "advice" => row.Advice,
            "rule" => row.Rule,
            _ => string.Empty,
        };
    }

    private void OnCellValuePushed(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.ColumnIndex != _selectColumnIndex || e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        var row = _rows[e.RowIndex];
        bool want = e.Value is bool b && b;
        if (row.Selected != want)
        {
            row.Selected = want;
            _selectedCount += want ? 1 : -1;
            long size = row.Suggestion.Size > 0 ? row.Suggestion.Size : 0;
            _selectedBytes += want ? size : -size;
            UpdateSummary();
        }
    }


    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        // On a checkbox, let the native key handler commit it. Keep row-wide Space on text columns.
        if (e.KeyCode == Keys.Space && _grid.CurrentCell is { } cell && cell.ColumnIndex != _selectColumnIndex &&
            cell.RowIndex is int r && r >= 0 && r < _rows.Count)
        {
            var row = _rows[r];
            bool want = !row.Selected;
            row.Selected = want;
            _selectedCount += want ? 1 : -1;
            long size = row.Suggestion.Size > 0 ? row.Suggestion.Size : 0;
            _selectedBytes += want ? size : -size;
            UpdateSummary();
            _grid.InvalidateRow(r);
            e.SuppressKeyPress = true;
        }
    }

    private void OnCellParsing(object? sender, DataGridViewCellParsingEventArgs e)
    {
        if (e.ColumnIndex != _selectColumnIndex || e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        var row = _rows[e.RowIndex];
        bool want = Convert.ToBoolean(e.Value, System.Globalization.CultureInfo.InvariantCulture);
        if (row.Selected != want)
        {
            row.Selected = want;
            _selectedCount += want ? 1 : -1;
            long size = row.Suggestion.Size > 0 ? row.Suggestion.Size : 0;
            _selectedBytes += want ? size : -size;
        }

        e.Value = row.Selected;
        e.ParsingApplied = true;
        UpdateSummary();
    }

    private void OnCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.ColumnIndex < 0 ||
            _grid.Columns[e.ColumnIndex].Name != "risk") return;
        var theme = _shell.Theme;
        var risk = _rows[e.RowIndex].Suggestion.Risk;
        // Keep native alternate row and selection backgrounds. Severity is local
        // to the badge; full-cell fills merge adjacent warnings into one slab.
        e.CellStyle!.ForeColor = risk == RiskLevel.Safe ? theme.TextSecondary : theme.TextPrimary;
        e.CellStyle.Font = risk == RiskLevel.Forbidden ? theme.FontBodyMedium : theme.FontBody;
    }

    private void PaintRiskBadge(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.ColumnIndex < 0 ||
            _grid.Columns[e.ColumnIndex].Name != "risk" || e.Graphics == null) return;
        var risk = _rows[e.RowIndex].Suggestion.Risk;
        if (risk is not (RiskLevel.Forbidden or RiskLevel.High)) return;

        var theme = _shell.Theme;
        int D(int n) => Math.Max(1,_grid.LogicalToDeviceUnits(n));
        var cell = e.CellBounds;
        var clip = Rectangle.Intersect(cell,e.ClipBounds);
        if (clip.IsEmpty) return;
        var label = Convert.ToString(e.FormattedValue) ?? string.Empty;
        var font = e.CellStyle?.Font ?? theme.FontBody;
        int h = Math.Min(cell.Height-2*D(4), Math.Max(D(20), font.Height+D(4)));
        int px = D(6), w = Math.Min(cell.Width-2*px, Ui.MeasureWidth(label,font)+D(16));
        if(h<4 || w<4) return; // very small geometry: native text/focus remains usable
        var badge = new Rectangle(cell.X+px,cell.Y+(cell.Height-h)/2,w,h);

        // Delegate row background, selection, borders, error and focus to the
        // actual DataGridView. Its cell value and UIA name remain unmodified.
        e.Paint(clip, DataGridViewPaintParts.Background | DataGridViewPaintParts.SelectionBackground | DataGridViewPaintParts.Border);
        var fill = risk==RiskLevel.Forbidden ? theme.DangerSubtle : theme.WarningSubtle;
        var ink = risk==RiskLevel.Forbidden ? theme.Danger : theme.Warning;
        var g=e.Graphics; var saved=g.Save();
        try
        {
            g.SetClip(clip,System.Drawing.Drawing2D.CombineMode.Intersect);
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path=Theme.CreateRoundedPath(badge,Math.Min(D(6),h/2));
            using var brush=new SolidBrush(fill);
            using var pen=new Pen(Theme.Blend(fill,ink,theme.IsDark?.28:.21));
            g.FillPath(brush,path); g.DrawPath(pen,path);
            TextRenderer.DrawText(g,label,font,badge,ink,TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
        }
        finally {g.Restore(saved);}
        e.Paint(clip, DataGridViewPaintParts.Focus | DataGridViewPaintParts.ErrorIcon);
        e.Handled=true;
    }


    /// <summary>Double-click opens the file; Ctrl+double-click reveals it in Explorer, as on the other pages.</summary>
    private void OnOpen(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count) return;

        // End editing first when double-clicking the checkbox cell, so the checked state is not left dirty.
        _grid.EndEdit();

        if ((Control.ModifierKeys & Keys.Control) != 0)
        {
            RowMenu.OpenLocationsDefault();
        }
        else
        {
            RowMenu.OpenDefault();
        }
    }

    /// <summary>On page activation: scan once after the index first becomes ready, on a background thread.</summary>
    public void RefreshIfStale()
    {
        if (_scannedOnce || _mode != CleanupMode.Rules || !Visible || !IsHandleCreated) return;
        _waitingForIndex = _service.IsBusy && !_service.IndexLoaded;
        if (_waitingForIndex || _service.Engine.VolumeCount == 0) return;
        OnScan(this, EventArgs.Empty);
    }

    private void StopScan()
    {
        if (_cts == null) return;
        var request = _cts;
        _cts = null;
        request.Cancel();
        SetBusy(false);
        _grid.EmptyTitle = L10n.T("扫描已停止", "Scan stopped");
        _grid.EmptySubtitle = L10n.T("点「扫描全盘」可重新分析。", "Choose Scan all to start again.");
        _grid.Invalidate();
        Ui.SetSummary(_summary, L10n.T("扫描已停止", "Scan stopped"));
    }

    private void OnScan(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || Disposing || IsDisposed || _mode != CleanupMode.Rules) return;
        if (_service.Engine.VolumeCount == 0)
        {
            if (_service.IsBusy && !_service.IndexLoaded) _waitingForIndex = true;
            else Ui.ShowInfo(this, L10n.T("索引为空，请先在托盘菜单或设置页“重建索引”。", "The index is empty. Choose Rebuild index in Settings or from the tray menu."));
            return;
        }

        _waitingForIndex = false;
        _scannedOnce = true;
        _cts?.Cancel();
        CancelFilter();
        var request = _cts = new CancellationTokenSource();
        var token = request.Token;
        SetBusy(true);
        _allRows = new();
        _rows = new();
        _grid.RowCount = 0;
        _selectedCount = 0;
        _selectedBytes = 0;
        _allSelected = false;
        _toggleSelect.Text = L10n.T("全选", "Select all");

        var progress = new Progress<double>(p =>
        {
            void UpdateProgress()
            {
                if (_cts != request || token.IsCancellationRequested || IsDisposed || Disposing) return;
                Ui.SetSummary(_summary, (L10n.IsEnglish ? $"Scanning… {p:0.0}%" : $"正在扫描… {p:0.0}%"));
                Band.SetProgress(_bandOwner, p / 100d);
            }
            if (token.IsCancellationRequested || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(UpdateProgress);
                else UpdateProgress();
            }
            catch (InvalidOperationException) when (!IsHandleCreated || token.IsCancellationRequested) { }
        });

        int maxPerVolume = _config.EffectiveMaxResults;
        bool recent = _scope.SelectedIndex == 1;
        long minModified = recent ? DateTime.Now.AddDays(-7).ToFileTimeUtc() : 0;
        Ui.SetSummary(_summary, recent ? L10n.T("正在扫描近 7 天新增/修改的对象…", "Checking files added or modified in the last 7 days…") : L10n.T("正在扫描全盘规则命中…", "Checking indexed files against cleanup rules…"));

        _ = Task.Run(() =>
        {
            List<CandidateVm>? rows = null;
            long bytes = 0;
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var scan = _shell.Searches.Begin();
                var found = _service.Rules.Scan(_service.Engine, maxPerVolume, progress, token, minModified);
                token.ThrowIfCancellationRequested();
                rows = new List<CandidateVm>(found.Count);
                foreach (var item in found)
                {
                    if ((rows.Count & 2047) == 0) token.ThrowIfCancellationRequested();
                    rows.Add(CandidateVm.From(item));
                    if (!item.Protected && item.Size > 0) bytes += item.Size;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { error = ex.Message; }

            void Show()
            {
                using (request)
                {
                    if (_cts != request || IsDisposed || Disposing) return;
                    _cts = null;
                    SetBusy(false);
                    if (_mode != CleanupMode.Rules) return;
                    if (error != null || rows == null || token.IsCancellationRequested)
                    {
                        _grid.EmptyTitle = error == null ? L10n.T("扫描已停止", "Scan stopped") : L10n.T("扫描失败", "Scan failed");
                        _grid.EmptySubtitle = error ?? L10n.T("点「扫描全盘」可重新分析。", "Choose Scan all to start again.");
                        _grid.Invalidate();
                        Ui.SetSummary(_summary, _grid.EmptyTitle, error == null ? null : L10n.T("扫描失败：", "Scan failed: ") + error);
                        return;
                    }

                    _allRows = rows;
                    LastScan = new CleanupScanSnapshot(rows.Count, bytes, DateTime.Now);
                    string scopeLabel = recent ? L10n.T("近 7 天", "Last 7 days") : L10n.T("全部文件", "All files");
                    ApplyFilter();
                    if (_riskFilter.SelectedIndex <= 0 && string.IsNullOrWhiteSpace(_textFilter.Text))
                        Ui.SetSummary(_summary, (L10n.IsEnglish ? $"Scan complete · {rows.Count:N0} suggestions" : $"扫描完成：共 {rows.Count:N0} 条建议"),
                            (L10n.IsEnglish ? $"Scan complete ({scopeLabel}) · {rows.Count:N0} suggestions" : $"扫描完成（{scopeLabel}）：共发现 {rows.Count:N0} 条建议"));
                }
            }

            try { BeginInvoke(Show); }
            catch (InvalidOperationException) { request.Dispose(); }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _filterDebounce.Dispose();
            ++_filterGeneration;
            _cts?.Cancel();
            _cts = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>Fills the filter box after "browse"; TextChanged re-runs the filter.</summary>
    private void PickFolder()
    {
        try
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = L10n.T("选择要清理的目录", "Choose a folder to review"),
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };

            string typed = _textFilter.Text.Trim();
            if (typed.Length > 0 && Directory.Exists(typed))
            {
                dialog.SelectedPath = typed;
            }

            if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
            {
                _textFilter.Text = dialog.SelectedPath ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("选择文件夹失败：", "Could not choose the folder: ") + ex.Message);
        }
    }

    private void SetBusy(bool busy)
    {
        Band.ShowStop = busy;
        _scan.Enabled = !busy;
        _cancel.Enabled = busy;
        _delete.Enabled = !busy;
        // Busy is shown by the result overlay, not a wait cursor; the page stays interactive.
        if (busy)
        {
            _grid.EmptyTitle = L10n.T("正在扫描…", "Scanning…");
            _grid.EmptySubtitle = L10n.T("只读扫描，不会修改任何文件；结果会随扫描进度逐步出现。", "Results appear as the scan runs. No files will change.");
            _grid.Invalidate();
            Band.Begin(_bandOwner, L10n.T("正在分析磁盘用途…", "Analyzing disk usage…"));
        }
        else
        {
            Band.End(_bandOwner);
        }
    }

    private void CancelFilter()
    {
        _filterDebounce.Stop();
        ++_filterGeneration;
        _band?.End(_filterOwner);
    }

    private void ApplyFilter()
    {
        CancelFilter();
        if (_mode != CleanupMode.Rules || _cts != null || IsDisposed || Disposing) return;
        int risk = _riskFilter.SelectedIndex;
        string text = _textFilter.Text.Trim();
        int generation = _filterGeneration;
        var snapshot = _allRows;

        void Bind(List<CandidateVm> picked)
        {
            _rows = picked;
            RecomputeSelectionTotals();
            _grid.EmptyTitle = _scannedOnce ? L10n.T("没有符合条件的清理建议", "No matching suggestions") : _ruleEmptyTitle;
            _grid.EmptySubtitle = _scannedOnce ? L10n.T("可以调整风险级别或筛选条件。", "Try a different risk level or filter.") : _ruleEmptySubtitle;
            Ui.SetRowCount(_grid, Math.Min(_rows.Count, Ui.MaxDisplayRows));
            _grid.Invalidate();
            UpdateSummary();
        }

        if (risk <= 0 && text.Length == 0)
        {
            Bind(snapshot);
            return;
        }

        List<CandidateVm> Filter()
        {
            var picked = new List<CandidateVm>(Math.Min(snapshot.Count, 4096));
            for (int i = 0; i < snapshot.Count; i++)
            {
                if ((i & 1023) == 0 && generation != Volatile.Read(ref _filterGeneration)) break;
                var row = snapshot[i];
                if (risk > 0)
                {
                    int level = row.Suggestion.Risk switch
                    {
                        RiskLevel.Safe => 1,
                        RiskLevel.Low => 2,
                        RiskLevel.Medium => 3,
                        RiskLevel.High => 4,
                        RiskLevel.Forbidden => 5,
                        _ => 0,
                    };
                    if (level != risk) continue;
                }
                if (text.Length > 0 && !row.Path.Contains(text, StringComparison.OrdinalIgnoreCase) &&
                    !row.Category.Contains(text, StringComparison.OrdinalIgnoreCase) &&
                    !row.Rule.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                picked.Add(row);
            }
            return picked;
        }

        if (snapshot.Count < 4000)
        {
            Bind(Filter());
            return;
        }

        Band.ShowStop = false;
        Band.Begin(_filterOwner, L10n.T("正在过滤清单…", "Filtering…"));
        _ = Task.Run(() =>
        {
            List<CandidateVm>? picked = null;
            string? error = null;
            try
            {
                using var scan = _shell.Searches.Begin();
                picked = Filter();
            }
            catch (Exception ex) { error = ex.Message; }

            void Done()
            {
                if (generation != _filterGeneration || IsDisposed || Disposing) return;
                _band?.End(_filterOwner);
                if (picked == null) Ui.SetSummary(_summary, L10n.T("筛选失败", "Filter failed"), L10n.T("筛选失败：", "Filter failed: ") + error);
                else Bind(picked);
            }

            try { BeginInvoke(Done); }
            catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed) { }
        });
    }

    private void SetSelection(Func<CandidateVm, bool> predicate)
    {
        if (_selectAllBusy) return;
        _selectAllBusy = true;
        try
        {
            foreach (var row in _rows)
            {
                row.Selected = predicate(row);
            }

            RecomputeSelectionTotals();
            _grid.Invalidate();
            UpdateSummary();
        }
        finally
        {
            _selectAllBusy = false;
        }
    }

    private int _selectedCount;
    private long _selectedBytes;

    /// <summary>Recomputes check totals after the row list changes; toggles update incrementally.</summary>
    private void RecomputeSelectionTotals()
    {
        _selectedCount = 0;
        _selectedBytes = 0;
        foreach (var row in _rows)
        {
            if (!row.Selected) continue;
            _selectedCount++;
            if (row.Suggestion.Size > 0) _selectedBytes += row.Suggestion.Size;
        }
    }

    private void UpdateSummary()
    {
        int shown = Math.Min(_rows.Count, Ui.MaxDisplayRows);
        string more = _rows.Count > shown
            ? (L10n.IsEnglish ? $". Showing the first {shown:N0}. Selection and removal apply to all matches. Narrow the list by keyword or risk" : $"，列表仅显示前 {shown:N0} 条（勾选/删除仍按完整清单统计；可用关键词或风险筛选缩小范围）")
            : string.Empty;

        // Only three key numbers here; totals and the display-limit explanation live in the tooltip.
        Ui.SetSummary(
            _summary,
            (L10n.IsEnglish ? $"{_rows.Count:N0} items · {_selectedCount:N0} selected · {Ui.FormatSize(_selectedBytes)} reclaimable" : $"共 {_rows.Count:N0} 条 · 已选 {_selectedCount:N0} 项 · 可释放 {Ui.FormatSize(_selectedBytes)}"),
            (L10n.IsEnglish ? $"{_rows.Count:N0} matches of {_allRows.Count:N0}{more} | Selected: {_selectedCount:N0} | " : $"共 {_rows.Count:N0} 条建议（全盘 {_allRows.Count:N0} 条）{more} | 已勾选 {_selectedCount:N0} 项 | ") +
            (L10n.IsEnglish ? $"Reclaimable: {Ui.FormatSize(_selectedBytes)}" : $"可释放空间：{Ui.FormatSize(_selectedBytes)}"));
    }

    private void OnDelete(object? sender, EventArgs e)
    {
        var selected = _rows.Where(r => r.Selected && !r.Suggestion.Protected).ToList();
        var forbidden = _rows.Count(r => r.Selected && r.Suggestion.Protected);
        if (forbidden > 0)
        {
            Ui.ShowError(this, (L10n.IsEnglish ? $"Skipped {forbidden} items in protected system folders. They cannot be removed." : $"有 {forbidden} 项位于系统保护目录（禁止删除），已自动跳过。"));
        }

        if (selected.Count == 0)
        {
            Ui.ShowInfo(this, L10n.T("请先勾选要删除的项目（“删除到回收站”安全可恢复，不会永久删除）。", "Select items first. Move to Bin sends them to the Recycle Bin, not permanent deletion."));
            return;
        }

        if (!_shell.ConfirmRecycle(selected.Select(r => (r.Path, r.Suggestion.Size)).ToList()))
        {
            return;
        }

        var paths = selected.Select(r => r.Suggestion.Path).ToList();
        OpResult deleteResult = null!;
        string manifest = string.Empty;

        // Recycle and index removal run on the thread pool; on the UI thread this froze the page for seconds.
        Ui.RunBackground(this, Band, new object(), (L10n.IsEnglish ? $"Moving {paths.Count} items to the Recycle Bin…" : $"移入回收站（{paths.Count} 项）…"), () =>
        {
            deleteResult = FileOps.RecycleToBin(paths);
            manifest = deleteResult.Success ? _shell.WriteDeleteManifest(paths, L10n.T("清理建议批量删除", "Cleanup selection")) : string.Empty;
            _service.Operations.Record(L10n.T("批量删除到回收站", "Move selection to Recycle Bin"), (L10n.IsEnglish ? $"{paths.Count} items" : $"{paths.Count} 项"),
                deleteResult.Success ? "成功" : "部分失败",
                (manifest.Length == 0 ? string.Empty : L10n.T("清单：", "List: ") + manifest + L10n.T("；", "; ")) + string.Join(" | ", deleteResult.Failed));

            if (!deleteResult.Success)
            {
                return L10n.T("删除失败：", "Could not remove: ") + deleteResult.Message;
            }

            foreach (var row in selected)
            {
                _service.Engine.RemoveUnder(row.Suggestion.Letter, row.Suggestion.Path);
            }

            return (L10n.IsEnglish ? $"Moved {paths.Count} items to the Recycle Bin" : $"已成功移入回收站 {paths.Count} 项");
        }, message =>
        {
            if (!deleteResult.Success)
            {
                Ui.ShowError(this, L10n.T("删除失败：", "Could not remove: ") + deleteResult.Message + Environment.NewLine +
                                     string.Join(Environment.NewLine, deleteResult.Failed.Take(10)) + Environment.NewLine +
                                     L10n.T("这些项目已被保留，未做永久删除。", "These items were kept. Nothing was permanently deleted."));
                return;
            }

            var removed = selected.ToHashSet();
            _allRows = _allRows.Where(row => !removed.Contains(row)).ToList();
            ApplyFilter();
            Ui.SetSummary(_summary, message);
            // Success uses a toast; modals stay for errors and confirmations.
            string manifestPath = manifest;
            _shell.ShowToast(L10n.T("已移入回收站", "Moved to the Recycle Bin"),
                (L10n.IsEnglish ? $"Moved {paths.Count} items to the Recycle Bin. The restore list has been saved." : $"已删除 {paths.Count} 项，可从回收站还原；清单已保存。"),
                L10n.T("查看清单", "View list"),
                () =>
                {
                    OpResult open = FileOps.Open(manifestPath);
                    if (!open.Success)
                    {
                        _shell.ShowToast(L10n.T("清单打开失败", "Could not open the list"), open.Message, null, null,
                            ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    }
                },
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        });
    }

    private void OnExport(object? sender, EventArgs e)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("CSV 文件|*.csv|所有文件|*.*", "CSV files|*.csv|All files|*.*"),
            FileName = $"diskatlas-cleanup-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var lines = new List<string> { L10n.T("路径,类别,风险,大小(字节),修改时间,建议,规则,是否受保护", "Path,Category,Risk,Size (bytes),Modified,Advice,Rule,Protected") };
            foreach (var row in _allRows)
            {
                lines.Add($"\"{row.Path.Replace("\"", "\"\"")}\",{row.Category},\"{row.RiskLabel}\",{row.Suggestion.Size}," +
                          $"{row.Modified},\"{row.Advice.Replace("\"", "\"\"")}\",{row.Rule},{row.Suggestion.Protected}");
            }
            File.WriteAllLines(dialog.FileName, lines, System.Text.Encoding.UTF8);
            Ui.SetSummary(_summary, L10n.T("已导出", "Exported"), L10n.T("已导出：", "Exported: ") + dialog.FileName);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导出失败：", "Could not export: ") + ex.Message);
        }
    }


    /// <summary>Mode switch: cancels the old scan and saves/restores Rules mode's scroll position.</summary>
    private void SwitchMode(CleanupMode mode)
    {
        if (_mode == mode)
        {
            return;
        }

        if (_mode == CleanupMode.Rules)
        {
            try
            {
                _savedRuleScroll = _grid.RowCount > 0 ? _grid.FirstDisplayedScrollingRowIndex : -1;
            }
            catch
            {
                _savedRuleScroll = -1;
            }
        }

        StopScan();
        CancelFilter();
        _mode = mode;
        _modeSelector.SetSelected(mode);
        _topBar.Visible = mode == CleanupMode.Rules;
        if (_modes is not null) _modes.CommandToolbar.Visible=mode!=CleanupMode.Rules;

        if (mode == CleanupMode.Rules)
        {
            _grid.EmptyIcon = _ruleEmptyIcon;
            _grid.EmptyTitle = _ruleEmptyTitle;
            _grid.EmptySubtitle = _ruleEmptySubtitle;
            Ui.SetRowCount(_grid, Math.Min(_rows.Count, Ui.MaxDisplayRows));
            if (_savedRuleScroll >= 0 && _grid.RowCount > 0)
            {
                try
                {
                    _grid.FirstDisplayedScrollingRowIndex = Math.Min(_savedRuleScroll, _grid.RowCount - 1);
                }
                catch
                {
                }
            }

            UpdateSummary();
            // Cancel the mode scan when switching back; its completion would overwrite the summary text.
            _modes?.CancelScans();
            if (_modesHost is not null)
            {
                _modesHost.Visible = false;
            }

            _ruleHost!.Visible = true;
        }
        else
        {
            // Mode content is created lazily; only the two Fill hosts swap visibility, so grids never overlap.
            Ui.SetRowCount(_grid, 0);
            _ruleHost!.Visible = false;
            EnsureModesControl().ShowMode(mode);
            _modesHost!.Visible = true;
            // Host just went from zero size to visible; lay out now or the first click lands on stale bounds.
            _modes?.ForceRelayout();
        }

        _detailsCommand?.Bind(mode==CleanupMode.Rules ? _details : _modes?.ActiveDetails);
        _grid.Invalidate();
        PerformLayout();
        _modeRow.PerformLayout();
    }

    /// <summary>Builds CleanupModesControl on the first switch to a non-Rules mode.</summary>
    private CleanupModesControl EnsureModesControl()
    {
        if (_modes is not null)
        {
            return _modes;
        }

        var control = new CleanupModesControl(_shell, (shortText, fullText) =>
        {
            if (!IsDisposed && !Disposing && _mode != CleanupMode.Rules)
            {
                Ui.SetSummary(_summary, shortText, fullText);
            }
        })
        {
            Dock = DockStyle.Fill,
        };
        _modes = control;
        _modesHost!.Controls.Add(control);
        if (_commandBand is not null) control.JoinCommandBand(_commandBand);
        return control;
    }

    private void LayoutModeSelector()
    {
        if (_modeSelector.IsDisposed)
        {
            return;
        }

        // Tab strip: 44 logical px plus 8 above and below, scaling with DPI.
        int pill = Math.Max(30, LogicalToDeviceUnits(44));
        int vertical = Math.Max(4, LogicalToDeviceUnits(8));
        var padding = new Padding(_modeRow.Padding.Left, vertical, _modeRow.Padding.Right, vertical);
        if (_modeRow.Padding != padding)
        {
            _modeRow.Padding = padding;
        }

        int rowHeight = pill + vertical * 2;
        if (_modeRow.Height != rowHeight)
        {
            _modeRow.Height = rowHeight;
        }

        // Matching the grid card's 14px padding aligns the track with the card edges.
        int width = Math.Max(120, _modeRow.ClientSize.Width - _modeRow.Padding.Horizontal);
        _modeSelector.SetBounds(_modeRow.Padding.Left, _modeRow.Padding.Top,
            width, Math.Max(28, _modeRow.ClientSize.Height - _modeRow.Padding.Vertical));
    }

    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        _header.FitToTheme();
        _topBar.BackColor = theme.Background;
        _topBar.Invalidate();
        _gridCard.BackColor = theme.Surface;
        _gridCard.Invalidate();
        _details?.ApplyTheme();
        _summary.BackColor = theme.Background;
        _summary.ForeColor = theme.TextSecondary;
        _summary.Font = theme.FontCaption;

        _riskFilter.BackColor = theme.Surface;
        _riskFilter.ForeColor = theme.TextPrimary;

        _textFilter.ApplyTheme();
        _pickFolder.Font = theme.FontCaption;
        _pickFolder.Invalidate();

        _modeRow.BackColor = theme.Background;
        _modeSelector.ApplyTheme(theme);
        LayoutModeSelector();

        if (_ruleHost is not null)
        {
            _ruleHost.BackColor = theme.Background;
        }

        if (_modesHost is not null)
        {
            _modesHost.BackColor = theme.Background;
        }

        _modes?.ApplyTheme();

        Ui.StyleGrid(_grid, theme);

        // StyleGrid leaves the grid read-only + EditProgrammatically, so check boxes cannot be toggled; use EnableEditing.
        if (_selectColumnIndex >= 0)
        {
            Ui.EnableEditing(_grid, _grid.Columns[_selectColumnIndex]);
            // Risk is a computed read-only label, not a TextBox editor. A native editor
            // covering the current risk cell would hide its badge and row selection.
            _grid.Columns["risk"]!.ReadOnly = true;
        }
        NightPageCards.RefreshOn(this);
    }

    private sealed class CandidateVm : IRiskRow
    {
        public bool Selected { get; set; }
        public required CleanupSuggestion Suggestion { get; init; }

        long IRowTarget.Size => Suggestion.Size;
        char IRowTarget.Letter => Suggestion.Letter;
        bool IRowTarget.IsDirectory => Suggestion.IsDirectory;
        int IRowTarget.NodeIndex => Suggestion.NodeIndex;
        bool IRiskRow.Protected => Suggestion.Protected;

        RiskLevel IRiskRow.Risk
        {
            get => Suggestion.Risk;
            set => Suggestion.Risk = value;
        }

        public string Path => Suggestion.Path;
        public string Category => RuleLabels.Display(Suggestion.Category);
        public string RiskLabel => RiskLevels.Label(Suggestion.Risk);
        public string Size => Suggestion.IsDirectory ? "—" : Ui.FormatSize(Suggestion.Size);
        public string Modified => Ui.FormatFileTime(Suggestion.Modified);
        public string Advice => RuleLabels.Display(Suggestion.Advice);
        public string Rule => RuleLabels.Display(Suggestion.Rule);

        public static CandidateVm From(CleanupSuggestion suggestion) => new() { Suggestion = suggestion };
    }
}
