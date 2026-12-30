using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DiskAtlas.Core;

namespace DiskAtlas.UI;

public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _showMain = new TintedMenuItem(L10n.T("显示主窗口", "Open DiskAtlas")) { Glyph = AppIcon.Open };
    private readonly ToolStripMenuItem _toggleFloating = new TintedMenuItem(L10n.T("显示悬浮窗", "Show Quick search")) { Glyph = AppIcon.Target };
    private readonly ToolStripMenuItem _togglePause = new TintedMenuItem(L10n.T("暂停索引", "Pause indexing")) { Glyph = AppIcon.Database };
    private readonly ToolStripMenuItem _rebuild = new TintedMenuItem(L10n.T("重建索引", "Rebuild index")) { Glyph = AppIcon.Refresh };
    private readonly ToolStripMenuItem _settings = new TintedMenuItem(L10n.T("设置", "Settings")) { Glyph = AppIcon.Gear };
    private readonly ToolStripMenuItem _cancelManagedExit = new TintedMenuItem(L10n.T("取消自动退出", "Cancel automatic exit"))
        { Name = "CancelManagedExit", Glyph = AppIcon.Info, Visible = false };
    private readonly ToolStripMenuItem _exit = new TintedMenuItem(L10n.T("退出", "Exit")) { Glyph = AppIcon.None };
    private readonly Icon _idleIcon;
    private readonly Icon _busyIcon;
    private bool _busyState;
    private int _managedExit;

    public event Action? ShowMainRequested;
    public event Action? ToggleFloatingRequested;
    public event Action? TogglePauseRequested;
    public event Action? RebuildRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;
    internal event Action? CancelManagedExitRequested;

    public TrayIcon(AppShell shell)
    {
        // Icons are built once per state; Refresh only swaps the reference.
        _idleIcon = BuildIcon(false);
        _busyIcon = BuildIcon(true);

        _menu = ThemedMenus.Apply(new ContextMenuStrip());
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _showMain, _toggleFloating, new ToolStripSeparator(), _togglePause, _rebuild, new ToolStripSeparator(), _settings, new ToolStripSeparator(), _cancelManagedExit, _exit,
        });

        _showMain.Click += (_, _) => ShowMainRequested?.Invoke();
        _toggleFloating.Click += (_, _) => ToggleFloatingRequested?.Invoke();
        _togglePause.Click += (_, _) => TogglePauseRequested?.Invoke();
        _rebuild.Click += (_, _) => RebuildRequested?.Invoke();
        _settings.Click += (_, _) => SettingsRequested?.Invoke();
        _exit.Click += (_, _) => ExitRequested?.Invoke();
        _cancelManagedExit.Click += (_, _) => CancelManagedExitRequested?.Invoke();

        _icon = new NotifyIcon
        {
            Icon = _idleIcon,
            Visible = Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") != "1",
            Text = "DiskAtlas",
            ContextMenuStrip = _menu,
        };
        _icon.MouseDoubleClick += (_, _) => ShowMainRequested?.Invoke();
    }

    internal void SetManagedExit(int state)
    {
        _managedExit = state;
        _cancelManagedExit.Visible = state == 1;
        _exit.Enabled = state == 0;
        _toggleFloating.Enabled = state == 0;
    }

    public void Refresh(bool paused, bool floatingVisible, bool busy, bool restricted, long totalNodes)
    {
        _togglePause.Text = paused ? L10n.T("恢复索引", "Resume indexing") : L10n.T("暂停索引", "Pause indexing");
        _togglePause.Enabled = !busy && _managedExit == 0;
        _rebuild.Enabled = !busy && _managedExit == 0;
        _toggleFloating.Text = floatingVisible ? L10n.T("隐藏悬浮窗", "Hide Quick search") : L10n.T("显示悬浮窗", "Show Quick search");

        // NotifyIcon setters cross into Shell_NotifyIcon; assign only when the value changes.
        string text = L10n.IsEnglish
            ? $"DiskAtlas — {(busy ? "Indexing…" : "Ready")} · {totalNodes:N0} indexed{(restricted ? " (restricted)" : string.Empty)}"
            : $"DiskAtlas — {(busy ? "索引中…" : "就绪")} {totalNodes:N0} 项{(restricted ? "（受限模式）" : string.Empty)}";
        if (_managedExit == 1)
            text = L10n.T("DiskAtlas：当前任务完成并保存后退出", "DiskAtlas: exits when current work finishes");
        else if (_managedExit == 2)
            text = L10n.T("DiskAtlas：正在停止任务，随后退出", "DiskAtlas: stopping work before exit");
        busy |= _managedExit != 0;
        if (!string.Equals(_icon.Text, text, StringComparison.Ordinal))
        {
            _icon.Text = text;
        }

        if (_busyState != busy)
        {
            _busyState = busy;
            _icon.Icon = busy ? _busyIcon : _idleIcon;
        }
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public void ShowError(string title, string text)
    {
        try
        {
            _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.Error);
        }
        catch
        {
        }
    }

    /// <summary>Builds the tray icon; the dot marks work in progress.</summary>
    private static Icon BuildIcon(bool busy = false)
    {
        using var native = new Icon(Ui.AppIcon(), new Size(32, 32));
        if (!busy) return (Icon)native.Clone();
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.DrawIcon(native, new Rectangle(0, 0, 32, 32));
            using var rim = new SolidBrush(Color.FromArgb(20, 23, 41));
            using var mark = new SolidBrush(Color.FromArgb(255, 203, 138));
            g.FillEllipse(rim, 20, 20, 12, 12);
            g.FillEllipse(mark, 22, 22, 8, 8);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _idleIcon.Dispose();
        _busyIcon.Dispose();
    }
}

public sealed class PromptForm : DeskDialog
{
    private readonly ThemedTextBox _text;

    public PromptForm(string title, string initial, int maxLength)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = Theme.Current.Surface;

        _text = new ThemedTextBox { Text = initial, Font = Theme.Current.FontBody };
        _text.MaxLength = maxLength;
        _text.AccessibleName = title;
        _text.ApplyTheme();
        _text.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                DialogResult = DialogResult.OK;
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        var ok = new FluentButton
        {
            Text = L10n.T("确定", "OK"),
            Tone = FluentButton.ButtonTone.Primary,
            DialogResult = DialogResult.OK,
        };
        var cancel = new FluentButton
        {
            Text = L10n.T("取消", "Cancel"),
            DialogResult = DialogResult.Cancel,
        };

        Controls.Add(_text);
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        var heading = new Label
        {
            Parent = this, Text = L10n.T("名称", "Name"), Font = Theme.Current.FontSubtitle,
            ForeColor = Theme.Current.TextPrimary, AutoEllipsis = true
        };
        DialogStyle.Title(heading, AppIcon.Doc);
        DialogStyle.Layout(this, 460, d =>
        {
            _text.SetBounds(d.Left, d.Heading(heading) + d.Space, d.Span, d.Row);
            return d.Buttons(_text.Bottom + d.Px(16), true, ok, cancel);
        });

        Shown += (_, _) =>
        {
            _text.FocusInput();
            _text.SelectAll();
        };
    }

    public string Value => _text.Text;
}

public sealed class ProgressWindow : DeskDialog
{
    private readonly Label _label = new();
    private readonly Label _detailLabel = new();
    private readonly FluentButton _cancel = new();
    private readonly FluentButton _background = new();
    private readonly ThemeRail _bar = new();
    private readonly Label _percent = new();

    public event Action? CancelRequested;

    public event Action? BackgroundRequested;

    public ProgressWindow(string title)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        // Bottom-right of the work area; centered would cover the table the user is reading.
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        ControlBox = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Theme.Current.Surface;

        PopupChrome.Attach(this, () => PopupChrome.Desk(Theme.Current));

        var theme = Theme.Current;

        int titleHeight = Ui.MeasureHeight(theme.FontSubtitle) + 4;
        int detailHeight = Ui.MeasureHeight(theme.FontCaption) + 2;

        _label.AutoSize = false;
        _label.Height = titleHeight;
        _label.Font = theme.FontSubtitle;
        _label.ForeColor = theme.TextPrimary;
        _label.BackColor = theme.Surface;
        _label.Text = title;
        _label.AutoEllipsis = false;

        _detailLabel.AutoSize = false;
        _detailLabel.Height = detailHeight;
        _detailLabel.Font = theme.FontCaption;
        _detailLabel.ForeColor = theme.TextSecondary;
        _detailLabel.BackColor = theme.Surface;
        _detailLabel.Text = string.Empty;

        _bar.Height = 5;

        _percent.AutoSize = false;
        _percent.Font = theme.FontCaption;
        _percent.ForeColor = theme.TextSecondary;
        _percent.BackColor = theme.Surface;
        _percent.TextAlign = ContentAlignment.MiddleRight;
        _percent.Text = "0%";

        _cancel.Text = L10n.T("取消索引", "Cancel indexing");
        _cancel.Tone = FluentButton.ButtonTone.Danger;
        _cancel.Click += (_, _) => CancelRequested?.Invoke();

        _background.Text = L10n.T("后台运行", "Run in background");
        _background.Tone = FluentButton.ButtonTone.Primary;
        _background.Click += (_, _) =>
        {
            BackgroundRequested?.Invoke();
            Hide();
        };

        Controls.Add(_label);
        Controls.Add(_detailLabel);
        Controls.Add(_bar);
        Controls.Add(_percent);
        Controls.Add(_cancel);
        Controls.Add(_background);

        DialogStyle.Title(_label, AppIcon.Database);
        _label.AutoEllipsis = true;
        _detailLabel.AutoEllipsis = true;
        _detailLabel.UseMnemonic = false;
        DialogStyle.Layout(this, 520, d =>
        {
            int top = d.Heading(_label);
            _detailLabel.SetBounds(d.Left, top, d.Span, Ui.MeasureHeight(_detailLabel.Font) + d.Px(4));
            int y = _detailLabel.Bottom + d.Space;
            int percentWidth = Math.Max(d.Px(48), Ui.MeasureWidth("100%", _percent.Font));
            _percent.SetBounds(d.Right - percentWidth, y, percentWidth, d.Row);
            _bar.SetBounds(d.Left, y + (d.Row - d.Px(6)) / 2, _percent.Left - d.Space - d.Left, d.Px(6));
            return d.Buttons(_percent.Bottom + d.Px(16), true, _cancel, _background);
        });
        MoveToCorner();
        DpiChanged += (_, _) => BeginInvoke(() => MoveToCorner(Screen.FromControl(this)));

        FormClosing += (_, e) =>
        {
            // Closing only hides the window; cancelling requires the button.
            e.Cancel = true;
            Hide();
        };
    }

    private void MoveToCorner(Screen? monitor = null)
    {
        monitor ??= Owner is { } owner ? Screen.FromControl(owner) : Screen.FromPoint(Cursor.Position);
        var area = monitor.WorkingArea;
        int pad = LogicalToDeviceUnits(DialogStyle.Inset);
        Location = new Point(Math.Max(area.Left, area.Right - Width - pad), Math.Max(area.Top, area.Bottom - Height - pad));
    }

    internal void ApplyAppearance()
    {
        var theme = Theme.Current;
        BackColor = _label.BackColor = _detailLabel.BackColor = _percent.BackColor = _bar.BackColor = theme.Surface;
        _label.ForeColor = theme.TextPrimary;
        _detailLabel.ForeColor = _percent.ForeColor = theme.TextSecondary;
        _label.Font = theme.FontSubtitle;
        _detailLabel.Font = _percent.Font = theme.FontCaption;
        _background.CornerBackdrop = _cancel.CornerBackdrop = theme.Background;
        DialogStyle.Command(_background);
        DialogStyle.Command(_cancel);
        if (IsHandleCreated) PopupChrome.Refresh(this);
        Invalidate(true);
    }

    public void Update(string text, double percent, string? detail = null)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => Update(text, percent, detail));
            return;
        }

        _label.Text = text;
        if (detail is not null)
        {
            _detailLabel.Text = detail;
        }

        _bar.SetPercent(percent, Visible);
        // NaN means unknown total; showing 0% would contradict the sweeping bar.
        _percent.Text = double.IsNaN(percent) ? "…" : $"{Math.Clamp(percent, 0, 100):0}%";
    }

    public void Finish()
    {
        if (InvokeRequired)
        {
            BeginInvoke(Finish);
            return;
        }

        _bar.SetPercent(100, false);
        _label.Text = L10n.T("完成", "Done");
        Hide();
    }

    protected override void SetVisibleCore(bool value)
    {
        base.SetVisibleCore(value);
        if (!Disposing && !IsDisposed) _bar?.SetAnimationVisible(value && Visible);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        MoveToCorner();
    }

    /// <summary>Known progress fills; -1 sweeps a marquee bar.</summary>
    private sealed class ThemeRail : Control
    {
        private double _percent;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 24 };
        private double _sweep;
        private bool _indeterminate;

        public ThemeRail()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.Current.Surface;
            _timer.Tick += (_, _) =>
            {
                _sweep += 0.055;
                if (_sweep > 1d)
                {
                    _sweep = 0;
                }

                Invalidate();
            };
        }

        public void SetPercent(double percent, bool windowVisible)
        {
            bool indeterminate = double.IsNaN(percent) || percent < 0 || percent > 100;
            _indeterminate = indeterminate;
            _percent = double.IsNaN(percent) ? 0 : Math.Clamp(percent, 0, 100);
            SetAnimationVisible(windowVisible);
            Invalidate();
        }

        internal void SetAnimationVisible(bool visible)
        {
            if (!Disposing && !IsDisposed) _timer.Enabled = visible && _indeterminate;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var theme = Theme.Current;
            g.Clear(theme.Surface);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            var rail = ClientRectangle;
            using (var back = new SolidBrush(theme.SecondarySurface))
            {
                Theme.FillRoundedRectangle(g, back, rail, 3);
            }

            using (var fill = new SolidBrush(theme.Primary))
            {
                if (_indeterminate)
                {
                    int w = Math.Max(40, rail.Width / 4);
                    int x = (int)((rail.Width - w) * (1 - Math.Abs(_sweep * 2 - 1)));
                    Theme.FillRoundedRectangle(g, fill, new Rectangle(rail.X + x, rail.Y, w, rail.Height), 3);
                }
                else if (_percent > 0)
                {
                    int w = Math.Max(6, (int)(rail.Width * _percent / 100d));
                    Theme.FillRoundedRectangle(g, fill, new Rectangle(rail.X, rail.Y, w, rail.Height), 3);
                }
                // At 0% the track stays empty; a static quarter bar would read as 25% done.
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
