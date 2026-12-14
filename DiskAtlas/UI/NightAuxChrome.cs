using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

public abstract class DeskDialog : Form
{
    private const int WM_NCCALCSIZE=0x83, WM_NCHITTEST=0x84, WM_GETMINMAXINFO=0x24, WM_DWMCOMPOSITIONCHANGED=0x31e;
    private protected NightTitleBar? _deskBar;
    private protected Control? _deskContent;
    private bool _activeResize, _pressedMax;
    private FormWindowState _lastState;
    internal Rectangle SheetBounds { get; private set; }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint hwnd, nint bounds, nint region, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Pt { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MinMax { public Pt Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }

    private protected int Inset => FormBorderStyle == FormBorderStyle.Sizable &&
        WindowState == FormWindowState.Normal ? LogicalToDeviceUnits(5) : 0;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style &= ~0x00C00000; // WS_CAPTION
            if (ShowInTaskbar)
                cp.ExStyle = (cp.ExStyle | 0x00040000) & ~0x00000080;
            return cp;
        }
    }

    internal void InstallSheet()
    {
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        Icon = Ui.AppIcon();
        AccessibleName ??= Text;
        if (FormBorderStyle == FormBorderStyle.None || _deskBar != null) return;
        _deskBar = new NightTitleBar(this, null, Text) { TabIndex = 999 };
        Controls.Add(_deskBar);
    }

    internal void SetSheetBounds(Rectangle card)
    {
        if (SheetBounds == card) return;
        SheetBounds = card;
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (SheetBounds.IsEmpty)
        {
            base.OnPaintBackground(e);
            return;
        }
        var t = Theme.Current;
        e.Graphics.Clear(t.Background);
        var card = SheetBounds;
        if (AutoScroll) card.Offset(AutoScrollPosition);
        DialogStyle.PaintCard(e.Graphics, card, t, LogicalToDeviceUnits(Theme.RadiusCard));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.Current.ApplyFormWindowAttributes(this);
    }

    protected override void OnLoad(EventArgs e)
    {
        if (_deskBar != null)
        {
            Theme.SetDpi(DeviceDpi);
            _deskBar.RefreshChrome();
        }
        base.OnLoad(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        if (_deskBar != null) Theme.SetDpi(e.DeviceDpiNew);
        base.OnDpiChanged(e);
        _deskBar?.RefreshChrome();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (Owner is Form owner && !owner.IsDisposed && owner.DeviceDpi != DeviceDpi)
        {
            Theme.SetDpi(owner.DeviceDpi);
            if (owner is MainForm main) main.ApplyTheme();
        }
        base.OnFormClosed(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_deskBar == null || WindowState == FormWindowState.Minimized || _lastState == WindowState) return;
        _lastState = WindowState;
        if (_deskContent != null) Padding = new Padding(Inset, 0, Inset, Inset);
        _deskBar.RefreshChrome();
    }

    private static Point MessagePoint(nint packed)
    {
        long xy = packed.ToInt64();
        return new Point(unchecked((short)xy), unchecked((short)(xy >> 16)));
    }

    private int Hit(Point p)
    {
        int n = Inset;
        if (n > 0)
        {
            bool l = p.X < n, r = p.X >= ClientSize.Width-n, t = p.Y < n, b = p.Y >= ClientSize.Height-n;
            if (l && t) return 13;
            if (r && t) return 14;
            if (l && b) return 16;
            if (r && b) return 17;
            if (l) return 10;
            if (r) return 11;
            if (t) return 12;
            if (b) return 15;
        }
        if (_deskBar != null && _deskBar.Bounds.Contains(p))
            return _deskBar.IsMaxPoint(new Point(p.X-_deskBar.Left,p.Y-_deskBar.Top)) ? 9 : 2;
        return 1;
    }

    protected override void WndProc(ref Message m)
    {
        if (FormBorderStyle == FormBorderStyle.None)
        {
            base.WndProc(ref m);
            return;
        }
        if(m.Msg==WM_NCCALCSIZE){
            // A maximized thickframe extends its outer rect past the monitor; clip it to the work area.
            if(m.LParam!=IntPtr.Zero && IsZoomed(m.HWnd)){
                var r=Marshal.PtrToStructure<NativeRect>(m.LParam);var work=Screen.FromHandle(m.HWnd).WorkingArea;
                r.Left=Math.Max(r.Left,work.Left);r.Top=Math.Max(r.Top,work.Top);
                r.Right=Math.Min(r.Right,work.Right);r.Bottom=Math.Min(r.Bottom,work.Bottom);
                if(r.Right>r.Left && r.Bottom>r.Top) Marshal.StructureToPtr(r,m.LParam,false);
            }
            m.Result=IntPtr.Zero;return;
        }
        if(m.Msg==WM_GETMINMAXINFO && m.LParam!=IntPtr.Zero){
            base.WndProc(ref m);
            var mm=Marshal.PtrToStructure<MinMax>(m.LParam);
            var mon=Screen.FromHandle(m.HWnd);var work=mon.WorkingArea;
            mm.MaxPosition.X=work.X-mon.Bounds.X;mm.MaxPosition.Y=work.Y-mon.Bounds.Y;
            mm.MaxSize.X=work.Width;mm.MaxSize.Y=work.Height;
            mm.MinTrack.X=Math.Min(mm.MinTrack.X,work.Width);mm.MinTrack.Y=Math.Min(mm.MinTrack.Y,work.Height);
            Marshal.StructureToPtr(mm,m.LParam,false);return;
        }
        switch (m.Msg)
        {
            case 0x112 when !ControlBox && (m.WParam.ToInt64() & 0xfff0) == 0xf060:
                m.Result = 0;
                return;
            case WM_NCHITTEST:
                int hit = Hit(PointToClient(MessagePoint(m.LParam)));
                _deskBar?.TrackMax(hit == 9);
                m.Result = hit;
                return;
            case 0xA1 when m.WParam == 9:
                _pressedMax = Capture = true;
                m.Result = 0;
                return;
            case 0x202 when _pressedMax:
            case 0xA2 when _pressedMax:
                var p = MessagePoint(m.LParam);
                if (m.Msg == 0xA2) p = PointToClient(p);
                _pressedMax = Capture = false;
                if (Hit(p) == 9)
                    WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                m.Result = 0;
                return;
            case 0x215: _pressedMax = false; break;
            case 0x2A2: _deskBar?.TrackMax(false); break;
            case WM_DWMCOMPOSITIONCHANGED: Theme.Current.ApplyFormWindowAttributes(this); break;
            case 0x214: _activeResize = true; break;
            case 0x232: _activeResize = false; break;
            case 0x47 when _activeResize:
                if (_deskContent == null)
                {
                    base.WndProc(ref m);
                    if (IsHandleCreated && Visible) RedrawWindow(Handle, 0, 0, 0x1 | 0x80 | 0x100);
                    return;
                }
                if (_deskContent is not { IsHandleCreated: true, Visible: true } content) break;
                nint hwnd = content.Handle;
                const int setRedraw = 0xB;
                Native.Win32.SendMessage(hwnd, setRedraw, 0, 0);
                try { base.WndProc(ref m); }
                finally { Native.Win32.SendMessage(hwnd, setRedraw, 1, 0); }
                RedrawWindow(hwnd, 0, 0, 0x1 | 0x20 | 0x80 | 0x100 | 0x400);
                if (IsHandleCreated) RedrawWindow(Handle, 0, 0, 0x80 | 0x100);
                return;
        }
        base.WndProc(ref m);
    }
}

internal abstract class NightDeskWindow : DeskDialog
{
    private Theme? _appearance;

    protected void InstallDeskFrame(Control content, AppShell? shell, string title)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        Icon = Ui.AppIcon();
        AccessibleName = Text = title;
        SetStyle(ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Theme.Current.Background;
        _deskBar = new NightTitleBar(this, shell, title) { TabIndex = 1 };
        _deskBar.AppearanceChanged += RefreshDesk;
        _deskContent = content;
        content.Dock = DockStyle.Fill;
        Controls.Add(content);
        Controls.Add(_deskBar);
    }

    protected abstract void ApplyDeskTheme();

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(Owner ?? this).WorkingArea;
        RefreshDesk();
        Size = new Size(Math.Min(area.Width, LogicalToDeviceUnits(1090)),
            Math.Min(area.Height, LogicalToDeviceUnits(690)));
        var box = Owner?.Bounds ?? area;
        Location = new Point(Math.Clamp(box.Left + (box.Width-Width)/2, area.Left, Math.Max(area.Left,area.Right-Width)),
            Math.Clamp(box.Top + (box.Height-Height)/2, area.Top, Math.Max(area.Top,area.Bottom-Height)));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_deskBar != null) RefreshDesk();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_deskBar != null && _appearance != Theme.Current) RefreshDesk();
    }

    private void RefreshDesk()
    {
        if (_deskBar == null || IsDisposed) return;
        Theme.SetDpi(DeviceDpi);
        var area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(area.Width, LogicalToDeviceUnits(850)),
            Math.Min(area.Height, LogicalToDeviceUnits(554)));
        _appearance = Theme.Current;
        _appearance.ApplyFormWindowAttributes(this);
        BackColor = _appearance.Background;
        Padding = new Padding(Inset, 0, Inset, Inset);
        _deskBar.RefreshChrome();
        ApplyDeskTheme();
        Invalidate(true);
    }
}
