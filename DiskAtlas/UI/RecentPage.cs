using DiskAtlas.Core;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

public sealed class RecentPage : ResultGridPage
{
    private readonly TableLayoutPanel _topLayout = new();
    private readonly PageHeader _header = new();
    private readonly CardPanel _gridCard = new();

    private DetailsPanelHost? _details;
    private DetailsHeaderCommand? _detailsCommand;
    // Chips and the date block are indivisible panels; the outer row does the wrapping.
    private readonly FlowLayoutPanel _timeRow = new();
    private readonly FlowLayoutPanel _chipContainer = new();
    private readonly FlowLayoutPanel _optionsRow = new();
    private readonly CalendarField _from;
    private readonly CalendarField _to;
    private readonly InlineLabel _fromLabel;
    private readonly InlineLabel _toLabel;
    private readonly FluentButton _applyCustom = new();
    private readonly ThemedCheckBox _useCreated = new();
    private readonly ThemedCheckBox _includeFolders = new();
    private readonly ThemedCheckBox _autoRefreshToggle = new();
    private readonly FluentButton _refreshButton = new();
    private readonly ThemedToolTip _tooltip = new();
    private Ui.FollowToolTip? _statTip;
    private readonly Label _statCard = new();
    private readonly System.Windows.Forms.Timer _autoRefresh = new();

    private readonly FlowLayoutPanel _folderRow = new();
    private readonly ThemedTextBox _folderBox = new();
    private readonly FluentButton _folderBrowse = new();
    private readonly FluentButton _folderClear = new();

    /// <summary>Normalized absolute prefix with a trailing backslash; null means unrestricted.</summary>
    private string? _folderScope;

    /// <summary>Root path without a trailing backslash, except for drive roots.</summary>
    private string? _folderRoot;

    private string _range = "week";

    /// <summary>Auto-refresh requeries only after the index changed, so the list does not flash.</summary>
    private int _indexDirty;
    private volatile bool _waitingForIndex;
    private object? _indexWaitOwner;
    private bool _stopped;
    private bool _syncingRange;
    private readonly List<FluentButton> _chipButtons = new();

    public RecentPage(AppShell shell)
        : base(shell)
    {
        _from = new CalendarField(shell);
        _to = new CalendarField(shell);
        // InlineLabel centers itself in the 32px row; a fixed margin drifts at high DPI.
        _fromLabel = new InlineLabel(L10n.T("从", "From")) { RowHeight = 32, Margin = new Padding(0, 0, 6, 0) };
        _toLabel = new InlineLabel(L10n.T("至", "To")) { RowHeight = 32, Margin = new Padding(0, 0, 6, 0) };
        _fromLabel.FitWidth();
        _toLabel.FitWidth();
        BuildLayout();
        BuildColumns();

        _details = new DetailsPanelHost(shell, _gridCard,
            () => SelectedHits().FirstOrDefault()?.Path);
        _details.TrackRows(Grid);
        _detailsCommand = new DetailsHeaderCommand(this, "RecentDetailsToggle");
        _detailsCommand.Bind(_details);
        SelectedHitChanged += _ => _details.Refresh();

        Ui.AcceptDirectoryDrop(_folderBox, directory => _folderBox.Text = directory);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        (_detailsCommand?.TryShortcut(keyData) ?? false) || base.ProcessCmdKey(ref msg,keyData);

    private void BuildLayout()
    {
        SuspendLayout();

        // AutoSize parent plus Dock=Top AutoSize child inflate each other; use the table directly.
        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("近期新增", "Recent files");
        _header.Subtitle = L10n.T("按修改或创建时间查看最近变动的文件，可限定到某个文件夹及其子目录", "Browse recent changes by modified or created date, including subfolders.");
        _header.Padding = new Padding(18, 12, 18, 6);

        _topLayout.Dock = DockStyle.Top;
        _topLayout.AutoSize = true;
        _topLayout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _topLayout.Padding = new Padding(16, 8, 16, 10);
        _topLayout.BackColor = Shell.Theme.Background;
        _topLayout.ColumnCount = 1;
        _topLayout.RowCount = 2;
        _topLayout.GrowStyle = TableLayoutPanelGrowStyle.FixedSize;
        _topLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 2; i++)
        {
            _topLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        _timeRow.AutoSize = true;
        _timeRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _timeRow.WrapContents = true;
        _timeRow.Margin = new Padding(0, 0, 0, 2);
        // Stretch to the row width, or AutoSize shrinks to the widest child and the chips wrap.
        _timeRow.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _chipContainer.AutoSize = true;
        _chipContainer.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _chipContainer.WrapContents = L10n.IsEnglish;
        _chipContainer.Margin = new Padding(0);

        (string Label, string Key)[] chips =
        {
            (L10n.T("今天", "Today"), "today"),
            (L10n.T("昨天", "Yesterday"), "yesterday"),
            (L10n.T("本周", "This week"), "week"),
            (L10n.T("本月", "This month"), "month"),
            (L10n.T("近 7 天", "7 days"), "7d"),
            (L10n.T("近 30 天", "30 days"), "30d"),
        };

        foreach (var (label, key) in chips)
        {
            var btn = new FluentButton
            {
                Text = label,
                CommandRole = NightCommandRole.Filter,
                Font = Shell.Theme.FontBodyMedium,
                Height = 30,
                Tone = FluentButton.ButtonTone.Neutral,
                Margin = new Padding(0, 0, 3, 4),
                Tag = key,
                Cursor = Cursors.Hand,
                ContentPadding = 18,
                MinimumSize = new Size(54, 30),
            };
            btn.Click += (_, _) => SelectRange(key);
            _chipButtons.Add(btn);
            _chipContainer.Controls.Add(btn);
        }


        _from.MinDate = new DateTime(1980, 1, 1);
        _from.MaxDate = DateTime.Now.AddYears(5);
        _from.Value = BoundsFor("week").From;
        _from.Height = 32;
        _from.Width = 166;
        _from.Margin = new Padding(0, 0, 10, 0);
        _from.ValueChanged += (_, _) =>
        {
            if (_syncingRange) return;
            _range = "custom";
            UpdateChipStyles();
        };

        _to.MinDate = new DateTime(1980, 1, 1);
        _to.MaxDate = DateTime.Now.AddYears(5);
        _to.Value = DateTime.Now;
        _to.Height = 32;
        _to.Width = 166;
        _to.Margin = new Padding(0, 0, 10, 0);
        _to.ValueChanged += (_, _) =>
        {
            if (_syncingRange) return;
            _range = "custom";
            UpdateChipStyles();
        };

        _applyCustom.Text = L10n.T("确定区间", "Apply dates");
        _applyCustom.Font = Shell.Theme.FontCaption;
        _applyCustom.Height = 30;
        _applyCustom.CommandRole = NightCommandRole.Utility;
        _applyCustom.Margin = new Padding(0, 2, 12, 0);
        _applyCustom.Click += (_, _) =>
        {
            _range = "custom";
            UpdateChipStyles();
            ExecuteQueryNow();
        };

        _useCreated.Text = L10n.T("按创建时间", "Date created");
        _useCreated.Font = Shell.Theme.FontCaption;
        _useCreated.Height = 26;
        _useCreated.Margin = new Padding(10, 6, 8, 0);
        _useCreated.CheckedChanged += (_, _) => ExecuteQueryNow();

        _includeFolders.Text = L10n.T("包含文件夹", "Include folders");
        _includeFolders.Font = Shell.Theme.FontCaption;
        _includeFolders.Height = 26;
        _includeFolders.Margin = new Padding(16, 6, 10, 0);
        _includeFolders.CheckedChanged += (_, _) => ExecuteQueryNow();

        _autoRefreshToggle.Text = L10n.T("自动刷新", "Auto-refresh");
        _autoRefreshToggle.Font = Shell.Theme.FontCaption;
        _autoRefreshToggle.Height = 26;
        _autoRefreshToggle.Margin = new Padding(0, 6, 0, 0);
        _autoRefreshToggle.Checked = Config.RecentAutoRefresh;
        _autoRefreshToggle.CheckedChanged += (_, _) => OnAutoRefreshToggled();
        _tooltip.SetToolTip(_autoRefreshToggle,
            L10n.T("关闭后不再定时重查（也不在后台触发索引同步）；", "Turn this off to stop timed searches and background index sync from this page. ") +
            L10n.T("进入本页、切换时间范围或点“刷新”时仍会查一次。", "Opening this page, changing the date range or selecting Refresh still runs a search."));

        _refreshButton.Text = L10n.T("刷新", "Refresh");
        _refreshButton.Font = Shell.Theme.FontCaption;
        _refreshButton.Height = 28;
        _refreshButton.Width = L10n.IsEnglish ? 88 : 62;
        _refreshButton.CommandRole = NightCommandRole.Primary;
        _refreshButton.Margin = new Padding(12, 2, 8, 0);
        _refreshButton.Click += (_, _) => ExecuteQueryNow();
        _tooltip.SetToolTip(_refreshButton, L10n.T("立即按当前条件重查一次（不依赖自动刷新）", "Run this search now, regardless of the auto-refresh setting."));

        _optionsRow.AutoSize = true;
        _optionsRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _optionsRow.WrapContents = L10n.IsEnglish;
        _optionsRow.Margin = new Padding(0);
        _optionsRow.Padding = new Padding(0);

        _optionsRow.Controls.Add(_fromLabel);
        _optionsRow.Controls.Add(_from);
        _optionsRow.Controls.Add(_toLabel);
        _optionsRow.Controls.Add(_to);
        _optionsRow.Controls.Add(_applyCustom);
        _optionsRow.Controls.Add(_useCreated);


        _folderRow.AutoSize = true;
        _folderRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _folderRow.WrapContents = true;
        _folderRow.Padding = new Padding(0, 2, 0, 0);

        var folderLabel = new Label
        {
            Text = L10n.T("文件夹", "Folder"),
            AutoSize = true,
            Font = Shell.Theme.FontCaption,
            ForeColor = Shell.Theme.TextSecondary,
            // Label transparency picks up an outer container color; match the row color explicitly.
            BackColor = Shell.Theme.Background,
            Margin = new Padding(0, 9, 4, 0),
        };

        _folderBox.Font = Shell.Theme.FontCaption;
        _folderBox.Width = 240;
        _folderBox.Height = 32;
        _folderBox.Margin = new Padding(0, 6, 10, 0);
        _folderBox.PlaceholderText = L10n.T("输入文件夹地址", "Enter a folder path");
        _folderBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ApplyFolder(_folderBox.Text);
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ApplyFolder(string.Empty);
            }
        };
        _folderBox.Leave += (_, _) =>
        {
            string typed = _folderBox.Text.Trim();
            if (!string.Equals(typed, _folderRoot ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                ApplyFolder(typed);
            }
        };

        _folderBrowse.Text = L10n.T("浏览", "Browse");
        _folderBrowse.Font = Shell.Theme.FontCaption;
        _folderBrowse.Height = 28;
        _folderBrowse.Width = L10n.IsEnglish ? 84 : 72;
        _folderBrowse.CommandRole = NightCommandRole.Utility;
        _folderBrowse.Margin = new Padding(0, 4, 8, 0);
        _folderBrowse.Click += (_, _) => BrowseFolder();

        _folderClear.Text = L10n.T("清除", "Clear");
        _folderClear.Font = Shell.Theme.FontCaption;
        _folderClear.Height = 28;
        _folderClear.Width = L10n.IsEnglish ? 70 : 64;
        _folderClear.CommandRole = NightCommandRole.Utility;
        _folderClear.Margin = new Padding(0, 4, 0, 0);
        _folderClear.Enabled = false;
        _folderClear.Click += (_, _) => ApplyFolder(string.Empty);

        _folderRow.Controls.Add(folderLabel);
        _folderRow.Controls.Add(_folderBox);
        _folderRow.Controls.Add(_folderBrowse);
        _folderRow.Controls.Add(_folderClear);
        _folderRow.Controls.Add(_refreshButton);
        _folderRow.Controls.Add(_includeFolders);
        _folderRow.Controls.Add(_autoRefreshToggle);

        _statCard.AutoSize = true;
        _statCard.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _statCard.Font = Shell.Theme.FontCaption;
        _statCard.ForeColor = Shell.Theme.Primary;
        _statCard.TextAlign = ContentAlignment.MiddleRight;
        _statCard.Margin = new Padding(0, 2, 0, 2);

        _timeRow.Controls.Add(_chipContainer);
        _timeRow.Controls.Add(_optionsRow);

        _topLayout.Controls.Add(_timeRow, 0, 0);
        _topLayout.Controls.Add(_folderRow, 0, 1);

        Summary.Dock = DockStyle.Bottom;
        Summary.AutoSize = false;
        Summary.Padding = new Padding(12, 4, 12, 4);
        Summary.Height = Ui.LineHeight(Shell.Theme.FontCaption, 12);
        Summary.Font = Shell.Theme.FontCaption;
        Summary.ForeColor = Shell.Theme.TextSecondary;

        BuildGrid();
        Grid.Dock = DockStyle.Fill;
        Grid.EmptyIcon = AppIcon.Clock;
        Grid.EmptyTitle = L10n.T("这个时间范围内没有变化", "No changes in this date range");
        Grid.EmptySubtitle = L10n.T("换一个更大的时间范围，或勾选“按创建时间”换个维度；也可以用文件夹范围缩小到某个项目。", "Widen the range or use Date created. You can also limit results to a project folder.");

        _gridCard.Dock = DockStyle.Fill;
        _gridCard.Padding = new Padding(1);
        _gridCard.BackColor = Shell.Theme.Surface;
        _gridCard.Controls.Add(Grid);

        var gridHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 10, 16, 6),
            BackColor = Shell.Theme.Background,
        };
        gridHost.Controls.Add(_gridCard);

        _autoRefresh.Interval = Math.Max(1000, Config.RecentRefreshMs);
        _autoRefresh.Tick += (_, _) =>
        {
            if (!Config.RecentAutoRefresh)
            {
                _autoRefresh.Stop();
                return;
            }

            if (!Visible || _stopped || _waitingForIndex || QueryInProgress || Band.IsBusy ||
                Service.Phase is not (IndexPhase.Idle or IndexPhase.Saving or IndexPhase.Syncing) ||
                Volatile.Read(ref _indexDirty) == 0) return;

            RefreshRecent(requestSync: false);
        };

        Service.Changed += MarkIndexChanged;
        Service.PhaseChanged += OnPhaseChanged;
        Band.StopRequested += StopPendingRefresh;
        VisibleChanged += (_, _) =>
        {
            if (Visible) ScheduleInitialRefresh();
        };

        Controls.Add(gridHost);
        Controls.Add(_topLayout);
        Controls.Add(_header);
        Controls.Add(Summary);
        NightPageCards.Install(this,_header,_topLayout).Body(gridHost);

        UpdateChipStyles();
        AdjustFolderBoxWidth();
        _topLayout.SizeChanged += (_, _) => AdjustFolderBoxWidth();

        _header.MetaColor = Shell.Theme.Primary;
        _statTip = Ui.UseFollowTip(_header, () => _header.Tag as string);

        ResumeLayout(false);
    }

    private void SelectRange(string key)
    {
        _range = key;
        UpdateChipStyles();
        PreviewRange();
        ExecuteQueryNow();
    }

    private void UpdateChipStyles()
    {
        foreach (var btn in _chipButtons)
        {
            bool isSelected = (btn.Tag as string) == _range;
            btn.Toggled = isSelected;
            btn.Font = Shell.Theme.FontBodyMedium;
            btn.AccessibleDescription = isSelected ? L10n.T("当前日期范围", "Current date range") : L10n.T("切换日期范围", "Change date range");
            btn.Invalidate();
        }
    }

    /// <summary>Uses FolderBrowserDialog; cancelling restores the currently active value.</summary>
    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = L10n.T("选择要筛选的文件夹（包含其所有子文件夹）", "Select a folder to include it and its subfolders"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            SelectedPath = _folderRoot ?? SuggestInitialFolder(),
        };

        if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            ApplyFolder(dialog.SelectedPath);
        }
        else
        {
            _folderBox.Text = _folderRoot ?? string.Empty;
        }
    }

    private string SuggestInitialFolder()
    {
        foreach (var directory in Config.IncludeDirectories)
        {
            if (!string.IsNullOrWhiteSpace(directory) && System.IO.Directory.Exists(directory))
            {
                return directory;
            }
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return System.IO.Directory.Exists(profile) ? profile : string.Empty;
    }

    /// <summary>Normalizes the input and requires an absolute path; invalid input keeps the filter.</summary>
    private void ApplyFolder(string? path)
    {
        string text = (path ?? string.Empty).Trim().Trim('"').Trim();
        if (text.Length == 0)
        {
            SetFolderScope(null);
            return;
        }

        string root = PathUtil.Normalize(text);
        if (root.Length == 2 && root[1] == ':')
        {
            root += "\\";      // "D:" → "D:\"
        }

        while (root.Length > 3 && root.EndsWith("\\", StringComparison.Ordinal))
        {
            root = root.TrimEnd('\\');
        }

        if (root.Length < 3 || root[1] != ':' || !System.IO.Path.IsPathRooted(root))
        {
            Summary.Text = L10n.T("文件夹要填绝对路径，例如 D:\\projects（留空表示不限文件夹）。", "Enter a full folder path such as D:\\projects. Leave blank for all folders.");
            _folderBox.Text = _folderRoot ?? string.Empty;
            return;
        }

        SetFolderScope(root);
    }

    /// <summary>StartQuery bumps the generation id, so callbacks of earlier queries are dropped.</summary>
    private void SetFolderScope(string? root)
    {
        _folderRoot = root;
        _folderScope = string.IsNullOrEmpty(root)
            ? null
            : (root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\");

        _folderBox.Text = root ?? string.Empty;
        _folderClear.Enabled = root is not null;
        _folderBox.Invalidate();

        ExecuteQueryNow();
    }

    private long _lastTotalBytes;

    /// <summary>Extracted so the stat line updates without a requery.</summary>
    private void UpdateStatCard()
    {
        string size = Ui.FormatSize(_lastTotalBytes);
        string shortText = (L10n.IsEnglish ? $"{Results.Count:N0} items · {size}" : $"范围统计：{Results.Count:N0} 项 · {size}");
        if (_folderRoot is not null)
        {
            shortText += $" · {_folderRoot}";
        }

        string full = (L10n.IsEnglish ? $"{Results.Count:N0} items · {size} total · {FolderScopeLabel}" : $"范围统计：{Results.Count:N0} 项，合计 {size}　·　{FolderScopeLabel}") +
                      (Config.RecentAutoRefresh ? L10n.T("　·　自动刷新开启", " · Auto-refresh on") : L10n.T("　·　自动刷新已关闭", " · Auto-refresh off"));

        _header.Meta = shortText;
        _header.Tag = full;
        _header.Invalidate();
    }

    /// <summary>Folder box takes the row's spare width (140–560) to keep the controls on one line.</summary>
    private void AdjustFolderBoxWidth()
    {
        if (_folderBox.Parent is null || _topLayout.ClientSize.Width <= 0)
        {
            return;
        }

        int fixedWidth = 0;
        foreach (Control c in _folderRow.Controls)
        {
            if (!ReferenceEquals(c, _folderBox))
            {
                fixedWidth += c.Width + c.Margin.Horizontal;
            }
        }

        int available = _topLayout.ClientSize.Width
                        - _topLayout.Padding.Horizontal
                        - _folderRow.Margin.Horizontal
                        - fixedWidth
                        - _folderBox.Margin.Horizontal
                        - 4;

        int width = Math.Clamp(available, 140, 560);
        if (_folderBox.Width != width)
        {
            _folderBox.Width = width;
        }

        // FlowLayoutPanel with AutoSize needs MaximumSize, or it shrinks to its widest child.
        int rowWidth = Math.Max(320,
            _topLayout.ClientSize.Width - _topLayout.Padding.Horizontal - _timeRow.Margin.Horizontal - 2);
        if (_timeRow.MaximumSize.Width != rowWidth)
        {
            _timeRow.MaximumSize = new Size(rowWidth, 0);
            if (L10n.IsEnglish) _optionsRow.MaximumSize = _chipContainer.MaximumSize = _timeRow.MaximumSize;
        }
    }

    private string FolderScopeLabel =>
        _folderRoot is null ? L10n.T("全部文件夹", "All folders") : (L10n.IsEnglish ? $"{_folderRoot} (including subfolders)" : $"{_folderRoot}（含子文件夹）");

    private static (DateTime From, DateTime To) BoundsFor(string range)
    {
        var now = DateTime.Now;
        var today = now.Date;
        return range switch
        {
            "today" => (today, today.AddDays(1).AddSeconds(-1)),
            "yesterday" => (today.AddDays(-1), today.AddDays(1).AddSeconds(-1)),
            "week" => (DiskAtlas.Core.Stats.TimeBuckets.StartOfWeek(now), today.AddDays(1).AddSeconds(-1)),
            "month" => (new DateTime(now.Year, now.Month, 1), today.AddDays(1).AddSeconds(-1)),
            "7d" => (now.AddDays(-7), now),
            "30d" => (now.AddDays(-30), now),
            _ => (now.AddDays(-7), now),
        };
    }

    /// <summary>Fills the pickers with ValueChanged suppressed, or the range is rewritten as custom.</summary>
    private void PreviewRange()
    {
        if (_range == "custom") return;
        var bounds = BoundsFor(_range);
        _syncingRange = true;
        try
        {
            _from.Value = bounds.From;
            _to.Value = bounds.To.Date;
        }
        finally
        {
            _syncingRange = false;
        }
    }

    protected override void ExecuteQuery(CancellationToken ct) => RefreshRecent(requestSync: true);

    private void RefreshRecent(bool requestSync)
    {
        _stopped = false;
        // Arm before reading readiness so a concurrent publication cannot be missed.
        _waitingForIndex = true;
        Interlocked.Exchange(ref _indexDirty, 0);
        _waitingForIndex = !Service.IndexLoaded && Service.Phase is
            IndexPhase.Discovering or IndexPhase.Loading or IndexPhase.Building or
            IndexPhase.DegradedScanning or IndexPhase.Rebuilding;
        if (_waitingForIndex && Service.Engine.TotalNodes == 0)
        {
            if (_indexWaitOwner == null)
            {
                _indexWaitOwner = new object();
                Band.ShowStop = true;
                Band.Begin(_indexWaitOwner, L10n.T("正在加载索引…", "Loading index…"));
                Ui.SetSummary(Summary, L10n.T("索引可用后将显示近期文件", "Recent files will appear when the index is ready."));
            }
            return;
        }

        EndIndexWait();
        if (requestSync && Config.RecentAutoRefresh && !Config.EnableUsnSync &&
            Service.Phase == IndexPhase.Idle && !Service.RestrictedMode)
        {
            Service.RequestSync();
        }

        DateTime from = _from.Value.Date;
        DateTime to = _to.Value.Date.AddDays(1).AddSeconds(-1);
        if (to < from) (from, to) = (to, from);

        long min = from.ToUniversalTime().ToFileTime();
        long max = to.ToUniversalTime().ToFileTime();

        var query = new Query();
        if (_useCreated.Checked)
        {
            query.MinCreated = min;
            query.MaxCreated = max;
        }
        else
        {
            query.MinModified = min;
            query.MaxModified = max;
        }

        if (!_includeFolders.Checked)
        {
            query.WantsFile = true;
        }

        // Folder scope ANDs with the time range; the trailing backslash keeps D:\proj from matching D:\projects.
        if (_folderScope is not null)
        {
            query.FolderScope = _folderScope;
        }

        bool refresh = !requestSync && LastResult != null && ReferenceEquals(LastResult.Query, Query);
        if (!refresh)
        {
            SortColumn = _useCreated.Checked ? "created" : "modified";
            SortDescending = true;
            SecondarySort = "name";
            SecondarySortDescending = false;
        }
        StartQuery(query, L10n.T("近期变更 {0:N0} 项（耗时 {1} ms）", "{0:N0} recent changes in {1} ms"), L10n.T("近期变更 {0:N0} 项 · {1} ms", "{0:N0} changes · {1} ms"), background: refresh);
    }

    private void MarkIndexChanged()
    {
        Interlocked.Exchange(ref _indexDirty, 1);
        ScheduleInitialRefresh();
    }

    private void OnPhaseChanged(IndexPhase phase, string status)
    {
        if (phase == IndexPhase.Idle && !Service.IndexLoaded) ScheduleInitialRefresh();
    }

    private void ScheduleInitialRefresh()
    {
        if (!_waitingForIndex || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(TryInitialRefresh); }
        catch (InvalidOperationException) { }
    }

    private void TryInitialRefresh()
    {
        if (!_waitingForIndex || !Visible || IsDisposed || _stopped) return;
        if (!Service.IndexLoaded)
        {
            if (Service.Phase == IndexPhase.Idle)
            {
                _waitingForIndex = false;
                EndIndexWait();
                Ui.SetSummary(Summary, Service.Status);
                return;
            }
            // Display one partial snapshot, then wait for the complete index.
            if (_indexWaitOwner == null || Service.Engine.TotalNodes == 0) return;
        }

        if (_indexWaitOwner == null && QueryInProgress) return;
        RefreshRecent(requestSync: false);
    }

    private void EndIndexWait()
    {
        if (_indexWaitOwner == null) return;
        Band.End(_indexWaitOwner);
        _indexWaitOwner = null;
    }

    protected override void OnQueryEnded(bool stopped)
    {
        if (stopped)
        {
            _stopped = true;
            _waitingForIndex = false;
        }
        else if (Service.IndexLoaded) ScheduleInitialRefresh();
    }

    private void StopPendingRefresh()
    {
        if (_indexWaitOwner == null || !Band.IsForeground(_indexWaitOwner)) return;
        _stopped = true;
        _waitingForIndex = false;
        EndIndexWait();
        Ui.SetSummary(Summary, L10n.T("查询已取消", "Search canceled"));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _waitingForIndex = false;
            Service.Changed -= MarkIndexChanged;
            Service.PhaseChanged -= OnPhaseChanged;
            _autoRefresh.Stop();
            _autoRefresh.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnResultsUpdated()
    {
        long totalBytes = 0;
        foreach (var r in Results)
        {
            if (r.Node.Size > 0) totalBytes += r.Node.Size;
        }

        _lastTotalBytes = totalBytes;
        UpdateStatCard();

        if (_folderScope is null || Results.Count > 0)
        {
            return;
        }

        Ui.SetSummary(Summary, (L10n.IsEnglish ? $"No matches · {ShortEmptyReason()}" : $"没有匹配项 · {ShortEmptyReason()}"), EmptyFolderMessage());
    }

    private string ShortEmptyReason()
    {
        string folder = _folderRoot ?? string.Empty;
        if (!System.IO.Directory.Exists(folder))
        {
            return L10n.T("文件夹不存在", "Folder unavailable");
        }

        if (folder.Length >= 2 && folder[1] == ':' && Service.Engine.GetVolume(char.ToUpperInvariant(folder[0])) is null)
        {
            return L10n.T("该盘未索引", "Drive not indexed");
        }

        return L10n.T("区间内无变化", "No changes in range");
    }

    /// <summary>Distinguishes a missing path, an unindexed drive and a truly empty range.</summary>
    private string EmptyFolderMessage()
    {
        string folder = _folderRoot ?? string.Empty;
        string range = $"{_from.Value:yyyy-MM-dd} ~ {_to.Value:yyyy-MM-dd}";

        if (!System.IO.Directory.Exists(folder))
        {
            return (L10n.IsEnglish ? $"Folder missing or inaccessible: {folder}. " : $"文件夹不存在或当前不可访问：{folder}。") +
                   L10n.T("如果它刚被改名、移动或所在盘未连接，索引可能还没同步 —— ", "It may have been moved or renamed, or the drive may be disconnected. ") +
                   L10n.T("可在“索引与设置”里重新索引，或点“清除”取消文件夹筛选。", "Rebuild the index in Settings or select Clear to remove the folder filter.");
        }

        if (folder.Length >= 2 && folder[1] == ':')
        {
            char letter = char.ToUpperInvariant(folder[0]);
            if (Service.Engine.GetVolume(letter) is null)
            {
                string indexed = Service.Engine.Letters.Count == 0
                    ? L10n.T("（当前没有已索引的盘）", " (no drives indexed)")
                    : (L10n.IsEnglish ? $" (indexed: {string.Join(", ", Service.Engine.Letters.Select(l => char.ToUpperInvariant(l) + ":"))})" : $"（当前已索引：{string.Join("、", Service.Engine.Letters.Select(l => char.ToUpperInvariant(l) + ":"))}）");
                return (L10n.IsEnglish ? $"“{folder}” is on drive {letter}:, which is not indexed{indexed}. " : $"“{folder}” 所在的 {letter}: 盘没有建立索引{indexed}，") +
                       L10n.T("所以在这个范围里找不到任何对象。可在“索引与设置”里加上这个盘。", "Add this drive in Settings to include it in searches.");
            }
        }

        return (L10n.IsEnglish ? $"No files were created or changed in “{folder}” or its subfolders during {range}. " : $"“{folder}” 及其所有子文件夹在 {range} 内没有新增或修改的对象。") +
               L10n.T("可以试试：① 换成“最近 30 天”或更早的区间；② 勾选“按创建时间”换个维度；", "Try the last 30 days, an earlier range or Date created. ") +
               L10n.T("③ 点“清除”取消文件夹筛选。", "Select Clear to remove the folder filter.");
    }

    public void StopRefresh()
    {
        _autoRefresh.Stop();
        _waitingForIndex = false;
        EndIndexWait();
        CancelCurrentQuery();
    }

    public void StartRefresh()
    {
        if (Config.RecentAutoRefresh)
        {
            _autoRefresh.Start();
        }
        else
        {
            _autoRefresh.Stop();
        }

        RefreshRecent(requestSync: false);
    }

    private void OnAutoRefreshToggled()
    {
        Config.RecentAutoRefresh = _autoRefreshToggle.Checked;
        Shell.SaveConfig();

        if (Config.RecentAutoRefresh)
        {
            if (Visible)
            {
                _autoRefresh.Start();
            }

            RefreshRecent(requestSync: false);
        }
        else
        {
            _autoRefresh.Stop();
            UpdateStatCard();   // stat line marks auto-refresh as off
        }
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        var theme = Shell.Theme;
        BackColor = theme.Background;
        _header.FitToTheme();
        _topLayout.BackColor = theme.Background;
        _topLayout.Invalidate();
        _gridCard.BackColor = theme.Surface;
        _gridCard.Invalidate();
        _details?.ApplyTheme();
        _chipContainer.BackColor = theme.Background;
        _statCard.ForeColor = theme.Primary;
        _statCard.Font = theme.FontCaption;
        Summary.ForeColor = theme.TextSecondary;
        Summary.Font = theme.FontCaption;
        _timeRow.BackColor = theme.Background;
        _optionsRow.BackColor = theme.Background;
        _folderRow.BackColor = theme.Background;
        _folderBox.Font = theme.FontCaption;
        _folderBox.ApplyTheme();
        _from.ApplyTheme();
        _to.ApplyTheme();
        _fromLabel.TextColor = theme.TextSecondary;
        _toLabel.TextColor = theme.TextSecondary;
        _fromLabel.Invalidate();
        _toLabel.Invalidate();

        foreach (Control c in _folderRow.Controls)
        {
            if (c is Label lbl)
            {
                lbl.ForeColor = theme.TextSecondary;
                lbl.Font = theme.FontCaption;
                lbl.BackColor = theme.Background;
            }
        }

        UpdateChipStyles();
        Ui.StyleGrid(Grid, theme);
        NightPageCards.RefreshOn(this);
    }
}
