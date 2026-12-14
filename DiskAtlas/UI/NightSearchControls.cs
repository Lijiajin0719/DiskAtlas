using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

internal sealed class NightSearchButton : Button
{
    private bool _hover, _pressed;
    internal NightSearchButton()
    {
        FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = e.Button == MouseButtons.Left; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (Width < 5 || Height < 5) return;
        var t = Theme.Current;
        g.Clear(Parent?.BackColor ?? t.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(1, 1, Width - 3, Height - 3);
        Color fill = _pressed ? t.PrimarySolidPressed : _hover ? t.PrimarySolidHover : t.PrimarySolid;
        Color ink = Color.White;
        using var shape = Theme.CreateRoundedPath(r, Math.Max(4, LogicalToDeviceUnits(Theme.RadiusControl)));
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, shape);
        int icon = LogicalToDeviceUnits(16), gap = LogicalToDeviceUnits(7);
        int text = Ui.MeasureWidth(Text, Font);
        int x = Math.Max(2, (Width - text - icon - gap) / 2);
        Icons.Draw(g, AppIcon.Search, new Rectangle(x, (Height - icon) / 2, icon, icon), ink, 1.6f);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x + icon + gap, 0, Width - x - icon - gap, Height), ink,
            TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues)
        {
            var inset = Rectangle.Inflate(r, -4, -4);
            ControlPaint.DrawFocusRectangle(g, inset, t.BorderFocus, fill);
        }
    }
}

internal sealed class NightUtilityButton : Button
{
    private readonly AppIcon? _icon;
    private bool _hover, _toggled;
    internal NightUtilityButton(AppIcon? icon)
    {
        _icon = icon; UseMnemonic = false; TabStop = true; FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
    internal bool Toggled { get => _toggled; set { _toggled = value; Invalidate(); } }
    private int S(int n) => Math.Max(1, LogicalToDeviceUnits(n));
    internal int IdealWidth => Ui.MeasureWidth(Text.Replace("&", "&&"), Font) + S(_icon.HasValue ? 34 : 39);
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var t = Theme.Current; var g = e.Graphics;
        Color bg = Parent?.Parent?.BackColor ?? t.Surface;
        g.Clear(bg); if(Width < 4 || Height < 4) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_hover || Toggled || (Focused && ShowFocusCues))
        {
            using var path = Theme.CreateRoundedPath(new Rectangle(1,1,Width-3,Height-3), S(6));
            using var fill = new SolidBrush(Toggled ? t.PrimarySubtle : t.SurfaceHover);
            g.FillPath(fill,path);
            if (Focused && ShowFocusCues) { using var p = new Pen(t.Primary); g.DrawPath(p,path); }
        }
        int iconW = S(_icon.HasValue ? 15 : 21), left = S(6), gap = S(5);
        Color ink = Toggled ? t.Primary : t.TextSecondary;
        if (_icon.HasValue) Icons.Draw(g, _icon.Value, new Rectangle(left,(Height-iconW)/2,iconW,iconW),ink,1.6f);
        else TextRenderer.DrawText(g, "Aa", Font, new Rectangle(left,0,iconW,Height), ink,
            TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter);
        int x = left+iconW+gap;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x,0,Math.Max(1,Width-x),Height),ink,
            TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
    }
}

/// <summary>Standalone inspector toggle, outside the resizable host pane.</summary>
internal sealed class DetailPaneButton : Button
{
    private readonly ThemedToolTip _tip = new();
    private bool _open, _hover;
    internal string HelpText => _tip.GetToolTip(this) ?? string.Empty;

    internal DetailPaneButton()
    {
        FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; Cursor = Cursors.Hand;
        Text = string.Empty; TabStop = true; AccessibleRole = AccessibleRole.PushButton;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetPaneState(false, false);
    }

    internal int CommandSide => Math.Max(30,LogicalToDeviceUnits(32));

    internal bool TryShortcut(Keys keyData)
    {
        if (keyData != (Keys.Alt | Keys.P) || !Enabled || !Visible) return false;
        PerformClick();
        return true;
    }

    internal void SetPaneState(bool available, bool open)
    {
        Enabled = available; _open = open;
        AccessibleName = open ? L10n.T("收起详细信息", "Hide details") : L10n.T("打开详细信息", "Show details");
        AccessibleDescription = available
            ? (open ? L10n.T("详细信息已展开，可收起右侧面板。", "Details are visible. Collapse the panel on the right.") : L10n.T("详细信息已收起，可展开右侧面板。", "Details are hidden. Expand the panel on the right."))
            : L10n.T("有检索结果后可以打开详细信息。", "Details are available when the search returns results.");
        if (available) AccessibleDescription += L10n.T(" 快捷键 Alt+P。", " Shortcut: Alt+P.");
        _tip.SetToolTip(this, available ? AccessibleName + "（Alt+P）" : AccessibleDescription);
        Invalidate();
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 6 || Height < 6) return;
        var g=e.Graphics; var t=Theme.Current; int D(int n)=>Math.Max(1,LogicalToDeviceUnits(n));
        g.Clear(Parent?.BackColor ?? t.Background); g.SmoothingMode = SmoothingMode.AntiAlias;
        bool active=Enabled&&_open;
        using var shape=Theme.CreateRoundedPath(new Rectangle(1,1,Width-3,Height-3),D(Theme.RadiusControl));
        using var fill=new SolidBrush(active ? t.PrimarySubtle : _hover&&Enabled ? t.SurfaceHover : t.Surface);
        using var edge=new Pen(Focused&&ShowFocusCues ? t.Primary : active ? Theme.Blend(t.BorderStrong,t.Primary,.55) : t.BorderStrong,
            Focused&&ShowFocusCues ? D(2) : 1);
        g.FillPath(fill,shape);g.DrawPath(edge,shape);
        Color ink = !Enabled ? t.TextMuted : active ? t.Primary : t.TextSecondary;
        float unit=DeviceDpi/96f, d=14*unit, x=(Width-1-d)/2f, y=(Height-1-d)/2f, cx=x+d/2, cy=y+d/2;
        using var pen=new Pen(ink,Math.Max(1.25f,1.4f*unit)){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
        g.DrawEllipse(pen,x,y,d,d);
        if(_open)g.DrawLines(pen,new[]{new PointF(cx-unit,cy-3*unit),new PointF(cx+2*unit,cy),new PointF(cx-unit,cy+3*unit)});
        else {using var dot=new SolidBrush(ink);g.FillEllipse(dot,cx-unit,cy-3.8f*unit,2*unit,2*unit);g.DrawLine(pen,cx,cy-.2f*unit,cx,cy+3.4f*unit);}
    }
    protected override void Dispose(bool disposing){ if(disposing)_tip.Dispose(); base.Dispose(disposing); }
}

internal sealed class NativeSearchEdit : TextBox
{
    // Observe composition lifetime only; every message still reaches the native window.
    internal bool Composing { get; private set; }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x010D) Composing=true;   // WM_IME_STARTCOMPOSITION
        else if(m.Msg==0x010E || m.Msg==0x0008) Composing=false;
        base.WndProc(ref m);
    }
}

internal static class NightSearchInput
{
    // Read-only IME query; no state changes, candidate handling or key interception.
    [DllImport("imm32.dll")] private static extern IntPtr ImmGetContext(IntPtr window);
    [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(IntPtr window, IntPtr context);
    [DllImport("imm32.dll", ExactSpelling = true)] private static extern int ImmGetCompositionStringW(IntPtr context, uint index, IntPtr buffer, uint size);
    internal static bool IsComposing(Control input)
    {
        if(input is NativeSearchEdit {Composing:true}) return true;
        if (!input.IsHandleCreated) return false;
        IntPtr window = input.Handle, context = ImmGetContext(window);
        if (context == IntPtr.Zero) return false;
        try { return ImmGetCompositionStringW(context, 8 /* GCS_COMPSTR */, IntPtr.Zero, 0) > 0; }
        finally { ImmReleaseContext(window, context); }
    }
}
