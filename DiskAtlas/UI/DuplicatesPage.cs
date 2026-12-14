using DiskAtlas.Core;
using DiskAtlas.Core.Rules;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Duplicate file analysis page; exact and near-duplicate groups share one grid and delete flow.</summary>
public sealed class DuplicatesPage : UserControl
{
    private readonly AppShell _shell;
    private readonly IndexService _service;
    private bool _loadingOptions;

    private readonly PageHeader _header = new();
    private readonly FlowLayoutPanel _topBar = new();
    private readonly FluentButton _scan = new();
    private readonly FluentButton _cancel = new();
    private readonly FluentButton _checkNonKeep = new();
    private readonly FluentButton _delete = new();
    private readonly FluentButton _export = new();
    private readonly ThemedComboBox _minSize = new(){AccessibleName=L10n.T("最小文件大小", "Minimum file size")};
    private readonly ThemedComboBox _keepStrategy = new(){AccessibleName=L10n.T("保留策略", "Keep preference")};
    private readonly ThemedComboBox _similarScope = new(){AccessibleName=L10n.T("相似分析范围", "Similar image limit")};
    private readonly FluentButton _checkAllGroups = new();
    private readonly PageStatusLabel _summary = new();
    internal PageStatusLabel PageSummary => _summary;
    private Ui.FollowToolTip? _summaryTip;

    private readonly SplitContainer _split = new();
    private readonly Panel _splitHost = new();

    private DetailsPanelHost? _details;
    private DetailsHeaderCommand? _detailsCommand;
    private readonly CardPanel _groupCard = new() { Name = "DuplicateGroupsCard", Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _groupBody = new() { Name = "DuplicateGroupBody", Dock = DockStyle.Fill };
    private readonly CardPanel _fileCard = new() { Name = "DuplicateFilesCard", Dock = DockStyle.Fill, Padding = new Padding(1) };
    private bool _initialSplitChosen;
    private readonly BufferedGrid _groups = new();

    private readonly Panel _fileHeader = new();
    private readonly Label _fileHeaderLabel = new();
    private readonly BufferedGrid _files = new() { JoinedHeader = true };

    private List<GroupVm> _groupRows = new();
    private List<GroupVm>? _previewRows;
    private readonly List<FileVm> _fileRows = new();

    private CancellationTokenSource? _cts;
    private List<DuplicateGroup> _found = new();
    private bool _loadingFiles;
    private int _fileSelectColumnIndex = -1;
    private RowActionMenu? _rowMenu;
    private bool _autoScanTried;
    private bool _waitingForIndex;

    private readonly HashSet<DuplicateGroup> _approximate = new(ReferenceEqualityComparer.Instance);

    /// <summary>Checked copies across all groups; group switches must not drop selections.</summary>
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);

    private KeepStrategy SelectedStrategy() => _keepStrategy.SelectedIndex switch
    {
        1 => KeepStrategy.Newest,
        2 => KeepStrategy.Earliest,
        3 => KeepStrategy.ShortestPath,
        4 => KeepStrategy.LargestSize,
        _ => KeepStrategy.PathOrder,
    };

    /// <summary>Max near-match candidates; 0 disables near-duplicate scanning.</summary>
    private int SimilarLimit() => _similarScope.SelectedIndex switch
    {
        1 => 500,
        2 => 2000,
        _ => 0,
    };

    private RowActionMenu RowMenu => _rowMenu ??= new RowActionMenu(
        this, _shell, SelectedFileTargets, null, null, text => _summary.Text = text,
        overlayProvider: () => Band);

    private IReadOnlyList<IRowTarget> SelectedFileTargets() =>
        _files.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => r.Index)
            .Where(i => i >= 0 && i < _fileRows.Count)
            .Select(i => (IRowTarget)_fileRows[i])
            .ToList();

    public DuplicatesPage(AppShell shell)
    {
        _shell = shell;
        _service = shell.Service;
        VisibleChanged += (_, _) => { if (Visible) ResumePendingScan(); };
        Disposed += (_, _) =>
        {
            EndIndexWait();
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        };
        DoubleBuffered = true;
        BuildLayout();
        RestoreOptions();
        ApplyTheme();
    }

    /// <summary>Restores the saved keep strategy and near-match level once, during construction.</summary>
    private void RestoreOptions()
    {
        _loadingOptions = true;
        try
        {
            _keepStrategy.SelectedIndex = Math.Clamp(_shell.Config.DuplicateKeepStrategy, 0, _keepStrategy.Items.Count - 1);
            _similarScope.SelectedIndex = _shell.Config.DuplicateSimilarLimit switch
            {
                >= 2000 => 2,
                > 0 => 1,
                _ => 0,
            };
        }
        finally
        {
            _loadingOptions = false;
        }
    }

    /// <summary>dHash Hamming distance threshold (0-16).</summary>
    private int SimilarDistance() => Math.Clamp(_shell.Config.SimilarImageDistance, 0, 16);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        (_detailsCommand?.TryShortcut(keyData) ?? false) || base.ProcessCmdKey(ref msg,keyData);

    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("重复文件", "Duplicates");
        _header.Subtitle = L10n.T("按大小筛选，大文件分段采样，完整 SHA-256 确认；可选近似图片比对和保留策略", "Compare file sizes, sample large files and verify with SHA-256. Optionally check for similar images.");
        _header.Padding = new Padding(18, 12, 18, 6);

        _topBar.Dock = DockStyle.Top;
        _topBar.AutoSize = true;
        _topBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _topBar.WrapContents = true;
        _topBar.Padding = new Padding(16, 10, 16, 10);
        _topBar.BackColor = _shell.Theme.Background;

        _minSize.Height = 32;
        _minSize.Margin = new Padding(0, 0, 12, 6);
        _minSize.Items.AddRange(new object[] { "≥ 1 KB", "≥ 64 KB", "≥ 1 MB", "≥ 16 MB", "≥ 256 MB" });
        _minSize.FitToContent();
        _minSize.SelectedIndex = 2;

        // Keep strategy only changes the recommendation, never the grouping decision.
        _keepStrategy.Height = 32;
        _keepStrategy.Margin = new Padding(0, 0, 12, 6);
        _keepStrategy.DropDownStyle = ComboBoxStyle.DropDownList;
        _keepStrategy.Items.AddRange(new object[]
        {
            L10n.T("建议保留：按路径序", "Keep: First by path"), L10n.T("建议保留：最新修改", "Keep: Newest"), L10n.T("建议保留：最早修改", "Keep: Oldest"),
            L10n.T("建议保留：路径最短", "Keep: Shortest path"), L10n.T("建议保留：体积最大", "Keep: Largest"),
        });
        _keepStrategy.FitToContent();
        _keepStrategy.SelectedIndex = 0;
        _keepStrategy.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingOptions)
            {
                return;
            }

            _shell.Config.DuplicateKeepStrategy = _keepStrategy.SelectedIndex;
            _shell.SaveConfig();
            ApplyKeepStrategy();
        };

        // Near-duplicate (dHash) is opt-in: it reads image data, so it must not run implicitly.
        _similarScope.Height = 32;
        _similarScope.Margin = new Padding(0, 0, 12, 6);
        _similarScope.DropDownStyle = ComboBoxStyle.DropDownList;
        _similarScope.Items.AddRange(new object[]
        {
            L10n.T("近似重复图片：关闭", "Similar images: Off"), L10n.T("近似重复图片：≤ 500 张", "Similar images: Up to 500"), L10n.T("近似重复图片：≤ 2000 张", "Similar images: Up to 2,000"),
        });
        _similarScope.FitToContent();
        _similarScope.SelectedIndex = 0;
        _similarScope.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingOptions)
            {
                return;
            }

            _shell.Config.DuplicateSimilarLimit = SimilarLimit();
            _shell.SaveConfig();
        };

        _scan.Text = L10n.T("扫描重复", "Find duplicates");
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

        // One-click select checks only non-keep copies; the keep copy is never checked.
        _checkNonKeep.Text = L10n.T("勾选非保留副本", "Select copies");
        _checkNonKeep.Height = 32;
        _checkNonKeep.Margin = new Padding(0, 0, 8, 6);
        _checkNonKeep.Tone = FluentButton.ButtonTone.Neutral;
        _checkNonKeep.Cursor = Cursors.Hand;
        _checkNonKeep.Click += OnCheckNonKeep;

        _checkAllGroups.Text = L10n.T("勾选所有组的非保留副本", "Select across groups");
        _checkAllGroups.Height = 32;
        _checkAllGroups.Margin = new Padding(0, 0, 8, 6);
        _checkAllGroups.Tone = FluentButton.ButtonTone.Neutral;
        _checkAllGroups.Cursor = Cursors.Hand;
        _checkAllGroups.Click += OnCheckAllGroups;

        _delete.Text = L10n.T("删除选中副本", "Remove selected");
        _delete.Height = 32;
        _delete.Margin = new Padding(0, 0, 8, 6);
        _delete.Tone = FluentButton.ButtonTone.Danger;
        _delete.Cursor = Cursors.Hand;
        _delete.Click += OnDelete;

        _export.Text = L10n.T("导出清单", "Export");
        _export.Height = 32;
        _export.Margin = new Padding(0, 0, 12, 6);
        _export.Tone = FluentButton.ButtonTone.Neutral;
        _export.Click += OnExport;

        _topBar.Controls.Add(_minSize);
        _topBar.Controls.Add(_keepStrategy);
        _topBar.Controls.Add(_similarScope);
        _topBar.Controls.Add(_scan);
        _topBar.Controls.Add(_cancel);
        _topBar.Controls.Add(_checkNonKeep);
        _topBar.Controls.Add(_checkAllGroups);
        _topBar.Controls.Add(_delete);
        _topBar.Controls.Add(_export);

        _scan.CommandRole = NightCommandRole.Primary;
        foreach (var b in new[] { _cancel, _checkNonKeep, _checkAllGroups, _export })
            b.CommandRole = NightCommandRole.Utility;
        // All commands share the native selector height; WinForms can change it after
        // creating or rescaling a combo HWND.
        foreach (var c in new[] { _minSize, _keepStrategy, _similarScope })
            c.SizeChanged += (_, _) => ApplyCommandMetrics();


        _summary.Parent = this;
        _summary.Dock = DockStyle.Bottom;
        _summary.Padding = new Padding(18, 5, 18, 5);
        _summary.Height = Ui.LineHeight(_shell.Theme.FontCaption, 12);
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _summary.AutoEllipsis = true;
        Ui.SetSummary(_summary, L10n.T("选择最小文件大小后点“扫描重复”", "Set a minimum size and choose Find duplicates"),
            L10n.T("选择最小文件大小后点击“扫描重复”（先筛选相同大小，大文件再分段采样，最后比对完整 SHA-256）", "Choose a minimum file size. DiskAtlas groups by size, samples large files and verifies exact matches with SHA-256."));
        _summaryTip = Ui.UseFollowTip(_summary, () => _summary.Tag as string);

        _split.Dock = DockStyle.Fill;
        _split.Orientation = Orientation.Horizontal;
        _split.SplitterWidth = 6;
        _split.Panel1MinSize = 120;
        _split.Panel2MinSize = 120;

        // Column headings identify the group table directly, without a duplicate caption.
        _groups.Dock = DockStyle.Fill;
        BindGrid(_groups);
        _groups.CellValueNeeded += OnGroupCellValueNeeded;
        _groups.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = L10n.T("重复组", "Group"), FillWeight = 150 });
        _groups.Columns.Add(new DataGridViewTextBoxColumn { Name = "content", HeaderText = L10n.T("重复内容（示例文件）", "Sample file"), FillWeight = 330 });
        _groups.Columns.Add(new DataGridViewTextBoxColumn { Name = "count", HeaderText = L10n.T("副本数", "Copies"), FillWeight = 100 });
        _groups.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = L10n.T("单份大小", "Each"), FillWeight = 110 });
        _groups.Columns.Add(new DataGridViewTextBoxColumn { Name = "savings", HeaderText = L10n.T("可节省空间", "Savings"), FillWeight = 120 });
        _groups.CurrentCellChanged += (_, _) => QueueFileLoad();
        _groups.SelectionChanged += (_, _) =>
        {
            if (_groups.SelectedRows.Count == 0)
            {
                ShowFilesFor(-1);
            }
        };
        _groups.CellDoubleClick += (_, _) => QueueFileLoad();

        _groupBody.Controls.Add(_groups);
        _groupCard.Controls.Add(_groupBody);
        _split.Panel1.Controls.Add(_groupCard);

        // Copies are an independent full-width card, not part of the inspector split.
        _fileHeader.Dock = DockStyle.Top;
        _fileHeader.Paint += (_, e) =>
        {
            int size = LogicalToDeviceUnits(16);
            var icon = new Rectangle(LogicalToDeviceUnits(12), (_fileHeader.Height - size) / 2, size, size);
            Icons.Draw(e.Graphics, AppIcon.Copy, icon, _shell.Theme.Primary, 1.6f);
        };
        _fileHeaderLabel.Text = L10n.T("组内文件清单", "Files in group");
        _fileHeaderLabel.Dock = DockStyle.Fill;
        _fileHeaderLabel.TextAlign = ContentAlignment.MiddleLeft;
        _fileHeaderLabel.AutoEllipsis = true;
        _fileHeader.Controls.Add(_fileHeaderLabel);

        _files.Dock = DockStyle.Fill;
        BindGrid(_files);
        var select = new DataGridViewCheckBoxColumn
        {
            CellTemplate = new CenteredCheckCell(),
            Name = "select",
            HeaderText = L10n.T("删除", "Remove"),
            FillWeight = 60,
            ReadOnly = false,
        };
        select.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        _files.Columns.Add(select);
        _fileSelectColumnIndex = _files.Columns.IndexOf(select);
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "path", HeaderText = L10n.T("完整路径", "Full path"), FillWeight = 480, Tag = 480 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "modified", HeaderText = L10n.T("修改时间", "Modified"), FillWeight = 160 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "keep", HeaderText = L10n.T("保留建议", "Action"), FillWeight = 120 });
        _files.CellValueNeeded += OnFileCellValueNeeded;
        _files.CellParsing += OnFileCellParsing;
        _files.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_files.IsCurrentCellDirty)
            {
                _files.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        _files.CellFormatting += OnFileCellFormatting;
        _files.CellContextMenuStripNeeded += (_, e) => e.ContextMenuStrip = RowMenu.Menu;
        _files.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _fileRows.Count)
            {
                return;
            }

            // Double-click opens the file itself; Ctrl+double-click reveals it, as on the other pages.
            _files.EndEdit();
            if ((Control.ModifierKeys & Keys.Control) != 0)
            {
                RowMenu.OpenLocationsDefault();
            }
            else
            {
                RowMenu.OpenDefault();
            }
        };

        _fileCard.Controls.Add(_files);
        _fileCard.Controls.Add(_fileHeader);
        _split.Panel2.Controls.Add(_fileCard);

        _files.EmptyIcon = AppIcon.File;
        _files.EmptyTitle = L10n.T("选择上方的重复组", "Select a group above");
        _files.EmptySubtitle = L10n.T("这里会列出组内全部副本，并标出建议保留的那一份。", "All copies will appear here, with one marked to keep.");
        _groups.EmptyIcon = AppIcon.Copy;
        _groups.EmptyTitle = L10n.T("尚未扫描", "Not scanned yet");
        _groups.EmptySubtitle = L10n.T("选择最小文件大小后，点左上角“扫描重复”开始比对。", "Set the minimum file size, then choose Find duplicates.");

        // Held as a field so ApplyTheme can repaint it; a local copy kept the construction-time Light color.
        _splitHost.Dock = DockStyle.Fill;
        _splitHost.Padding = new Padding(16, 10, 16, 6);
        _splitHost.BackColor = _shell.Theme.Background;
        _splitHost.Controls.Add(_split);

        _details = new DetailsPanelHost(_shell, _groupBody, () =>
        {
            if (_files.SelectedRows.Count == 0 || _files.SelectedRows[0].Index < 0 ||
                _files.SelectedRows[0].Index >= _fileRows.Count)
            {
                return null;
            }
            return _fileRows[_files.SelectedRows[0].Index].Path;
        });
        _details.TrackRows(_files);
        _detailsCommand = new DetailsHeaderCommand(this, "DuplicatesDetailsToggle");
        _detailsCommand.Bind(_details);
        // Resolve a preview only while visible, including reopening after a group change.
        _details.ToggleStateChanged += (_, open) => { if (open) _details.Refresh(); };
        _files.SelectionChanged += (_, _) => { if (_details.IsVisible) _details.Refresh(); };
        _files.CurrentCellChanged += (_, _) => { if (_details.IsVisible) _details.Refresh(); };

        Controls.Add(_splitHost);
        Controls.Add(_summary);
        Controls.Add(_topBar);
        Controls.Add(_header);

        NightPageCards.Install(this, _header, _topBar).Body(_splitHost);
        // The initial 50/50 split is set once; afterwards the native splitter keeps the user ratio.
        _split.SizeChanged += (_, _) => ChooseInitialSplit();
        _split.HandleCreated += (_, _) => ChooseInitialSplit();
        DpiChangedAfterParent += (_, _) => ApplyCardMetrics();
        ApplyCardMetrics();
        ResumeLayout(true);
    }

    private void ChooseInitialSplit()
    {
        if (_initialSplitChosen || !_split.IsHandleCreated ||
            _split.Height <= _split.Panel1MinSize + _split.Panel2MinSize + _split.SplitterWidth) return;
        _initialSplitChosen = true;
        _split.SplitterDistance = (_split.Height - _split.SplitterWidth) / 2;
    }

    private bool _sizingCommands;
    private void ApplyCommandMetrics()
    {
        if (_sizingCommands || _topBar.Controls.Count < 9 || IsDisposed) return;
        _sizingCommands = true;
        _topBar.SuspendLayout();
        try
        {
            int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));
            int height = Math.Max(D(32), Math.Max(_minSize.Height, Math.Max(_keepStrategy.Height, _similarScope.Height)));
            foreach (Control command in _topBar.Controls)
            {
                // Anchor to the row start: ComboBox reports a taller preferred height than its HWND, so FlowLayoutPanel centering would offset only the buttons.
                command.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                if (command is FluentButton button)
                {
                    button.TabStop = true;
                    button.ContentPadding = 24;
                    if (button.Height != height) button.Height = height;
                    button.FitToContent();
                }
                var margin = new Padding(0, 0, D(8), D(8));
                if (command.Margin != margin) command.Margin = margin;
            }
            var pad = new Padding(_topBar.Padding.Left, D(6), _topBar.Padding.Right, D(2));
            if (_topBar.Padding != pad) _topBar.Padding = pad;
        }
        finally { _topBar.ResumeLayout(true); _sizingCommands = false; }
    }

    private void ApplyCardMetrics()
    {
        int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));
        ApplyCommandMetrics();
        _split.SplitterWidth = D(9);
        _fileHeader.Height = Math.Max(D(32), Ui.MeasureHeight(_fileHeaderLabel.Font) + D(10));
        _fileHeader.Padding = new Padding(D(34), D(2), D(12), 0);
        foreach (var card in new[] { _groupCard, _fileCard })
        {
            if (card.Radius != D(Theme.RadiusCard)) card.Radius = D(Theme.RadiusCard);
            if (card.Padding != new Padding(1)) card.Padding = new Padding(1);
        }
    }

    private static void BindGrid(DataGridView grid)
    {
        grid.BorderStyle = BorderStyle.None;
        grid.VirtualMode = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.ReadOnly = false;
        grid.RowHeadersVisible = false;
        grid.EditMode = DataGridViewEditMode.EditOnEnter;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.AutoGenerateColumns = false;
    }

    private void OnGroupCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        var rows = _previewRows ?? _groupRows;
        if (e.RowIndex < 0 || e.RowIndex >= rows.Count)
        {
            e.Value = string.Empty;
            return;
        }

        var row = rows[e.RowIndex];
        e.Value = _groups.Columns[e.ColumnIndex].Name switch
        {
            "name" => row.Display,
            "content" => row.ContentText,
            "count" => row.CountText,
            "size" => row.SizeText,
            "savings" => row.SavingsText,
            _ => string.Empty,
        };
    }

    private void OnFileCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _fileRows.Count)
        {
            e.Value = e.ColumnIndex == _fileSelectColumnIndex ? false : string.Empty;
            return;
        }

        var row = _fileRows[e.RowIndex];
        if (e.ColumnIndex == _fileSelectColumnIndex)
        {
            e.Value = row.Selected;
            return;
        }

        e.Value = _files.Columns[e.ColumnIndex].Name switch
        {
            "path" => row.Path,
            "modified" => row.Modified,
            "keep" => row.Keep,
            _ => string.Empty,
        };
    }

    private void OnFileCellParsing(object? sender, DataGridViewCellParsingEventArgs e)
    {
        if (e.ColumnIndex != _fileSelectColumnIndex || e.RowIndex < 0 || e.RowIndex >= _fileRows.Count)
        {
            return;
        }

        var row = _fileRows[e.RowIndex];
        bool want = Convert.ToBoolean(e.Value, System.Globalization.CultureInfo.InvariantCulture);

        // Suggested keep copies are never checkable; one click would queue the only copy for deletion.
        if (want && row.IsKeep)
        {
            e.Value = false;
            e.ParsingApplied = true;
            row.Selected = false;
            _selectedPaths.Remove(row.Path);
            _files.InvalidateRow(e.RowIndex);
            Ui.SetSummary(_summary, L10n.T("建议保留项不能勾选", "The recommended copy cannot be selected"),
                (L10n.IsEnglish ? $"This group keeps {row.Path} based on “{DuplicateKeeper.Label(SelectedStrategy())}”. " : $"这一组的保留项是 {row.Path}（按「{DuplicateKeeper.Label(SelectedStrategy())}」推荐）；")
                + L10n.T("要删它请先在上方换保留策略，或直接到检索页删除。", "To remove it, choose another preference or remove it from File search."));
            return;
        }

        row.Selected = want;
        if (want)
        {
            _selectedPaths.Add(row.Path);
        }
        else
        {
            _selectedPaths.Remove(row.Path);
        }

        e.Value = row.Selected;
        e.ParsingApplied = true;
        _files.InvalidateRow(e.RowIndex);
    }

    private void OnFileCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _fileRows.Count) return;
        if (_files.Columns[e.ColumnIndex].Name != "keep") return;
        if (!_fileRows[e.RowIndex].IsKeep) return;

        e.CellStyle!.ForeColor = _shell.Theme.Success;
        e.CellStyle.Font = _shell.Theme.FontBodyMedium;
    }

    private long MinSizeFromCombo() => _minSize.SelectedIndex switch
    {
        0 => 1024,
        1 => 64 * 1024,
        2 => 1024 * 1024,
        3 => 16L * 1024 * 1024,
        4 => 256L * 1024 * 1024,
        _ => 1024 * 1024,
    };

    private void OnScan(object? sender, EventArgs e) => RequestScan(automatic: false);

    private void RequestScan(bool automatic)
    {
        if (_cts != null || _waitingForIndex) return;
        _autoScanTried = true;
        if (!_service.IndexLoaded && (automatic || _service.IsBusy || _service.Phase != IndexPhase.Idle))
        {
            // Some volumes can already be visible while the rest of the index is still loading.
            _waitingForIndex = true;
            _service.Changed += IndexChanged;
            SetBusy(true);
            Ui.SetSummary(_summary, L10n.T("索引就绪后自动开始比对", "Comparison will start when the index is ready"));
            ResumePendingScan();
            return;
        }
        StartScan();
    }

    private void IndexChanged() => ReportUi(ResumePendingScan);

    private void EndIndexWait()
    {
        if (!_waitingForIndex) return;
        _waitingForIndex = false;
        _service.Changed -= IndexChanged;
    }

    private void ResumePendingScan()
    {
        if (!_waitingForIndex || !Visible || IsDisposed) return;
        if (!_service.IndexLoaded)
        {
            if (_service.IsBusy || _service.Phase != IndexPhase.Idle || _service.Status.Length == 0) return;
            EndIndexWait();
            SetBusy(false);
            Ui.SetSummary(_summary, L10n.T("索引未就绪，请重建索引后再扫描", "Rebuild the index before scanning"), _service.Status);
            return;
        }
        EndIndexWait();
        StartScan();
    }

    private void StopScan()
    {
        if (_waitingForIndex)
        {
            EndIndexWait();
            SetBusy(false);
            Ui.SetSummary(_summary, L10n.T("扫描已停止", "Scan stopped"));
            return;
        }
        _cts?.Cancel();
    }

    private async void StartScan()
    {
        if (_service.Engine.VolumeCount == 0)
        {
            _autoScanTried = false;
            SetBusy(false);
            Ui.SetSummary(_summary, L10n.T("索引为空，请先在托盘或设置中“重建索引”。", "The index is empty. Choose Rebuild index from the tray menu or Settings."));
            return;
        }

        var owner = _cts = new CancellationTokenSource();
        SetBusy(true);
        var strategy = SelectedStrategy();
        long minSize = MinSizeFromCombo();
        int similarLimit = SimilarLimit();
        int distance = SimilarDistance();
        var token = owner.Token;
        Ui.SetSummary(_summary, _service.Phase == IndexPhase.Saving
            ? L10n.T("正在保存索引，等待读取文件大小…", "Saving the index before reading file sizes…") : L10n.T("正在筛选相同大小的文件…", "Grouping files by size…"));

        // Only final results enter _found, the source for selection, export and deletion.
        var preview = _found.Count == 0 ? new System.Collections.Concurrent.ConcurrentQueue<GroupVm>() : null;
        var staged = _previewRows = preview == null ? null : new List<GroupVm>(64);
        bool closed = false;
        int verified = 0;
        void FlushPreview()
        {
            if (closed || preview == null || staged == null || _previewRows != staged ||
                token.IsCancellationRequested || _cts != owner || preview.IsEmpty) return;
            while (preview.TryDequeue(out var row)) staged.Add(row);
            Ui.SetRowCount(_groups, staged.Count);
            _groups.Invalidate();
        }
        void Verified(DuplicateGroup group)
        {
            int count = Interlocked.Increment(ref verified);
            if (preview == null || count > 64 || token.IsCancellationRequested) return;
            var row = GroupVm.From(group, count);
            row.Display = L10n.T("已核验", "Verified");
            row.SavingsOverride = Ui.FormatSize(group.Savings);
            preview.Enqueue(row);
            if (count == 1) ReportUi(UpdateProgress);
        }

        var progress = new DuplicateFinder.ScanProgress();
        var images = new DuplicateFinder.ScanProgress();
        bool comparingImages = false, sorting = false, completed = false;
        long lastChange = Environment.TickCount64;
        double lastFraction = -1;
        using var timer = new System.Windows.Forms.Timer { Interval = 160 };
        void CloseProgress()
        {
            if (closed) return;
            closed = true;
            timer.Stop();
            preview?.Clear();
            if (_cts == owner) _previewRows = null;
        }
        void UpdateProgress()
        {
            if (closed || IsDisposed || !Visible || _cts != owner) return;
            if (token.IsCancellationRequested)
            {
                Band.SetLabel(_bandOwner, L10n.T("正在停止比对…", "Stopping comparison…"));
                return;
            }
            var state = progress.Snapshot();
            bool similar = Volatile.Read(ref comparingImages);
            double fraction = similar ? 0.85 + 0.14 * images.Snapshot().Percent
                : Math.Min(0.99, state.Percent / 100 * (similarLimit > 0 ? 0.85 : 1));
            if (fraction != lastFraction)
            {
                lastFraction = fraction;
                lastChange = Environment.TickCount64;
            }
            long stall = (Environment.TickCount64 - lastChange) / 1000;
            string label = Volatile.Read(ref sorting) ? L10n.T("正在整理重复组…", "Organizing groups…")
                : similar ? L10n.T("正在比对近似图片…", "Comparing similar images…")
                : state.Percent < 5 ? L10n.T("正在筛选同大小文件…", "Grouping files by size…")
                : state.Completed == state.Total ? L10n.T("正在整理重复组…", "Organizing groups…")
                : (L10n.IsEnglish ? $"Comparing · {Ui.FormatSize(state.BytesRead)} read" : $"比对中 · 已读 {Ui.FormatSize(state.BytesRead)}");
            if (stall >= 2) label += (L10n.IsEnglish ? $" · Waiting {stall} s" : $" · 等待 {stall} 秒");
            Band.SetLabel(_bandOwner, label);
            if (fraction > 0) Band.SetProgress(_bandOwner, fraction);
            string count = state.Total > 0 ? (L10n.IsEnglish ? $" · {state.Completed:N0}/{state.Total:N0} checked" : $" · 已处理 {state.Completed:N0}/{state.Total:N0} 项") : "";
            Ui.SetSummary(_summary, (L10n.IsEnglish ? $"{label}{count} · Verified groups: {Volatile.Read(ref verified):N0}" : $"{label}{count} · 已核验 {Volatile.Read(ref verified):N0} 组"));
            FlushPreview();
        }
        timer.Tick += (_, _) => UpdateProgress();
        timer.Start();
        try
        {
            var result = await Task.Run(() =>
            {
                using var scan = _shell.Searches.Begin();
                var groups = _service.Duplicates.Find(minSize, progress, token, Verified);

                // Near-duplicate comparison runs only when the user picks a level; it reads every image.
                var approximate = new List<DuplicateGroup>();
                string similarNote = string.Empty;
                if (similarLimit > 0 && !token.IsCancellationRequested)
                {
                    Volatile.Write(ref comparingImages, true);
                    var candidates = ImageSimilarity.CollectCandidates(
                        _service.Engine, minSize, similarLimit, token, out bool truncated);
                    var byPath = new Dictionary<string, ImageCandidate>(StringComparer.OrdinalIgnoreCase);
                    foreach (var candidate in candidates)
                    {
                        byPath.TryAdd(candidate.Path, candidate);
                    }

                    var clusters = ImageSimilarity.GroupSimilar(
                        candidates.Select(candidate => candidate.Path).ToList(),
                        distance,
                        similarLimit,
                        images,
                        token);

                    foreach (var cluster in clusters)
                    {
                        var group = new DuplicateGroup();
                        foreach (string path in cluster.Items)
                        {
                            if (!byPath.TryGetValue(path, out var candidate))
                            {
                                continue;
                            }

                            group.Files.Add(new CleanupSuggestion
                            {
                                Path = candidate.Path,
                                Name = System.IO.Path.GetFileName(candidate.Path),
                                Size = candidate.Size,
                                Modified = candidate.Modified,
                                Letter = candidate.Letter,
                                NodeIndex = candidate.NodeIndex,
                                Category = L10n.T("近似重复图片", "Similar images"),
                                Risk = RiskLevel.Medium,
                                Rule = L10n.T("感知哈希近似", "Perceptual hash"),
                                Advice = L10n.T("画面与保留项近似（非完全一致）", "Visually similar, not identical to the recommended copy"),
                            });
                        }

                        if (group.Files.Count < 2)
                        {
                            continue;
                        }

                        group.Size = group.Files[0].Size;
                        group.Hash = $"dHash:{cluster.RepresentativeHash:X16}";
                        approximate.Add(group);
                    }

                    similarNote = (L10n.IsEnglish ? $"; compared {candidates.Count:N0} images" : $"；近似比对 {candidates.Count:N0} 张")
                        + (truncated ? L10n.T("（候选已达上限，仅比对前一部分图片）", " (limit reached; only the first batch was compared)") : string.Empty)
                        + (ImageSimilarity.LastFailureCount > 0
                            ? (L10n.IsEnglish ? $"; skipped {ImageSimilarity.LastFailureCount} unreadable images" : $"，{ImageSimilarity.LastFailureCount} 张读图失败已跳过") : string.Empty);
                }

                token.ThrowIfCancellationRequested();
                Volatile.Write(ref sorting, true);
                int exactCount = groups.Count;
                groups.AddRange(approximate);
                var rows = new List<GroupVm>(groups.Count);
                for (int i = 0; i < groups.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    bool similar = i >= exactCount;
                    DuplicateKeeper.Apply(groups[i], strategy, similar);
                    rows.Add(GroupVm.From(groups[i], i + 1, similar));
                }

                return (groups, approximate, rows, exactCount, similarNote);
            }, token);

            CloseProgress();
            if (IsDisposed || _cts != owner) return;
            token.ThrowIfCancellationRequested();
            _approximate.Clear();
            _approximate.UnionWith(result.approximate);
            _selectedPaths.Clear();
            _found = result.groups;
            _groupRows = result.rows;
            ShowFilesFor(-1);
            // Cap the grid, not the underlying result set.
            Ui.SetRowCount(_groups, Math.Min(_groupRows.Count, Ui.MaxDisplayRows));
            if (_groups.RowCount > 0)
            {
                // Replacing a preview with the same row count raises no CurrentCellChanged.
                _groups.CurrentCell = _groups[0, 0];
                _groups.Rows[0].Selected = true;
                QueueFileLoad();
            }
            _groups.Invalidate();

            long savings = _found.Sum(g => g.Savings);
            int approxCount = result.approximate.Count;
            Ui.SetSummary(_summary,
                (L10n.IsEnglish ? $"Exact groups: {result.exactCount:N0}" : $"{result.exactCount:N0} 组精确重复") + (approxCount > 0 ? (L10n.IsEnglish ? $" · Similar groups: {approxCount:N0}" : $" · {approxCount:N0} 组画面近似") : string.Empty) +
                (L10n.IsEnglish ? $" · Reclaimable: {Ui.FormatSize(savings)}" : $" · 可释放 {Ui.FormatSize(savings)}"),
                (L10n.IsEnglish ? $"Exact groups: {result.exactCount:N0} · Similar image groups: {approxCount:N0}" : $"共 {result.exactCount:N0} 组内容完全一致、{approxCount:N0} 组画面近似")
                + result.similarNote +
                (L10n.IsEnglish ? $". Keep: {DuplicateKeeper.Label(SelectedStrategy())}. Reclaimable: {Ui.FormatSize(savings)}. " : $"；按「{DuplicateKeeper.Label(SelectedStrategy())}」推荐保留项，可释放空间：{Ui.FormatSize(savings)}。")
                + L10n.T("近似重复只按画面指纹判断，可能包含缩略图/调色后的不同版本，删除前请看一眼明细。", "Review similar images before removal. Thumbnails and edits can share a visual fingerprint."));
            completed = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!IsDisposed && _cts == owner) Ui.SetSummary(_summary, L10n.T("扫描已停止", "Scan stopped"));
        }
        catch (Exception ex)
        {
            if (!IsDisposed && _cts == owner) Ui.SetSummary(_summary, L10n.T("扫描失败", "Scan failed"), L10n.T("扫描失败：", "Scan failed: ") + ex.Message);
        }
        finally
        {
            CloseProgress();
            if (!IsDisposed && _cts == owner) SetBusy(false, completed);
        }
    }

    /// <summary>Marshals progress text to the UI thread; drops it silently when disposed.</summary>
    private void ReportUi(Action update)
    {
        try
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (InvokeRequired) BeginInvoke(update);
            else update();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>Recomputes each group's keep copy; a newly suggested keep copy is unchecked automatically.</summary>
    private void ApplyKeepStrategy(bool raiseSummary = true)
    {
        KeepStrategy strategy = SelectedStrategy();
        long savings = 0;
        foreach (var group in _found)
        {
            var keep = DuplicateKeeper.Apply(group, strategy, _approximate.Contains(group));
            savings += group.Savings;
            if (keep is not null)
            {
                _selectedPaths.Remove(keep.Path);
            }
        }

        for (int i = 0; i < _groupRows.Count && i < _found.Count; i++)
        {
            _groupRows[i].Group = _found[i];
            _groupRows[i].SavingsOverride = Ui.FormatSize(_found[i].Savings);
        }

        int current = _groups.CurrentRow?.Index ?? -1;
        ShowFilesFor(current);
        _groups.Invalidate();

        if (raiseSummary && _found.Count > 0)
        {
            Ui.SetSummary(_summary,
                (L10n.IsEnglish ? $"Keep: {DuplicateKeeper.Label(strategy)} · Reclaimable: {Ui.FormatSize(savings)}" : $"保留策略：{DuplicateKeeper.Label(strategy)} · 可释放 {Ui.FormatSize(savings)}"),
                (L10n.IsEnglish ? $"Kept copies now follow “{DuplicateKeeper.Label(strategy)}”. Groups are unchanged. Reclaimable: {Ui.FormatSize(savings)}. " : $"已按「{DuplicateKeeper.Label(strategy)}」重新推荐保留项（分组判定未变），合计可释放 {Ui.FormatSize(savings)}；")
                + L10n.T("勾选集合里若有新的保留项已自动取消勾选。", "Newly recommended copies have been deselected."));
        }
    }

    /// <summary>Checks every non-keep copy in the current group and reports count and size.</summary>
    private void OnCheckNonKeep(object? sender, EventArgs e)
    {
        if (_fileRows.Count == 0)
        {
            Ui.SetSummary(_summary, L10n.T("先在上方选择一个重复组，再一键勾选非保留副本", "Select a group before choosing its extra copies."));
            return;
        }

        int checkedNow = 0;
        long bytes = 0;
        foreach (var row in _fileRows)
        {
            if (row.IsKeep || row.Selected)
            {
                continue;
            }

            row.Selected = true;
            _selectedPaths.Add(row.Path);
            checkedNow++;
            bytes += row.File.Size;
        }

        _files.Invalidate();
        Ui.SetSummary(_summary,
            checkedNow > 0
                ? (L10n.IsEnglish ? $"Added {checkedNow} copies ({Ui.FormatSize(bytes)}) · Selected: {_selectedPaths.Count:N0}" : $"已勾选 {checkedNow} 个非保留副本（{Ui.FormatSize(bytes)}），建议保留项未勾选 · 当前共勾 {_selectedPaths.Count:N0} 项")
                : L10n.T("当前组没有未勾选的非保留副本（保留项默认不勾）", "All extra copies in this group are selected."),
            checkedNow > 0
                ? (L10n.IsEnglish ? $"Selected {checkedNow} extra copies in this group ({Ui.FormatSize(bytes)}). Total across groups: {_selectedPaths.Count:N0}. " : $"本组已勾选 {checkedNow} 个非保留副本，合计 {Ui.FormatSize(bytes)}；连同其它组当前共勾 {_selectedPaths.Count:N0} 项，")
                  + L10n.T("“建议保留”的一份保持未勾选，点“删除选中副本”会一次处理所有组里勾选的副本", "The recommended copy is excluded. Remove selected applies to all groups.")
                : L10n.T("当前组内除建议保留项外都已勾选", "All copies except the recommended one are selected in this group."));
    }

    /// <summary>Checks every non-keep copy across all groups.</summary>
    private void OnCheckAllGroups(object? sender, EventArgs e)
    {
        if (_found.Count == 0)
        {
            Ui.SetSummary(_summary, L10n.T("还没有扫描结果：先点左上角“扫描重复”", "Choose Find duplicates to begin."));
            return;
        }

        int added = 0;
        long bytes = 0;
        foreach (var group in _found)
        {
            foreach (var file in group.Files)
            {
                if (ReferenceEquals(group.Keep, file) || _selectedPaths.Contains(file.Path))
                {
                    continue;
                }

                _selectedPaths.Add(file.Path);
                added++;
                bytes += file.Size;
            }
        }

        int current = _groups.CurrentRow?.Index ?? -1;
        ShowFilesFor(current);
        Ui.SetSummary(_summary,
            added > 0
                ? (L10n.IsEnglish ? $"Selected copies across {_found.Count:N0} groups · Added {added:N0} ({Ui.FormatSize(bytes)})" : $"已勾选全部 {_found.Count:N0} 组的非保留副本：新增 {added:N0} 项（{Ui.FormatSize(bytes)}）")
                : (L10n.IsEnglish ? $"All extra copies selected: {_selectedPaths.Count:N0}" : $"所有组的非保留副本都已勾选（共 {_selectedPaths.Count:N0} 项）"),
            added > 0
                ? (L10n.IsEnglish ? $"Added {added:N0} copies ({Ui.FormatSize(bytes)}). Each group keeps one copy based on “{DuplicateKeeper.Label(SelectedStrategy())}”. " : $"跨组勾选新增 {added:N0} 项、合计 {Ui.FormatSize(bytes)}；每组按「{DuplicateKeeper.Label(SelectedStrategy())}」")
                  + L10n.T("保留一份未勾选。“删除选中副本”会一次处理所有组的勾选项，删除前请确认清单", "Review the selection before removal. Remove selected applies to all groups.")
                : (L10n.IsEnglish ? $"Remove selected sends {_selectedPaths.Count:N0} items to the Recycle Bin." : $"当前共 {_selectedPaths.Count:N0} 项待删，点“删除选中副本”进回收站"));
    }

    internal void EnsureAutoScan()
    {
        if (_autoScanTried || _found.Count > 0 || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (!IsDisposed && Visible && !_autoScanTried) RequestScan(automatic: true);
        });
    }

    private void SetBusy(bool busy, bool completed = false)
    {
        Band.ShowStop = busy;
        _scan.Enabled = !busy;
        _minSize.Enabled = !busy;
        _export.Enabled = !busy;
        _cancel.Enabled = busy;
        _delete.Enabled = !busy;
        _checkNonKeep.Enabled = !busy;
        _checkAllGroups.Enabled = !busy;
        _keepStrategy.Enabled = !busy;
        _similarScope.Enabled = !busy;
        // Overlay instead of a wait cursor; the page stays interactive during the scan.
        if (busy)
        {
            string label = _waitingForIndex ? L10n.T("正在等待索引就绪…", "Waiting for the index…") : L10n.T("正在比对重复内容…", "Comparing file contents…");
            _groups.EmptyTitle = label;
            _groups.EmptySubtitle = L10n.T("完整校验通过的重复组会先在这里显示。", "Verified groups will appear here first.");
            if (_found.Count == 0)
            {
                _files.EmptyTitle = L10n.T("比对完成后可查看组内文件", "Group contents appear after comparison");
                _files.EmptySubtitle = L10n.T("扫描期间仅预览前 64 组已确认的结果。", "While scanning, only the first 64 verified groups are shown.");
                _files.Invalidate();
            }
            _groups.Invalidate();
            Band.Begin(_bandOwner, label);
        }
        else
        {
            _cts?.Dispose();
            _cts = null;
            Band.End(_bandOwner);
            if (_found.Count == 0 && (_groupRows.Count != 0 || _groups.RowCount != 0))
            {
                _groupRows.Clear();
                Ui.SetRowCount(_groups, 0);
            }
            _groups.EmptyTitle = completed ? L10n.T("暂无重复组", "No duplicate groups") : L10n.T("尚未完成扫描", "Scan incomplete");
            _groups.EmptySubtitle = L10n.T("可调整最小文件大小后重新扫描。", "Try a different minimum file size and scan again.");
            _files.EmptyTitle = L10n.T("选择上方的重复组", "Select a group above");
            _files.EmptySubtitle = L10n.T("这里会列出组内全部副本，并标出建议保留的那一份。", "All copies will appear here, with one marked to keep.");
            _groups.Invalidate();
            _files.Invalidate();
        }
    }

    private SearchProgressBand Band => _band ??= CreateBand();

    private SearchProgressBand CreateBand()
    {
        var band = Ui.AttachProgressBand(_groups.Parent ?? this, _groups);
        band.ShowStop = false;
        band.StopRequested += StopScan;
        return band;
    }
    private SearchProgressBand? _band;
    private readonly object _bandOwner = new();

    /// <summary>Coalesces repeated selection changes into one load on the next message loop.</summary>
    private void QueueFileLoad()
    {
        if (_loadingFiles || !IsHandleCreated)
        {
            return;
        }

        _loadingFiles = true;
        BeginInvoke(() =>
        {
            try
            {
                int index = _groups.CurrentRow?.Index ?? -1;
                ShowFilesFor(index);
            }
            finally
            {
                _loadingFiles = false;
            }
        });
    }

    private void ShowFilesFor(int groupIndex)
    {
        _fileRows.Clear();
        if (groupIndex >= 0 && groupIndex < _found.Count)
        {
            var group = _found[groupIndex];
            _fileRows.Capacity = group.Files.Count;
            foreach (var file in group.Files)
            {
                // _selectedPaths is the authority for checks; group and strategy changes preserve them.
                _fileRows.Add(FileVm.From(file,
                    ReferenceEquals(group.Keep, file),
                    _selectedPaths.Contains(file.Path)));
            }
        }

        // Full list stays in _fileRows; the grid draws only Ui.MaxDisplayRows rows.
        _fileHeaderLabel.Text = _fileRows.Count == 0
            ? L10n.T("组内文件清单", "Files in group") : (L10n.IsEnglish ? $"Files in group · {_fileRows.Count:N0}" : $"组内文件清单 · {_fileRows.Count:N0} 份");
        Ui.SetRowCount(_files, Math.Min(_fileRows.Count, Ui.MaxDisplayRows));
        _files.Invalidate();
        // Two groups can have the same number of copies: the native grid can keep the
        // same current-cell index without firing a selection event for the new path.
        if (_details?.IsVisible == true) _details.Refresh();
    }

    private void OnDelete(object? sender, EventArgs e)
    {
        // Delete target = checked set intersect current scan, excluding suggested keep copies.
        var targets = new List<CleanupSuggestion>();
        var verify = new Dictionary<string,(long Size,string Hash)>(StringComparer.OrdinalIgnoreCase);
        var keepers = _found.Where(g=>g.Keep!=null).Select(g=>g.Keep!.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _found)
        {
            foreach (var file in group.Files)
            {
                if (!ReferenceEquals(group.Keep, file) && _selectedPaths.Contains(file.Path))
                {
                    if (keepers.Contains(file.Path)) continue;
                    if (!_approximate.Contains(group) && group.Keep != null)
                    {
                        verify[group.Keep.Path]=(group.Size,group.Hash);
                        verify[file.Path]=(group.Size,group.Hash);
                    }
                    targets.Add(file);
                }
            }
        }

        targets = targets
            .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (targets.Count == 0)
        {
            Ui.ShowInfo(this, L10n.T("请在下方列表中勾选要删除的重复副本（保留项默认未勾选）。", "Select the copies to remove in the lower list. The recommended copy is excluded."));
            return;
        }

        long size = targets.Sum(f => f.Size);
        var result = Ui.Confirm(this, L10n.T("删除确认", "Confirm removal"),
            (L10n.IsEnglish ? $"Move {targets.Count} duplicate copies ({Ui.FormatSize(size)}) to the Recycle Bin?\n\n" : $"即将移入回收站 {targets.Count} 个重复副本，合计 {Ui.FormatSize(size)}。\n\n")
            + L10n.T("所有删除均进入 Windows 回收站，安全可恢复。\n", "You can restore these files from the Windows Recycle Bin.\n")
            + L10n.T("· 覆盖所有分组里勾选的副本（不只当前选中的那一组）；\n", "· This applies to selections in every group, not just the current group.\n")
            + L10n.T("· 每组按当前保留策略留下的那一份不会被删。\n\n是否继续？", "· The recommended copy in each group will stay in place.\n\nContinue?"));
        if (result != DialogResult.Yes) return;

        var paths = targets.Select(f => f.Path).ToList();
        OpResult deleteResult = null!;

        // Recycle and index removal run off the UI thread.
        Ui.RunBackground(this, Band, new object(), (L10n.IsEnglish ? $"Moving {paths.Count} items to the Recycle Bin…" : $"移入回收站（{paths.Count} 项）…"), () =>
        {
            foreach (var (path,expected) in verify)
            {
                if (DuplicateFinder.StillMatches(path,expected.Size,expected.Hash)) continue;
                deleteResult = OpResult.Fail(L10n.T("保留项或副本已变化或不可读，本次未删除任何文件。请重新扫描。", "A file changed or could not be read. Nothing was removed. Scan again."));
                deleteResult.Failed.Add(path);
                return deleteResult.Message;
            }
            deleteResult = FileOps.RecycleToBin(paths);
            _service.Operations.Record(L10n.T("删除重复文件", "Remove duplicates"), (L10n.IsEnglish ? $"{paths.Count} items" : $"{paths.Count} 项"),
                deleteResult.Success ? "成功" : "部分失败", string.Join(" | ", deleteResult.Failed));

            if (!deleteResult.Success)
            {
                return L10n.T("删除失败：", "Could not remove: ") + deleteResult.Message;
            }

            foreach (var file in targets)
            {
                char letter = file.Letter;
                _service.Engine.RemoveUnder(letter, file.Path);
            }

            return (L10n.IsEnglish ? $"Moved {targets.Count} copies to the Recycle Bin" : $"已删除 {targets.Count} 个副本至回收站");
        }, message =>
        {
            if (!deleteResult.Success)
            {
                Ui.ShowError(this, L10n.T("删除失败：", "Could not remove: ") + deleteResult.Message + Environment.NewLine +
                                     string.Join(Environment.NewLine, deleteResult.Failed.Take(10)));
                return;
            }

            foreach (var path in paths)
            {
                _selectedPaths.Remove(path);
            }

            RebuildGroupRows();
            Ui.SetSummary(_summary, message,
                message + (L10n.IsEnglish ? $". You can restore all {paths.Count} copies from the deletion list in Logs." : $"；已删除的 {paths.Count} 个副本进入回收站，可在日志页「从删除清单还原」整体回滚。"));
        });
    }

    /// <summary>Rebuilds both lists after deletion; groups with fewer than two copies disappear.</summary>
    private void RebuildGroupRows()
    {
        var survivors = new List<DuplicateGroup>();
        foreach (var group in _found)
        {
            group.Files.RemoveAll(file => _selectedPaths.Contains(file.Path) && !ReferenceEquals(group.Keep, file));
            if (group.Files.Count < 2)
            {
                _approximate.Remove(group);
                continue;
            }

            if (group.Keep is null || !group.Files.Contains(group.Keep))
            {
                DuplicateKeeper.Apply(group, SelectedStrategy(), _approximate.Contains(group));
            }

            group.Savings = _approximate.Contains(group)
                ? Math.Max(0, group.Files.Sum(file => file.Size) - (group.Keep?.Size ?? group.Size))
                : group.Size * (group.Files.Count - 1);
            survivors.Add(group);
        }

        _found = survivors;
        _groupRows.Clear();
        int index = 1;
        foreach (var group in survivors)
        {
            _groupRows.Add(GroupVm.From(group, index++, _approximate.Contains(group)));
        }

        int current = _groups.CurrentRow?.Index ?? -1;
        Ui.SetRowCount(_groups, Math.Min(_groupRows.Count, Ui.MaxDisplayRows));
        _groups.ClearSelection();
        _groups.Invalidate();
        ShowFilesFor(current >= 0 && current < survivors.Count ? current : -1);
    }

    private void OnExport(object? sender, EventArgs e)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("CSV 文件|*.csv|所有文件|*.*", "CSV files|*.csv|All files|*.*"),
            FileName = $"diskatlas-duplicates-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var lines = new List<string> { L10n.T("重复组,文件路径,大小(字节),建议保留,副本数,可节省(字节)", "Group,Path,Size (bytes),Keep,Copies,Savings (bytes)") };
            int index = 1;
            foreach (var group in _found)
            {
                foreach (var file in group.Files)
                {
                    lines.Add($"{index},\"{file.Path.Replace("\"", "\"\"")}\",{file.Size},{ReferenceEquals(group.Keep, file)},{group.Files.Count},{group.Size}");
                }
                index++;
            }
            File.WriteAllLines(dialog.FileName, lines, System.Text.Encoding.UTF8);
            Ui.SetSummary(_summary, L10n.T("已导出", "Exported"), L10n.T("已导出：", "Exported: ") + dialog.FileName);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导出失败：", "Could not export: ") + ex.Message);
        }
    }

    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        _header.FitToTheme();
        _topBar.BackColor = theme.Background;
        _topBar.Invalidate();

        _groupCard.BackColor = _groupBody.BackColor = _fileCard.BackColor = theme.Surface;

        _fileHeader.BackColor = _fileHeaderLabel.BackColor = theme.HeaderSurface;
        _fileHeader.Invalidate();
        _fileHeaderLabel.ForeColor = theme.TextPrimary;
        _fileHeaderLabel.Font = theme.FontBodyMedium;

        _minSize.BackColor = theme.Surface;
        _minSize.ForeColor = theme.TextPrimary;
        _keepStrategy.BackColor = theme.Surface;
        _keepStrategy.ForeColor = theme.TextPrimary;
        _similarScope.BackColor = theme.Surface;
        _similarScope.ForeColor = theme.TextPrimary;

        _summary.BackColor = theme.Background;
        _summary.ForeColor = theme.TextSecondary;
        _summary.Font = theme.FontCaption;

        _split.BackColor = theme.Background;
        _split.Panel1.BackColor = theme.Background;
        _split.Panel2.BackColor = theme.Background;
        _details?.ApplyTheme();

        // Repaints the split host background; the construction-time color would stay Light in Dark.
        _splitHost.BackColor = theme.Background;
        _splitHost.Invalidate();

        NightPageCards.RefreshOn(this);
        ApplyCardMetrics();
        Ui.StyleGrid(_groups, theme);
        Ui.StyleGrid(_files, theme);
        _files.Columns[_fileSelectColumnIndex].Width = LogicalToDeviceUnits(L10n.IsEnglish ? 80 : 68);

        // StyleGrid sets ReadOnly + EditProgrammatically, which blocks check boxes; use EnableEditing.
        if (_fileSelectColumnIndex >= 0)
        {
            Ui.EnableEditing(_files, _files.Columns[_fileSelectColumnIndex]);
        }
    }

    private sealed class GroupVm
    {
        public DuplicateGroup Group { get; set; } = new();
        public string Display { get; set; } = string.Empty;

        /// <summary>Savings recomputed after a keep-strategy change; overrides Group.Savings.</summary>
        public string SavingsOverride { get; set; } = string.Empty;

        /// <summary>Sample name, extension and common folder of the duplicate set.</summary>
        public string ContentText { get; set; } = string.Empty;
        public string CountText => Group.Files.Count == 0 ? "0" : (L10n.IsEnglish ? $"{Group.Files.Count}" : $"{Group.Files.Count} 份");
        public string SizeText => Ui.FormatSize(Group.Size);
        public string SavingsText => SavingsOverride.Length > 0 ? SavingsOverride : Ui.FormatSize(Group.Savings);

        public static GroupVm From(DuplicateGroup group, int index, bool approximate = false)
        {
            var first = group.Files.Count > 0 ? group.Files[0] : null;
            string name = first?.Name ?? L10n.T("(空组)", "(Empty group)");
            string ext = string.IsNullOrEmpty(first?.Path)
                ? string.Empty
                : System.IO.Path.GetExtension(first.Path).TrimStart('.').ToUpperInvariant();
            string dir = string.IsNullOrEmpty(first?.Path)
                ? string.Empty
                : (System.IO.Path.GetDirectoryName(first.Path) ?? string.Empty);
            if (dir.Length > 58)
            {
                dir = "…" + dir[^55..];
            }

            string content = ext.Length > 0 ? (L10n.IsEnglish ? $"{name} ({ext} file)" : $"{name}（{ext} 文件）") : name;
            if (dir.Length > 0)
            {
                content += L10n.T(" · 常见于 ", " · Folder: ") + dir;
            }

            if (approximate)
            {
                content = L10n.T("画面近似 · ", "Similar image · ") + content;
            }

            return new GroupVm
            {
                Group = group,
                // "≈" marks a perceptual-hash group rather than an exact content match.
                Display = approximate ? $"≈#{index:D3}" : $"#{index:D3}",
                ContentText = content,
            };
        }
    }

    private sealed class FileVm : IRiskRow
    {
        public bool Selected { get; set; }
        public CleanupSuggestion File { get; set; } = new();

        long IRowTarget.Size => File.Size;
        char IRowTarget.Letter => File.Letter;
        bool IRowTarget.IsDirectory => File.IsDirectory;
        int IRowTarget.NodeIndex => File.NodeIndex;
        bool IRiskRow.Protected => File.Protected;

        RiskLevel IRiskRow.Risk
        {
            get => File.Risk;
            set => File.Risk = value;
        }
        public string Path => File.Path;
        public string Modified => Ui.FormatFileTime(File.Modified);
        public string Keep => IsKeep ? L10n.T("建议保留", "Keep") : L10n.T("副本", "Copy");
        public bool IsKeep { get; set; }

        public static FileVm From(CleanupSuggestion file, bool keep, bool selected = false) => new()
        {
            File = file,
            IsKeep = keep,
            Selected = selected && !keep,
        };
    }
}
