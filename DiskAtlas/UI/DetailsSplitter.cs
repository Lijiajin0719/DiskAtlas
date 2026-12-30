namespace DiskAtlas.UI;

/// <summary>Resize grip; child controls on this narrow strip would be unclickable.</summary>
public sealed class DetailsSplitter : Control
{
    private const int SplitterWidth = 8;
    private const int MinPanelWidth = 180;
    private const int MaxPanelWidth = 640;
    private const int DefaultPanelWidth = 320;
    private bool _hover;
    private bool _dragging, _tracking;
    private int _startCoordinate;
    private int _startWidth, _lastReportedWidth;

    internal bool ResizeLeftPane { get; init; }
    internal bool Horizontal { get; init; }
    // For a horizontal grip the value is the top pane's height, not a width.
    public Func<int>? GetWidth { get; set; }

    public event Action? ResetRequested;

    public event Action<int>? WidthChanged;

    public event Action<bool>? DragStateChanged;
    public event Action? DragCancelled;
    public event Action<int>? KeyboardWidthRequested;

    public DetailsSplitter()
    {
        Dock = DockStyle.Left;
        Width = SplitterWidth;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
        AccessibleRole = AccessibleRole.Grip;
        AccessibleDescription = L10n.T("左右方向键每次调整十个逻辑像素，Home 或双击恢复默认宽度。", "Use Left or Right to adjust the width by 10 pixels. Press Home or double-click to reset.");
        Cursor = Cursors.VSplit;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Background;
    }

    public void ApplyTheme()
    {
        BackColor = Theme.Current.Background;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyMetrics();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyMetrics();
    }

    private void ApplyMetrics()
    {
        if (Horizontal)
        {
            Cursor = Cursors.HSplit;
            AccessibleDescription = L10n.T("上下方向键每次调整十个逻辑像素，Home 或双击恢复默认高度。",
                "Use Up or Down to adjust the height by 10 pixels. Press Home or double-click to reset.");
        }
        else if (!ResizeLeftPane) Width = Math.Max(1, LogicalToDeviceUnits(SplitterWidth));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        bool highContrast = SystemInformation.HighContrast;
        using var brush = new SolidBrush(highContrast ? SystemColors.Window : Horizontal ? theme.Surface : theme.Background);
        e.Graphics.FillRectangle(brush, ClientRectangle);
        bool active = _hover || _tracking || (Focused && ShowFocusCues);
        int width = Math.Max(2,LogicalToDeviceUnits(active ? 3 : 2));
        int span = Horizontal ? Width : Height;
        int length = Math.Min(span, LogicalToDeviceUnits(36));
        if (length <= width) return;
        float a = (span - 1 - length + width) * .5f;
        // Only the details host has an extra native splitter pixel on the left.
        float across = Horizontal ? (Height - 1) * .5f : (Width - (ResizeLeftPane ? 1 : 2)) * .5f;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        // Neutral against both gutter backgrounds, with a 3.2:1 contrast at the core.
        int gray = theme.IsDark ? 102 : 137;
        Color ink = highContrast
            ? (active ? SystemColors.Highlight : SystemColors.WindowText)
            : (active ? theme.Primary : Color.FromArgb(gray, gray, gray));
        using var grip = new Pen(ink, width)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        };
        if (Horizontal)
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            using var rule = new Pen(highContrast ? SystemColors.WindowText : theme.Border);
            e.Graphics.DrawLine(rule, 0, across, Width - 1, across);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawLine(grip, a, across, span - 1 - a, across);
        }
        else e.Graphics.DrawLine(grip, across, a, across, span - 1 - a);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        Focus();
        _tracking = true;
        _dragging = false;
        _startCoordinate = ScreenCoordinate(e.Location);
        _lastReportedWidth = _startWidth = GetWidth?.Invoke() ?? 0;
        Capture = true;
        DragStateChanged?.Invoke(true);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        TrackWidth(e.Location);
    }

    private void TrackWidth(Point location)
    {
        if (!_tracking || !Capture)
        {
            return;
        }

        int delta = ScreenCoordinate(location) - _startCoordinate;
        if (!_dragging && delta == 0)
        {
            return;
        }

        _dragging = true;
        int next = Horizontal || ResizeLeftPane ? _startWidth + delta : Math.Clamp(_startWidth - delta,
            LogicalToDeviceUnits(MinPanelWidth), LogicalToDeviceUnits(MaxPanelWidth));
        if (next == _lastReportedWidth) return;
        _lastReportedWidth = next;
        WidthChanged?.Invoke(next);
    }

    private int ScreenCoordinate(Point location)
    {
        Point screen = PointToScreen(location);
        return Horizontal ? screen.Y : screen.X;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            TrackWidth(e.Location);
            EndDrag(cancel: false);
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_tracking && !Capture) EndDrag(cancel: true);
    }

    protected override void OnDoubleClick(EventArgs e)
    {
        if (!_dragging)
        {
            ResetRequested?.Invoke();
        }
    }

    private bool IsDirection(Keys key) => Horizontal ? key is Keys.Up or Keys.Down : key is Keys.Left or Keys.Right;

    protected override bool IsInputKey(Keys keyData) =>
        IsDirection(keyData & Keys.KeyCode) || (keyData & Keys.KeyCode) is Keys.Home or Keys.Escape || base.IsInputKey(keyData);

    protected override bool ProcessKeyMessage(ref Message m)
    {
        // Cancel the grip before the form previews Escape as a page shortcut.
        const int WM_KEYDOWN = 0x0100;
        if (_tracking && m.Msg == WM_KEYDOWN && (Keys)m.WParam == Keys.Escape)
            return ProcessKeyEventArgs(ref m);
        return base.ProcessKeyMessage(ref m);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_tracking && (IsDirection(e.KeyCode) || e.KeyCode is Keys.Escape or Keys.Home))
        {
            if (e.KeyCode == Keys.Escape) EndDrag(cancel: true);
        }
        else if (e.KeyCode == Keys.Home) ResetRequested?.Invoke();
        else if (IsDirection(e.KeyCode))
        {
            int delta = Math.Max(1, LogicalToDeviceUnits(10)) * (e.KeyCode is Keys.Left or Keys.Up ? 1 : -1);
            int current = GetWidth?.Invoke() ?? LogicalToDeviceUnits(DefaultPanelWidth);
            KeyboardWidthRequested?.Invoke(Horizontal || ResizeLeftPane ? current - delta : Math.Clamp(current + delta,
                LogicalToDeviceUnits(MinPanelWidth), LogicalToDeviceUnits(MaxPanelWidth)));
        }
        else { base.OnKeyDown(e); return; }
        e.Handled = e.SuppressKeyPress = true;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    private void EndDrag(bool cancel)
    {
        if (!_tracking) return;
        _tracking = _dragging = false;
        if (Capture) Capture = false;
        Invalidate();
        if (cancel) DragCancelled?.Invoke();
        DragStateChanged?.Invoke(false);
    }
}
