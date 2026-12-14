using System.ComponentModel;
using System.Diagnostics;
using DiskAtlas.Core;
using DiskAtlas.Core.Background;

namespace DiskAtlas.UI;

public sealed class BackgroundPage : UserControl
{
    internal static Func<CancellationToken, BackgroundSnapshot>? TestSource { get; set; }
    internal Func<BackgroundService, IServiceSettings>? TestSettings { get; set; }
    internal Func<string, bool>? TestConfirm { get; set; }
    private bool CanEdit => !_isolated || TestSettings != null && TestConfirm != null;
    private readonly bool _isolated = Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1";
    private readonly AppShell _shell;
    private readonly ProgramIconCache _icons = new();
    private readonly PageHeader _heading = new() { Title = L10n.T("后台管理", "Background Manager"), Name = "BackgroundHeader", MetaPill = true };
    private readonly ThemedTextBox _filter = new()
    {
        Name = "BackgroundFilter", PlaceholderText = L10n.T("程序、路径、服务名或 PID", "App, path, service or PID"), AccessibleName = L10n.T("筛选后台程序", "Filter background apps"), MaxLength = 512
    };
    private readonly FlowLayoutPanel _commands = Bar(), _tabs = Bar(), _actions = Bar();
    private readonly Panel _body = new() { Dock = DockStyle.Fill }, _detail = new() { Dock = DockStyle.Bottom };
    private readonly CardPanel _list = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly CardPanel _card = new() { Dock = DockStyle.Fill, SmoothCorners = true };
    private readonly Label _name = Line(), _hint = Line(), _path = Line();
    private readonly BufferedGrid _grid = new()
    {
        Name = "BackgroundGrid", AccessibleName = L10n.T("后台程序列表", "Background apps"), Dock = DockStyle.Fill, VirtualMode = true,
        ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        EmptyIcon = AppIcon.BackgroundApps, EmptyTitle = L10n.T("正在读取后台程序", "Reading background apps…"), CompactEmpty = true
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15000 };
    private readonly Dictionary<string, (BackgroundService Initial, BackgroundService Last)> _changes = new();
    private readonly FluentButton _refresh, _auto, _details, _copy, _windows, _edit, _undo, _services;
    private ContextMenuStrip? _menu;
    private Form? _waitingForSystem;
    private bool HasChoice => Current?.Service is { CanChange: true } s && _mode.SelectedIndex >= 0 &&
        _modes[_mode.SelectedIndex] != s.Mode;
    private readonly ThemedComboBox _mode = new() { Name = "BackgroundMode", AccessibleName = L10n.T("服务启动方式", "Service startup type"), AutoFit = false };
    private readonly List<FluentButton> _filters = [];
    private readonly ServiceMode[] _modes = [ServiceMode.Automatic, ServiceMode.Manual, ServiceMode.Disabled];
    private BackgroundProjection _data = new(BackgroundSnapshot.Empty);
    private BackgroundRow[] _rows = [];
    private BackgroundRow? _selection;
    private BackgroundView _view;
    private CancellationTokenSource? _loading;
    private bool _replacing, _changing, _descending;
    private int _sort;
    private string _notices = "", _timestamp = "";
    private int _processCount;
    private BackgroundRow? Current => _grid.CurrentCell is { RowIndex: var i } && i >= 0 && i < _rows.Length ? _rows[i] : null;

    public BackgroundPage(AppShell shell)
    {
        _shell = shell;
        _icons.Attach(this, () => _grid.Invalidate());
        SuspendLayout();
        DoubleBuffered = true;
        _commands.Controls.Add(_filter);
        _filter.TextChanged += (_, _) => Project();
        _filter.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { _filter.Clear(); e.SuppressKeyPress = true; }
        };
        _refresh = Button(_commands, L10n.T("刷新", "Refresh"), RefreshNow, NightCommandRole.Primary);
        _auto = Button(_commands, L10n.T("自动刷新 · 15 秒", "Auto-refresh · 15 s"), ToggleTimer, NightCommandRole.Utility);
        _auto.Toggled = _shell.Config.BackgroundAutoRefresh;
        _windows = Button(_commands, L10n.T("Windows 登录启动项", "Windows startup apps"), WindowsStartup);
        _windows.AccessibleDescription = L10n.T("打开 Windows 设置，选择哪些应用在登录时自动运行。不会更改服务。", "Open Windows Settings to choose which apps start at sign-in. This does not change services.");
        _windows.Enabled = !_isolated;
        foreach (var (view, label) in new[]
        {
            (BackgroundView.Running, L10n.T("全部进程", "All processes")), (BackgroundView.Hidden, L10n.T("无主窗口", "No window")),
            (BackgroundView.Detached, L10n.T("父进程退出", "Parent exited")), (BackgroundView.Login, L10n.T("登录启动", "Sign-in")),
            (BackgroundView.Services, L10n.T("Windows 服务", "Services")), (BackgroundView.Editable, L10n.T("可调服务", "Editable"))
        })
        {
            var button = Button(_tabs, label, () => SelectView(view), NightCommandRole.Filter);
            button.Name = "BackgroundView" + view;
            button.Toggled = view == _view;
            _filters.Add(button);
        }

        foreach (var (key, title, weight) in new[]
        {
            ("program", L10n.T("程序 / 服务", "App / Service"), 245), ("state", L10n.T("运行状态", "Status"), 102), ("owner", L10n.T("主程序线索", "Window"), 124),
            ("start", L10n.T("启动方式", "Startup"), 120), ("source", L10n.T("来源", "Source"), 133), ("memory", L10n.T("工作集", "Working set"), 110), ("pid", "PID", 100)
        })
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = key, HeaderText = title, Tag = weight });
        _grid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _rows.Length) e.Value = Display(_rows[e.RowIndex], e.ColumnIndex);
        };
        _grid.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex == 5 && e.CellStyle is { } style)
                style.Alignment = DataGridViewContentAlignment.MiddleRight;
        };
        _grid.CellPainting += PaintIdentity;
        _grid.CurrentCellChanged += (_, _) =>
        {
            if (!_replacing && !ReferenceEquals(Current, _selection)) ShowSelection();
        };
        _grid.CellMouseDoubleClick += (_, e) => { if (e.RowIndex >= 0 && e.Button == MouseButtons.Left) ShowDetails(); };
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && e.RowIndex < _rows.Length && e.ColumnIndex >= 0)
                _grid.CurrentCell = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
        };
        _grid.CellContextMenuStripNeeded += (_, e) => e.ContextMenuStrip = MenuForRow(e.RowIndex);
        _grid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _descending = e.ColumnIndex == _sort ? !_descending : e.ColumnIndex == 5;
            _sort = e.ColumnIndex;
            Project();
        };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { ShowDetails(); e.SuppressKeyPress = true; }
            else if ((e.KeyData == (Keys.Shift | Keys.F10) || e.KeyData == Keys.Apps)
                && _grid.CurrentCell is { } cell && MenuForRow(cell.RowIndex) is { } menu)
            {
                var bounds = _grid.GetCellDisplayRectangle(cell.ColumnIndex, cell.RowIndex, true);
                menu.Show(_grid, new Point(bounds.Left + D(8), bounds.Bottom));
                e.SuppressKeyPress = true;
            }
        };
        _list.Controls.Add(_grid);
        _body.Controls.Add(_list);

        _details = Button(_actions, L10n.T("详细信息", "Details"), ShowDetails);
        _copy = Button(_actions, L10n.T("复制路径", "Copy path"), () => Copy(Current?.Path));
        _mode.Items.AddRange(_modes.Select(BackgroundProjection.Describe).Cast<object>().ToArray());
        _actions.Controls.Add(_mode);
        _edit = Button(_actions, L10n.T("更改启动方式", "Change startup"), () => Change(false), NightCommandRole.Primary);
        _undo = Button(_actions, L10n.T("恢复原设置", "Restore"), () => Change(true));
        _services = Button(_actions, L10n.T("打开 Windows 服务", "Open Windows Services"), WindowsServices);
        _services.Name = "BackgroundServiceConsole";
        _services.AccessibleDescription = L10n.T("在系统服务列表中找到对应名称，双击查看启动类型和可用权限。", "Find the service by name, then double-click to see its startup type and available options.");
        _details.Name = "BackgroundDetails";
        _edit.Name = "BackgroundApply";
        _undo.Name = "BackgroundRestore";
        _copy.Name = "BackgroundCopyPath";
        _refresh.Name = "BackgroundRefresh";
        _auto.Name = "BackgroundAuto";
        _windows.Name = "BackgroundWindowsStartup";
        _mode.SelectedIndexChanged += (_, _) => EnableChanges();
        _actions.SizeChanged += (_, _) => LayoutDetails();
        _card.SizeChanged += (_, _) => LayoutDetails();
        _detail.PaddingChanged += (_, _) => LayoutDetails();
        _actions.Dock = DockStyle.Top;
        _card.Controls.AddRange([_actions, _hint, _path, _name]);
        _detail.Controls.Add(_card);
        Controls.AddRange([_body, _detail]);
        NightPageCards.InstallSmooth(this, _heading, _commands, _tabs).Body(_body, bottom: 10).Body(_detail);
        _timer.Tick += (_, _) =>
        {
            if (_shell.Config.BackgroundAutoRefresh && FindForm() is { WindowState: not FormWindowState.Minimized, Enabled: true }
                && !_mode.DroppedDown && !HasChoice && _menu?.Visible != true)
                RefreshNow();
        };
        VisibleChanged += (_, _) => TrackVisibility();
        HandleCreated += (_, _) => TrackVisibility();
        DpiChangedAfterParent += (_, _) => ApplyTheme();
        ApplyTheme();
        ShowSelection();
        ResumeLayout(true);
    }

    private static FlowLayoutPanel Bar() => new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty
    };
    private static Label Line() => new()
    {
        AutoEllipsis = true, Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
    };

    private static FluentButton Button(Control bar, string label, Action action, NightCommandRole role = NightCommandRole.Utility)
    {
        var button = new FluentButton
        {
            Text = label, AccessibleName = label, CommandRole = role, TabStop = true, ContentPadding = 22
        };
        button.Click += (_, _) => action();
        bar.Controls.Add(button);
        return button;
    }

    public void FocusFilter()
    {
        _filter.FocusInput();
        _filter.SelectAll();
    }

    private int D(int value) => Math.Max(1, LogicalToDeviceUnits(value));

    public void ApplyTheme()
    {
        var t = _shell.Theme;
        BackColor = _body.BackColor = _detail.BackColor = t.Background;
        _list.BackColor = _card.BackColor = _actions.BackColor = t.Surface;
        _list.Radius = D(Theme.RadiusCard);
        _heading.Padding = new Padding(D(14), D(10), D(14), D(7));
        _heading.FitToTheme();
        _heading.MetaColor = t.Primary;
        _tabs.Padding = new Padding(0, D(3), 0, D(6));
        _filter.Width = D(235);
        _filter.Font = t.FontBody;
        _filter.ApplyTheme();
        _mode.Font = t.FontBody;
        _mode.Width = Math.Max(D(116), _mode.MeasureContentWidth() + D(16));
        _mode.DropDownWidth = _mode.Width;
        foreach (var bar in new[] { _commands, _tabs, _actions })
        foreach (Control c in bar.Controls)
        {
            c.Margin = new Padding(0, 0, D(8), D(4));
            if (c is FluentButton f) { f.Font = t.FontBody; f.FitToContent(); }
            if (bar == _actions && c is not ThemedComboBox) c.Height = D(34);
        }
        _mode.SetCommandHeight(D(34));
        foreach (var label in new[] { _name, _hint, _path })
        {
            label.BackColor = t.Surface;
            label.ForeColor = label == _name ? t.TextPrimary : t.TextSecondary;
            label.Font = label == _name ? t.FontBodyMedium : t.FontCaption;
            label.Height = Math.Max(D(22), Ui.MeasureHeight(label.Font) + D(5));
        }
        _card.Padding = new Padding(D(14), D(8), D(14), D(6));
        _actions.Padding = new Padding(0, D(6), 0, 0);
        LayoutDetails();
        Ui.StyleGrid(_grid, t);
        _grid.MultiSelect = false;
        _grid.DefaultCellStyle.Padding = _grid.AlternatingRowsDefaultCellStyle.Padding = new Padding(D(9), 0, D(6), 0);
        int[] minimum = [165, 90, 106, 105, 106, 95, 84];
        foreach (DataGridViewColumn c in _grid.Columns)
        {
            c.MinimumWidth = Math.Max(D(minimum[c.Index]), Ui.MeasureWidth(c.HeaderText, t.FontBodyMedium) + D(30));
            c.DefaultCellStyle.Padding = _grid.DefaultCellStyle.Padding;
        }
        _grid.Columns["memory"]!.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        NightPageCards.RefreshOn(this);
        Invalidate(true);
    }

    private void LayoutDetails()
    {
        int width = Math.Max(1, _card.ClientSize.Width - _card.Padding.Horizontal);
        int commands = _actions.GetPreferredSize(new Size(width, 0)).Height;
        int height = _detail.Padding.Vertical + _card.Padding.Vertical + _name.Height + _hint.Height + _path.Height +
            Math.Max(D(44), commands) + D(2);
        if (_detail.Height != height) _detail.Height = height;
    }

    private void TrackVisibility()
    {
        if (IsDisposed || Disposing) return;
        if (!Visible || !IsHandleCreated)
        {
            _timer.Stop();
            ForgetSystemWindow();
            CancelScan();
            return;
        }
        _auto.Toggled = _shell.Config.BackgroundAutoRefresh;
        _timer.Enabled = _auto.Toggled;
        RefreshNow();
    }

    private void ToggleTimer()
    {
        _auto.Toggled = !_auto.Toggled;
        _shell.Config.BackgroundAutoRefresh = _auto.Toggled;
        if (!_isolated) _shell.SaveConfig();
        _timer.Enabled = _auto.Toggled && Visible;
        if (_timer.Enabled && !HasChoice) RefreshNow();
    }

    private void CancelScan()
    {
        var previous = _loading;
        _loading = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void Run<T>(Func<T> read, Action<T?, Exception?> publish) where T : class
    {
        _ = Task.Run(() =>
        {
            T? result = null;
            Exception? failure = null;
            try { result = read(); }
            catch (Exception ex) { failure = ex; }
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (!IsDisposed && !Disposing) publish(result, failure);
                });
            }
            catch (InvalidOperationException) { }
        });
    }

    public void RefreshNow()
    {
        if (!Visible || !IsHandleCreated || _loading != null || _changing || IsDisposed || Disposing) return;
        var current = _loading = new CancellationTokenSource();
        var token = current.Token;
        _refresh.Enabled = false;
        _heading.Meta = L10n.T("正在读取…", "Reading…");
        EnableChanges();
        var fixture = TestSource;
        Run(() => _isolated ? fixture?.Invoke(token) ?? BackgroundSnapshot.Empty : BackgroundInventory.Read(token),
            (snapshot, error) =>
            {
                if (current != _loading) return;
                _loading = null;
                current.Dispose();
                _refresh.Enabled = true;
                if (!Visible || token.IsCancellationRequested) return;
                if (error != null || snapshot == null)
                {
                    _heading.Meta = L10n.T("刷新失败", "Refresh failed");
                    _heading.Subtitle = L10n.T("未能完整读取后台状态，保留上次结果。请稍后刷新。", "Could not refresh all entries. Showing the last results. Try again later.");
                    _grid.EmptyTitle = L10n.T("无法读取后台状态", "Could not read background activity");
                    EnableChanges();
                    _grid.Invalidate();
                    return;
                }
                _data = new BackgroundProjection(snapshot);
                _processCount = snapshot.Processes.Count;
                _notices = string.Join(L10n.T("；", "; "), snapshot.Notices);
                _timestamp = DateTime.Now.ToString("HH:mm:ss");
                Project();
            });
    }

    private void SelectView(BackgroundView view)
    {
        _view = view;
        for (int i = 0; i < _filters.Count; i++) _filters[i].Toggled = i == (int)view;
        Project();
    }

    private static string Display(BackgroundRow row, int column) => column switch
    {
        0 => row.Label, 1 => row.State, 2 => row.Owner, 3 => row.Startup, 4 => row.Source,
        5 => Ui.FormatSize(row.WorkingBytes), 6 => row.Pids.Length > 0 ? row.Pids : "—", _ => ""
    };

    private void Project()
    {
        var old = Current?.Key;
        int top = _grid.FirstDisplayedScrollingRowIndex;
        var text = _filter.Text.Trim();
        var source = _data.Rows(_view).Where(x => x.Matches(text));
        var ordered = _sort switch
        {
            5 => _descending ? source.OrderByDescending(x => x.WorkingBytes) : source.OrderBy(x => x.WorkingBytes),
            6 => _descending ? source.OrderByDescending(FirstPid) : source.OrderBy(FirstPid),
            _ => _descending ? source.OrderByDescending(x => Display(x, _sort), StringComparer.CurrentCultureIgnoreCase)
                             : source.OrderBy(x => Display(x, _sort), StringComparer.CurrentCultureIgnoreCase)
        };
        _replacing = true;
        try
        {
            _rows = ordered.ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            Ui.SetRowCount(_grid, _rows.Length);
            foreach (DataGridViewColumn col in _grid.Columns)
                col.HeaderCell.SortGlyphDirection = col.Index != _sort ? SortOrder.None
                    : _descending ? SortOrder.Descending : SortOrder.Ascending;
            if (_rows.Length > 0)
            {
                int selected = Array.FindIndex(_rows, x => x.Key == old);
                int i = Math.Max(0, selected);
                if (_grid.CurrentCell?.RowIndex != i) _grid.CurrentCell = _grid.Rows[i].Cells[0];
                if (selected >= 0 && top >= 0 && top < _rows.Length && _grid.DisplayedRowCount(false) > 0)
                    _grid.FirstDisplayedScrollingRowIndex = top;
            }
        }
        finally { _replacing = false; }

        _heading.Meta = (L10n.IsEnglish ? $"{_rows.Length:N0} items  ·  {_timestamp}" : $"{_rows.Length:N0} 项  ·  {_timestamp}");
        _heading.Subtitle = _notices.Length > 0 ? _notices : _view switch
        {
            BackgroundView.Hidden => L10n.T("仅显示没有可见主窗的程序，托盘应用也在其中。", "Apps without a visible main window, including apps in the system tray."),
            BackgroundView.Detached => L10n.T("原父进程已退出，后台进程仍存活。这不代表程序异常。", "A parent process exited but the app is still running. This is often normal."),
            BackgroundView.Login => L10n.T("在上方「Windows 登录启动项」中开关登录自启。关掉自启后仍能手动打开应用。", "Use Windows startup apps to turn sign-in launch on or off. You can still open apps manually."),
            BackgroundView.Services => L10n.T("右键可查看服务选项。更改启动类型不会停止当前进程，系统管理的服务请在 Windows 中查看。", "Right-click a service for options. Changing its startup type does not stop a running process."),
            BackgroundView.Editable => L10n.T("仅列出签名和身份已确认、无依赖且有权调整的第三方辅助服务。", "Only verified third-party helpers with no dependencies and permission to make changes appear here."),
            _ => (L10n.IsEnglish ? $"{_processCount:N0} processes grouped by app path. Double-click for PIDs, paths and startup details." : $"{_processCount:N0} 个进程，按程序路径分组。双击查看 PID、路径和启动来源。")
        };
        _grid.EmptyTitle = text.Length != 0 ? L10n.T("没有匹配的项目", "No matching items") : _view == BackgroundView.Editable ? L10n.T("没有可调整的服务", "No editable services") : L10n.T("这里暂时没有项目", "No items here");
        _grid.EmptySubtitle = _view == BackgroundView.Editable ? L10n.T("切到「Windows 服务」查看原因，或在「登录启动」管理自启应用。", "Open Services to see why, or Sign-in to review startup apps.") : "";
        _grid.Invalidate();
        ShowSelection();
    }

    private static int FirstPid(BackgroundRow row) =>
        int.TryParse(row.Pids.Split(',')[0], out var pid) ? pid : 0;

    private void PaintIdentity(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Length || e.ColumnIndex is < 0 or > 2 || Disposing || IsDisposed) return;
        var row = _rows[e.RowIndex];
        var t = _shell.Theme;
        var color = e.ColumnIndex switch
        {
            1 when row.State == L10n.T("运行中", "Running") => t.Success,
            1 => t.TextSecondary,
            2 when row.Detached => t.Warning,
            2 when row.Owner == L10n.T("主窗运行中", "Visible") => t.Primary,
            2 => t.TextSecondary,
            _ => t.TextPrimary
        };
        e.PaintBackground(e.CellBounds, true);
        var rect = Rectangle.Inflate(e.CellBounds, -D(9), 0);
        if (e.ColumnIndex == 0)
        {
            int side = Math.Min(D(21), e.CellBounds.Height - D(4));
            if (side > 0)
            {
                var icon = _icons.Get(row.Path, side);
                e.Graphics!.DrawImage(icon, rect.X, rect.Y + (rect.Height - side) / 2, side, side);
                rect.X += side + D(8);
                rect.Width -= side + D(8);
            }
        }
        if (rect.Width > 0)
            TextRenderer.DrawText(e.Graphics!, Display(row, e.ColumnIndex), t.FontBody, rect, color,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        e.Handled = true;
    }

    private void ShowSelection()
    {
        var row = _selection = Current;
        _name.Text = row == null ? L10n.T("选择程序查看详情", "Select an app for details") : $"{row.Label}  ·  {row.State}  ·  {row.Owner}";
        if (row == null && _view == BackgroundView.Editable) _name.Text = L10n.T("可直接调整的服务需通过签名、依赖关系与权限检查。", "Only services that pass signature, dependency and permission checks can be edited here.");
        _path.Text = row?.Path ?? (row == null ? "" : L10n.T("无法确认可执行文件路径", "Executable path unavailable"));
        _hint.Text = row switch
        {
            { Service: { CanChange: true } svc } => (L10n.IsEnglish ? $"Startup: {row.Startup}  ·  Choose a type and confirm. This will not stop {svc.Name}." : $"当前：{row.Startup}  ·  选择新方式后确认，不会停止正在运行的服务  ·  {svc.Name}"),
            { Service: { } svc } => (L10n.IsEnglish ? $"{svc.Protection}. Check the startup type for {svc.Name} in Windows Services." : $"{svc.Protection}。请在 Windows「服务」中查看 {svc.Name} 的启动类型。"),
            { Login: true, HasService: true } => L10n.T("同时匹配登录项和服务，请分别查看 Windows 登录启动项与服务设置。", "This app has a sign-in entry and a service. Check both Windows startup apps and Services."),
            { HasService: true } => L10n.T("该程序关联多个服务。请在「Windows 服务」中按 PID 查找，再选择具体服务。", "Several services share this process. Find the PID under Services and select a service."),
            { Login: true } => L10n.T("在上方「Windows 登录启动项」核对登录自启开关。关闭后仍可手动打开应用。", "Check Windows startup apps for the actual sign-in setting. You can still open the app manually."),
            null when _view == BackgroundView.Editable => L10n.T("其余服务可在 Windows「服务」中查看；登录自启请使用上方的「Windows 登录启动项」。", "Review other services in Windows Services. Use Windows startup apps to manage sign-in."),
            _ => row?.Detail ?? ""
        };
        _copy.Enabled = row?.Path != null && !_isolated;
        _details.Enabled = row != null;
        var service = row?.Service;
        _mode.Visible = _edit.Visible = service?.CanChange == true;
        _services.Visible = row?.HasService == true && service?.CanChange != true ||
            row == null && _view is BackgroundView.Services or BackgroundView.Editable;
        _mode.SelectedIndex = service?.CanChange == true ? Array.IndexOf(_modes, service.Mode) : -1;
        EnableChanges();
    }

    private void EnableChanges()
    {
        var service = Current?.Service;
        bool allowed = service?.CanChange == true && !_changing && CanEdit && _loading == null
            && ReferenceEquals(_selection, Current);
        _mode.Enabled = allowed;
        _edit.Enabled = allowed && _mode.SelectedIndex >= 0;
        _edit.Text = _edit.AccessibleName = HasChoice ? L10n.T("应用启动方式", "Apply change") : L10n.T("更改启动方式", "Change startup");
        _services.Enabled = !_isolated && !_changing;
        _undo.Visible = service?.CanChange == true && _changes.ContainsKey(service.Id);
        _undo.Enabled = allowed && _changes.TryGetValue(service!.Id, out var record) &&
            record.Last.Mode == service.Mode && ServiceEdits.SameService(record.Last, service);
    }

    private void ShowDetails()
    {
        if (Current is not { } row) return;
        var lines = new List<string>
        {
            L10n.T("程序或服务：", "App or service: ") + row.Label, L10n.T("可执行文件：", "Executable: ") + (row.Path ?? L10n.T("未知", "Unknown")),
            L10n.T("运行状态：", "Status: ") + row.State, L10n.T("主程序线索：", "Window: ") + row.Owner, L10n.T("来源：", "Source: ") + row.Source,
            L10n.T("启动方式：", "Startup type: ") + row.Startup, L10n.T("工作集：", "Working set: ") + Ui.FormatSize(row.WorkingBytes),
            L10n.T("PID：", "PID: ") + (row.Pids.Length == 0 ? "—" : row.Pids), "", row.Detail
        };
        if (row.Service is { } svc)
        {
            lines.Add(L10n.T("服务标识：", "Service ID: ") + svc.Id);
            lines.Add(svc.CanChange ? L10n.T("仅更改启动类型，不停止当前进程。", "Changing the startup type does not stop the current process.") : svc.Protection);
        }
        lines.Add("");
        lines.Add(L10n.T("主窗只表示当前桌面上的可见窗口。服务、托盘程序和其他登录会话可能没有可见主窗。", "Only windows on this desktop are visible. Services, tray apps and other sessions may have no visible window."));
        lines.Add(L10n.T("未匹配不等于不会自启；计划任务、商店应用和程序自身的启动方式可能不在此清单中。", "An unmatched app may still start automatically through a scheduled task, a Store app or its own settings."));
        using var report = new InsightReportForm(_shell, L10n.T("后台程序详情", "Background app details"), row.Label, lines);
        report.ShowDialog(FindForm());
    }

    internal ContextMenuStrip? MenuForRow(int index)
    {
        if (index < 0 || index >= _rows.Length || !ReferenceEquals(Current, _rows[index])) return null;
        var row = _rows[index];
        var menu = _menu ??= ThemedMenus.Apply(new ContextMenuStrip { Name = "BackgroundMenu" });
        if (menu.Visible) return menu;
        var oldItems = menu.Items.Cast<ToolStripItem>().ToArray();
        menu.Items.Clear();
        foreach (var old in oldItems) old.Dispose();
        void Add(string name, string label, AppIcon glyph, Action command, bool enabled = true)
        {
            var item = new TintedMenuItem(label) { Name = "BackgroundMenu" + name, Glyph = glyph, Enabled = enabled };
            item.Click += (_, _) =>
            {
                if (ReferenceEquals(Current, row) && !IsDisposed && !Disposing) command();
            };
            menu.Items.Add(item);
        }

        Add("Details", L10n.T("详细信息", "Details"), AppIcon.Info, ShowDetails);
        Add("Locate", L10n.T("定位程序文件", "Show executable in File Explorer"), AppIcon.Folder, () => Locate(row), !_isolated && row.Path != null);
        Add("CopyPath", L10n.T("复制程序路径", "Copy executable path"), AppIcon.Copy, () => Copy(row.Path), !_isolated && row.Path != null);
        if (row.Pids.Length > 0) Add("CopyPid", L10n.T("复制 PID", "Copy PID"), AppIcon.Copy, () => Copy(row.Pids), !_isolated);
        if (row.Service is { } service)
        {
            Add("CopyService", L10n.T("复制服务名称", "Copy service name"), AppIcon.Copy, () => Copy(service.Name), !_isolated);
            if (service.CanChange)
            {
                menu.Items.Add(new ToolStripSeparator());
                foreach (var mode in _modes)
                {
                    var same = mode == service.Mode;
                    var label = (same ? L10n.T("当前：", "Current: ") : L10n.T("改为", "Change to ")) + BackgroundProjection.Describe(mode);
                    Add(mode.ToString(), label, same ? AppIcon.Check : AppIcon.Bolt, () =>
                    {
                        if (!_mode.Enabled || _changing || _loading != null) return;
                        _mode.SelectedIndex = Array.IndexOf(_modes, mode);
                        Change(false);
                    }, !same && _mode.Enabled);
                }
                if (_undo.Visible) Add("Restore", L10n.T("恢复原设置", "Restore"), AppIcon.Refresh, () => Change(true), _undo.Enabled);
            }
        }
        menu.Items.Add(new ToolStripSeparator());
        if (row.HasService) Add("Service", L10n.T("打开 Windows 服务", "Open Windows Services"), AppIcon.Gear, WindowsServices, !_isolated && !_changing);
        if (row.Login || !row.HasService) Add("Login", L10n.T("打开 Windows 登录启动项", "Open Windows startup apps"), AppIcon.Gear, WindowsStartup, !_isolated);
        Add("Refresh", L10n.T("刷新列表", "Refresh list"), AppIcon.Refresh, RefreshNow, _loading == null && !_changing);
        return menu;
    }

    private void Copy(string? value)
    {
        if (_isolated || string.IsNullOrWhiteSpace(value)) return;
        var result = FileOps.CopyText(this, value);
        if (!result.Success) Ui.ShowError(this, result.Message);
    }

    private void Locate(BackgroundRow row)
    {
        if (_isolated || row.Path is not { } path) return;
        if (Path.GetDirectoryName(path) is not { } folder || !BackgroundInventory.LocalFolder(folder))
        {
            Ui.ShowInfo(this, L10n.T("仅支持定位可访问的本机程序。", "Only accessible local apps can be located."));
            return;
        }
        var result = FileOps.OpenLocation(path);
        if (!result.Success) Ui.ShowError(this, result.Message);
    }

    private void WindowsStartup() => OpenSystemPanel(false);
    private void WindowsServices() => OpenSystemPanel(true);

    private void OpenSystemPanel(bool services)
    {
        if (_isolated || _changing) return;
        var info = new ProcessStartInfo(services ? Path.Combine(Environment.SystemDirectory, "mmc.exe") :
            "ms-settings:startupapps") { UseShellExecute = true };
        if (services) info.ArgumentList.Add(Path.Combine(Environment.SystemDirectory, "services.msc"));
        ForgetSystemWindow();
        _waitingForSystem = FindForm();
        if (_waitingForSystem != null) _waitingForSystem.Activated += OnReturnFromSystem;
        try
        {
            using var process = Process.Start(info);
            if (services && Current?.Service is { } svc)
                _shell.ShowToast(L10n.T("已打开 Windows 服务", "Windows Services opened"), (L10n.IsEnglish ? $"Double-click “{svc.Name}” to check its startup type." : $"双击「{svc.Name}」查看启动类型。"));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ForgetSystemWindow();
            Ui.ShowInfo(this, services ? L10n.T("请在 Windows 搜索「服务」，按名称查看启动类型。", "Search Windows for Services, then find the service by name to check its startup type.") :
                L10n.T("请打开 Windows「设置 → 应用 → 启动」检查登录启动项。", "Open Windows Settings → Apps → Startup to check your sign-in apps."));
        }
    }

    private void OnReturnFromSystem(object? sender, EventArgs e)
    {
        ForgetSystemWindow();
        if (!HasChoice) RefreshNow();
    }

    private void ForgetSystemWindow()
    {
        if (_waitingForSystem != null) _waitingForSystem.Activated -= OnReturnFromSystem;
        _waitingForSystem = null;
    }

    private void Change(bool undo)
    {
        if (!CanEdit || _changing || _loading != null || !ReferenceEquals(Current, _selection)
            || Current?.Service is not { CanChange: true } service) return;
        if (undo ? !_undo.Enabled : !_edit.Enabled) return;
        if (!undo && !HasChoice)
        {
            _mode.Focus();
            _mode.DroppedDown = true;
            return;
        }
        var target = undo ? _changes[service.Id].Initial.Mode : _modes[_mode.SelectedIndex];
        string effect = target switch
        {
            ServiceMode.Automatic => L10n.T("下次启动 Windows 时，系统会尝试启动它。", "Windows will try to start this service at the next boot."),
            ServiceMode.Manual => L10n.T("程序仍可按需启动此服务，开机不再自动启动。", "The service will no longer start automatically at boot. Apps can still start it on demand."),
            _ => L10n.T("服务将不能启动，依赖它的功能可能不可用。", "The service will not start. Features that depend on it may stop working.")
        };
        if (service.Id.Equals("OptionsPlusUpdaterService", StringComparison.OrdinalIgnoreCase)
            && target != ServiceMode.Automatic)
            effect += L10n.T(" 可能影响 Logi Options+ 更新及设备功能。", " Logi Options+ updates and device features may be affected.");
        string prompt = (L10n.IsEnglish ? $"{service.Name} ({service.Id})\n{service.Path}\n\n" : $"{service.Name}（{service.Id}）\n{service.Path}\n\n") +
            $"{BackgroundProjection.Describe(service.Mode)} → {BackgroundProjection.Describe(target)}\n" +
            (L10n.IsEnglish ? $"{effect}\n\nThis affects all users on this PC. It does not stop a running process. You can restore the previous setting during this session." : $"{effect}\n\n此更改对整台电脑生效，不会停止当前进程。可在本次使用期间恢复原设置。");
        _changing = true;
        if (_isolated ? TestConfirm?.Invoke(prompt) != true :
            Ui.Confirm(this, undo ? L10n.T("恢复服务启动方式", "Restore service startup type") : L10n.T("更改服务启动方式", "Change service startup type"), prompt) != DialogResult.Yes)
        {
            _changing = false;
            if (!IsDisposed && !Disposing) ShowSelection();
            return;
        }
        if (IsDisposed || Disposing) return;
        _mode.Enabled = false;
        EnableChanges();
        var fixture = TestSettings;
        Run(() =>
        {
            using var settings = _isolated ? fixture!(service) : ServiceInventory.Open(service);
            return ServiceEdits.Apply(service, target, settings);
        }, (updated, error) =>
        {
            _changing = false;
            if (error != null || updated == null)
            {
                if (!_isolated) Ui.ShowError(this, (L10n.IsEnglish ? $"Check the current setting in Windows Services.\n{error?.Message}" : $"请在 Windows 服务中核对当前设置。\n{error?.Message}"));
            }
            else
            {
                var initial = _changes.TryGetValue(service.Id, out var old) && ServiceEdits.SameService(old.Last, service)
                    && old.Last.Mode == service.Mode ? old.Initial : service;
                if (initial.Mode == target) _changes.Remove(service.Id);
                else _changes[service.Id] = (initial, updated);
                if (!_isolated) _shell.ShowToast(L10n.T("启动方式已确认", "Startup type confirmed"), $"{service.Name} · {BackgroundProjection.Describe(target)}");
            }
            if (Visible && !IsDisposed && !Disposing) { ShowSelection(); RefreshNow(); }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ForgetSystemWindow();
            _menu?.Dispose();
            _replacing = true;
            _timer.Dispose();
            CancelScan();
            _icons.Dispose();
        }
        base.Dispose(disposing);
    }
}
