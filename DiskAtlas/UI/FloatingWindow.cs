using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DiskAtlas.Core;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

/// <summary>Themed ToolStrip renderer; the chrome window owns the edge, so only content is drawn here.</summary>
public sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
{
    public ThemedMenuRenderer()
        : base(new ThemedColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(NightFieldChrome.PopupFace(Theme.Current));
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        // The chrome window draws the hairline edge under the clipped content window.
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed)) return;
        var t = Theme.Current;
        int x = Scale(e.ToolStrip, 4), y = Scale(e.ToolStrip, 2);
        var box = new Rectangle(x, y, Math.Max(1, e.Item.Width - 2*x), Math.Max(1, e.Item.Height - 2*y));
        using var brush = new SolidBrush(e.Item is TintedMenuItem { Danger: true }
            ? t.DangerSubtle : e.Item.Pressed ? t.PrimarySubtleStrong : t.PrimarySubtle);
        Theme.FillRoundedRectangle(e.Graphics, brush, box, Scale(e.ToolStrip, Theme.RadiusControl));
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        // Keep the glyph gutter on the same surface; no Win32 gradient separator.
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        if (e.Direction != ArrowDirection.Right)
        {
            e.ArrowColor = Theme.Current.TextSecondary;
            base.OnRenderArrow(e);
            return;
        }
        var t = Theme.Current;
        var owner = e.Item?.Owner;
        int side = Scale(owner, 16);
        var box = new Rectangle(e.ArrowRectangle.Left + (e.ArrowRectangle.Width - side) / 2,
            e.ArrowRectangle.Top + (e.ArrowRectangle.Height - side) / 2, side, side);
        Icons.Draw(e.Graphics, AppIcon.ChevronRight, box,
            e.Item is { Enabled: false } ? t.TextMuted : e.Item?.Selected == true ? t.Primary : t.TextSecondary,
            1.6f * (owner?.DeviceDpi ?? 96) / 96f);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var theme = Theme.Current;
        int y = e.Item.Height / 2;
        int inset = Scale(e.ToolStrip, 12);
        using var pen = new Pen(theme.Border, 1f);
        e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset, y);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var theme = Theme.Current;
        bool disabled = !e.Item.Enabled;
        bool danger = e.Item is TintedMenuItem { Danger: true };
        e.TextColor = disabled
            ? theme.TextMuted
            : danger
                ? theme.Danger
                : e.Item.Selected ? theme.Primary : theme.TextPrimary;

        string shortcut = (e.Item as ToolStripMenuItem)?.ShortcutKeyDisplayString ?? string.Empty;
        // WinForms also calls this method for its separate shortcut column. We lay out both once.
        if (shortcut.Length > 0 && e.Text == shortcut && e.Text != e.Item.Text) return;
        if (e.Item is TintedMenuItem { Glyph: not AppIcon.None, Checked: false } command)
        {
            int side = Scale(e.ToolStrip, 16), gap = Scale(e.ToolStrip, 7);
            var icon = new Rectangle(Math.Max(Scale(e.ToolStrip, 4), e.TextRectangle.X - gap - side),
                (e.Item.Height - side) / 2, side, side);
            Icons.Draw(e.Graphics, command.Glyph, icon,
                !disabled && !danger && !e.Item.Selected ? theme.TextSecondary : e.TextColor,
                1.6f * (e.ToolStrip?.DeviceDpi ?? 96) / 96f);
        }
        var shortcutFont = theme.FontCaption;
        int shortcutWidth = shortcut.Length > 0 ? Ui.MeasureWidth(shortcut, shortcutFont) : 0;
        int shortcutLeft = e.Item.Width - shortcutWidth - Scale(e.ToolStrip, 12);

        // The item's own text rectangle leaves more room below than above; centre on the full row.
        var bounds = new Rectangle(e.TextRectangle.X, 0,
            Math.Max(10, e.TextRectangle.Width - 4), e.Item.Height);
        if (shortcutWidth > 0)
        {
            bounds.Width = Math.Max(10, Math.Min(bounds.Width,
                shortcutLeft - bounds.Left - Scale(e.ToolStrip, 8)));
        }

        // During an inter-monitor transition WinForms can rescale an already scaled item.
        var font = theme.FontBody;
        TextRenderer.DrawText(e.Graphics, e.Item.Text ?? string.Empty, font, bounds, e.TextColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (shortcutWidth > 0 && shortcutLeft > bounds.Left)
        {
            TextRenderer.DrawText(e.Graphics, shortcut, shortcutFont,
                new Rectangle(shortcutLeft, bounds.Y, shortcutWidth + 2, bounds.Height),
                disabled ? theme.TextMuted : Theme.Alpha(theme.TextMuted, 220),
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var theme = Theme.Current;
        var box = e.ImageRectangle;
        float cx = box.X + box.Width / 2f, cy = box.Y + box.Height / 2f;
        float arm = Math.Min(box.Width, box.Height) / 2f;
        using var pen = new Pen(theme.Primary, Math.Max(1.4f, (e.ToolStrip?.DeviceDpi ?? 96) / 96f * 1.5f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(cx - arm * 0.5f, cy),
            new PointF(cx - arm * 0.15f, cy + arm * 0.35f),
            new PointF(cx + arm * 0.5f, cy - arm * 0.35f),
        });
    }

    internal static int Scale(ToolStrip? strip, int n) => strip?.LogicalToDeviceUnits(n) ?? n;

    private sealed class ThemedColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => NightFieldChrome.PopupFace(Theme.Current);
        public override Color MenuItemSelected => Theme.Current.SurfaceHover;
        public override Color MenuItemSelectedGradientBegin => Theme.Current.SurfaceHover;
        public override Color MenuItemSelectedGradientEnd => Theme.Current.SurfaceHover;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuBorder => Theme.Current.Border;
        public override Color ImageMarginGradientBegin => NightFieldChrome.PopupFace(Theme.Current);
        public override Color ImageMarginGradientMiddle => NightFieldChrome.PopupFace(Theme.Current);
        public override Color ImageMarginGradientEnd => NightFieldChrome.PopupFace(Theme.Current);
        public override Color SeparatorDark => Theme.Current.Border;
        public override Color SeparatorLight => Theme.Current.Border;
        public override Color ToolStripGradientBegin => NightFieldChrome.PopupFace(Theme.Current);
        public override Color ToolStripGradientMiddle => NightFieldChrome.PopupFace(Theme.Current);
        public override Color ToolStripGradientEnd => NightFieldChrome.PopupFace(Theme.Current);
    }
}

/// <summary>Menu item that can paint its text in the danger colour.</summary>
public sealed class TintedMenuItem : ToolStripMenuItem
{
    public TintedMenuItem(string text) : base(text)
    {
    }

    public bool Danger { get; set; }
    internal AppIcon Glyph { get; init; }
}

public static class ThemedMenus
{
    private static readonly Padding MenuPadding = new(5, 6, 5, 6);
    private static readonly Padding ItemPadding = new(10, 6, 10, 6);

    public static ContextMenuStrip Apply(ContextMenuStrip menu)
    {
        menu.Renderer = new ThemedMenuRenderer();
        menu.BackColor = NightFieldChrome.PopupFace(Theme.Current);
        menu.ForeColor = Theme.Current.TextPrimary;
        menu.Font = Theme.Current.FontBody;
        menu.ShowImageMargin = false;
        menu.DropShadowEnabled = false;
        menu.AutoSize = true;
        menu.Padding = Pad(menu, MenuPadding);
        menu.HandleCreated += (_, _) => InstantPopup.Apply(menu.Handle);
        if (menu.IsHandleCreated)
        {
            InstantPopup.Apply(menu.Handle);
        }

        menu.Opening += (_, _) =>
        {
            menu.BackColor = NightFieldChrome.PopupFace(Theme.Current);
            menu.ForeColor = Theme.Current.TextPrimary;
            menu.Font = Theme.Current.FontBody;
            menu.Padding = Pad(menu, MenuPadding);
            Configure(menu);
        };
        menu.Opened += (_, _) => Settle(menu);

        PopupChrome.AttachMenu(menu);
        new ItemTips(menu);

        return menu;
    }

    /// <summary>WinForms rescales the font when the real DPI arrives, so re-apply the metrics now that
    /// the handle is known, then size the drop-down to its items: the preferred width leaves out their
    /// padding, and AutoSize would snap an explicit width straight back.</summary>
    private static void Settle(ToolStripDropDown menu, bool verifyScale = true)
    {
        menu.Font = Theme.Current.FontBody;
        menu.Padding = Pad(menu, MenuPadding);
        Configure(menu);
        menu.PerformLayout();

        var preferred = menu.GetPreferredSize(Size.Empty);
        int content = 0;
        foreach (ToolStripItem item in menu.Items)
        {
            content = Math.Max(content, item.Width);
        }

        menu.AutoSize = false;
        var work = Screen.FromRectangle(menu.Bounds).WorkingArea;
        int width = Math.Min(work.Width, Math.Max(preferred.Width, content));
        int height = Math.Min(preferred.Height, work.Height);
        bool bottomAnchored = menu.Bottom >= work.Bottom - 1;
        int x = Math.Max(work.Left, Math.Min(menu.Left, work.Right - width));
        int y = Math.Max(work.Top, Math.Min(bottomAnchored ? menu.Bottom - height : menu.Top,
            work.Bottom - height));
        menu.SetBounds(x, y, width, height);

        // Reused menus can receive their DPI adjustment after Opened. Check once
        // after this window-message turn, not on every paint or mouse movement.
        if (verifyScale && menu.IsHandleCreated && !menu.IsDisposed)
        {
            menu.BeginInvoke(new Action(() =>
            {
                if (menu.IsDisposed || !menu.Visible) return;
                var body = Theme.Current.FontBody;
                if (!body.Equals(menu.Font) ||
                    menu.Items.OfType<ToolStripMenuItem>().Any(node => !body.Equals(node.Font)))
                    Settle(menu, verifyScale: false);
            }));
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ToolStripDropDown, object> Prepared = new();

    private static Padding Pad(ToolStrip strip, Padding padding)
    {
        var reference = Metrics(strip);
        return new Padding(
            reference.LogicalToDeviceUnits(padding.Left), reference.LogicalToDeviceUnits(padding.Top),
            reference.LogicalToDeviceUnits(padding.Right), reference.LogicalToDeviceUnits(padding.Bottom));
    }

    /// <summary>Until the handle exists DeviceDpi is the process default, which inflates the first
    /// layout; the control that opened the menu is on the same monitor and knows the real DPI.</summary>
    private static Control Metrics(ToolStrip strip)
    {
        if (strip.IsHandleCreated)
        {
            return strip;
        }

        for (ToolStrip? owner = strip; owner is not null; owner = (owner as ToolStripDropDown)?.OwnerItem?.Owner)
        {
            if (owner is ContextMenuStrip { SourceControl: { IsHandleCreated: true } source })
            {
                return source;
            }
        }

        return strip;
    }

    private static void Configure(ToolStripDropDown current)
    {
        if (current is ToolStripDropDownMenu rows &&
            current.Items.OfType<TintedMenuItem>().Any(item => item.Glyph != AppIcon.None))
            rows.ShowImageMargin = true;
        foreach (var item in current.Items)
        {
            if (item is ToolStripMenuItem node)
            {
                // A reused tray menu carries a per-item font after a monitor change.
                node.Font = Theme.Current.FontBody;
                node.Padding = Pad(current, ItemPadding);
            }

            if (item is not ToolStripDropDownItem { HasDropDownItems: true } parent)
            {
                continue;
            }

            var child = parent.DropDown;
            child.BackColor = NightFieldChrome.PopupFace(Theme.Current);
            child.ForeColor = Theme.Current.TextPrimary;
            child.Font = Theme.Current.FontBody;
            child.Renderer = current.Renderer;
            if (child is ToolStripDropDownMenu drop)
            {
                drop.ShowImageMargin = false;
            }

            child.Padding = Pad(child, MenuPadding);
            if (!Prepared.TryGetValue(child, out _))
            {
                Prepared.Add(child, new object());
                child.DropShadowEnabled = false;
                child.HandleCreated += (_, _) => InstantPopup.Apply(child.Handle);
                if (child.IsHandleCreated)
                {
                    InstantPopup.Apply(child.Handle);
                }

                child.Opened += (_, _) => Settle(child);
                new ItemTips(child);
                PopupChrome.AttachMenu(child);
            }

            Configure(child);
        }
    }

    /// <summary>Disabled items explain themselves; the system item tooltip cannot follow the theme.</summary>
    private sealed class ItemTips
    {
        private readonly ToolStripDropDown _menu;
        private readonly ThemedToolTip _tip = new() { AutoPopDelay = 8000 };
        private readonly System.Windows.Forms.Timer _delay = new() { Interval = 350 };
        private ToolStripItem? _hover;

        public ItemTips(ToolStripDropDown menu)
        {
            _menu = menu;
            _menu.ShowItemToolTips = false;
            _delay.Tick += (_, _) => Show();
            menu.MouseMove += (_, e) => Hover(menu.GetItemAt(e.Location));
            menu.MouseLeave += (_, _) => Clear();
            menu.Closed += (_, _) => Clear();
            menu.Disposed += (_, _) =>
            {
                _delay.Dispose();
                _tip.Dispose();
            };
        }

        private void Hover(ToolStripItem? item)
        {
            if (ReferenceEquals(item, _hover))
            {
                return;
            }

            _hover = item;
            _delay.Stop();
            _tip.Hide(_menu);
            if (item is not null && !string.IsNullOrEmpty(item.ToolTipText))
            {
                _delay.Start();
            }
        }

        private void Clear()
        {
            _hover = null;
            _delay.Stop();
            _tip.Hide(_menu);
        }

        private void Show()
        {
            _delay.Stop();
            if (_hover is not { } item || string.IsNullOrEmpty(item.ToolTipText))
            {
                return;
            }

            var point = _menu.PointToClient(Cursor.Position);
            _tip.ShowNear(item.ToolTipText, _menu, point, 8000);
        }
    }
}

/// <summary>Floating ball: click opens the panel, double-click the main window, right-click menu; drag snaps to screen edges.</summary>
public sealed class FloatingBall : Form
{
    private const int BallDiameter = 54;
    private const int BallHoverDiameter = 58;
    private const int WindowSize = 84;
    private static readonly Point BallCenter = new(35, 48);
    private static readonly Rectangle BadgeBounds = new(52, 5, 28, 28);

    private readonly AppShell _shell;
    private readonly FloatingCommandPanel _panel;
    private Point _dragOffset;
    private bool _dragging;
    private bool _hover;
    private int _newFilesCount;
    private bool _shown;

    private readonly System.Windows.Forms.Timer _scanTimer = new() { Interval = 33 };
    private long _scanStarted;
    private float _scanAngle;
    private readonly Animator _scaleAnim = new();
    private readonly Animator _badgeAnim = new();
    private readonly ThemedToolTip _tip = new() { InitialDelay = 350, ReshowDelay = 200, AutoPopDelay = 6000 };
    private double _scaleAmount;
    private double _badgePulse;

    public FloatingBall(AppShell shell, FloatingCommandPanel panel)
    {
        _shell = shell;
        _panel = panel;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        Size = new Size(WindowSize, WindowSize);
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        MinimizeBox = false;
        MaximizeBox = false;
        ControlBox = false;
        BackColor = shell.Theme.Surface;

        UpdateRegion();
        SetDefaultLocation();

        MouseDown += OnBallMouseDown;
        MouseMove += OnBallMouseMove;
        MouseUp += OnBallMouseUp;
        MouseEnter += (_, _) =>
        {
            _hover = true;
            _scaleAnim.Play(_scaleAmount, 1, 120, v => { _scaleAmount = v; Invalidate(); });
            _tip.SetToolTip(this, L10n.T("单击：快捷检索　双击：打开主窗口　右键：更多", "Click to search · Double-click for the main window · Right-click for more"));
            UpdateRegion();
            Invalidate();
        };
        MouseLeave += (_, _) =>
        {
            _hover = false;
            _scaleAnim.Play(_scaleAmount, 0, 120, v => { _scaleAmount = v; Invalidate(); });
            UpdateRegion();
            Invalidate();
        };
        MouseClick += OnBallMouseClick;
        MouseDoubleClick += (_, _) => _shell.ShowMain();
        LocationChanged += (_, _) => _panel.Reposition(this);

        BuildContextMenu();
        _scanTimer.Tick += (_, _) =>
        {
            // Elapsed time, not frame count: don't burst through missed frames after a UI stall.
            _scanAngle = (Environment.TickCount64 - _scanStarted) % 1440 * .25f;
            Invalidate(CircleRect());
        };
        _shell.Searches.Changed += SearchActivityChanged;
        VisibleChanged += (_, _) => SyncScan();
        HandleCreated += (_, _) => SyncScan();
    }

    private void SearchActivityChanged()
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        if (!InvokeRequired) { SyncScan(); return; }
        try { BeginInvoke((Action)SyncScan); }
        catch (InvalidOperationException) { } // Window closed while a search finished.
    }

    private void SyncScan()
    {
        if (IsDisposed || Disposing) return;
        bool active = Visible && _shell.Searches.IsActive;
        if (active == _scanTimer.Enabled) return;
        _scanStarted = Environment.TickCount64;
        _scanAngle = 0;
        _scanTimer.Enabled = active;
        if (!active) Invalidate(CircleRect()); // Restore the original, exact resting angle.
    }

    public Rectangle BallScreenBounds
    {
        get
        {
            var rect = CircleRect();
            return new Rectangle(Location.X + rect.X, Location.Y + rect.Y, rect.Width, rect.Height);
        }
    }

    /// <summary>Hit area must follow the hover scale, or clicks land outside the drawn ball.</summary>
    private Rectangle CircleRect()
    {
        int d = BallDiameter + (int)Math.Round((BallHoverDiameter - BallDiameter) * Math.Clamp(_scaleAmount, 0, 1));
        return new Rectangle(BallCenter.X - d / 2, BallCenter.Y - d / 2, d, d);
    }

    private void UpdateRegion()
    {
        using var path = new GraphicsPath();
        path.AddEllipse(CircleRect());
        if (BadgeVisible)
        {
            path.AddEllipse(BadgeBounds);
        }

        var previous = Region;
        Region = new Region(path);
        previous?.Dispose();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000008;  // WS_EX_TOPMOST
            cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000080;  // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    private void SetDefaultLocation()
    {
        var screen = Screen.PrimaryScreen?.WorkingArea ?? Screen.AllScreens[0].WorkingArea;
        int defaultX = screen.Right - Width - 24;
        int defaultY = screen.Bottom - Height - 24;

        int savedX = _shell.Config.FloatingWindowX;
        int savedY = _shell.Config.FloatingWindowY;
        if (savedX > screen.Left - 200 && savedY > screen.Top - 200 &&
            Screen.AllScreens.Any(s => s.WorkingArea.Contains(new Point(savedX + Width / 2, savedY + Height / 2))))
        {
            Location = new Point(savedX, savedY);
        }
        else
        {
            Location = new Point(defaultX, defaultY);
        }
    }

    public void EnsureVisible()
    {
        if (!_shown)
        {
            _shown = true;
            Show();
        }
        else if (!Visible)
        {
            Show();
        }
        else
        {
            return;
        }

        var center = new Point(Location.X + Width / 2, Location.Y + Height / 2);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.Contains(center)))
        {
            SetDefaultLocation();
        }

        _panel.Reposition(this);
        Invalidate();
    }

    /// <summary>Moves the ball to the cursor monitor only when it is not already there, so the hotkey never disturbs a placed ball.</summary>
    public void EnsureOnCursorScreen()
    {
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        var center = new Point(Location.X + Width / 2, Location.Y + Height / 2);
        if (work.Contains(center))
        {
            return;
        }

        int x = work.Right - Width - (int)Math.Round(24 * (DeviceDpi > 0 ? DeviceDpi / 96.0 : 1.0));
        int y = work.Top + (work.Height - Height) / 2;
        Location = new Point(x, y);
        _panel.Reposition(this);
        Invalidate();
    }

    /// <summary>Badge shows when enabled and there are unread additions.</summary>
    private bool BadgeVisible => _shell.Config.FloatingBadgeEnabled && _newFilesCount > 0;

    /// <summary>Badge toggle applies immediately: recompute hit area and repaint.</summary>
    public void RefreshBadge()
    {
        _badgePulse = 0;
        UpdateRegion();
        Invalidate();
    }

    public void IncrementNewFiles(int count = 1)
    {
        _newFilesCount += count;
        if (!_shell.Config.FloatingBadgeEnabled)
        {
            // Counting continues while the badge is hidden; enabling it shows the latest count.
            return;
        }

        _badgeAnim.Play(_badgePulse, 1, 200, v =>
        {
            _badgePulse = v;
            Invalidate();
        }, () => _badgeAnim.Play(1, 0, 420, v => { _badgePulse = v; Invalidate(); }, ease: Ease.OutCubic));

        UpdateRegion();
        Invalidate();
    }

    public void ResetNewFiles()
    {
        if (_newFilesCount == 0)
        {
            return;
        }

        _newFilesCount = 0;
        UpdateRegion();
        Invalidate();
    }

    private void BuildContextMenu()
    {
        var menu = ThemedMenus.Apply(new ContextMenuStrip());

        menu.Items.Add(Item(L10n.T("快捷检索面板", "Quick search"), AppIcon.Search, () => TogglePanel()));
        menu.Items.Add(Item(L10n.T("打开主窗口", "Open main window"), AppIcon.Open, () => _shell.ShowMain()));
        menu.Items.Add(Item(L10n.T("打开数据目录", "Open data folder"), AppIcon.Folder, () => _shell.OpenDataDirectory()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(L10n.T("暂停 / 恢复索引", "Pause / resume indexing"), AppIcon.Database, () => _shell.TogglePause()));
        menu.Items.Add(Item(L10n.T("后台重建索引", "Rebuild index in background"), AppIcon.Refresh, () => _shell.Rebuild()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(L10n.T("系统设置", "Settings"), AppIcon.Gear, () =>
        {
            _shell.ShowMain();
            _shell.Main?.ShowPage("settings");
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item(L10n.T("隐藏悬浮球", "Hide floating button"), AppIcon.Target, () => _shell.ToggleFloating()));
        menu.Items.Add(Item(L10n.T("退出 DiskAtlas", "Exit DiskAtlas"), AppIcon.None, () => _shell.RaiseExit()));

        ContextMenuStrip = menu;
    }

    private static ToolStripMenuItem Item(string text, AppIcon glyph, Action action)
    {
        var node = new TintedMenuItem(text) { Glyph = glyph };
        node.Click += (_, _) => action();
        return node;
    }

    private void TogglePanel()
    {
        if (_panel.Visible)
        {
            _panel.Hide();
        }
        else
        {
            ResetNewFiles();
            _panel.ShowNear(this);
        }
    }

    private void OnBallMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !_dragging)
        {
            TogglePanel();
        }
    }

    private void OnBallMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _dragOffset = e.Location;
            Invalidate();
        }
    }

    private void OnBallMouseMove(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        if (!_dragging)
        {
            if (Math.Abs(e.X - _dragOffset.X) < 3 && Math.Abs(e.Y - _dragOffset.Y) < 3)
            {
                return;
            }

            _dragging = true;
            Invalidate();
        }

        Location = PointToScreen(new Point(e.X - _dragOffset.X, e.Y - _dragOffset.Y));
    }

    private void OnBallMouseUp(object? sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;

        var screen = Screen.FromPoint(Location).WorkingArea;
        const int snapDistance = 56;
        const int margin = 8;
        int x = Location.X;
        int y = Location.Y;

        if (Math.Abs(x - screen.Left) < snapDistance) x = screen.Left + margin;
        else if (Math.Abs(screen.Right - (x + Width)) < snapDistance) x = screen.Right - Width - margin;

        if (Math.Abs(y - screen.Top) < snapDistance) y = screen.Top + margin;
        else if (Math.Abs(screen.Bottom - (y + Height)) < snapDistance) y = screen.Bottom - Height - margin;

        Location = new Point(
            Math.Clamp(x, screen.Left, screen.Right - Width),
            Math.Clamp(y, screen.Top, screen.Bottom - Height));

        _shell.Config.FloatingWindowX = Location.X;
        _shell.Config.FloatingWindowY = Location.Y;
        _shell.SaveConfig();
        Invalidate();
    }

    public void ApplyTheme()
    {
        BackColor = _shell.Theme.Surface;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _shell.Theme;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var circle = CircleRect();
        float scale = circle.Width / (float)BallDiameter;

        if (_dragging)
        {
            using var glow = new Pen(Theme.Alpha(theme.Primary, 90), 2f);
            g.DrawEllipse(glow, RectangleF.Inflate(circle, 3, 3));
        }

        using (var brush = new LinearGradientBrush(circle,
                   theme.Primary,
                   Theme.Blend(theme.Primary, Color.Black, 0.32),
                   LinearGradientMode.ForwardDiagonal))
        {
            g.FillEllipse(brush, circle);
        }

        using (var gloss = new SolidBrush(Theme.Alpha(Color.White, 26)))
        {
            g.FillEllipse(gloss, new RectangleF(
                circle.X + circle.Width * 0.16f, circle.Y + circle.Height * 0.10f,
                circle.Width * 0.68f, circle.Height * 0.42f));
        }

        using (var pen = new Pen(Theme.Alpha(Color.White, _hover || _dragging ? 190 : 110), 1.4f))
        {
            g.DrawEllipse(pen, circle);
        }

        float cx = circle.X + circle.Width / 2f, cy = circle.Y + circle.Height / 2f;
        float outer = 16.5f * scale, inner = 10.5f * scale;
        using (var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 2.2f * scale))
        {
            g.DrawEllipse(pen, cx - outer, cy - outer, outer * 2, outer * 2);
        }

        using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 1.6f * scale))
        {
            g.DrawEllipse(pen, cx - inner, cy - inner, inner * 2, inner * 2);
        }

        float a0 = -84f + _scanAngle, a1 = -18f + _scanAngle;
        const int steps = 28;
        float span = (a1 - a0) / steps;
        float pie = outer - 1.2f * scale;
        using var sweep = new SolidBrush(Color.White);
        for (int i = 0; i < steps; i++)
        {
            float u = i / (steps - 1f);
            sweep.Color = Color.FromArgb((int)(40 + 150 * MathF.Pow(u, 1.3f)), 255, 255, 255);
            g.FillPie(sweep, cx - pie, cy - pie, pie * 2, pie * 2, a0 + (a1 - a0) * u, span + 1.5f);
        }

        float edge = a1 * MathF.PI / 180f;
        using (var pen = new Pen(Color.White, 2.2f * scale)
               {
                   StartCap = LineCap.Round,
                   EndCap = LineCap.Round,
               })
        {
            g.DrawLine(pen, cx, cy, cx + outer * MathF.Cos(edge), cy + outer * MathF.Sin(edge));
        }

        using (var pivot = new SolidBrush(Color.White))
        {
            g.FillEllipse(pivot, cx - 2.8f * scale, cy - 2.8f * scale, 5.6f * scale, 5.6f * scale);
        }

        float blip = -58f * MathF.PI / 180f;
        float bx = cx + 12f * scale * MathF.Cos(blip), by = cy + 12f * scale * MathF.Sin(blip);
        using (var mark = new SolidBrush(Color.FromArgb(240, 180, 91)))
        {
            g.FillEllipse(mark, bx - 2.8f * scale, by - 2.8f * scale, 5.6f * scale, 5.6f * scale);
        }

        if (BadgeVisible)
        {
            DrawBadge(g, theme);
        }
    }

    /// <summary>Badge with a bounce when the count changes.</summary>
    private void DrawBadge(Graphics g, Theme theme)
    {
        string badgeText = _newFilesCount > 99 ? "99+" : _newFilesCount.ToString("N0");

        int grow = (int)Math.Round(Math.Clamp(_badgePulse, 0, 1) * 2);
        var rect = Rectangle.Inflate(BadgeBounds, grow, grow);

        using (var shadow = new SolidBrush(Color.FromArgb(60, 0, 0, 0)))
        {
            g.FillEllipse(shadow, rect.X + 1, rect.Y + 2, rect.Width, rect.Height);
        }

        using (var brush = new SolidBrush(theme.Danger))
        {
            g.FillEllipse(brush, rect);
        }

        using (var pen = new Pen(theme.Surface, 2f))
        {
            g.DrawEllipse(pen, rect);
        }

        float fontSize = badgeText.Length >= 3 ? 7.5f : 8.5f;
        using var font = Theme.MakeFont(theme.FontCaption.FontFamily.Name, fontSize, FontStyle.Bold);
        TextRenderer.DrawText(g, badgeText, font, rect, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shell.Searches.Changed -= SearchActivityChanged;
            _scanTimer.Dispose();
            _scaleAnim.Dispose();
            _badgeAnim.Dispose();
            _tip.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Floating command panel. Every metric derives from DeviceDpi/96; never set Form.Opacity:
/// WinForms then adds WS_EX_LAYERED permanently and unpainted areas turn transparent.</summary>
public sealed partial class FloatingCommandPanel : Form, IWheelScrollHost
{
    // 96 DPI base sizes; multiplied by S = DeviceDpi / 96.
    private const int BaseWidth = 460;
    private const int BaseHeight = 560;
    private const int BaseMinWidth = 380;
    private const int BaseMinHeight = 420;
    private const int BaseSearchHeight = 56;
    private const int BaseBottomHeight = 52;
    private const int BaseEdgeGrip = 6;
    private const int BaseRepositionGap = 10;
    private const int BaseScreenMargin = 8;

    // Manual right/bottom edge resize for the borderless form.
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_CAPTURECHANGED = 0x0215;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const int HTCLIENT = 1;
    private const int HTRIGHT = 11;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMRIGHT = 17;

    private readonly AppShell _shell;
    private readonly FluentSearchBox _searchBox;
    private readonly FloatingResultList _list = new();
    private readonly FloatingDetailStrip _detail = new();
    private readonly FloatingBottomBar _bottomBar = new();
    private readonly FluentButton _openMainBtn = new();
    private readonly System.Windows.Forms.Timer _debounceTimer = new();
    private CancellationTokenSource? _searchCts;
    private SearchEngine? _quickSearch;
    private PanelIndex? _requestedIndex;
    private (PanelIndex Index, List<SearchHit> Hits)? _recent;
    private bool _latestFiles;
    private bool _refreshPending;
    private bool _waitingForIndex;
    private readonly SynchronizationContext _uiContext =
        SynchronizationContext.Current as WindowsFormsSynchronizationContext ?? new WindowsFormsSynchronizationContext();
    private readonly object _workerGate = new();
    private Action? _nextSearch;
    private bool _workerRunning;

    private readonly System.Windows.Forms.Timer _outsideProbe = new() { Interval = 140 };
    private List<SearchHit> _hits = new();
    private RowActionMenu? _rowMenu;
    private readonly EventHandler _mainActivated;

    private double _scale = 1;
    private int _searchHeight = BaseSearchHeight;
    private int _bottomHeight = BaseBottomHeight;
    private int _edgeGrip = BaseEdgeGrip;
    private long _lastElapsedMs;
    private string _statusText = L10n.T("就绪", "Ready");

    // No WS_THICKFRAME, so a non-client hit starts a manual SetCapture resize loop.
    private bool _manualResize;
    private bool _resizeRight;
    private bool _resizeBottom;
    private Point _resizeStartCursor;
    private Size _resizeStartSize;

    public FloatingCommandPanel(AppShell shell)
    {
        _shell = shell;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        BackColor = Theme.Current.Background;
        KeyPreview = true;
        Font = Theme.Current.FontBody;

        PopupChrome.Attach(this, () => PopupChrome.Desk(Theme.Current));

        _searchBox = new FluentSearchBox(shell) { TabIndex = 0 };
        InitSearchMode();
        _searchBox.SearchTextChanged += (_, _) =>
        {
            CancelSearch();
            ClearResults(); // Enter or a click must never open a row from a previous query.
            if (!Visible) return;
            if (string.IsNullOrWhiteSpace(_searchBox.TextValue))
            {
                RunSearch(_searchBox.TextValue);
                return;
            }
            _list.SetPlaceholder(L10n.T("准备搜索", "Ready to search"), L10n.T("按 Enter 立即搜索", "Press Enter to search now"));
            SetStatus(L10n.T("输入完成后自动搜索", "Search starts when you stop typing"));
            _detail.SetHint(L10n.T("按 Esc 收起", "Esc to hide"));
            _debounceTimer.Start();
        };
        _searchBox.SearchKeyDown += OnSearchKeyDown;
        VisibleChanged += (_, _) =>
        {
            if (!Visible && !Disposing && !IsDisposed && !RecreatingHandle)
            {
                _modeMenu?.Close();
                CancelSearch();
                ClearResults();
                SetStatus(L10n.T("就绪", "Ready"));
                _detail.SetHint(L10n.T("悬停或选中一行查看完整路径", "Hover over or select a row to see its full path"));
            }
        };

        _outsideProbe.Tick += (_, _) =>
        {
            _outsideProbe.Stop();
            if (Visible && Form.ActiveForm is null && _modeMenu?.Visible != true)
            {
                Hide();
            }
        };
        Activated += (_, _) => _outsideProbe.Stop();
        Disposed += (_, _) => _outsideProbe.Dispose();

        _debounceTimer.Interval = 150;
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            RunSearch(_searchBox.TextValue);
        };

        _list.ActivateRequested += (hit, locate) => OpenHit(hit, locate);
        _list.SelectionChanged += OnListSelectionChanged;
        _list.HoverChanged += OnListHoverChanged;
        _list.BuildMenu = () => RowMenu.Menu;
        _list.PreviewShell = _shell;

        _openMainBtn.Text = L10n.T("在主窗口打开", "Open in app");
        _openMainBtn.Tone = FluentButton.ButtonTone.Primary;
        DialogStyle.Command(_openMainBtn);
        _openMainBtn.AutoFit = false;
        _openMainBtn.Click += (_, _) =>
        {
            Hide();
            if (_contentMode) _shell.ShowFullTextSearch(_searchBox.TextValue);
            else _shell.ShowSearch(L10n.T("快捷检索", "Quick search"), _searchBox.TextValue);
        };
        _bottomBar.Controls.Add(_openMainBtn);

        _detail.SetHint(L10n.T("悬停或选中一行查看完整路径", "Hover over or select a row to see its full path"));

    // Manual layout instead of Dock: fixed four sections, and the 6*S edge band must stay free for the resize grip.
        Controls.Add(_list);
        Controls.Add(_detail);
        Controls.Add(_bottomBar);
        Controls.Add(_searchBox);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _modeMenu?.Visible != true)
            {
                Hide();
                e.Handled = true;
            }
        };

        // Collapse when the main window activates, not on Deactivate: the index progress window can steal focus.
        _mainActivated = OnMainActivated;
        ApplyTheme();
    }

    private RowActionMenu RowMenu => _rowMenu ??= new RowActionMenu(
        _list, _shell,
        () => _list.SelectedTargets(),
        null,
        null,
        SetStatus);

    public FloatingResultList ResultList => _list;

    public FloatingDetailStrip DetailStrip => _detail;

    public string StatusText => _statusText;

    private int Px(int baseline) => (int)Math.Round(baseline * _scale);

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (RecreatingHandle) _outsideProbe.Stop();
        // DeviceDpi is unreliable before the handle exists; recompute once it does.
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        RecalculateMetrics();
        ApplyInitialSize(Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 1000), fromConfig: true);
        LayoutChildren();
        Invalidate();
    }

    /// <summary>Re-derives every size token from DeviceDpi; call on handle creation, DPI change and theme change.</summary>
    private void RecalculateMetrics()
    {
        var theme = _shell.Theme;
        _scale = (DeviceDpi > 0 ? DeviceDpi : 96) / 96.0;
        _searchHeight = Px(BaseSearchHeight);
        _edgeGrip = Math.Max(2, Px(BaseEdgeGrip));

        // Footer height follows measured text; 52 is only a floor, a hard-coded value clipped the button at 150%.
        _bottomHeight = Math.Max(Px(BaseBottomHeight), Ui.LineHeight(theme.FontBody, Px(14)));

        MinimumSize = new Size(Px(BaseMinWidth), Px(BaseMinHeight));
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        MaximumSize = new Size(
            Math.Max(MinimumSize.Width, (int)Math.Round(work.Width * 0.92)),
            Math.Max(MinimumSize.Height, (int)Math.Round(work.Height * 0.92)));

        DialogStyle.Command(_openMainBtn);
        _searchBox.Height = _searchHeight;
        _bottomBar.Height = _bottomHeight;
        _bottomBar.Font = theme.FontCaption;
        _detail.ApplyTheme();
    }

    /// <summary>Base 460x560, floor 380x420, clamped to the work area (width <= 45%, height <= 80%).</summary>
    private Size NormalizePanelSize(int width, int height, Rectangle work)
    {
        int minW = Px(BaseMinWidth);
        int minH = Px(BaseMinHeight);
        int maxW = Math.Max(minW, (int)Math.Round(work.Width * 0.45));
        int maxH = Math.Max(minH, (int)Math.Round(work.Height * 0.8));

        if (width < minW || height < minH || width > work.Width || height > work.Height)
        {
            width = Px(BaseWidth);
            height = Px(BaseHeight);
        }

        return new Size(Math.Clamp(width, minW, maxW), Math.Clamp(height, minH, maxH));
    }

    private void ApplyInitialSize(Rectangle work, bool fromConfig)
    {
        MaximumSize = new Size(
            Math.Max(MinimumSize.Width, (int)Math.Round(work.Width * 0.92)),
            Math.Max(MinimumSize.Height, (int)Math.Round(work.Height * 0.92)));

        int width = fromConfig ? _shell.Config.FloatingWindowWidth : Width;
        int height = fromConfig ? _shell.Config.FloatingWindowHeight : Height;
        var size = NormalizePanelSize(width, height, work);
        if (Size != size)
        {
            Size = size;
        }
    }

    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;

        _searchBox.ApplyTheme();
        RefreshModeChrome();
        _list.ApplyTheme();
        _detail.ApplyTheme();
        _bottomBar.ApplyTheme();

        RecalculateMetrics();
        LayoutChildren();
        _shell.Theme.ApplyFormWindowAttributes(this);
        if (IsHandleCreated && Visible) PopupChrome.Refresh(this);
        Invalidate();
    }

    /// <summary>Collapses the panel when the main window activates.</summary>
    private void OnMainActivated(object? sender, EventArgs e)
    {
        if (Visible)
        {
            Hide();
        }
    }

    /// <summary>Collapses on any click outside the panel. Focus leaving the process or landing on the main window
    /// collapses; focus on the app's own windows (progress, dialogs) keeps it open.</summary>
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!Visible || RecreatingHandle || _modeMenu?.Visible == true)
        {
            return;
        }

        Form? active = Form.ActiveForm;
        if (active is null)
        {
            // Recheck after the delay (see _outsideProbe); collapse only when focus really left the process.
            _outsideProbe.Stop();
            _outsideProbe.Start();
            return;
        }

        if (ReferenceEquals(active, this) || active.Owner == this)
        {
            return;
        }

        if (active is DiskAtlas.UI.MainForm)
        {
            Hide();
        }
    }

    public void ShowNear(FloatingBall ball)
    {
        ApplyTheme();

        // Create the handle first: DeviceDpi is only correct once it exists (150% -> 144).
        _ = Handle;
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        RecalculateMetrics();

        var anchor = ball.BallScreenBounds;
        var work = Screen.FromRectangle(anchor).WorkingArea;
        ApplyInitialSize(work, fromConfig: true);
        LayoutChildren();

        var main = _shell.Main;
        if (main is not null)
        {
            main.Activated -= _mainActivated;
            main.Activated += _mainActivated;
        }

        // Size and position before Show(); resizing afterwards makes the panel flash.
        Reposition(ball);
        Show();
        Reposition(ball);

        Activate();
        _searchBox.FocusInput();
        RunSearch(_searchBox.TextValue);
    }

    /// <summary>Positions above the ball, then below, then right/left, clamping only when none fits;
    /// top/bottom-only placement put the panel over the ball on small screens.</summary>
    public void Reposition(FloatingBall ball)
    {
        var anchor = ball.BallScreenBounds;
        var screen = Screen.FromRectangle(anchor).WorkingArea;
        int gap = Px(BaseRepositionGap);
        int margin = Px(BaseScreenMargin);

        // Top/bottom candidates align the right edge to the ball; flip left when it does not fit.
        int horizontal = anchor.Right - Width;
        if (horizontal < screen.Left + margin)
        {
            horizontal = anchor.Left;
        }

        if (horizontal + Width > screen.Right - margin)
        {
            horizontal = screen.Right - Width - margin;
        }

        horizontal = Math.Max(screen.Left + margin, horizontal);

        int sideY = Math.Clamp(
            anchor.Top + (anchor.Height - Height) / 2,
            screen.Top + margin,
            Math.Max(screen.Top + margin, screen.Bottom - margin - Height));

        var candidates = new[]
        {
            new Point(horizontal, anchor.Top - Height - gap),   // 1: above the ball (highest priority)
            new Point(horizontal, anchor.Bottom + gap),         // 2: below the ball
            new Point(anchor.Right + gap, sideY),               // 3: right of the ball
            new Point(anchor.Left - Width - gap, sideY),        // 4: left of the ball
        };

        Point chosen = candidates[0];
        bool found = false;
        foreach (var candidate in candidates)
        {
            var panelRect = new Rectangle(candidate.X, candidate.Y, Width, Height);
            if (!IsFullyOnScreen(panelRect, screen, margin) || panelRect.IntersectsWith(anchor))
            {
                continue;
            }

            chosen = candidate;
            found = true;
            break;
        }

        if (!found)
        {
            int fallbackY = anchor.Top - Height - gap;
            if (fallbackY < screen.Top + margin)
            {
                fallbackY = anchor.Bottom + gap;
            }

            if (fallbackY + Height > screen.Bottom - margin)
            {
                fallbackY = Math.Max(screen.Top + margin, screen.Bottom - Height - margin);
            }

            chosen = new Point(horizontal, fallbackY);
        }

        if (Location != chosen)
        {
            Location = chosen;
        }
    }

    private static bool IsFullyOnScreen(Rectangle panelRect, Rectangle screen, int margin) =>
        panelRect.Left >= screen.Left + margin &&
        panelRect.Top >= screen.Top + margin &&
        panelRect.Right <= screen.Right - margin &&
        panelRect.Bottom <= screen.Bottom - margin;

    /// <summary>Four sections in manual layout; the right/bottom _edgeGrip band stays free for the form resize grip.</summary>
    private void LayoutChildren()
    {
        if (Width <= 0 || Height <= 0)
        {
            return;
        }

        int pad = Px(10);
        int left = pad;
        int right = Math.Max(left + Px(80), Width - pad);
        int top = pad;
        int bottom = Math.Max(top + Px(80), Height);
        int contentWidth = Math.Max(1, right - left);
        const int sep = 1;

        int searchHeight = _searchHeight;
        int bottomHeight = _bottomHeight;
        int detailHeight = Math.Max(1, _detail.PreferredHeight);

        _searchBox.SetBounds(left, top, contentWidth, searchHeight);
        _bottomBar.SetBounds(left, bottom - bottomHeight, contentWidth, bottomHeight);

        int inset = Px(6);
        int detailBottom = _bottomBar.Top - inset;
        _detail.SetBounds(left + inset, detailBottom - detailHeight, contentWidth - inset * 2, detailHeight);

        int listTop = _searchBox.Bottom + Px(12) + inset;
        int listBottom = _detail.Top - sep;
        _list.SetBounds(left + inset, listTop, contentWidth - inset * 2, Math.Max(1, listBottom - listTop));

        LayoutBottomBar();
        Invalidate();
    }

    /// <summary>Footer layout: button right-aligned by measured content, status text takes the rest.</summary>
    private void LayoutBottomBar()
    {
        if (_bottomBar.Width <= 0)
        {
            return;
        }

        int pad = Px(4);
        int gap = Px(DialogStyle.Gap);
        int buttonHeight = DialogStyle.Height(this);
        int buttonWidth = Math.Max(Px(112), _openMainBtn.MeasureContentWidth());
        _openMainBtn.SetBounds(
            Math.Max(pad, _bottomBar.Width - pad - buttonWidth),
            (_bottomBar.Height - buttonHeight) / 2,
            buttonWidth,
            buttonHeight);

        int textWidth = Math.Max(0, _openMainBtn.Left - pad - gap);
        _bottomBar.TextBounds = new Rectangle(pad, 0, textWidth, _bottomBar.Height);
        _bottomBar.StatusText = _statusText;
    }

    private void RefreshStatus()
    {
        SetStatus(_hits.Count == 0
            ? L10n.T("没有匹配项 · 换个关键词，或用 ext: / size: / date: 精确描述", "No matches · Try another keyword or use ext:, size: or date:")
            : (L10n.IsEnglish ? $"{_hits.Count} items · {_lastElapsedMs} ms · Double-click to open" : $"{_hits.Count} 项 · {_lastElapsedMs} ms · 双击打开 · 右键更多"));

        _detail.SetHint(_hits.Count == 0
            ? L10n.T("没有匹配项 · 换个关键词试试", "No matches · Try another keyword")
            : L10n.T("悬停或选中一行查看完整路径", "Hover over or select a row to see its full path"));
        _detail.SetHit(_list.HoveredHit ?? _list.SelectedHit);
    }

    private void SetStatus(string text)
    {
        if (string.Equals(_statusText, text, StringComparison.Ordinal))
        {
            return;
        }

        _statusText = text ?? string.Empty;
        _bottomBar.StatusText = _statusText;
    }

    private void OnListSelectionChanged()
    {
        _detail.SetHit(_list.HoveredHit ?? _list.SelectedHit);
    }

    private void OnListHoverChanged()
    {
        // Reached only on a real hover-row change; the list dedupes. No window or layout work here.
        _detail.SetHit(_list.HoveredHit ?? _list.SelectedHit);
    }

    private readonly record struct PanelIndex(SearchEngine Search, string Signature, bool Ready);

    private PanelIndex CaptureIndex()
    {
        // Keep one independent queue, sharing the index and assist cache but not a main-page scan.
        var service = _shell.Service;
        var source = service.Search;
        if (_quickSearch == null || _quickSearch.ShowHiddenFiles != source.ShowHiddenFiles ||
            _quickSearch.ShowSystemFiles != source.ShowSystemFiles ||
            _quickSearch.ChineseAssistEnabled != source.ChineseAssistEnabled ||
            !_quickSearch.IgnorePaths.SequenceEqual(source.IgnorePaths))
        {
            _quickSearch = new SearchEngine(service.Engine)
            {
                ScanWorkerLimit = 1,
                ShowHiddenFiles = source.ShowHiddenFiles,
                ShowSystemFiles = source.ShowSystemFiles,
                ChineseAssistEnabled = source.ChineseAssistEnabled,
            };
            _quickSearch.IgnorePaths.AddRange(source.IgnorePaths);
        }
        return new PanelIndex(_quickSearch, source.IndexSignature(), service.IndexLoaded);
    }

    internal void NotifyIndexChanged()
    {
        if (_contentMode)
        {
            RefreshContentIfWaiting();
            return;
        }
        if (!Visible || Disposing || IsDisposed || _requestedIndex is not { } previous) return;
        if (!_latestFiles && !_waitingForIndex && (previous.Ready || !_shell.Service.IndexLoaded)) return;
        if (previous == CaptureIndex()) return;
        if (_searchCts != null)
        {
            _refreshPending = true;
            return;
        }
        RunSearch(_searchBox.TextValue);
    }

    private void CancelSearch()
    {
        _debounceTimer.Stop();
        _requestedIndex = null;
        _refreshPending = false;
        _waitingForIndex = false;
        _waitingForContent = false;
        var previous = _searchCts;
        _searchCts = null;
        lock (_workerGate)
        {
            if (_nextSearch != null)
            {
                _nextSearch = null;
                previous?.Dispose();
                return;
            }
        }
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { } // A destroyed handle rejected the completion.
    }

    private void ClearResults()
    {
        if (_hits.Count != 0) _hits = new();
        _list.SetHits(_hits);
    }

    private void ShowResults(List<SearchHit> hits, long elapsed)
    {
        _hits = hits;
        _lastElapsedMs = elapsed;
        _list.SetHits(hits);
        RefreshStatus();
    }

    // One worker per burst. Page scans can occupy every pool thread.
    private void QueueSearch(Action work)
    {
        lock (_workerGate)
        {
            _nextSearch = work;
            if (_workerRunning) return;
            _ = Task.Factory.StartNew(DrainSearches, CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            _workerRunning = true;
        }
    }

    private void DrainSearches()
    {
        while (true)
        {
            Action? run;
            lock (_workerGate)
            {
                run = _nextSearch;
                _nextSearch = null;
                if (run == null)
                {
                    _workerRunning = false;
                    return;
                }
            }
            run();
        }
    }

    private static Query ParseSearch(string text)
    {
        string raw = text.Trim();
        var nl = DiskAtlas.Core.Insights.NlQuery.Compile(raw);
        return QueryParser.Parse(nl.Applied ? nl.Compiled : raw);
    }

    private void RunSearch(string queryText)
    {
        CancelSearch();
        if (!Visible || IsDisposed || Disposing) return;
        _shell.Service.Touch();
        if (_contentMode)
        {
            RunContentSearch(queryText);
            return;
        }
        var index = CaptureIndex();
        _requestedIndex = index;
        bool latest = _latestFiles = string.IsNullOrWhiteSpace(queryText);
        if (latest && _recent is { } cache && cache.Index == index)
        {
            ShowResults(cache.Hits, 0);
            return;
        }

        if (_shell.Service.Engine.TotalNodes == 0)
        {
            _waitingForIndex = true;
            _recent = null;
            ClearResults();
            string title = index.Ready ? L10n.T("索引中还没有文件", "No files indexed yet") : L10n.T("索引尚未就绪", "Index not ready");
            _list.SetPlaceholder(title, L10n.T("索引可用后会自动显示结果", "Results will appear when the index is ready"));
            SetStatus(title);
            _detail.SetHint(L10n.T("按 Esc 收起", "Esc to hide"));
            return;
        }

        bool refreshing = latest && _recent is { } old &&
            old.Index.Search == index.Search && ReferenceEquals(old.Hits, _hits) && _hits.Count != 0;
        if (!refreshing)
        {
            ClearResults();
            _list.SetPlaceholder(L10n.T("正在检索…", "Searching…"), L10n.T("输入新关键词可替换这次搜索", "Type a new keyword to replace this search"));
            SetStatus(L10n.T("正在检索…", "Searching…"));
            _detail.SetHint(L10n.T("按 Esc 收起并停止搜索", "Esc to hide and stop searching"));
        }
        else SetStatus(L10n.T("正在更新最近文件…", "Updating recent files…"));

        var request = _searchCts = new CancellationTokenSource();
        var token = request.Token;
        QueueSearch(() =>
        {
            List<SearchHit>? hits = null;
            long elapsed = 0;
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var lease = _shell.Searches.Begin();
                var query = latest
                    ? new Query { WantsFile = true, MinModified = 0, SortKey = "modified", SortDescending = true }
                    : ParseSearch(queryText);
                var result = index.Search.Run(query, 30, token);
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    error = result.Error;
                }
                else
                {
                    var rows = result.Hits;
                    // A hidden 30-row snapshot must not pin a replaced directory table.
                    if (latest) foreach (var row in rows) _ = row.Path;
                    hits = rows;
                    elapsed = result.ElapsedMs;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { error = ex.Message; }

            void Complete()
            {
                using (request)
                {
                    if (!ReferenceEquals(request, _searchCts)) return;
                    _searchCts = null;
                    if (IsDisposed || Disposing || !Visible || token.IsCancellationRequested) return;
                    if (_refreshPending && !index.Ready && _shell.Service.IndexLoaded)
                    {
                        RunSearch(_searchBox.TextValue);
                        return;
                    }
                    if (hits is null)
                    {
                        ClearResults();
                        _list.SetPlaceholder(L10n.T("搜索未完成", "Search incomplete"), error ?? L10n.T("请稍后重试", "Try again shortly"));
                        SetStatus(L10n.T("搜索异常：", "Search error: ") + error);
                        _detail.SetHint(L10n.T("请稍后重试", "Try again shortly"));
                        return;
                    }
                    if (latest) _recent = (index, hits);
                    ShowResults(hits, elapsed);
                    if (_refreshPending && hits.Count > 0) NotifyIndexChanged();
                }
            }

            // A DPI transition can replace the panel handle while a search is running.
            try { _uiContext.Post(_ => Complete(), null); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.InvalidAsynchronousStateException)
            {
                request.Dispose();
            }
        });
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Alt && e.KeyCode == Keys.Down)
        {
            ShowModeMenu();
            e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.Down)
        {
            _list.Focus();
            _list.MoveSelection(1);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            if (_debounceTimer.Enabled) RunSearch(_searchBox.TextValue);
            else if (_searchCts is null) OpenSelected((e.Modifiers & Keys.Control) != 0);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private void OpenSelected(bool openLocation)
    {
        var hit = _list.SelectedHit;
        if (hit is null)
        {
            return;
        }

        OpenHit(hit, openLocation);
    }

    private void OpenHit(SearchHit hit, bool openLocation)
    {
        Hide();
        if (openLocation)
        {
            Core.FileOps.OpenLocation(hit.Path);
        }
        else
        {
            Core.FileOps.Open(hit.Path);
        }
    }

    /// <summary>Wheel host: the wheel scrolls the result list from any child of the panel.</summary>
    public bool TryHandleWheel(Control? hovered, int delta)
    {
        if (IsDisposed || !Visible)
        {
            return false;
        }

        if (hovered is not null && !ReferenceEquals(hovered, this) && !IsInside(hovered))
        {
            return false;
        }

        _list.HandleWheel(delta);
        return true;
    }

    /// <summary>Fallback when the message filter misses: the panel forwards its own wheel to the list.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_list.HandleWheel(e.Delta))
        {
            return;
        }

        base.OnMouseWheel(e);
    }

    private bool IsInside(Control control)
    {
        for (Control? c = control; c is not null; c = c.Parent)
        {
            if (ReferenceEquals(c, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Right/bottom edge resize; LayoutChildren keeps the 6*S band free so WM_NCHITTEST can start the loop.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            base.WndProc(ref m);
            if (m.Result.ToInt32() == HTCLIENT)
            {
                var screen = new Point(
                    unchecked((short)((long)m.LParam & 0xFFFF)),
                    unchecked((short)(((long)m.LParam >> 16) & 0xFFFF)));
                var client = PointToClient(screen);
                bool right = client.X >= ClientSize.Width - _edgeGrip && client.X <= ClientSize.Width;
                bool bottom = client.Y >= ClientSize.Height - _edgeGrip && client.Y <= ClientSize.Height;
                if (right || bottom)
                {
                    m.Result = (IntPtr)(right && bottom ? HTBOTTOMRIGHT : right ? HTRIGHT : HTBOTTOM);
                }
            }

            return;
        }

        if (m.Msg == WM_NCLBUTTONDOWN)
        {
            // No WS_THICKFRAME, so DefWindowProc will not resize; record the start, SetCapture and track WM_MOUSEMOVE.
            int hit = m.WParam.ToInt32();
            if (hit is HTRIGHT or HTBOTTOM or HTBOTTOMRIGHT)
            {
                BeginManualResize(hit,
                    new Point(
                        unchecked((short)((long)m.LParam & 0xFFFF)),
                        unchecked((short)(((long)m.LParam >> 16) & 0xFFFF))));
                return;
            }
        }
        else if (m.Msg == WM_MOUSEMOVE && _manualResize)
        {
            ContinueManualResize();
            return;
        }
        else if (m.Msg == WM_LBUTTONUP && _manualResize)
        {
            EndManualResize();
            return;
        }
        else if (m.Msg == WM_CAPTURECHANGED && _manualResize)
        {
            // Capture lost (Alt+Tab etc.): end the resize and persist the size.
            EndManualResize();
            return;
        }

        if (m.Msg == WM_EXITSIZEMOVE)
        {
            base.WndProc(ref m);
            PersistPanelSize();
            return;
        }

        base.WndProc(ref m);
    }

    private void BeginManualResize(int hit, Point screenCursor)
    {
        _resizeRight = hit is HTRIGHT or HTBOTTOMRIGHT;
        _resizeBottom = hit is HTBOTTOM or HTBOTTOMRIGHT;
        _resizeStartCursor = screenCursor;
        _resizeStartSize = Size;
        _manualResize = true;
        Capture = true;
        Cursor = _resizeRight && _resizeBottom
            ? Cursors.SizeNWSE
            : _resizeRight ? Cursors.SizeWE : Cursors.SizeNS;
    }

    private void ContinueManualResize()
    {
        var cursor = Cursor.Position;
        int width = _resizeStartSize.Width + (_resizeRight ? cursor.X - _resizeStartCursor.X : 0);
        int height = _resizeStartSize.Height + (_resizeBottom ? cursor.Y - _resizeStartCursor.Y : 0);
        width = Math.Clamp(width, MinimumSize.Width, Math.Max(MinimumSize.Width, MaximumSize.Width));
        height = Math.Clamp(height, MinimumSize.Height, Math.Max(MinimumSize.Height, MaximumSize.Height));
        if (Size.Width != width || Size.Height != height)
        {
            Size = new Size(width, height);
        }
    }

    private void EndManualResize()
    {
        if (!_manualResize)
        {
            return;
        }

        _manualResize = false;
        Capture = false;
        Cursor = Cursors.Default;
        PersistPanelSize();
    }

    private void PersistPanelSize()
    {
        try
        {
            var config = _shell.Config;
            if (config.FloatingWindowWidth == Width && config.FloatingWindowHeight == Height)
            {
                return;
            }

            config.FloatingWindowWidth = Width;
            config.FloatingWindowHeight = Height;
            _shell.SaveConfig();
        }
        catch
        {
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        g.Clear(theme.Background);
        var card = Rectangle.FromLTRB(_searchBox.Left, _searchBox.Bottom + Px(12),
            _searchBox.Right, _bottomBar.Top);
        DialogStyle.PaintCard(g, card, theme, Px(Theme.RadiusCard));
        using var pen = new Pen(NightFieldChrome.PopupEdge(theme), 1f);
        g.DrawLine(pen, _detail.Left, _detail.Top - 1, _detail.Right, _detail.Top - 1);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildren();
    }

    /// <summary>On a DPI change: scale the panel and re-layout every child.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);

        int oldDpi = e.DeviceDpiOld > 0 ? e.DeviceDpiOld : DeviceDpi;
        int newDpi = e.DeviceDpiNew > 0 ? e.DeviceDpiNew : DeviceDpi;
        double ratio = oldDpi > 0 ? (double)newDpi / oldDpi : 1.0;

        RecalculateMetrics();
        var work = Screen.FromHandle(Handle).WorkingArea;
        var size = NormalizePanelSize(
            (int)Math.Round(Width * ratio),
            (int)Math.Round(Height * ratio),
            work);
        if (Size != size)
        {
            Size = size;
        }
        else
        {
            LayoutChildren();
        }

        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelSearch();
            _debounceTimer.Dispose();
            DisposeSearchMode();
            UnsubscribeMainActivated();
        }

        base.Dispose(disposing);
    }

    /// <summary>Unsubscribes from main window events; main can outlive the panel.</summary>
    private void UnsubscribeMainActivated()
    {
        var main = _shell.Main;
        if (main is not null && !main.IsDisposed)
        {
            try
            {
                main.Activated -= _mainActivated;
            }
            catch
            {
            }
        }
    }
}

/// <summary>Fixed details strip inside the panel, replacing the cursor-following TopMost popup that covered list rows.</summary>
public sealed class FloatingDetailStrip : Control
{
    private SearchHit? _hit;
    private string _hint = L10n.T("悬停或选中一行查看完整路径", "Hover over or select a row to see its full path");

    public FloatingDetailStrip()
    {
        DoubleBuffered = true;
        TabStop = false;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    private int Px(int baseline) =>
        (int)Math.Round(baseline * (DeviceDpi > 0 ? DeviceDpi / 96.0 : 1.0));

    /// <summary>Height from measured text: 6 + name line + 2 + path line + 6, floor 58.</summary>
    public int PreferredHeight
    {
        get
        {
            var theme = Theme.Current;
            int nameHeight = Math.Max(1, Ui.MeasureHeight(theme.FontBodyMedium));
            int captionHeight = Math.Max(1, Ui.MeasureHeight(theme.FontCaption));
            return Math.Max(Px(58), Px(6) + nameHeight + Px(2) + captionHeight + Px(6));
        }
    }

    public SearchHit? CurrentHit => _hit;

    public void SetHit(SearchHit? hit)
    {
        if (ReferenceEquals(_hit, hit))
        {
            return;
        }

        _hit = hit;
        Invalidate();
    }

    public void SetHint(string hint)
    {
        if (string.Equals(_hint, hint, StringComparison.Ordinal))
        {
            return;
        }

        _hint = hint ?? string.Empty;
        if (_hit is null)
        {
            Invalidate();
        }
    }

    public void ApplyTheme()
    {
        BackColor = Theme.Current.Surface;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(theme.Surface);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        int padX = Px(14);
        int padY = Px(6);
        int nameHeight = Math.Max(1, Ui.MeasureHeight(theme.FontBodyMedium));
        int captionHeight = Math.Max(1, Ui.MeasureHeight(theme.FontCaption));
        int right = Math.Max(padX, Width - padX);

        var hit = _hit;
        if (hit is null)
        {
            TextRenderer.DrawText(g, _hint, theme.FontBody,
                new Rectangle(padX, 0, Math.Max(10, right - padX), Height), theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            return;
        }

        int contentHeight = Px(6) + nameHeight + Px(2) + captionHeight + Px(6);
        int contentTop = Math.Max(0, (Height - contentHeight) / 2);
        int nameTop = contentTop + Px(6);

        TextRenderer.DrawText(g, hit.Name, theme.FontBodyMedium,
            new Rectangle(padX, nameTop, Math.Max(10, right - padX), nameHeight), theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int secondTop = nameTop + nameHeight + Px(2);
        string meta = hit.Node.IsDirectory
            ? Ui.FormatFileTime(hit.Node.Modified)
            : $"{Ui.FormatFileTime(hit.Node.Modified)} · {Ui.FormatSize(hit.Node.Size)}";
        // Measure right-aligned text with padding; TextMetrics defaults to NoPadding and the first character gets clipped.
        int metaWidth = TextMetrics.Width(meta, theme.FontCaption, noPadding: false) + Px(2);
        int metaLeft = right - metaWidth;
        int pathWidth = Math.Max(0, metaLeft - padX - Px(10));
        if (pathWidth < Px(80))
        {
            metaLeft = padX + Px(80);
            metaWidth = Math.Max(0, right - metaLeft);
            pathWidth = Math.Max(0, Math.Min(Px(80), right - padX - Px(10)));
        }

        TextRenderer.DrawText(g, hit.Path, theme.FontCaption,
            new Rectangle(padX, secondTop, pathWidth, captionHeight), theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (metaWidth > 0)
        {
            TextRenderer.DrawText(g, meta, theme.FontCaption,
                new Rectangle(metaLeft, secondTop, metaWidth, captionHeight), theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>Footer bar: painted status text plus a content-sized primary button; a Label would overlap the button.</summary>
public sealed class FloatingBottomBar : Panel
{
    private string _statusText = string.Empty;

    public FloatingBottomBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer, true);
    }

    public Rectangle TextBounds { get; set; }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = value ?? string.Empty;
            Invalidate();
        }
    }

    public void ApplyTheme()
    {
        BackColor = Theme.Current.Background;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(theme.Background);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var bounds = TextBounds;
        if (bounds.Width <= 0)
        {
            return;
        }

        TextRenderer.DrawText(g, _statusText, theme.FontCaption, bounds, theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Painted result list: the system ListView stays white in dark mode. Row tops live in a table because
/// heights vary with the 1-2 line name; the wheel moves a target offset with a 15 ms OutCubic tween.</summary>
public sealed class FloatingResultList : Control, IWheelScrollTarget
{
    private int RowPad => Px(_snippets is null ? 10 : 7);
    private const int BaseIconSize = 20;
    private const int BaseIconX = 12;
    private const int BaseNameX = 44;
    private const int BaseNameRightPad = 16;
    private const int BaseRowGap = 2;
    private const int BaseScrollBar = 4;
    private const int BaseScrollBarHover = 6;

    private sealed class RowLayout
    {
        public int Top;
        public int Height;
        public string Line1 = string.Empty;
        public string? Line2;
        public int LineCount;
        public bool Truncated;
    }

    private readonly List<SearchHit> _hits = new();
    private IReadOnlyList<FloatingTextSnippet>? _snippets;
    private RowLayout[] _rows = Array.Empty<RowLayout>();
    private int _contentHeight;
    private bool _layoutValid;

    private int _nameLineHeight;
    private int _metaLineHeight;
    private double _scrollPx;
    private double _scrollTarget;
    private readonly System.Windows.Forms.Timer _scrollTimer = new() { Interval = 15 };
    private readonly System.Diagnostics.Stopwatch _scrollClock = new();
    private double _scrollFrom;
    private int _scrollDurationMs;
    private bool _animating;

    private int _selected = -1;
    private int _hover = -1;
    private bool _thumbHover;
    private bool _thumbDrag;
    private int _thumbGrab;

    public FloatingResultList()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;

        _scrollTimer.Tick += (_, _) => OnScrollTick();
    }

    public event Action<SearchHit, bool>? ActivateRequested;

    public event Action? SelectionChanged;

    public event Action? HoverChanged;

    public Func<ContextMenuStrip>? BuildMenu { get; set; }

    public AppShell? PreviewShell { get; set; }

    public int SelectedIndex => _selected;
    public int HoverIndex => _hover;
    public int ResultCount => _hits.Count;
    public int ContentPixelHeight { get { EnsureLayout(); return _contentHeight; } }
    public double ScrollOffsetPixels { get { EnsureLayout(); return _scrollPx; } }
    public double ScrollTargetPixels { get { EnsureLayout(); return _scrollTarget; } }

    public int GetRowTop(int index)
    {
        EnsureLayout();
        return index >= 0 && index < _rows.Length ? _rows[index].Top : 0;
    }

    public int GetRowHeight(int index)
    {
        EnsureLayout();
        return index >= 0 && index < _rows.Length ? _rows[index].Height : 0;
    }

    public int GetRowLineCount(int index)
    {
        EnsureLayout();
        return index >= 0 && index < _rows.Length ? _rows[index].LineCount : 0;
    }

    public bool IsRowNameTruncated(int index)
    {
        EnsureLayout();
        return index >= 0 && index < _rows.Length && _rows[index].Truncated;
    }

    public SearchHit? SelectedHit =>
        _selected >= 0 && _selected < _hits.Count ? _hits[_selected] : null;

    public SearchHit? HoveredHit =>
        _hover >= 0 && _hover < _hits.Count ? _hits[_hover] : null;

    public IReadOnlyList<IRowTarget> SelectedTargets() =>
        SelectedHit is null ? Array.Empty<IRowTarget>() : new IRowTarget[] { new HitRow(SelectedHit) };

    private int Px(int baseline) =>
        (int)Math.Round(baseline * (DeviceDpi > 0 ? DeviceDpi / 96.0 : 1.0));

    private (string Title, string Hint)? _placeholder;

    internal void SetPlaceholder(string title, string hint)
    {
        _placeholder = (title, hint);
        Invalidate();
    }

    public void SetHits(List<SearchHit> hits) => SetHits(hits, null);

    internal void SetHits(List<SearchHit> hits, IReadOnlyList<FloatingTextSnippet>? snippets)
    {
        _snippets = snippets;
        _placeholder = null;
        _hits.Clear();
        _hits.AddRange(hits);
        _selected = _hits.Count > 0 ? 0 : -1;
        _hover = -1;
        _scrollPx = 0;
        _scrollTarget = 0;
        _scrollTimer.Stop();
        _animating = false;
        _layoutValid = false;
        Invalidate();
        SelectionChanged?.Invoke();
        HoverChanged?.Invoke();
    }

    public void ApplyTheme()
    {
        BackColor = Theme.Current.Surface;
        _layoutValid = false;
        Invalidate();
    }


    private void EnsureLayout()
    {
        if (_layoutValid)
        {
            return;
        }

        // TextMetrics is a global cache; align it with the monitor DPI before measuring and painting.
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);

        var theme = Theme.Current;
        _nameLineHeight = Math.Max(1, Ui.MeasureHeight(theme.FontBody));
        _metaLineHeight = Math.Max(1, Ui.MeasureHeight(theme.FontCaption));

        int nameX = Px(BaseNameX);
        int availableWidth = Math.Max(Px(48), Width - Px(4) - nameX - Px(BaseNameRightPad));

        int count = _hits.Count;
        if (_rows.Length != count)
        {
            _rows = new RowLayout[count];
        }

        int top = 0;
        for (int i = 0; i < count; i++)
        {
            var row = _rows[i];
            if (row is null)
            {
                row = new RowLayout();
                _rows[i] = row;
            }

            WrapName(_hits[i].Name, availableWidth, row);
            int nameLines = row.LineCount;
            row.Top = top;
            // Row height = 10 + name lines * line height + 2 + meta line + 10.
            row.Height = RowPad + nameLines * _nameLineHeight + Px(2) + _metaLineHeight + RowPad;
            top += row.Height;
        }

        _contentHeight = top;
        double maxScroll = MaxScrollPx;
        _scrollPx = Math.Clamp(_scrollPx, 0, maxScroll);
        _scrollTarget = Math.Clamp(_scrollTarget, 0, maxScroll);
        if (!_animating)
        {
            _scrollPx = _scrollTarget;
        }

        _layoutValid = true;
    }

    /// <summary>Wraps the name to at most two lines, breaking at space/underscore/hyphen; TextRenderer's
    /// WordBreak does not split long unspaced filenames and clips them.</summary>
    private void WrapName(string name, int availableWidth, RowLayout row)
    {
        row.Line1 = name ?? string.Empty;
        row.Line2 = null;
        row.LineCount = 1;
        row.Truncated = false;

        if (row.Line1.Length == 0 || availableWidth <= 0)
        {
            return;
        }

        var font = Theme.Current.FontBody;
        if (MeasureName(row.Line1, font) <= availableWidth)
        {
            return;
        }

        int breakAt = FindNameBreak(row.Line1, availableWidth, font);
        string original = row.Line1;
        string first = original.Substring(0, breakAt).TrimEnd();
        row.Line1 = first.Length > 0 ? first : original.Substring(0, Math.Min(1, original.Length));
        string rest = original.Substring(breakAt).TrimStart();

        row.LineCount = 2;
        if (rest.Length == 0)
        {
            return;
        }

        row.Line2 = rest;
        row.Truncated = MeasureName(rest, font) > availableWidth;
    }

    private static int MeasureName(string text, Font font) =>
        string.IsNullOrEmpty(text) ? 0 : TextMetrics.Width(text, font);

    private static int FindNameBreak(string text, int availableWidth, Font font)
    {
        int lo = 1;
        int hi = text.Length - 1;
        int best = 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (MeasureName(text.Substring(0, mid), font) <= availableWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        // Break near the end only; backing off too far leaves a nearly empty first line and false truncation.
        int floor = Math.Max(1, best - Math.Max(2, best / 4));
        for (int i = Math.Min(best, text.Length - 1); i > floor; i--)
        {
            char c = text[i - 1];
            if (c is ' ' or '_' or '-' or '.')
            {
                return i;
            }
        }

        return Math.Max(1, Math.Min(best, text.Length - 1));
    }


    public double MaxScrollPx => Math.Max(0, _contentHeight - Height);

    private double AverageRowHeight => _hits.Count == 0
        ? 1
        : Math.Max(1, (double)_contentHeight / _hits.Count);

    private int PageRows => Math.Max(1, (int)(Height / AverageRowHeight));

    /// <summary>Wheel: 1 notch = 2 rows, accumulated as delta/120 pixels, so high-resolution wheels move smoothly.</summary>
    public bool HandleWheel(int delta)
    {
        if (_hits.Count == 0 || delta == 0)
        {
            return true;
        }

        EnsureLayout();
        if (MaxScrollPx <= 0.5)
        {
            return true;
        }

        double pixels = (delta / 120.0) * 2.0 * AverageRowHeight;
        AnimateScrollTo(_scrollTarget - pixels);
        return true;
    }

    private void AnimateScrollTo(double target)
    {
        EnsureLayout();
        target = Math.Clamp(target, 0, MaxScrollPx);
        if (Math.Abs(target - _scrollTarget) < 0.01 && Math.Abs(_scrollPx - target) < 0.5)
        {
            return;
        }

        _scrollTarget = target;

        // System animations off or under half a pixel: snap without animating.
        if (!Motion.Enabled || Math.Abs(target - _scrollPx) < 0.5)
        {
            _scrollTimer.Stop();
            _animating = false;
            if ((int)Math.Round(_scrollPx) != (int)Math.Round(target))
            {
                _scrollPx = target;
                Invalidate();
            }
            else
            {
                _scrollPx = target;
            }

            return;
        }

        _scrollFrom = _scrollPx;
        _scrollClock.Restart();
        _scrollDurationMs = 160;
        _animating = true;
        _scrollTimer.Start();
    }

    private void OnScrollTick()
    {
        double raw = _scrollClock.Elapsed.TotalMilliseconds / Math.Max(1, _scrollDurationMs);
        double next;
        if (raw >= 1)
        {
            _scrollTimer.Stop();
            _animating = false;
            next = _scrollTarget;
        }
        else
        {
            next = _scrollFrom + (_scrollTarget - _scrollFrom) * Ease.OutCubic(raw);
        }

        if ((int)Math.Round(next) == (int)Math.Round(_scrollPx))
        {
            _scrollPx = next;
            return; // Only repaint when the offset actually changed.
        }

        _scrollPx = next;
        Invalidate();
    }

    /// <summary>Keyboard moves selection and scrolls it into view; the wheel does neither.</summary>
    public void MoveSelection(int delta)
    {
        if (_hits.Count == 0)
        {
            return;
        }

        int next = Math.Clamp(_selected < 0 ? 0 : _selected + delta, 0, _hits.Count - 1);
        if (next == _selected)
        {
            EnsureSelectionVisible();
            return;
        }

        _selected = next;
        Invalidate();
        SelectionChanged?.Invoke();
        EnsureSelectionVisible();
    }

    private void SelectIndex(int index)
    {
        if (index < 0 || index >= _hits.Count || index == _selected)
        {
            return;
        }

        _selected = index;
        Invalidate();
        SelectionChanged?.Invoke();
    }

    private void EnsureSelectionVisible()
    {
        if (_hits.Count == 0)
        {
            return;
        }

        EnsureLayout();
        double top = _rows[_selected].Top;
        double bottom = top + _rows[_selected].Height;
        if (top < _scrollTarget)
        {
            AnimateScrollTo(top);
        }
        else if (bottom > _scrollTarget + Height)
        {
            AnimateScrollTo(bottom - Height);
        }
    }


    private int FirstRowAt(int offset)
    {
        int lo = 0;
        int hi = _rows.Length - 1;
        int result = _rows.Length;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_rows[mid].Top + _rows[mid].Height > offset)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return result;
    }

    private int RowAt(int clientY)
    {
        if (_hits.Count == 0)
        {
            return -1;
        }

        EnsureLayout();
        int contentY = clientY + (int)Math.Round(_scrollPx);
        int index = FirstRowAt(contentY);
        if (index >= _rows.Length)
        {
            return -1;
        }

        return contentY >= _rows[index].Top && contentY < _rows[index].Top + _rows[index].Height
            ? index
            : -1;
    }


    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        EnsureLayout();

        if (_hits.Count == 0)
        {
            DrawEmpty(g, theme);
            return;
        }

        int offset = (int)Math.Round(_scrollPx);
        g.SetClip(ClientRectangle);
        int first = FirstRowAt(offset);
        for (int i = first; i < _rows.Length; i++)
        {
            int y = _rows[i].Top - offset;
            if (y >= Height)
            {
                break;
            }

            DrawRow(g, theme, i, y);
        }

        g.ResetClip();
        DrawScrollBar(g, theme);
    }

    private void DrawRow(Graphics g, Theme theme, int index, int y)
    {
        var hit = _hits[index];
        var row = _rows[index];
        int rowGap = Px(BaseRowGap);
        int left = Px(2);
        var rect = new Rectangle(left, y, Math.Max(10, Width - Px(4)), Math.Max(1, row.Height - rowGap));

        bool selected = index == _selected;
        bool hover = index == _hover;

        if (selected || hover)
        {
            using var brush = new SolidBrush(selected ? theme.PrimarySubtle : theme.SurfaceHover);
            Theme.FillRoundedRectangle(g, brush, rect, Px(Theme.RadiusControl));
        }

        int iconSize = Px(BaseIconSize);
        var iconRect = new Rectangle(
            rect.X + Px(BaseIconX),
            rect.Y + (rect.Height - iconSize) / 2,
            iconSize,
            iconSize);
        var icon = hit.Node.IsDirectory ? AppIcon.Folder : Icons.ForPath(hit.Path, false);
        Icons.Draw(g, icon, iconRect, hit.Node.IsDirectory ? theme.Primary : theme.TextSecondary, 1.6f * DeviceDpi / 96f);

        int nameX = rect.X + Px(BaseNameX);
        int nameWidth = Math.Max(10, rect.Right - Px(BaseNameRightPad) - nameX);
        int lineHeight = _nameLineHeight;
        int textTop = rect.Y + RowPad;
        var nameColor = selected ? theme.Primary : theme.TextPrimary;

        DrawNameLine(g, row.Line1, nameColor, nameX, textTop, nameWidth, lineHeight, false);
        if (row.LineCount > 1 && row.Line2 is not null)
        {
            DrawNameLine(g, row.Line2, nameColor, nameX, textTop + lineHeight, nameWidth, lineHeight,
                row.Truncated);
        }

        int metaTop = textTop + row.LineCount * lineHeight + Px(2);
        var metaBounds = new Rectangle(nameX, metaTop, nameWidth, _metaLineHeight);
        if (_snippets is { } snippets && !string.IsNullOrWhiteSpace(snippets[index].Text))
        {
            snippets[index].Paint(g, theme, metaBounds);
        }
        else
        {
            string meta = hit.Node.IsDirectory
                ? Ui.FormatFileTime(hit.Node.Modified)
                : $"{Ui.FormatFileTime(hit.Node.Modified)} · {Ui.FormatSize(hit.Node.Size)}";
            TextRenderer.DrawText(g, meta, theme.FontCaption, metaBounds, theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private static void DrawNameLine(Graphics g, string text, Color color, int x, int y,
        int width, int height, bool ellipsis)
    {
        // EndEllipsis with NoPadding matches TextMetrics; it only engages on a 1px measurement gap.
        var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, text, Theme.Current.FontBody, new Rectangle(x, y, width, height),
            color, flags);
    }

    private void DrawEmpty(Graphics g, Theme theme)
    {
        int iconSize = Px(26);
        Icons.Draw(g, AppIcon.Search,
            new Rectangle(Width / 2 - iconSize / 2, Math.Max(0, Height / 2 - Px(48)), iconSize, iconSize),
            theme.TextMuted, 1.6f);

        TextRenderer.DrawText(g, _placeholder?.Title ?? L10n.T("没有匹配项", "No matches"), theme.FontBodyMedium,
            new Rectangle(0, Height / 2 - Px(12), Width, Px(24)), theme.TextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _placeholder?.Hint ?? L10n.T("换个关键词，或用 ext: / size: / date: 精确描述", "Try another keyword or use ext:, size: or date:"), theme.FontCaption,
            new Rectangle(0, Height / 2 + Px(14), Width, Px(22)), theme.TextMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }


    private Rectangle TrackRect()
    {
        int width = _thumbHover || _thumbDrag ? Px(BaseScrollBarHover) : Px(BaseScrollBar);
        width = Math.Max(2, width);
        return new Rectangle(Width - Px(2) - width, Px(2), width, Math.Max(1, Height - Px(4)));
    }

    private Rectangle ThumbRect(Rectangle track)
    {
        double maxScroll = MaxScrollPx;
        if (maxScroll <= 0.5 || _contentHeight <= 0)
        {
            return Rectangle.Empty;
        }

        double visibleRatio = Math.Clamp((double)Height / _contentHeight, 0.05, 1.0);
        int thumbHeight = Math.Min(track.Height, Math.Max(Px(24), (int)(track.Height * visibleRatio)));
        double t = Math.Clamp(_scrollPx / maxScroll, 0, 1);
        int thumbTop = track.Y + (int)((track.Height - thumbHeight) * t);
        return new Rectangle(track.X, thumbTop, track.Width, thumbHeight);
    }

    private void DrawScrollBar(Graphics g, Theme theme)
    {
        if (MaxScrollPx <= 0.5)
        {
            return;
        }

        var track = TrackRect();
        var thumb = ThumbRect(track);
        if (thumb.IsEmpty)
        {
            return;
        }

        using (var back = new SolidBrush(theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, back, track, Px(2));
        }

        using var brush = new SolidBrush(Theme.Alpha(theme.TextMuted, _thumbHover || _thumbDrag ? 210 : 150));
        Theme.FillRoundedRectangle(g, brush, thumb, Px(2));
    }

    private bool InScrollbarBand(int x)
    {
        EnsureLayout();
        return _hits.Count > 0 && MaxScrollPx > 0.5 && x >= Width - Px(12);
    }

    private void BeginThumbDrag(MouseEventArgs e)
    {
        var thumb = ThumbRect(TrackRect());
        _thumbDrag = true;
        _thumbGrab = e.Y - thumb.Y;
        _scrollTimer.Stop();
        _animating = false;
        Capture = true;
        Invalidate();
    }

    private void DragThumb(int y)
    {
        EnsureLayout();
        var track = TrackRect();
        var thumb = ThumbRect(track);
        int range = track.Height - thumb.Height;
        if (range <= 0)
        {
            return;
        }

        double t = Math.Clamp((double)(y - _thumbGrab - track.Y) / range, 0, 1);
        _scrollTimer.Stop();
        _animating = false;
        _scrollTarget = t * MaxScrollPx;
        if ((int)Math.Round(_scrollPx) != (int)Math.Round(_scrollTarget))
        {
            _scrollPx = _scrollTarget;
            Invalidate();
        }
        else
        {
            _scrollPx = _scrollTarget;
        }
    }

    private void JumpOnTrack(MouseEventArgs e)
    {
        EnsureLayout();
        var track = TrackRect();
        var thumb = ThumbRect(track);
        int range = track.Height - thumb.Height;
        if (range <= 0)
        {
            return;
        }

        double t = Math.Clamp((double)(e.Y - thumb.Height / 2 - track.Y) / range, 0, 1);
        AnimateScrollTo(t * MaxScrollPx);
    }


    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_thumbDrag)
        {
            DragThumb(e.Y);
            return;
        }

        bool scrollBand = InScrollbarBand(e.X);
        if (scrollBand != _thumbHover)
        {
            _thumbHover = scrollBand;
            Invalidate();
        }

        if (scrollBand)
        {
            Cursor = Cursors.Default;
            return;
        }

        int index = RowAt(e.Y);
        if (index != _hover)
        {
            _hover = index;
            Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
            HoverChanged?.Invoke();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        bool changed = _hover != -1;
        _hover = -1;
        if (_thumbHover)
        {
            _thumbHover = false;
            changed = true;
        }

        Cursor = Cursors.Default;
        if (changed)
        {
            Invalidate();
            HoverChanged?.Invoke();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        Focus();

        if (InScrollbarBand(e.X))
        {
            var thumb = ThumbRect(TrackRect());
            if (!thumb.IsEmpty && thumb.Contains(e.Location))
            {
                BeginThumbDrag(e);
            }
            else
            {
                JumpOnTrack(e);
            }

            return;
        }

        int index = RowAt(e.Y);
        if (index >= 0)
        {
            SelectIndex(index);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button == MouseButtons.Left && _thumbDrag)
        {
            _thumbDrag = false;
            _thumbHover = InScrollbarBand(e.X);
            Capture = false;
            Invalidate();
            return;
        }

        if (e.Button == MouseButtons.Right && BuildMenu is not null)
        {
            int index = RowAt(e.Y);
            if (index >= 0)
            {
                SelectIndex(index);
                BuildMenu().Show(Cursor.Position);
            }
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_thumbDrag && !Capture)
        {
            _thumbDrag = false;
            Invalidate();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        int index = RowAt(e.Y);
        if (index >= 0)
        {
            ActivateRequested?.Invoke(_hits[index], (ModifierKeys & Keys.Control) != 0);
        }
    }

    /// <summary>Fallback entry; the message filter and panel call HandleWheel directly.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        HandleWheel(e.Delta);
    }

    /// <summary>Arrow keys count as dialog navigation keys by default; declare them input keys or they never reach OnKeyDown.</summary>
    protected override bool IsInputKey(Keys keyData) => keyData switch
    {
        Keys.Up or Keys.Down or Keys.Left or Keys.Right => true,
        _ => base.IsInputKey(keyData),
    };

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Keys.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Keys.PageUp:
                MoveSelection(-PageRows);
                e.Handled = true;
                break;
            case Keys.PageDown:
                MoveSelection(PageRows);
                e.Handled = true;
                break;
            case Keys.Home:
                MoveSelection(-_hits.Count);
                e.Handled = true;
                break;
            case Keys.End:
                MoveSelection(_hits.Count);
                e.Handled = true;
                break;
            case Keys.Enter:
                if (_selected >= 0 && _selected < _hits.Count)
                {
                    ActivateRequested?.Invoke(_hits[_selected], (e.Modifiers & Keys.Control) != 0);
                }

                e.Handled = true;
                break;
            case Keys.Space:
                if (_selected >= 0 && _selected < _hits.Count)
                {
                    QuickLookOverlay.ShowFor(PreviewShell, _hits[_selected].Path, this);
                }

                e.Handled = true;
                break;
        }
    }


    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Width changed: recompute variable row heights; the scroll offset is kept but clamped.
        _layoutValid = false;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        _layoutValid = false;
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        TextMetrics.SetDpi(DeviceDpi > 0 ? DeviceDpi : 96);
        _layoutValid = false;
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _scrollTimer.Stop();
            _scrollTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class HitRow : IRowTarget
    {
        private readonly SearchHit _hit;

        public HitRow(SearchHit hit) => _hit = hit;

        public string Path => _hit.Path;
        public long Size => _hit.Node.Size;
        public char Letter => _hit.Letter;
        public bool IsDirectory => _hit.Node.IsDirectory;
        public int NodeIndex => _hit.NodeIndex;
        public long Frn => _hit.Node.Frn;
    }
}

public sealed class FloatingWindow : IDisposable
{
    private readonly AppShell _shell;
    private readonly FloatingBall _ball;
    private readonly FloatingCommandPanel _panel;

    public FloatingWindow(AppShell shell)
    {
        _shell = shell;
        _panel = new FloatingCommandPanel(shell);
        _ball = new FloatingBall(shell, _panel);
        _ball.FormClosed += (_, _) => FormClosed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsDisposed => _ball.IsDisposed;

    public bool Visible => _ball.Visible;

    public Rectangle BallBounds => _ball.Bounds;

    public bool TopMost
    {
        get => _ball.TopMost;
        set
        {
            _ball.TopMost = value;
            _panel.TopMost = value;
        }
    }

    /// <summary>Overall opacity percentage (50-100).</summary>
    public int OpacityPercent
    {
        set
        {
            double v = Math.Clamp(value, 50, 100) / 100.0;
            try
            {
                // Only the ball gets opacity; setting it on a Form adds WS_EX_LAYERED for good and the wallpaper shows through.
                _ball.Opacity = v;
            }
            catch
            {
                _ball.Opacity = 1.0;
            }
        }
    }

    public event EventHandler? FormClosed;

    public void Show() => _ball.EnsureVisible();

    /// <summary>Opens the panel anchored on the cursor monitor without showing or enabling the ball.</summary>
    internal void ShowPanelWithoutBall()
    {
        // Reuse its preferred anchor on the cursor's monitor without ever calling Show()
        // on the ball, or altering the persisted desktop-switch preference.
        _ball.EnsureOnCursorScreen();
        ResetNewFiles();
        _panel.ShowNear(_ball);
    }

    public void ShowPanelAtCursor()
    {
        _ball.EnsureVisible();
        _ball.EnsureOnCursorScreen();
        ResetNewFiles();
        _panel.ShowNear(_ball);
    }

    public void Hide()
    {
        _ball.Hide();
        _panel.Hide();
    }

    public void Activate() => _ball.Activate();

    public void IncrementNewFiles(int count = 1) => _ball.IncrementNewFiles(count);

    public void ResetNewFiles() => _ball.ResetNewFiles();

    public void RefreshBadge() => _ball.RefreshBadge();

    public void NotifyIndexChanged(bool countNewFiles = true)
    {
        if (countNewFiles) _ball.IncrementNewFiles();
        _panel.NotifyIndexChanged();
    }

    public void ApplyTheme()
    {
        _ball.ApplyTheme();
        _panel.ApplyTheme();
    }

    public void Dispose()
    {
        _ball.Dispose();
        _panel.Dispose();
    }
}