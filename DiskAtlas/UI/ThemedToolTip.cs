namespace DiskAtlas.UI;

/// <summary>Position first, then measure at the anchor monitor's DPI. Never consume focus.</summary>
internal static class TipPlacement
{
    internal static Rectangle Prepare(Form window, Point anchor)
    {
        var screen = Screen.FromPoint(anchor);
        var area = screen.WorkingArea;
        if (!window.IsHandleCreated || Screen.FromControl(window).DeviceName != screen.DeviceName)
        {
            // Move the created, still hidden HWND before measuring. A preset Location
            // can defer WM_DPICHANGED until the first resize and restore the 300x300 default.
            _ = window.Handle;
            window.Location = new Point(area.Left + 8, area.Top + 8);
        }
        int edge = Math.Max(1, window.LogicalToDeviceUnits(6));
        return Rectangle.Inflate(area, -edge, -edge);
    }

    internal static Point Locate(Point anchor, Point offset, Size size, Rectangle area)
    {
        int x = anchor.X + offset.X, y = anchor.Y + offset.Y;
        if (x + size.Width > area.Right) x = anchor.X - offset.X - size.Width;
        if (y + size.Height > area.Bottom) y = anchor.Y - offset.Y - size.Height;
        return new Point(Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - size.Width)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));
    }
}

/// <summary>Themed stand-in for the system ToolTip: same call shape, drawn in a chrome window.</summary>
internal sealed class ThemedToolTip : IDisposable
{
    private sealed class TipWindow : Form
    {
        private string _text = string.Empty;
        private Font _font = Theme.Current.FontBody;
        private int _padX, _padY;

        public TipWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            // Use WS_EX_TOPMOST below. Form.TopMost activates the HWND during creation.
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            PopupChrome.Attach(this, () => PopupChrome.Menu(Theme.Current));
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000008 | 0x00000080; // NOACTIVATE | TOPMOST | TOOLWINDOW
                return cp;
            }
        }

        /// <summary>Measures at the window's own DPI so the box hugs the wrapped text.</summary>
        private int _dpi;
        private Size _area;
        public void Prepare(string text, Size area)
        {
            var theme = Theme.Current;
            if (_text == text && _font == theme.FontBody && _dpi == DeviceDpi &&
                area == _area && BackColor == NightFieldChrome.PopupFace(theme)) return;
            _text = text;
            _font = theme.FontBody;
            _dpi = DeviceDpi;
            _area = area;
            _padX = LogicalToDeviceUnits(12);
            _padY = LogicalToDeviceUnits(8);
            using var g = CreateGraphics();
            int max = Math.Max(1, Math.Min(LogicalToDeviceUnits(460), area.Width - _padX * 2));
            var measured = TextRenderer.MeasureText(g, text, _font, new Size(max, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            Size = new Size(Math.Min(measured.Width, max) + _padX * 2,
                Math.Min(area.Height, measured.Height + _padY * 2));
            BackColor = NightFieldChrome.PopupFace(theme);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var theme = Theme.Current;
            e.Graphics.Clear(NightFieldChrome.PopupFace(theme));
            TextRenderer.DrawText(e.Graphics, _text, _font,
                new Rectangle(_padX, _padY, Math.Max(1, Width - _padX * 2), Math.Max(1, Height - _padY * 2)),
                theme.TextPrimary, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    private readonly Dictionary<Control, string> _texts = new();
    private readonly HashSet<Control> _hooked = new();
    private readonly System.Windows.Forms.Timer _showTimer = new();
    private readonly System.Windows.Forms.Timer _popTimer = new();
    private TipWindow? _window;
    private Control? _pending;
    private Control? _current;
    private bool _disposed;

    public int InitialDelay { get; set; } = 500;

    public int ReshowDelay { get; set; } = 100;

    public int AutoPopDelay { get; set; } = 5000;

    public ThemedToolTip()
    {
        _showTimer.Tick += (_, _) => ShowPending();
        _popTimer.Tick += (_, _) => Hide();
    }

    public string? GetToolTip(Control control) =>
        _texts.TryGetValue(control, out string? text) ? text : null;

    public void SetToolTip(Control control, string? text)
    {
        if (_disposed || control.IsDisposed)
        {
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            _texts.Remove(control);
            if (_pending == control)
            {
                _pending = null;
                _showTimer.Stop();
            }

            if (_current == control)
            {
                Hide();
            }

            return;
        }

        _texts[control] = text;
        if (_hooked.Add(control))
        {
            control.MouseEnter += OnEnter;
            control.MouseLeave += OnLeave;
            control.MouseDown += OnLeave;
            control.MouseWheel += OnLeave;
            control.Disposed += OnOwnerDisposed;
        }
    }

    public void Show(string text, Control owner, int x, int y, int duration) =>
        Present(text, owner, new Point(x, y), Point.Empty, duration);

    internal void ShowNear(string text, Control owner, Point point, int duration) =>
        Present(text, owner, point, new Point(14, 20), duration);

    private void Present(string text, Control owner, Point point, Point offset, int duration)
    {
        if (_disposed || owner.IsDisposed || string.IsNullOrEmpty(text)) return;
        _pending = null;
        _showTimer.Stop();
        var window = Window();
        var anchor = owner.PointToScreen(point);
        var area = TipPlacement.Prepare(window, anchor);
        window.Prepare(text, area.Size);
        var scaled = new Point(window.LogicalToDeviceUnits(offset.X), window.LogicalToDeviceUnits(offset.Y));
        window.Location = TipPlacement.Locate(anchor, scaled, window.Size, area);
        if (!window.Visible) window.Show();
        _current = owner;
        _popTimer.Stop();
        _popTimer.Interval = Math.Max(1, duration);
        _popTimer.Start();
    }

    public void Hide(Control owner)
    {
        if (_current == owner)
        {
            Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pending = _current = null;
        _showTimer.Stop();
        _popTimer.Stop();
        _showTimer.Dispose();
        _popTimer.Dispose();
        foreach (var control in _hooked.ToArray())
        {
            Unhook(control);
        }

        _window?.Dispose();
        _window = null;
        _texts.Clear();
    }

    private void OnEnter(object? sender, EventArgs e)
    {
        if (sender is not Control control || !_texts.ContainsKey(control))
        {
            return;
        }

        _pending = control;
        _showTimer.Interval = Math.Max(1, _window is { Visible: true } ? ReshowDelay : InitialDelay);
        _showTimer.Start();
    }

    private void Leave(Control control)
    {
        if (_disposed)
        {
            return;
        }

        if (_pending == control)
        {
            _pending = null;
            _showTimer.Stop();
        }

        if (_current == control)
        {
            Hide();
        }
    }

    private void OnLeave(object? sender, EventArgs e)
    {
        if (sender is Control control) Leave(control);
    }

    private void OnOwnerDisposed(object? sender, EventArgs e)
    {
        if (sender is not Control control) return;
        Leave(control);
        Unhook(control);
    }

    private void Unhook(Control control)
    {
        if (_hooked.Remove(control))
        {
            control.MouseEnter -= OnEnter;
            control.MouseLeave -= OnLeave;
            control.MouseDown -= OnLeave;
            control.MouseWheel -= OnLeave;
            control.Disposed -= OnOwnerDisposed;
        }
        _texts.Remove(control);
    }

    private void ShowPending()
    {
        _showTimer.Stop();
        Control? control = _pending;
        _pending = null;
        if (control is null || control.IsDisposed || !control.Visible ||
            !_texts.TryGetValue(control, out string? text) || string.IsNullOrEmpty(text))
        {
            return;
        }

        ShowNear(text, control, control.PointToClient(Cursor.Position), AutoPopDelay);
    }

    private void Hide()
    {
        if (_disposed)
        {
            return;
        }

        _popTimer.Stop();
        _showTimer.Stop();
        _current = null;
        _window?.Hide();
    }

    private TipWindow Window() => _window ??= new TipWindow();


}
