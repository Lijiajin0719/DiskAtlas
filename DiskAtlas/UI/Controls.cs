using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DiskAtlas.UI;

/// <summary>Fluent button: 8px radius, hairline border, text only. Width follows content (Width is a
/// floor), so 100-200% DPI never clips the label.</summary>
public sealed class FluentButton : Button
{
    private bool _hover;
    private bool _pressed;
    private bool _fitting;
    private int _minWidth = 72;
    private double _hoverAmount;
    private readonly Animator _hoverAnim = new();

    public enum ButtonTone
    {
        Neutral,
        Primary,
        Danger,
        DangerSolid,
    }

    public ButtonTone Tone { get; set; } = ButtonTone.Neutral;
    internal NightCommandRole CommandRole { get; set; }

    /// <summary>Fills with Surface; a neutral button on a Surface parent would otherwise vanish.</summary>
    public bool Filled { get; set; }

    private Color? _cornerBackdrop;
    /// <summary>Optional backdrop where a button overlays a sibling surface rather than its own parent.</summary>
    public Color? CornerBackdrop
    {
        get => _cornerBackdrop;
        set
        {
            if (_cornerBackdrop == value) return;
            _cornerBackdrop = value;
            Invalidate();
        }
    }

    private bool _toggled;

    /// <summary>Selected state; must invalidate on set, or the previous button stays lit.</summary>
    public bool Toggled
    {
        get => _toggled;
        set
        {
            if (_toggled == value)
            {
                return;
            }

            _toggled = value;
            Invalidate();
        }
    }

    /// <summary>Auto width from content (default true); off uses the caller width strictly.</summary>
    public bool AutoFit { get; set; } = true;

    /// <summary>Total left/right content padding.</summary>
    public int ContentPadding { get; set; } = 30;

    public FluentButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Color.Transparent;
        FlatAppearance.MouseDownBackColor = Color.Transparent;
        MinimumSize = new Size(72, Theme.ControlHeight);
        Height = Theme.ControlHeight;
        Cursor = Cursors.Hand;
        Font = Theme.Current.FontBody;
        TabStop = false;
    }

    /// <summary>Width setter records a floor, then grows to fit content so high DPI never clips.</summary>
    public new int Width
    {
        get => base.Width;
        set
        {
            if (value > 0)
            {
                _minWidth = Math.Max(_minWidth, value);
            }

            base.Width = value;
            FitToContent();
        }
    }

    /// <summary>Size setter path also records the floor.</summary>
    public new Size Size
    {
        get => base.Size;
        set
        {
            if (value.Width > 0)
            {
                _minWidth = Math.Max(_minWidth, value.Width);
            }

            base.Size = value;
            FitToContent();
        }
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitToContent();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitToContent();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Widths set before the handle exists are already final, so record them as the floor.
        _minWidth = Math.Max(_minWidth, base.Width);
        FitToContent();
    }

    public int MeasureContentWidth(Graphics g)
    {
        if (CommandRole == NightCommandRole.Ordinary)
            return TextMetrics.Width(Text, Font, noPadding: false) + ContentPadding;
        // Size to the same device context and typography the opted-in command actually paints.
        // Reserve the bold width for filters too: selecting a tab must not shuffle its neighbors.
        var face = CommandRole is NightCommandRole.Filter or NightCommandRole.Primary
            ? Theme.Current.FontBodyMedium : Theme.Current.FontBody;
        return TextRenderer.MeasureText(g,Text,face,Size.Empty,TextFormatFlags.NoPadding |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + LogicalToDeviceUnits(ContentPadding);
    }

    public int MeasureContentWidth()
    {
        if (CommandRole != NightCommandRole.Ordinary && IsHandleCreated)
        { using var g=CreateGraphics(); return MeasureContentWidth(g); }
        return TextMetrics.Width(Text, Font, noPadding:false) + ContentPadding;
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (CommandRole != NightCommandRole.Ordinary) FitToContent();
    }

    /// <summary>Grows the width to fit content, never below the caller's floor.</summary>
    public void FitToContent()
    {
        if (!AutoFit || _fitting)
        {
            return;
        }

        if (Dock is DockStyle.Top or DockStyle.Bottom)
        {
            return;
        }

        _fitting = true;
        try
        {
            int target = Math.Max(_minWidth, MeasureContentWidth());
            if (base.Width != target)
            {
                base.Width = target;
            }
        }
        finally
        {
            _fitting = false;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        base.OnMouseEnter(e);
        _hoverAnim.Play(_hoverAmount, 1, 120, v => { _hoverAmount = v; Invalidate(); });
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        base.OnMouseLeave(e);
        _hoverAnim.Play(_hoverAmount, 0, 120, v => { _hoverAmount = v; Invalidate(); });
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        _pressed = true;
        base.OnMouseDown(mevent);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _pressed = false;
        base.OnMouseUp(mevent);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        if (Width < 2 || Height < 2) return;
        if (CommandRole != NightCommandRole.Ordinary)
        { NightCommandChrome.PaintButton(g,this,_pressed,Focused && ShowFocusCues,Enabled ? _hoverAmount : 0); return; }
        var rect = ClientRectangle;
        int radius = Math.Min(LogicalToDeviceUnits(Theme.RadiusControl), Math.Min(Width, Height) / 2);
        double hover = Enabled ? _hoverAmount : 0;

        Color back;
        Color fore;
        Color border;

        if (!Enabled)
        {
            back = theme.SecondarySurface;
            fore = theme.TextMuted;
            border = theme.Border;
        }
        else
        {
            switch (Tone)
            {
                case ButtonTone.Primary:
                    // Primary tone uses the PrimarySolid states: flat accent fill, white text, no shadow.
                    back = Theme.Blend(theme.PrimarySolid, theme.PrimarySolidHover, hover);
                    if (_pressed) back = theme.PrimarySolidPressed;
                    fore = Color.White;
                    border = Color.Empty;
                    break;

                case ButtonTone.Danger:
                    back = Theme.Blend(theme.DangerSubtle,
                        Theme.Blend(theme.DangerSubtle, theme.Danger, 0.14), hover);
                    if (_pressed) back = Theme.Blend(theme.DangerSubtle, theme.Danger, 0.22);
                    fore = theme.Danger;
                    border = Theme.Alpha(theme.Danger, (int)(58 + 70 * hover));
                    break;

                case ButtonTone.DangerSolid:
                    back = Theme.Blend(theme.Danger, Theme.Blend(theme.Danger, Color.Black, 0.12), hover);
                    if (_pressed) back = Theme.Blend(theme.Danger, Color.Black, 0.18);
                    fore = Color.White;
                    border = Color.Empty;
                    break;

                default:
                    if (Toggled)
                    {
                        back = Theme.Blend(theme.PrimarySubtle,
                            Theme.Blend(theme.PrimarySubtle, theme.Primary, 0.10), hover);
                        fore = theme.Primary;
                        border = Theme.Alpha(theme.Primary, 70);
                    }
                    else
                    {
                        var baseFill = Filled ? theme.SecondarySurface : theme.Surface;
                        var baseBorder = Filled ? theme.BorderStrong : theme.Border;
                        back = Theme.Blend(baseFill, theme.SurfaceHover, hover);
                        if (_pressed) back = Theme.Blend(theme.SurfaceHover, theme.Border, 0.45);
                        fore = theme.TextPrimary;
                        border = Theme.Blend(baseBorder, theme.BorderStrong, hover);
                    }
                    break;
            }
        }

        // UserPaint does not erase: clear with the parent color first, or old colors stay in the rounded corners.
        Color backdrop = CornerBackdrop ?? Parent?.BackColor ?? theme.Background;
        g.Clear(backdrop);
        // Border as an inset filled silhouette; a pen centered on the edge is clipped and leaves light corners.
        if (border.IsEmpty)
        {
            using var brush = new SolidBrush(back);
            Theme.FillRoundedRectangle(g, brush, rect, radius);
        }
        else
        {
            Color edgeColor = border.A == 255 ? border : Theme.Blend(back, Color.FromArgb(255, border), border.A / 255d);
            using var edge = new SolidBrush(edgeColor);
            Theme.FillRoundedRectangle(g, edge, rect, radius);
            int inset = Math.Max(1, LogicalToDeviceUnits(1));
            var inner = Rectangle.Inflate(rect, -inset, -inset);
            using var brush = new SolidBrush(back);
            Theme.FillRoundedRectangle(g, brush, inner, Math.Max(0, radius - inset));
        }

        if (Tone == ButtonTone.Primary && Enabled && hover > 0.02)
        {
            // Faint inner highlight keeps the solid fill from looking pasted on in dark themes.
            using var gloss = new Pen(Theme.Alpha(Color.White, (int)(26 * hover)), 1f);
            Theme.DrawRoundedRectangle(g, gloss,
                new Rectangle(1, 1, Width - 2, Height - 2), Math.Max(0, radius - 1));
        }

        int textOffset = _pressed ? 1 : 0;
        var textRect = ClientRectangle;
        textRect.Offset(0, textOffset);

        TextRenderer.DrawText(g, Text, Font, textRect, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        if (Focused && Enabled)
        {
            using var pen = new Pen(Theme.Alpha(theme.BorderFocus, 150), 2f) { Alignment = PenAlignment.Inset };
            Theme.DrawRoundedRectangle(g, pen, new Rectangle(2, 2, Width - 4, Height - 4), Math.Max(0, radius - 2));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hoverAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Live navigation rail. Persist its width only at the end of a gesture.</summary>
public sealed class SidebarNav : Panel
{
    private readonly AppShell _shell;
    private readonly FlowLayoutPanel _list = new();
    private readonly List<RailButton> _links = new();

    private readonly BallSwitch _ballSwitch = new();
    private readonly ResizeGrip _grip;
    private readonly RailButton _collapse = new(L10n.T("收起导航", "Collapse"), AppIcon.ChevronRight);
    private readonly ThemedToolTip _tip = new();
    private readonly Animator _cueAnim = new();
    private double _indY;
    private string _activeKey = "search";
    private bool _collapsed;
    private bool _saveQueued;
    private bool? _lastBallState;
    private const int MaxLogical = 280, DefaultLogical = 178;
    private static int MinLogical => L10n.IsEnglish ? 172 : 104;

    private readonly (string Key, string Label, AppIcon Icon)[] Pages =
    {
        ("search",L10n.T("文件检索", "File search"),AppIcon.Search), ("fulltext",L10n.T("全文搜索", "Full-text search"),AppIcon.TextSearch),
        ("recent",L10n.T("近期文件", "Recent files"),AppIcon.Clock), ("duplicates",L10n.T("重复候选", "Duplicates"),AppIcon.Copy),
        ("cleanup",L10n.T("清理建议", "Cleanup"),AppIcon.Broom), ("stats",L10n.T("分类统计", "Statistics"),AppIcon.Chart),
        ("insight",L10n.T("搜索洞察", "Insights"),AppIcon.Target),
        ("agents",L10n.T("AI 空间", "AI Space"),AppIcon.AgentStorage), ("background",L10n.T("后台管理", "Background Manager"),AppIcon.BackgroundApps),
        ("settings",L10n.T("设置", "Settings"),AppIcon.Gear), ("log",L10n.T("运行日志", "Activity log"),AppIcon.Doc)
    };

    private int Px(int n) => Math.Max(1, (int)Math.Round(n * DeviceDpi / 96d));
    private int Expanded => Px(Math.Clamp(_shell.Config.NavigationWidth, MinLogical, MaxLogical));
    private int Compact => Px(53);
    internal int ExpandedWidthLogical => Math.Clamp(_shell.Config.NavigationWidth, MinLogical, MaxLogical);

    public SidebarNav(AppShell shell, Action<string> onNavigate)
    {
        _shell = shell;
        Name = "NightNavigation"; AccessibleName = L10n.T("功能导航", "Navigation");
        _collapsed = shell.Config.NavigationCollapsed;
        _grip = new ResizeGrip(this) { Name="NavigationResizeGrip", TabIndex=4 };
        Dock = DockStyle.Left; Width = _collapsed ? Compact : Expanded; DoubleBuffered = true;
        _list.FlowDirection = FlowDirection.TopDown; _list.WrapContents = false;
        _list.AutoScroll = true; _list.TabStop = false;
        _list.Paint += OnListPaint;
        _list.Scroll += (_, _) => SlideIndicator();
        _list.MouseWheel += (_, _) => SlideIndicator();
        Controls.Add(_list);
        foreach (var (key, label, icon) in Pages)
        {
            var entry = new RailButton(label, icon) { Name = "Nav_" + key, Tag = key, TabIndex = _links.Count };
            entry.Click += (_, _) => { if (_activeKey != key) onNavigate(key); };
            _tip.SetToolTip(entry, label);
            _links.Add(entry); _list.Controls.Add(entry);
        }
        _list.TabIndex=0; _ballSwitch.TabIndex=1; _collapse.TabIndex=2; _grip.TabIndex=3;

        _collapse.Name="NavCollapse";
        _collapse.FooterAnchor = _ballSwitch.FooterAnchor;
        _ballSwitch.Name="FloatingBallSwitch";
        _ballSwitch.Click += (_,_) => shell.SetFloatingEnabled(!shell.Config.FloatingWindowEnabled);

        _collapse.Click += (_,_) => Collapsed=!Collapsed;

        _tip.SetToolTip(_grip,L10n.T("拖动调整导航宽度；左右键微调，Shift 加速；Home 或双击复位", "Drag to resize. Use Left or Right for finer steps, or hold Shift for larger steps. Double-click or press Home to reset."));
        Controls.Add(_ballSwitch); Controls.Add(_collapse); Controls.Add(_grip);
        _shell.FloatingEnabledChanged += ReflectBall;
        UpdateRailContents(); ApplyTheme(); RefreshStatus();
    }

    public bool Collapsed
    {
        get => _collapsed;
        set
        {
            if (_collapsed==value) return;
            CommitWidth(value,ExpandedWidthLogical,true);
        }
    }

    private void UpdateRailContents()
    {
        foreach (var b in _links) b.Compact=_collapsed;
        _collapse.Compact=_ballSwitch.Compact=_collapsed;
        _collapse.AccessibleName=_collapse.Text=_collapsed?L10n.T("展开导航", "Expand"):L10n.T("收起导航", "Collapse");
        _tip.SetToolTip(_collapse,_collapse.Text);
    }

    private void CommitWidth(bool compact,int logical,bool animate)
    {
        logical=Math.Clamp(logical,MinLogical,MaxLogical);
        int target=compact?Compact:Px(logical);
        if (_collapsed==compact && Width==target && _shell.Config.NavigationWidth==logical) return;
        var previousBounds=Bounds;
        _collapsed=compact;
        var host=Parent;
        host?.SuspendLayout();
        SuspendLayout();
        try
        {
            _shell.Config.NavigationWidth=logical;
            _shell.Config.NavigationCollapsed=compact;
            UpdateRailContents();
            if(Width!=target) Width=target;
        }
        finally {ResumeLayout(true);host?.ResumeLayout(true);}
        // Let the paint transition land first. The text may have been painted into two HWNDs (rail
        // button and the released strip); invalidating only the rail misses the second.
        RepaintCommittedRail(previousBounds,host);
        double dest=compact?0:180;
        if(animate && Visible && IsHandleCreated)
            _cueAnim.Play(_collapse.CueAngle,dest,120,v=>{_collapse.CueAngle=v;_collapse.Invalidate();});
        else {_cueAnim.Stop(); _collapse.CueAngle=dest;}
        QueueWidthSave();
    }

    private void QueueWidthSave()
    {
        if(IsHandleCreated && !_saveQueued)
        {
            _saveQueued=true;
            BeginInvoke((Action)(()=>{_saveQueued=false;if(!IsDisposed)_shell.SaveConfig();}));
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PaintRect {internal int Left,Top,Right,Bottom;
        internal PaintRect(Rectangle r){Left=r.Left;Top=r.Top;Right=r.Right;Bottom=r.Bottom;}}

    [System.Runtime.InteropServices.DllImport("user32.dll",ExactSpelling=true)]
    private static extern bool RedrawWindow(IntPtr hwnd,ref PaintRect box,IntPtr region,uint flags);

    private void RepaintCommittedRail(Rectangle before,Control? parent)
    {
        if(!IsHandleCreated||!Visible||parent is null||!parent.IsHandleCreated){Invalidate(true);return;}
        const uint flush=0x0001u|0x0080u|0x0100u; // INVALIDATE | ALLCHILDREN | UPDATENOW
        var bounds=new PaintRect(ClientRectangle);
        RedrawWindow(Handle,ref bounds,IntPtr.Zero,flush);
        if(before.Right<=Right)return;
        var freed=Rectangle.Intersect(parent.ClientRectangle,
            Rectangle.FromLTRB(Right,before.Top,before.Right,before.Bottom));
        if(freed.Width<=0||freed.Height<=0)return;
        var strip=new PaintRect(freed);
        // RDW_ERASE on the swept rectangle only, never refresh/rearrange the entire form.
        RedrawWindow(parent.Handle,ref strip,IntPtr.Zero,flush|0x0004u);
    }

    private void ResizeRail(int pixels, bool compact)
    {
        if (_collapsed != compact)
        {
            _collapsed = compact;
            UpdateRailContents();
            _cueAnim.Stop();
            _collapse.CueAngle = compact ? 0 : 180;
        }
        if (Width == pixels) return;
        if (FindForm() is MainForm form) form.ResizeNavigation(pixels);
        else Width = pixels;
    }

    private void SaveDragWidth()
    {
        int logical = Math.Clamp((int)Math.Round(Width * 96d / DeviceDpi), MinLogical, MaxLogical);
        if (!_shell.Config.NavigationCollapsed && _shell.Config.NavigationWidth == logical) return;
        _shell.Config.NavigationWidth = logical;
        _shell.Config.NavigationCollapsed = false;
        QueueWidthSave();
    }

    public string ActiveKey
    {
        get => _activeKey;
        set
        {
            bool changed = !string.Equals(_activeKey, value, StringComparison.Ordinal);
            _activeKey = value;
            foreach (var b in _links)
            {
                b.CurrentPage = Equals(b.Tag, value);
                b.AccessibleDescription = b.CurrentPage ? L10n.T("当前页面", "Current page") : L10n.T("转到该页面", "Open page");
                b.Invalidate();
                if (changed && b.CurrentPage && _list.Visible) _list.ScrollControlIntoView(b);
            }
            SlideIndicator();
        }
    }

    /// <summary>Target Y of the active page indicator, centered on the selected row.</summary>
    private double IndicatorTarget()
    {
        int h = Px(20);
        foreach (var b in _links)
        {
            if (b.CurrentPage) return b.Top + (b.Height - h) / 2d;
        }
        return _indY;
    }

    private void SlideIndicator()
    {
        if (_links.Count == 0) return;
        _indY = IndicatorTarget();
        _list.Invalidate();
    }

    private void OnListPaint(object? sender, PaintEventArgs e)
    {
        if (_links.Count == 0) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(Px(6), (int)Math.Round(_indY), Px(2), Px(20));
        if (rect.Height < 2) return;
        using var brush = new SolidBrush(_shell.Theme.Primary);
        Theme.FillRoundedRectangle(g, brush, rect, Px(1));
    }

    public void ApplyTheme()
    {
        BackColor = _list.BackColor = _shell.Theme.Sidebar;
        foreach (var b in _links) b.Font = _shell.Theme.FontBody;
        _ballSwitch.Font = _shell.Theme.FontBody;
        ActiveKey = _activeKey;
        Width = _collapsed ? Compact : Expanded;
        if(!_cueAnim.IsRunning)_collapse.CueAngle=_collapsed?0:180;
        PerformLayout(); Invalidate(true);
    }

    public void RefreshStatus()
    {
        ReflectBall(_shell.Config.FloatingWindowEnabled);
    }

    private void ReflectBall(bool on)
    {
        if(IsDisposed||_lastBallState==on) return;
        _lastBallState=on;
        _ballSwitch.Checked=on;
        _ballSwitch.AccessibleDescription=on?L10n.T("已开启桌面悬浮球", "Quick search is on"):L10n.T("已关闭桌面悬浮球", "Quick search is off");
        _tip.SetToolTip(_ballSwitch,_ballSwitch.AccessibleDescription+L10n.T("，单击切换 · Ctrl+Shift+B", ". Click to toggle · Ctrl+Shift+B"));
        _ballSwitch.Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_links is null || _list is null || _collapse is null || _grip is null) return;
        int inset=Px(10), gap=Px(2), item=Math.Max(Px(40),Font.Height+Px(10));
        if (L10n.IsEnglish && !_collapsed)
            item = Math.Max(item, 2 * Ui.MeasureHeight(_shell.Theme.FontBodyMedium) + Px(4));
        int foot=Math.Max(Px(31),Font.Height+Px(7)), bottom=Height-inset, grip=Px(6);
        int body=Math.Max(1,Width-grip), inner=Math.Max(1,body-2*inset);
        _grip.SetBounds(body,0,grip,Height);
        _collapse.SetBounds(inset,bottom-foot,inner,foot);
        _ballSwitch.SetBounds(inset,_collapse.Top-gap-item,inner,item);
        int top=Px(10),listH=Math.Max(1,_ballSwitch.Top-gap-top);
        _list.SetBounds(0,top,body,listH);
        int bar=_links.Count*(item+gap)>listH?SystemInformation.VerticalScrollBarWidth:0;
        _list.SuspendLayout();
        try
        {
            foreach(var b in _links)
            {
                var margin=new Padding(inset,0,inset,gap);
                var size=new Size(Math.Max(1,inner-bar),item);
                if(b.Margin!=margin)b.Margin=margin;
                if(b.Size!=size)b.Size=size;
            }
        } finally {_list.ResumeLayout(true);}
        double target = IndicatorTarget();
        if (Math.Abs(target - _indY) > 0.5) { _indY = target; _list.Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Current.SidebarBorder);
        e.Graphics.DrawLine(pen,Width-1,0,Width-1,Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _shell.FloatingEnabledChanged -= ReflectBall; _cueAnim.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }

    // Real CheckBox semantics for UI Automation, keyboard and assistive technologies.
    private sealed class BallSwitch : CheckBox
    {
        internal bool Compact;
        internal BallSwitch()
        {
            Text=L10n.T("悬浮球", "Quick search"); AccessibleName=L10n.T("桌面悬浮球开关", "Quick search floating button"); AutoSize=false; AutoCheck=false;
            Cursor=Cursors.Hand; FlatStyle=FlatStyle.Flat; TabStop=true;
            SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|
                     ControlStyles.AllPaintingInWmPaint|ControlStyles.ResizeRedraw,true);
        }
        private int Px(int n)=>Math.Max(1,(int)Math.Round(DeviceDpi*n/96d));

        // Use the route type size; first reduce whitespace, never text.
        // On large text settings stack the track below the label instead of truncating it.
        internal (float CenterX, int LabelX) FooterAnchor()
        {
            var (icon, label, _) = Parts();
            // The bulb and the line beneath it share x=7.5 in the 16-unit design.
            return (icon.X + 7.5f * icon.Width / 16f, label.X);
        }

        private (Rectangle Icon, Rectangle Label, Rectangle Track) Parts()
        {
            int tw=Ui.MeasureWidth(Text,Font)+Px(1), th=Ui.MeasureHeight(Font);
            int left=Px(8),glyph=Px(16),gap=Px(6),sw=Px(29),sh=Px(17),right=Px(2);
            if(Compact)
            {
                int icon=Px(13),h=Px(13),w=Math.Min(Px(24),Width);
                int y=(Height-icon-Px(3)-h)/2;
                return (new Rectangle((Width-icon)/2,y,icon,icon),Rectangle.Empty,
                    new Rectangle((Width-w)/2,y+icon+Px(3),w,h));
            }
            if (left+glyph+gap+tw+gap+sw+right>Width)
            { left=Px(3);glyph=Px(14);gap=Px(3);sw=Px(22);sh=Px(14);right=Px(1); }
            int labelX=left+glyph+gap,trackX=Width-right-sw;
            if (trackX-gap-labelX>=tw)
                return (new Rectangle(left,(Height-glyph)/2,glyph,glyph),
                    new Rectangle(labelX,0,trackX-gap-labelX,Height),
                    new Rectangle(trackX,(Height-sh)/2,sw,sh));
            int top=Math.Max(0,(Height-th-Px(2)-sh)/2);
            return (new Rectangle(left,top+(th-glyph)/2,glyph,glyph),
                new Rectangle(labelX,top,Math.Max(0,Width-labelX-right),th),
                new Rectangle(trackX,top+th+Px(2),sw,sh));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var t=Theme.Current;var g=e.Graphics;g.Clear(t.Sidebar);
            var (icon,label,track)=Parts();
            if(track.Width<=0||track.Height<=0)return;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float u=icon.Width/16f;
            using(var stroke=new Pen(Checked?t.Primary:t.SidebarText,Math.Max(1f,1.45f*u))
                { StartCap=LineCap.Round,EndCap=LineCap.Round })
            {
                g.DrawEllipse(stroke,icon.X+3*u,icon.Y+u,9*u,9*u);
                g.DrawArc(stroke,icon.X+4.8f*u,icon.Y+2.8f*u,5.5f*u,5.5f*u,195,88);
                g.DrawLine(stroke,icon.X+4*u,icon.Y+13.4f*u,icon.X+11*u,icon.Y+13.4f*u);
            }
            if(!label.IsEmpty) TextRenderer.DrawText(g,Text,Font,label,t.SidebarText,
                TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|
                TextFormatFlags.VerticalCenter);
            using var bg=new SolidBrush(Checked?t.Primary:t.SidebarHover);
            Theme.FillRoundedRectangle(g,bg,track,track.Height/2);
            using var edge=new Pen(Checked?t.Primary:t.BorderStrong);
            Theme.DrawRoundedRectangle(g,edge,track,track.Height/2);
            int inset=Px(2),d=Math.Max(3,track.Height-2*inset);
            int thumb=Checked?track.Right-d-inset:track.Left+inset;
            using var dot=new SolidBrush(Checked?(t.IsDark?t.Background:Color.White):t.TextMuted);
            g.FillEllipse(dot,thumb,track.Y+(track.Height-d)/2,d,d);
            if(Focused&&ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-1,-1),t.BorderFocus,t.Sidebar);
        }
    }

    private sealed class ResizeGrip : Control
    {
        private readonly SidebarNav _rail;
        private bool _originCompact;
        private int _originX,_originWidth;
        private bool _pressed,_moved,_hot;
        internal ResizeGrip(SidebarNav rail)
        {
            _rail=rail; Cursor=Cursors.VSplit; TabStop=true; AccessibleRole=AccessibleRole.Grip;
            AccessibleName=L10n.T("调整导航宽度", "Resize navigation");AccessibleDescription=L10n.T("左右键调宽，Shift 加速，Home 恢复默认", "Press Left or Right to resize, hold Shift for larger steps, or press Home to reset.");
            SetStyle(ControlStyles.Selectable|ControlStyles.StandardDoubleClick|ControlStyles.UserPaint|
                     ControlStyles.ResizeRedraw|ControlStyles.OptimizedDoubleBuffer,true);
        }
        protected override bool IsInputKey(Keys keyData) =>
            (keyData&Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Home or Keys.Escape || base.IsInputKey(keyData);
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);if(e.Alt||e.Control)return;
            if(e.KeyCode==Keys.Escape && _pressed)End(false,0);
            else if(e.KeyCode==Keys.Home)_rail.CommitWidth(false,DefaultLogical,false);
            else if(e.KeyCode is Keys.Left or Keys.Right)
                _rail.CommitWidth(false,_rail.ExpandedWidthLogical+(e.KeyCode==Keys.Left?-1:1)*(e.Shift?24:4),false);
            else return;
            e.Handled=e.SuppressKeyPress=true;
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);_hot=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);_hot=false;Invalidate();}
        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
        protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);if(e.Button!=MouseButtons.Left)return;
            if(e.Clicks>=2){if(_pressed)End(false,0);_rail.CommitWidth(false,DefaultLogical,false);return;}
            Focus();_originX=PointToScreen(e.Location).X;_originWidth=_rail.Width;
            _originCompact = _rail.Collapsed;
            _pressed=true;_moved=false;Capture=true;Invalidate();
            if (Capture && FindForm() is MainForm form) form.BufferNavigation(true);
        }
        private int Target(int dx) => Math.Clamp(_originWidth+dx,_rail.Px(MinLogical),_rail.Px(MaxLogical));
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);if(!_pressed||!Capture)return;
            int dx=PointToScreen(e.Location).X-_originX;
            if (!_moved && (dx == 0 || (_originCompact && dx <= 0))) return;
            _moved = true;
            _rail.ResizeRail(Target(dx), false);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);if(e.Button!=MouseButtons.Left||!_pressed)return;
            int dx=PointToScreen(e.Location).X-_originX;
            End(_moved || (_originCompact ? dx > 0 : dx != 0), Target(dx));
        }
        private void End(bool commit,int width)
        {
            _pressed = false;
            if (Capture) Capture = false;
            try
            {
                if (commit)
                {
                    _rail.ResizeRail(width, false);
                    _rail.SaveDragWidth();
                }
                else if (_moved) _rail.ResizeRail(_originWidth, _originCompact);
            }
            finally
            {
                if (FindForm() is MainForm form) form.BufferNavigation(false);
                _moved = false;
                Invalidate();
            }
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);if(_pressed&&!Capture)End(false,0);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var t=Theme.Current;var g=e.Graphics;g.Clear(t.Sidebar);
            using var line=new Pen(t.SidebarBorder);g.DrawLine(line,Width-1,0,Width-1,Height);
            int h=Math.Min(Height/3,_rail.Px(_hot||_pressed||Focused?52:28));
            using var ink=new SolidBrush(_hot||_pressed||Focused?t.TextSecondary:t.BorderStrong);
            Theme.FillRoundedRectangle(g,ink,new Rectangle(Math.Max(0,(Width-2)/2),(Height-h)/2,
                Math.Max(2,_rail.Px(2)),h),2);
        }
    }

    private sealed class RailButton : Button
    {
        private readonly AppIcon _icon;
        private bool _hover;
        internal bool CurrentPage, Compact;
        internal double CueAngle;
        internal Func<(float CenterX, int LabelX)>? FooterAnchor;
        internal RailButton(string caption, AppIcon icon)
        {
            _icon = icon; Text = AccessibleName = caption;
            AccessibleRole = AccessibleRole.PushButton;
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
        }
        protected override void OnMouseEnter(EventArgs e) {base.OnMouseEnter(e); _hover=true; Invalidate();}
        protected override void OnMouseLeave(EventArgs e) {base.OnMouseLeave(e); _hover=false; Invalidate();}
        protected override void OnPaint(PaintEventArgs e)
        {
            var t = Theme.Current; var g = e.Graphics; g.Clear(t.Sidebar);
            int Px(int n) => Math.Max(1,(int)Math.Round(n*DeviceDpi/96d));
            var r = new Rectangle(0,0,Width-1,Height-1);
            if(r.Width < 2 || r.Height < 2) return;
            int radius = Px(6);
            if (CurrentPage)
            {
                using var field = new SolidBrush(t.PrimarySubtle);
                Theme.FillRoundedRectangle(g,field,r,radius);
            }
            else if (_hover || (Focused && ShowFocusCues))
            {
                using var field = new SolidBrush(t.SidebarHover); Theme.FillRoundedRectangle(g,field,r,radius);
            }
            int glyph = Px(16), x = Compact ? (Width-glyph)/2 : Px(L10n.IsEnglish ? 7 : 12);
            var ink = CurrentPage ? t.Primary : _hover ? t.TextPrimary : t.TextSecondary;
            var glyphRect=new Rectangle(x,(Height-glyph)/2,glyph,glyph);
            var footer = FooterAnchor?.Invoke();
            if (_icon==AppIcon.ChevronRight)
            {
                var state=g.Save();
                try
                {
                    // Rotate around the drawn chevron, not its box (x=12.5 in a 24-unit icon).
                    // Icons.Draw uses PixelOffsetMode.Half; the switch uses the GDI+ default.
                    g.TranslateTransform((footer?.CenterX ?? (x+glyph/2f)) + .5f, Height/2f);
                    g.RotateTransform((float)CueAngle);
                    g.TranslateTransform(-12.5f*glyph/24f, -glyph/2f);
                    Icons.Draw(g,_icon,new Rectangle(0,0,glyph,glyph),ink,Math.Max(1.3f,DeviceDpi/80f));
                }
                finally {g.Restore(state);}
            }
            else Icons.Draw(g,_icon,glyphRect,ink,Math.Max(1.3f,DeviceDpi/80f));
            if (!Compact)
            {
                x = footer?.LabelX ?? (x + glyph + Px(L10n.IsEnglish ? 6 : 11));
                int width = Math.Max(0, Width - x - Px(L10n.IsEnglish ? 4 : 10));
                var font = CurrentPage ? t.FontBodyMedium : t.FontBody;
                var color = CurrentPage ? t.TextPrimary : ink;
                const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                int split = L10n.IsEnglish ? Text.IndexOf(' ') : -1;
                if (split > 0 && Ui.MeasureWidth(Text, t.FontBodyMedium) > width)
                {
                    int half = Height / 2;
                    TextRenderer.DrawText(g, Text[..split], font, new Rectangle(x, 0, width, half), color, flags);
                    TextRenderer.DrawText(g, Text[(split + 1)..], font, new Rectangle(x, half, width, Height - half), color, flags);
                }
                else TextRenderer.DrawText(g, Text, font, new Rectangle(x, 0, width, Height), color, flags);
            }
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(r,-Px(3),-Px(3)),t.BorderFocus,t.Sidebar);
        }
    }
}

/// <summary>Search box (38px high, 6px radius); the focus state only swaps the border to the accent color.</summary>
public sealed class FluentSearchBox : Panel
{
    private readonly AppShell _shell;
    private readonly NativeSearchEdit _inner = new();
    private Control? _prefix;
    internal bool FullTextHero { get; init; }
    private bool ShowHint => FullTextHero && _prefix == null && Width >= Scaled(230);
    private bool _isFocused;
    private Rectangle _clearRect;
    private Rectangle _pillRect;
    private bool _clearHover;
    private double _focusAmount;
    private double _pillAmount = 1;
    private readonly Animator _focusAnim = new();
    private readonly Animator _pillAnim = new();

    public event EventHandler? SearchTextChanged;
    public event KeyEventHandler? SearchKeyDown;

    /// <summary>Focus event; byUser is true only for click/key focus, so history expands only when the user asked.</summary>
    public event Action<bool, bool>? SearchFocusChanged;

    public bool IsInputFocused => _inner.Focused;

    /// <summary>Set before GotFocus for user-initiated focus and cleared after.</summary>
    private bool _focusByUser;

    public FluentSearchBox(AppShell shell)
    {
        _shell = shell;
        Height = 38;
        Padding = new Padding(0);
        DoubleBuffered = true;
        BackColor = shell.Theme.Surface;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _inner.BorderStyle = BorderStyle.None;
        _inner.Font = shell.Theme.FontBody;
        _inner.AccessibleName = L10n.T("文件搜索表达式", "File search query");
        _inner.PlaceholderText = L10n.T("搜索全盘文件：关键词、*.log、ext:pdf、size:>10MB、date:today", "Search files: keyword, *.log, ext:pdf, size:>10MB, date:today");
        _inner.BackColor = shell.Theme.Surface;
        _inner.ForeColor = shell.Theme.TextPrimary;
        _inner.Margin = Padding.Empty;

        _inner.GotFocus += (_, _) =>
        {
            _isFocused = true;
            _focusAnim.Play(_focusAmount, 1, 120, v => { _focusAmount = v; Invalidate(); });
            _pillAnim.Play(_pillAmount, 0, 120, v => { _pillAmount = v; LayoutInner(); Invalidate(); });
            Invalidate();
            // byUser is true only for a click/key focus; programmatic focus (startup, page switch, refocus)
            // must not expand history.
            SearchFocusChanged?.Invoke(true, _focusByUser);
            _focusByUser = false;
        };
        _inner.LostFocus += (_, _) =>
        {
            _isFocused = false;
            _focusAnim.Play(_focusAmount, 0, 120, v => { _focusAmount = v; Invalidate(); });
            _pillAnim.Play(_pillAmount, _inner.Text.Length > 0 ? 0 : 1, 120,
                v => { _pillAmount = v; LayoutInner(); Invalidate(); });
            Invalidate();
            SearchFocusChanged?.Invoke(false, false);
        };
        _inner.KeyDown += (_, _) =>
        {
            // Focus arriving by keyboard counts as user focus and GotFocus follows. An input that already
            // has focus gets no second GotFocus, so the flag would leak into the next programmatic focus.
            if (!_inner.Focused)
            {
                _focusByUser = true;
            }
        };
        _inner.MouseEnter += (_, _) => RaiseHoverIfNeeded();
        _inner.MouseLeave += (_, _) => RaiseHoverIfNeeded();
        _inner.MouseDown += (_, _) => NotifyUserPointer();
        _inner.TextChanged += (_, e) =>
        {
            if (!_isFocused)
            {
                // Programmatic text changes settle the pill at once (duration 0) and reposition the clear button.
                _pillAnim.Play(_pillAmount, _inner.Text.Length > 0 ? 0 : 1, 0,
                    v => { _pillAmount = v; LayoutInner(); Invalidate(); });
                LayoutInner();
            }

            SearchTextChanged?.Invoke(this, e);
            Invalidate();
        };
        _inner.KeyDown += (s,e) => { if(e.KeyCode==Keys.ProcessKey || ((e.KeyCode is Keys.Enter or Keys.Up or Keys.Down or Keys.Escape or Keys.Tab) && NightSearchInput.IsComposing(_inner))) return; SearchKeyDown?.Invoke(s,e); };

        Controls.Add(_inner);
        LayoutInner();

        MouseMove += (_, e) =>
        {
            bool wasHover = _clearHover;
            _clearHover = _clearRect.Contains(e.Location) && _inner.Text.Length > 0;
            if (wasHover != _clearHover)
            {
                Cursor = _clearHover ? Cursors.Hand : Cursors.IBeam;
                Invalidate();
            }
        };
        MouseLeave += (_, _) =>
        {
            if (_clearHover)
            {
                _clearHover = false;
                Cursor = Cursors.IBeam;
                Invalidate();
            }
        };
        MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && _clearRect.Contains(e.Location) && _inner.Text.Length > 0)
            {
                _inner.Clear();
                _inner.Focus();
                return;
            }

            NotifyUserPointer();
            _inner.Focus();
        };
    }

    public string TextValue
    {
        get => _inner.Text;
        set => _inner.Text = value;
    }

    internal void SetPrefix(Control control)
    {
        _prefix = control;
        Controls.Add(control);
        LayoutInner();
        Invalidate();
    }

    internal void RefreshPrefixLayout()
    {
        LayoutInner();
        Invalidate();
    }

    internal Color PrefixBackdrop => _inner.BackColor;
    internal string InputAccessibleName { set => _inner.AccessibleName = value; }

    public string PlaceholderText
    {
        get => _inner.PlaceholderText;
        set { _inner.PlaceholderText = value ?? string.Empty; Invalidate(); }
    }

    /// <summary>Programmatic focus; does not expand history. Use FocusInputFromUser for user semantics.</summary>
    public void FocusInput()
    {
        _inner.Focus();
        _inner.SelectAll();
    }

    public void FocusInputFromUser()
    {
        bool alreadyFocused = _inner.Focused;
        _focusByUser = true;
        _inner.Focus();
        _inner.SelectAll();
        if (alreadyFocused)
        {
            // Focus was already inside (repeated Ctrl+F); GotFocus will not fire again, so notify here.
            SearchFocusChanged?.Invoke(true, true);
            _focusByUser = false;
        }
    }

    /// <summary>Restores focus without expanding history (after deleting a history item).</summary>
    public void RestoreFocusQuietly() => _inner.Focus();

    /// <summary>A pointer press on the box counts as user focus. A press that lands on the inner input
    /// never reaches the outer MouseClick, and an input that already has focus gets no second GotFocus,
    /// so the notification has to be raised here.</summary>
    private void NotifyUserPointer()
    {
        if (_inner.Focused)
        {
            _focusByUser = false;
            SearchFocusChanged?.Invoke(true, true);
        }
        else
        {
            _focusByUser = true;
        }
    }

    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);if(_shell!=null && _inner!=null)ApplyTheme();}
    public void ClearText() => _inner.Clear();

    public void ApplyTheme()
    {
        BackColor = _shell.Theme.Surface;
        _inner.Font = _shell.Theme.FontBody;
        _inner.BackColor = FullTextHero ? _shell.Theme.Surface : NightFieldChrome.EditorFill(this,_shell.Theme);
        _inner.ForeColor = NightFieldChrome.EditorInk(this,_shell.Theme);
        LayoutInner();
        Invalidate();
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        LayoutInner();
    }

    /// <summary>DeviceDpi is only valid after handle creation; re-layout the inner elements.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        LayoutInner();
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        LayoutInner();
        Invalidate();
    }

    /// <summary>Pointer entered the box (including the inner TextBox); deduped by screen rect.</summary>
    public event Action? InputHovered;

    private bool _hovering;

    private bool PointerInsideBox =>
        IsHandleCreated && RectangleToScreen(ClientRectangle).Contains(Cursor.Position);

    private void RaiseHoverIfNeeded()
    {
        bool inside = PointerInsideBox;
        if (inside && !_hovering)
        {
            _hovering = true;
            if (FullTextHero) Invalidate();
            InputHovered?.Invoke();
        }
        else if (!inside)
        {
            _hovering = false;
            if (FullTextHero) Invalidate();
        }
    }

    /// <summary>True while the pointer is over the search box.</summary>
    public bool IsPointerInside => PointerInsideBox;

    public Rectangle ScreenBounds => IsHandleCreated ? RectangleToScreen(ClientRectangle) : Rectangle.Empty;

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        RaiseHoverIfNeeded();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        RaiseHoverIfNeeded();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!PointerInsideBox)
        {
            _hovering = false;
            if (FullTextHero) Invalidate();
        }
    }

    private float ScaleFactor => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    private int Scaled(int baseline) => (int)Math.Round(baseline * ScaleFactor);

    /// <summary>Inner elements scale by DeviceDpi; a fixed left=42 and 15px icon pushed text against the icon at 150%. Height stays the caller's.</summary>
    private void LayoutInner()
    {
        var theme = _shell.Theme;
        int left = Scaled(42);
        int rightMargin = Scaled(10);
        int gap = Scaled(4);
        int clearSize = Scaled(24);
        if (_prefix is { } prefix)
        {
            const int inset = 8;
            int boxHeight = Math.Min(Height, Scaled(32));
            int prefixWidth = Math.Min(prefix.GetPreferredSize(Size.Empty).Width, Math.Max(Scaled(56), Width - Scaled(108)));
            prefix.SetBounds(Scaled(inset), (Height - boxHeight) / 2, prefixWidth, boxHeight);
            left = prefix.Right + Scaled(12);
            _clearRect = new Rectangle(Width - rightMargin - clearSize, (Height - clearSize) / 2, clearSize, clearSize);
            int editorHeight = Math.Max(Scaled(16), Math.Min(Height - Scaled(10), _inner.PreferredHeight + Scaled(2)));
            _inner.SetBounds(left, (Height - editorHeight) / 2, Math.Max(Scaled(40), _clearRect.Left - gap - left), editorHeight);
            return;
        }

        // Pill width is measured from "Ctrl K"; a fixed 44px clips the tail at 150%.
        int pillHeight = Math.Max(Scaled(21), theme.FontMicro.Height + Scaled(4));
        int pillWidth = Math.Max(Scaled(44), TextMetrics.Width("Ctrl K", theme.FontMicro, noPadding: false) + Scaled(12));
        _pillRect = new Rectangle(
            Math.Max(left + Scaled(40), Width - rightMargin - pillWidth),
            (Height - pillHeight) / 2,
            pillWidth,
            pillHeight);

        // The clear button sits left of the pill and moves to the far right once the pill fades.
        int clearShownLeft = _pillRect.Left - gap - clearSize;
        int clearHiddenLeft = Width - rightMargin - clearSize;
        int clearLeft = ShowHint ? clearShownLeft : (int)Math.Round(clearShownLeft + (clearHiddenLeft - clearShownLeft) * (1 - _pillAmount));
        _clearRect = new Rectangle(
            Math.Min(clearLeft, clearHiddenLeft),
            (Height - clearSize) / 2,
            clearSize,
            clearSize);

        int textRight = Math.Max(left + Scaled(40), _clearRect.Left - gap);
        int textWidth = Math.Max(Scaled(40), textRight - left);
        int textHeight = Math.Max(Scaled(16), Math.Min(Height - Scaled(10), _inner.PreferredHeight + Scaled(2)));
        _inner.SetBounds(left, (Height - textHeight) / 2, textWidth, textHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _shell.Theme;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        float scale = Math.Max(1f, ScaleFactor);
        if (FullTextHero && Width > 4 && Height > 4)
        {
            using var shape = Theme.CreateRoundedPath(new Rectangle(0,0,Width - 2,Height - 2), Scaled(11));
            using var fill = new SolidBrush(theme.Surface);
            using var edge = new Pen(Theme.Blend(theme.BorderStrong,theme.Primary,_focusAmount),Math.Max(1,scale));
            g.FillPath(fill,shape);
            g.DrawPath(edge,shape);
        }
        else NightFieldChrome.Editor(g,this,theme,_focusAmount);
        // Magnifier follows the accent on focus and scales with DPI.
        if (_prefix is { } prefix)
        {
            using var divider = new Pen(theme.Border);
            int x = prefix.Right + Scaled(5);
            g.DrawLine(divider, x, prefix.Top + Scaled(1), x, prefix.Bottom - Scaled(1));
        }
        else
        {
            float iconX = Scaled(15);
            int iconY = (Height - Scaled(16)) / 2;
            using (var pen = new Pen(FullTextHero ? theme.Primary : Theme.Blend(theme.TextMuted, theme.Primary, _focusAmount), 1.8f * Math.Min(scale, 1.6f))
                   {
                       StartCap = LineCap.Round,
                       EndCap = LineCap.Round,
                   })
            {
                g.DrawEllipse(pen, iconX, iconY, 10.5f * scale, 10.5f * scale);
                g.DrawLine(pen, iconX + 8.6f * scale, iconY + 8.6f * scale,
                    iconX + 13f * scale, iconY + 13f * scale);
            }
        }

        if (_inner.Text.Length > 0 && (!ShowHint || _hovering || _clearHover))
        {
            if (_clearHover)
            {
                using var hover = new SolidBrush(theme.SecondarySurface);
                Theme.FillRoundedRectangle(g, hover, _clearRect, _clearRect.Height / 2);
            }

            int xInset = Math.Max(4, Scaled(7));
            var xRect = new Rectangle(_clearRect.X + xInset, _clearRect.Y + xInset,
                Math.Max(2, _clearRect.Width - xInset * 2), Math.Max(2, _clearRect.Height - xInset * 2));
            using var xPen = new Pen(_clearHover ? theme.TextPrimary : theme.TextMuted, 1.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawLine(xPen, xRect.Left, xRect.Top, xRect.Right, xRect.Bottom);
            g.DrawLine(xPen, xRect.Right, xRect.Top, xRect.Left, xRect.Bottom);
        }

        int alpha = ShowHint ? 255 : (int)(255 * Math.Clamp(_pillAmount, 0, 1));
        if (_prefix is null && alpha > 8)
        {
            int pillRadius = Scaled(5);
            using (var brush = new SolidBrush(Theme.Alpha(theme.SecondarySurface, alpha)))
            {
                Theme.FillRoundedRectangle(g, brush, _pillRect, pillRadius);
            }

            using (var pen = new Pen(Theme.Alpha(theme.Border, alpha), 1f))
            {
                Theme.DrawRoundedRectangle(g, pen, _pillRect, pillRadius);
            }

            TextRenderer.DrawText(g, "Ctrl K", theme.FontMicro, _pillRect,
                Theme.Alpha(theme.TextMuted, alpha),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _focusAnim.Dispose();
            _pillAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Themed owner-drawn combo; the drop-down itself stays a native popup.</summary>
public sealed class ThemedComboBox : ComboBox
{
    private bool _hover;
    private bool _dropped;
    private bool _fitting;
    private int _minWidth = 60;

    internal string Caption { get; set; } = "";
    internal bool ExtensionChoices { get; init; }
    internal string DropDownActionText { get; set; } = "";
    internal Action? DropDownAction { get; set; }

    public bool AutoFit { get; set; } = true;

    public ThemedComboBox()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        Cursor = Cursors.Hand;
        ItemHeight = 26;
        Font = Theme.Current.FontBody;
        Height = Theme.ControlHeight;
    }

    public new int Width
    {
        get => base.Width;
        set
        {
            if (value > 0)
            {
                _minWidth = Math.Max(_minWidth, value);
            }

            base.Width = value;
            FitToContent();
        }
    }

    public new Size Size
    {
        get => base.Size;
        set
        {
            if (value.Width > 0)
            {
                _minWidth = Math.Max(_minWidth, value.Width);
            }

            base.Size = value;
            FitToContent();
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitToContent();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _minWidth = Math.Max(_minWidth, base.Width);
        SyncPopupMetrics();
        FitToContent();
    }

    private const int TextLeftPad = 13;
    private const int TextZone = TextLeftPad + 40;

    public int MeasureContentWidth(Graphics g) => MeasureContentWidth();

    public int MeasureContentWidth()
    {
        int widest = 0;
        foreach (var item in Items)
        {
            widest = Math.Max(widest, TextMetrics.Width(GetItemText(item) ?? string.Empty, Font, noPadding: false));
        }

        return widest + NightFieldChrome.D(this,TextZone+3);
    }

    public void FitToContent()
    {
        if (!AutoFit || _fitting || Items.Count == 0)
        {
            return;
        }

        if (Dock is DockStyle.Top or DockStyle.Bottom or DockStyle.Fill)
        {
            return;
        }

        _fitting = true;
        try
        {
            int target = Math.Max(_minWidth, MeasureContentWidth());
            if (base.Width != target)
            {
                base.Width = target;
            }
        }
        finally
        {
            _fitting = false;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        base.OnMouseEnter(e);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        base.OnMouseLeave(e);
        Invalidate();
    }

    protected override void OnDataSourceChanged(EventArgs e)
    {
        base.OnDataSourceChanged(e);
        FitToContent();
    }

    // The displayed list belongs to a separate HWND, not ComboLBox. Expose that
    // actual list and its current expand state instead of the hidden system list.
    private sealed class SelectionAccessibility : ControlAccessibleObject
    {
        private readonly ThemedComboBox _control;
        internal SelectionAccessibility(ThemedComboBox c):base(c){_control=c;}
        public override AccessibleRole Role=>AccessibleRole.ComboBox;
        public override AccessibleStates State=>(base.State&~(AccessibleStates.Expanded|AccessibleStates.Collapsed))|
            (_control._dropped?AccessibleStates.Expanded:AccessibleStates.Collapsed);
        public override string? Value { get=>_control.GetItemText(_control.SelectedItem);set=>base.Value=value; }
        public override string? DefaultAction=>_control._dropped?L10n.T("收起", "Collapse"):L10n.T("展开", "Expand");
        public override void DoDefaultAction(){if(_control._dropped)_control.FinishSelection(-1);else _control.OpenSelection();}
        public override int GetChildCount()=>_control._dropped&&_control._popup!=null?1:0;
        public override AccessibleObject? GetChild(int index)=>index==0&&GetChildCount()!=0?_control._popup!.ListAccessibility:null;
    }
    protected override AccessibleObject CreateAccessibilityInstance()=>new SelectionAccessibility(this);
    private NightSelectionPopup? _popup;
    private void OpenSelection(){
        if(!Enabled||Disposing||IsDisposed||_dropped||Items.Count==0)return;
        _popup ??= new NightSelectionPopup(this);
        _dropped = true;
        try
        {
            base.OnDropDown(EventArgs.Empty);
            SyncPopupMetrics();
            _popup.Open();
            AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }
        catch { _dropped = false; _popup.Dismiss(); throw; }
        Invalidate(); Update();
    }
    internal void FinishSelection(int index){
        if(!_dropped)return;
        _dropped=false;_popup?.Dismiss();
        if (index >= 0 && index < Items.Count)
        {
            SelectedIndex = index;
            OnSelectionChangeCommitted(EventArgs.Empty);
        }
        AccessibilityNotifyClients(AccessibleEvents.StateChange,-1);base.OnDropDownClosed(EventArgs.Empty);Invalidate();
        if (index == Items.Count && DropDownAction is { } action && IsHandleCreated)
            BeginInvoke((Action)(() => { if (!IsDisposed && !Disposing) action(); }));
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys keys){
        if(_dropped && _popup!=null){if(_popup.Navigate(keys))return true;}
        else if(keys==Keys.F4||keys==(Keys.Alt|Keys.Down)||keys==Keys.Space){OpenSelection();return true;}
        return base.ProcessCmdKey(ref msg,keys);
    }
    protected override void WndProc(ref Message m){
        const int CB_SHOWDROPDOWN=0x14f,CB_GETDROPPEDSTATE=0x157;
        if(m.Msg==CB_GETDROPPEDSTATE){m.Result=_dropped?(nint)1:0;return;}
        if(m.Msg==CB_SHOWDROPDOWN){if(m.WParam!=0)OpenSelection();else FinishSelection(-1);m.Result=1;return;}
        if(m.Msg==0x201||m.Msg==0x203){Focus();if(_dropped)FinishSelection(-1);else OpenSelection();m.Result=0;return;}
        if(m.Msg==0x100||m.Msg==0x104){var key=(Keys)(int)m.WParam | (m.Msg==0x104?Keys.Alt:Keys.None);
            if(_dropped && _popup!=null && _popup.Navigate(key)){m.Result=0;return;}
            if(!_dropped&&(key==Keys.F4||key==(Keys.Alt|Keys.Down)||key==Keys.Space)){OpenSelection();m.Result=0;return;}}
        if(_dropped && m.Msg==0x102 && _popup!=null){char ch=(char)(int)m.WParam;if(!char.IsControl(ch))_popup.TypeAhead(ch);m.Result=0;return;}
        if (_dropped && m.Msg == 0x020A && _popup != null)
        {
            _popup.ScrollWheel((short)(m.WParam.ToInt64() >> 16));
            m.Result = 0;
            return;
        }
        base.WndProc(ref m);
    }
    protected override void OnVisibleChanged(EventArgs e){if(!Visible)FinishSelection(-1);base.OnVisibleChanged(e);}
    protected override void OnEnabledChanged(EventArgs e){if(!Enabled)FinishSelection(-1);base.OnEnabledChanged(e);}
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        NightFieldChrome.Option(e.Graphics,e.Bounds,DeviceDpi,(e.State & DrawItemState.Selected)!=0,
            e.Index==SelectedIndex,Enabled,GetItemText(Items[e.Index]) ?? string.Empty,Font);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        NightFieldChrome.Field(e.Graphics,this,Focused||_dropped,_hover,open:_dropped,keyboardFocus:Focused&&ShowFocusCues);
        string text = SelectedItem == null ? "" : GetItemText(SelectedItem) ?? "";
        NightFieldChrome.Label(e.Graphics, this, Caption.Length == 0 ? text : $"{Caption}  {text}", false);
    }
    private int _commandHeight;
    internal void SetCommandHeight(int height)
    {
        _commandHeight=height;
        if(!IsHandleCreated)return;
        // Owner-drawn Win32 combo has distinct list/selection metrics. Assigning
        // Height alone is ignored by its fixed-height selection window.
        int current=(int)Native.Win32.SendMessage(Handle,0x154,(IntPtr)(-1),IntPtr.Zero);
        int target=Math.Max(1,height-(Height-current));
        if(current!=target)Native.Win32.SendMessage(Handle,0x153,(IntPtr)(-1),(IntPtr)target);
    }
    private void SyncPopupMetrics()
    {
        int target = Math.Max(NightFieldChrome.D(this,30),TextRenderer.MeasureText("国Ag",Font).Height+NightFieldChrome.D(this,8));
        if (ItemHeight!=target) ItemHeight=target;
        if (_commandHeight>0) SetCommandHeight(_commandHeight);
        int widest=Items.Count==0?0:Items.Cast<object>().Max(x=>TextMetrics.Width(GetItemText(x)??string.Empty,Font,noPadding:false));
        if (DropDownAction != null)
            widest = Math.Max(widest, TextMetrics.Width(DropDownActionText, Font));
        int wanted=Math.Max(Width,widest+NightFieldChrome.D(this,52));
        if(IsHandleCreated)wanted=Math.Min(wanted,Screen.FromControl(this).WorkingArea.Width);
        if (wanted>0&&DropDownWidth!=wanted) DropDownWidth=wanted;
    }
    protected override void OnDpiChangedAfterParent(EventArgs e) {base.OnDpiChangedAfterParent(e);SyncPopupMetrics();FitToContent();Invalidate();}
    protected override void OnHandleDestroyed(EventArgs e){FinishSelection(-1);_popup?.Dispose();_popup=null;base.OnHandleDestroyed(e);}
    protected override void Dispose(bool disposing){if(disposing)_popup?.Dispose();base.Dispose(disposing);}

}

internal static class CheckMarkMetrics
{
    internal static int Px(int dpi, int n) => CapsuleMetrics.Px(dpi, n);
    internal static Rectangle Box(Rectangle area, int dpi, bool center)
    {
        int pad = Math.Min(Px(dpi, 3), Math.Max(0, (Math.Min(area.Width, area.Height) - 1) / 2));
        int side = Math.Min(Px(dpi, 16), Math.Min(area.Height, area.Width) - 2 * pad);
        if (side <= 0) return Rectangle.Empty;
        return new Rectangle(area.X + (center ? (area.Width - side) / 2 : pad),
            area.Y + (area.Height - side) / 2, side, side);
    }

    internal static void Draw(Graphics g, Rectangle bounds, CheckState state, Theme theme, bool enabled, bool hover)
    {
        if (bounds.Width < 3 || bounds.Height < 3) return;
        var saved = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = bounds.Width / 16f;
            bool active = state != CheckState.Unchecked;
            Color back = !enabled ? theme.SecondarySurface : active ? theme.PrimarySolid : hover ? theme.SurfaceHover : theme.Surface;
            Color edge = !enabled ? theme.Border : active ? theme.PrimarySolid : hover ? theme.Primary : theme.BorderStrong;
            var r = new Rectangle(bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
            int radius = Math.Max(2, (int)Math.Round(4 * unit));
            using var fill = new SolidBrush(back);
            using var outline = new Pen(edge, Math.Max(1f, 1.15f * unit));
            Theme.FillRoundedRectangle(g, fill, r, radius);
            Theme.DrawRoundedRectangle(g, outline, r, radius);
            if (active)
            {
                using var ink = new Pen(enabled ? Color.White : theme.TextMuted, Math.Max(1.6f, 1.75f * unit))
                    { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                PointF P(float x, float y) => new(bounds.X + x * unit, bounds.Y + y * unit);
                if (state == CheckState.Indeterminate) g.DrawLine(ink, P(4.1f, 7.6f), P(11.4f, 7.6f));
                else g.DrawLines(ink, new[] { P(3.6f, 7.9f), P(6.6f, 10.9f), P(12.1f, 4.9f) });
            }
        }
        finally { g.Restore(saved); }
    }
}

// Keep WinForms' editing, commit/parse, keyboard and accessibility behavior; customize only ink
// and its centered, slightly forgiving pointer target (also used by DataGridView input).
internal sealed class CenteredCheckCell : DataGridViewCheckBoxCell
{
    protected override Rectangle GetContentBounds(Graphics graphics, DataGridViewCellStyle cellStyle, int rowIndex)
    {
        if (DataGridView is null || rowIndex < 0 || ColumnIndex < 0) return Rectangle.Empty;
        var size = GetSize(rowIndex);
        int side = Math.Min(Math.Min(size.Width, size.Height), CheckMarkMetrics.Px(DataGridView.DeviceDpi, 26));
        return side <= 0 ? Rectangle.Empty : new Rectangle((size.Width - side) / 2, (size.Height - side) / 2, side, side);
    }
    protected override void Paint(Graphics graphics, Rectangle clipBounds, Rectangle cellBounds, int rowIndex,
        DataGridViewElementStates cellState, object? value, object? formattedValue, string? errorText,
        DataGridViewCellStyle cellStyle, DataGridViewAdvancedBorderStyle advancedBorderStyle, DataGridViewPaintParts paintParts)
    {
        base.Paint(graphics, clipBounds, cellBounds, rowIndex, cellState, value, formattedValue, errorText, cellStyle,
            advancedBorderStyle, paintParts & ~DataGridViewPaintParts.ContentForeground);
        if ((paintParts & DataGridViewPaintParts.ContentForeground) == 0 || DataGridView is not { } grid) return;
        CheckState state = formattedValue is CheckState tri ? tri :
            formattedValue is true ? CheckState.Checked : CheckState.Unchecked;
        CheckMarkMetrics.Draw(graphics, CheckMarkMetrics.Box(cellBounds, grid.DeviceDpi, center: true),
            state, Theme.Current, grid.Enabled && (cellState & DataGridViewElementStates.ReadOnly) == 0, false);
    }
}

public sealed class ThemedCheckBox : CheckBox
{
    private bool _hover;
    private bool _fitting;
    private int _minWidth = 24;

    public bool AutoFit { get; set; } = true;

    public ThemedCheckBox()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        AutoSize = false;
        Height = 26;
        Font = Theme.Current.FontBody;
    }

    public new int Width
    {
        get => base.Width;
        set
        {
            if (value > 0)
            {
                _minWidth = Math.Max(_minWidth, value);
            }

            base.Width = value;
            FitToContent();
        }
    }

    public new Size Size
    {
        get => base.Size;
        set
        {
            if (value.Width > 0)
            {
                _minWidth = Math.Max(_minWidth, value.Width);
            }

            base.Size = value;
            FitToContent();
        }
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitToContent();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitToContent();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _minWidth = Math.Max(_minWidth, base.Width);
        FitToContent();
    }

    public int MeasureContentWidth(Graphics g) => MeasureContentWidth();

    private int Px(int n) => CheckMarkMetrics.Px(DeviceDpi, n);
    public int MeasureContentWidth() => Px(3) + Px(16) + Px(8) + TextMetrics.Width(Text, Font, noPadding: true) + Px(5);
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); FitToContent(); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    public void FitToContent()
    {
        if (!AutoFit || _fitting || Text.Length == 0)
        {
            return;
        }

        _fitting = true;
        try
        {
            int target = Math.Max(_minWidth, MeasureContentWidth());
            if (base.Width != target)
            {
                base.Width = target;
            }
        }
        finally
        {
            _fitting = false;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        base.OnMouseEnter(e);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        base.OnMouseLeave(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        var box = CheckMarkMetrics.Box(ClientRectangle, DeviceDpi, center: false);
        CheckMarkMetrics.Draw(g, box, CheckState, theme, Enabled, _hover);
        int left = box.Right + Px(8);
        var textRect = new Rectangle(left, 0, Math.Max(0, Width - left - Px(5)), Height);
        if (textRect.Width > 0)
            TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? theme.TextPrimary : theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | CapsuleMetrics.Flags);
        if (Focused && ShowFocusCues && Width > 5 && Height > 5)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -1, -1), theme.TextSecondary, BackColor);
    }
}

/// <summary>Themed ListBox: no native border, painted rounded outline, row height follows the font.</summary>
public sealed class ThemedListBox : LiveListBox
{
    internal Func<int, DialogStyle.ListRow?>? DialogRow { get; set; }
    internal bool SettingsRows { get; private set; }
    internal void UseSettingsRows()
    {
        SettingsRows = true;
        DrawMode = DrawMode.OwnerDrawFixed;
        ApplyTheme();
    }
    private bool _hover;

    public ThemedListBox()
    {
        BorderStyle = BorderStyle.None;
        DrawMode = DrawMode.Normal;
        IntegralHeight = false;
        Font = Theme.Current.FontBody;
        BackColor = Theme.Current.Surface;
        ForeColor = Theme.Current.TextPrimary;
        ItemHeight = Ui.MeasureHeight(Theme.Current.FontBody) + 8;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = false; Invalidate(); };
    }

    public void ApplyTheme()
    {
        Font = Theme.Current.FontBody;
        ItemHeight = Ui.MeasureHeight(Font) + LogicalToDeviceUnits(SettingsRows ? 12 : 8);
        BackColor = SystemInformation.HighContrast && SettingsRows ? SystemColors.Window : Theme.Current.Surface;
        ForeColor = SystemInformation.HighContrast && SettingsRows ? SystemColors.WindowText : Theme.Current.TextPrimary;
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (SettingsRows) ApplyTheme();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count)
        {
            return;
        }

        if (DialogRow?.Invoke(e.Index) is { } describedRow)
        {
            DialogStyle.DrawRow(this, e, describedRow);
            return;
        }

        var theme = Theme.Current;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        if (SettingsRows)
        {
            bool contrast = SystemInformation.HighContrast;
            using (var surface = new SolidBrush(BackColor)) e.Graphics.FillRectangle(surface, e.Bounds);
            var row = Rectangle.Inflate(e.Bounds, -LogicalToDeviceUnits(2), -LogicalToDeviceUnits(2));
            if (row.Width <= 1 || row.Height <= 1) return;
            if (selected)
            {
                using var fill = new SolidBrush(contrast ? SystemColors.Highlight : theme.PrimarySubtle);
                var state = e.Graphics.Save();
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Theme.FillRoundedRectangle(e.Graphics, fill, row, LogicalToDeviceUnits(6));
                e.Graphics.Restore(state);
            }
            var content = Rectangle.Inflate(row, -LogicalToDeviceUnits(9), 0);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, content,
                selected ? (contrast ? SystemColors.HighlightText : theme.Primary) : ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues && (e.State & DrawItemState.Focus) != 0)
            {
                using var stroke = new Pen(contrast ? SystemColors.WindowText : theme.BorderFocus);
                Theme.DrawRoundedRectangle(e.Graphics, stroke,
                    new Rectangle(row.X, row.Y, row.Width-1, row.Height-1), LogicalToDeviceUnits(6));
            }
            return;
        }
        using (var brush = new SolidBrush(selected ? theme.PrimarySubtle : theme.Surface))
        {
            e.Graphics.FillRectangle(brush, e.Bounds);
        }

        var bounds = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 16), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, Items[e.Index]?.ToString() ?? string.Empty, Font, bounds,
            selected ? theme.Primary : theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var theme = Theme.Current;
        using var pen = new Pen(_hover ? theme.BorderStrong : theme.Border, 1f);
        Theme.DrawRoundedRectangle(e.Graphics, pen,
            new Rectangle(0, 0, Width - 1, Height - 1), Theme.RadiusControl);
    }
}

/// <summary>Fully painted check list. CheckedListBox draws its box at a fixed offset, so a 32px row clipped it,
/// and it cannot follow the theme.</summary>
public sealed class ColumnToggleList : Control
{
    private readonly List<(string Text, bool Checked, object? Tag)> _items = new();
    private int _hover = -1;
    private int _current;
    private int _rowHeight;
    private int _columns = 1;

    /// <summary>Column count; wide layouts switch to a grid.</summary>
    public int Columns
    {
        get => _columns;
        set
        {
            int next = Math.Clamp(value, 1, 4);
            if (next == _columns)
            {
                return;
            }

            _columns = next;
            SyncHeight();
            Invalidate();
        }
    }

    public ColumnToggleList()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
        BackColor = Theme.Current.Surface;
        Cursor = Cursors.Hand;
        _rowHeight = Ui.MeasureHeight(Theme.Current.FontBody) + 10;
    }

    public IReadOnlyList<(string Text, bool Checked, object? Tag)> Items => _items;

    public event EventHandler<int>? ItemCheckedChanged;

    /// <summary>Re-measure the row height after a theme change; font sizes may differ.</summary>
    public void ApplyTheme()
    {
        _rowHeight = Ui.MeasureHeight(Theme.Current.FontBody) + 10;
        BackColor = Theme.Current.Surface;
        SyncHeight();
        Invalidate();
    }

    public void Add(string text, bool isChecked, object? tag = null)
    {
        _items.Add((text, isChecked, tag));
        SyncHeight();
        Invalidate();
    }

    public void Clear()
    {
        _items.Clear();
        _current = 0;
        _hover = -1;
        SyncHeight();
        Invalidate();
    }

    /// <summary>Height must be computed: VStack reads Height for non-AutoSize children.</summary>
    private void SyncHeight()
    {
        Height = Math.Max(_rowHeight, RowCount * _rowHeight) + 2;
    }

    private int RowCount => _items.Count <= 0
        ? 0
        : (_items.Count + _columns - 1) / _columns;

    private int IndexAt(Point location)
    {
        if (_items.Count == 0)
        {
            return -1;
        }

        int row = location.Y / Math.Max(1, _rowHeight);
        int column = _columns <= 1 ? 0 : Math.Clamp(location.X / Math.Max(1, ColumnWidth), 0, _columns - 1);

        int index = row * _columns + column;
        return index >= 0 && index < _items.Count ? index : -1;
    }

    private int ColumnWidth => _columns <= 1
        ? Math.Max(1, Width)
        : Math.Max(120, (Width - 8) / _columns);

    /// <summary>Usable text width per cell: measure from the cell right edge to the text start, not row.Width minus an absolute x.</summary>
    private int CellWidth => _columns <= 1 ? Math.Max(1, Width) : Math.Max(40, ColumnWidth - 8);

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Space or Keys.Enter
            ? true
            : base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_items.Count == 0)
        {
            return;
        }

        switch (e.KeyCode)
        {
            case Keys.Up:
                _current = Math.Max(0, _current - _columns);
                e.Handled = true;
                Invalidate();
                break;
            case Keys.Down:
                _current = Math.Min(_items.Count - 1, _current + _columns);
                e.Handled = true;
                Invalidate();
                break;
            case Keys.Left:
                if (_columns > 1 && _current % _columns > 0)
                {
                    _current--;
                    e.Handled = true;
                    Invalidate();
                }

                break;
            case Keys.Right:
                if (_columns > 1 && _current + 1 < _items.Count && _current % _columns < _columns - 1)
                {
                    _current++;
                    e.Handled = true;
                    Invalidate();
                }

                break;
            case Keys.Space:
            case Keys.Enter:
                Toggle(_current);
                e.Handled = true;
                break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = IndexAt(e.Location);
        if (index != _hover)
        {
            _hover = index;
            Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1)
        {
            _hover = -1;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int index = IndexAt(e.Location);
        if (index >= 0)
        {
            _current = index;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        int index = IndexAt(e.Location);
        if (index >= 0)
        {
            Toggle(index);
        }
    }

    private void Toggle(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        var item = _items[index];
        _items[index] = (item.Text, !item.Checked, item.Tag);
        Invalidate();
        ItemCheckedChanged?.Invoke(this, index);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        g.Clear(Parent?.BackColor ?? theme.Surface);

        int columnWidth = ColumnWidth;
        int cellWidth = CellWidth;
        for (int i = 0; i < _items.Count; i++)
        {
            int top = (i / _columns) * _rowHeight;
            int left = (i % _columns) * columnWidth;
            bool hover = i == _hover;
            bool current = i == _current && Focused;
            bool isChecked = _items[i].Checked;

            if (hover || current)
            {
                using var brush = new SolidBrush(current ? theme.PrimarySubtle : theme.SurfaceHover);
                Theme.FillRoundedRectangle(g, brush,
                    new Rectangle(left + 2, top + 1, Math.Max(4, cellWidth - 6), _rowHeight - 2), 8);
            }

            int boxSize = 18;
            int boxTop = top + (_rowHeight - boxSize) / 2;
            var box = new Rectangle(left + 8, boxTop, boxSize, boxSize);

            if (isChecked)
            {
                using var brush = new SolidBrush(theme.Primary);
                Theme.FillRoundedRectangle(g, brush, box, 5);
            }
            else
            {
                using var brush = new SolidBrush(theme.Surface);
                Theme.FillRoundedRectangle(g, brush, box, 5);

                using var pen = new Pen(theme.BorderStrong, 1.4f);
                Theme.DrawRoundedRectangle(g, pen, box, 5);
            }

            if (isChecked)
            {
                using var pen = new Pen(Color.White, 2f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round,
                };
                g.DrawLine(pen, box.X + 4.5f, box.Y + 9.5f, box.X + 7.5f, box.Y + 12.5f);
                g.DrawLine(pen, box.X + 7.5f, box.Y + 12.5f, box.X + 13.5f, box.Y + 5.5f);
            }

            int textLeft = box.Right + 12;
            int textRight = left + cellWidth - 6;
            var textRect = new Rectangle(textLeft, top, Math.Max(10, textRight - textLeft), _rowHeight);
            TextRenderer.DrawText(g, _items[i].Text, theme.FontBody, textRect,
                isChecked ? theme.TextPrimary : theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _items.Clear();
        }

        base.Dispose(disposing);
    }
}


/// <summary>Themed text box: a Panel with a borderless TextBox inside; 8px radius, hairline border, 32px row height.</summary>
public sealed class ThemedTextBox : Panel
{
    private readonly TextBox _inner = new();
    private readonly Label _placeholderLabel = new();
    private bool _focused;
    private string _placeholder = string.Empty;
    private double _focusAmount;
    private readonly Animator _focusAnim = new();

    public ThemedTextBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Theme.ControlHeight;
        BackColor = Theme.Current.Surface;
        TabStop = true;

        _inner.BorderStyle = BorderStyle.None;
        // A TextBox rejects a transparent background, so the inner fill matches the card color.
        _inner.BackColor = Theme.Current.Surface;
        _inner.Font = Theme.Current.FontBody;
        _inner.ForeColor = Theme.Current.TextPrimary;
        _inner.KeyDown += (s, e) => KeyDown?.Invoke(s, e);
        _inner.Leave += (s, e) =>
        {
            _focused = false; UpdatePlaceholder();
            _focusAnim.Play(_focusAmount, 0, 120, v => { _focusAmount = v; Invalidate(); });
            Leave?.Invoke(s, e);
            Invalidate();
        };
        _inner.GotFocus += (_, _) =>
        {
            _focused = true;
            _placeholderLabel.Visible = false;
            _focusAnim.Play(_focusAmount, 1, 120, v => { _focusAmount = v; Invalidate(); });
        };
        _inner.TextChanged += (s, e) =>
        {
            UpdatePlaceholder();
            Invalidate();
            TextChanged?.Invoke(s, e);
        };

        // Placeholder must be a Label above the TextBox; the TextBox paints over anything the parent draws.
        _placeholderLabel.TabStop = false;
        _placeholderLabel.AutoSize = false;
        _placeholderLabel.BackColor = Color.Transparent;
        _placeholderLabel.ForeColor = Theme.Current.TextMuted;
        // Placeholder uses the input font with only a muted color; a smaller caption font read as a size mismatch.
        _placeholderLabel.Font = _inner.Font;
        _placeholderLabel.TextAlign = ContentAlignment.MiddleLeft;
        _placeholderLabel.Cursor = Cursors.IBeam;
        _placeholderLabel.Click += (_, _) => _inner.Focus();
        _placeholderLabel.Visible = false;

        Controls.Add(_inner);
        Controls.Add(_placeholderLabel);
        LayoutInner();
    }

    public string Text
    {
        get => _inner.Text;
        set => _inner.Text = value;
    }

    public string PlaceholderText
    {
        get => _placeholder;
        set
        {
            _placeholder = value ?? string.Empty;
            UpdatePlaceholder();
            Invalidate();
        }
    }

    public new Font Font
    {
        get => _inner.Font;
        set
        {
            _inner.Font = value ?? SystemFonts.DefaultFont;
            _placeholderLabel.Font = _inner.Font;   // placeholder matches the input font size
            LayoutInner();
            Invalidate();
        }
    }

    public event EventHandler? TextChanged;
    public new event KeyEventHandler? KeyDown;
    public new event EventHandler? Leave;

    public int MaxLength
    {
        get => _inner.MaxLength;
        set => _inner.MaxLength = value;
    }

    public void Clear() => _inner.Clear();

    public void SelectAll() => _inner.SelectAll();

    public bool ReadOnly { get=>_inner.ReadOnly; set{_inner.ReadOnly=value;ApplyTheme();} }
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);if(_inner!=null)_inner.AccessibleName=AccessibleName??PlaceholderText;}
    protected override void OnEnabledChanged(EventArgs e){base.OnEnabledChanged(e);if(_inner!=null && _placeholderLabel!=null)ApplyTheme();}
    protected override void OnDpiChangedAfterParent(EventArgs e){base.OnDpiChangedAfterParent(e);LayoutInner();Invalidate();}
    public void FocusInput() => _inner.Focus();

    public void ApplyTheme()
    {
        var t=Theme.Current; BackColor=_inner.BackColor=_placeholderLabel.BackColor=NightFieldChrome.EditorFill(this,t,_inner.ReadOnly);
        _inner.ForeColor=NightFieldChrome.EditorInk(this,t); _placeholderLabel.Font=_inner.Font;
        LayoutInner();
        UpdatePlaceholder();
        Invalidate();
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        LayoutInner();
    }

    private void LayoutInner()
    {
        int pad=NightFieldChrome.D(this,12);
        int height = Math.Max(16, Math.Min(Height - 8, _inner.PreferredHeight + 2));
        _inner.SetBounds(pad, (Height - height) / 2, Math.Max(20, Width - pad * 2), height);
        _placeholderLabel.Bounds=_inner.Bounds;
        UpdatePlaceholder();
    }

    private void UpdatePlaceholder()
    {
        _placeholderLabel.Text = _placeholder;
        _placeholderLabel.ForeColor = Theme.Current.TextMuted;
        _placeholderLabel.Font = _inner.Font;
        _placeholderLabel.Visible = _placeholder.Length > 0 && _inner.Text.Length == 0 && !_inner.Focused;
        _placeholderLabel.BringToFront();
    }

    protected override void OnPaint(PaintEventArgs e) => NightFieldChrome.Editor(e.Graphics,this,Theme.Current,_focusAmount,_inner.ReadOnly);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _focusAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Themed numeric box replacing NumericUpDown, whose Win32 spin buttons cannot follow the theme.
/// Steps are painted capsules holding at 400 ms, then repeating at 60 ms.</summary>
public sealed class ThemedNumericBox : Panel
{
    private const int WheelMessage = 0x020A;
    private int StepperWidth => NightFieldChrome.D(this,22);
    private int InnerPad => NightFieldChrome.D(this,12);

    private readonly NumberEdit _inner = new();
    private readonly Animator _focusAnim = new();
    private readonly System.Windows.Forms.Timer _repeat = new() { Interval = 400 };

    private decimal _value;
    private decimal _minimum;
    private decimal _maximum = 100m;
    private decimal _increment = 1m;
    private double _focusAmount;
    private bool _updatingText;
    private bool _suppressCommit;
    private int _hoverPart;
    private int _pressedPart;
    private bool _thousandsSeparator = true;

    /// <summary>1 = upper (increment), 2 = lower (decrement).</summary>
    private const int Up = 1;
    private const int Down = 2;

    public ThemedNumericBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Theme.ControlHeight;
        BackColor = Theme.Current.Surface;
        TabStop = true;
        AccessibleRole = System.Windows.Forms.AccessibleRole.SpinButton;

        _inner.BorderStyle = BorderStyle.None;
        _inner.BackColor = Theme.Current.Surface;
        _inner.ForeColor = Theme.Current.TextPrimary;
        _inner.Font = Theme.Current.FontBody;
        _inner.TextAlign = HorizontalAlignment.Right;
        // The cap only needs to fit the widest maximum; out-of-range input is clamped on blur.
        _inner.MaxLength = 16;

        _inner.GotFocus += (_, _) =>
        {
            _focusAmount = 1;
            Invalidate();
        };
        _inner.Leave += (_, _) =>
        {
            _focusAnim.Play(_focusAmount, 0, 120, v => { _focusAmount = v; Invalidate(); });
            Commit();
            Leave?.Invoke(this, EventArgs.Empty);
        };
        _inner.TextChanged += (_, _) =>
        {
            if (_updatingText)
            {
                return;
            }

            Invalidate();
        };
        _inner.KeyPress += (_, e) =>
        {
            char c = e.KeyChar;
            if (char.IsControl(c))
            {
                return;
            }

            bool separator = _thousandsSeparator && (c == ',' || c == ' ' || c == '，');
            if (!char.IsDigit(c) && !separator && c != '-' && c != '.')
            {
                e.Handled = true;
            }
        };
        _inner.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Up)
            {
                Step(+1);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                Step(-1);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                Commit();
                _inner.SelectAll();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }

            KeyDown?.Invoke(this, e);
        };

        _repeat.Tick += (_, _) =>
        {
            if (_pressedPart == 0)
            {
                _repeat.Stop();
                return;
            }

            // Hold 400 ms, then repeat every 60 ms, matching the system spin buttons.
            _repeat.Interval = 60;
            Step(_pressedPart == Up ? +1 : -1);
        };

        Controls.Add(_inner);
        LayoutInner();
        ShowValue();
    }

    public event EventHandler? ValueChanged;

    public new event KeyEventHandler? KeyDown;

    public new event EventHandler? Leave;

    public event EventHandler? ValueEdited
    {
        add => ValueChanged += value;
        remove => ValueChanged -= value;
    }

    public decimal Value
    {
        get => _value;
        set
        {
            decimal next = Clamp(value);
            if (next == _value)
            {
                ShowValue();
                return;
            }

            _value = next;
            ShowValue();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public decimal Minimum
    {
        get => _minimum;
        set
        {
            _minimum = value;
            if (_maximum < _minimum)
            {
                _maximum = _minimum;
            }

            Value = _value;
        }
    }

    public decimal Maximum
    {
        get => _maximum;
        set
        {
            _maximum = value;
            if (_minimum > _maximum)
            {
                _minimum = _maximum;
            }

            Value = _value;
        }
    }

    public decimal Increment
    {
        get => _increment;
        set => _increment = value <= 0m ? 1m : value;
    }

    public bool ThousandsSeparator
    {
        get => _thousandsSeparator;
        set
        {
            _thousandsSeparator = value;
            ShowValue();
        }
    }

    public int DecimalPlaces { get; set; }

    public HorizontalAlignment TextAlign
    {
        get => _inner.TextAlign;
        set => _inner.TextAlign = value;
    }

    public new Font Font
    {
        get => _inner.Font;
        set
        {
            _inner.Font = value ?? SystemFonts.DefaultFont;
            LayoutInner();
            Invalidate();
        }
    }

    public string DisplayText => _inner.Text;

    /// <summary>Width reserved for padding and the step arrows; add it when sizing from measured text.</summary>
    public int TextChromeWidth => InnerPad * 2 + StepperWidth + 8;

    public void FocusInput() => _inner.Focus();

    public void SelectAllText() => _inner.SelectAll();

    public void ApplyTheme()
    {
        var theme = Theme.Current;
        BackColor = theme.Surface;
        _inner.BackColor = NightFieldChrome.EditorFill(this,theme);
        _inner.ForeColor = Enabled ? theme.TextPrimary : theme.TextMuted;
        LayoutInner();
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        // Disabled = read-only + muted text; disabling the inner TextBox would paint it system gray.
        _inner.ReadOnly = !Enabled; _inner.BackColor=NightFieldChrome.EditorFill(this,Theme.Current);
        _inner.ForeColor = Enabled ? Theme.Current.TextPrimary : Theme.Current.TextMuted;
        Cursor = Enabled ? Cursors.Default : Cursors.Default;
        Invalidate();
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        LayoutInner();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var box=NightFieldChrome.Editor(g,this,theme,_focusAmount);
        DrawStepper(g, theme, box);
    }

    private void DrawStepper(Graphics g, Theme theme, Rectangle box)
    {
        if (!Enabled)
        {
            return;
        }

        var column = new Rectangle(box.Right - StepperWidth, box.Y + 1, StepperWidth - 1, box.Height - 2);
        if (column.Width < 8 || column.Height < 12)
        {
            return;
        }

        using (var hairline = new Pen(theme.Border, 1f))
        {
            g.DrawLine(hairline, column.Left, column.Top + 2, column.Left, column.Bottom - 3);
        }

        int half = column.Height / 2;
        var upRect = new Rectangle(column.Left + 1, column.Top, column.Width - 1, half);
        var downRect = new Rectangle(column.Left + 1, column.Top + half, column.Width - 1, column.Height - half);

        PaintChevronCell(g, theme, upRect, hovered: _hoverPart == Up, pressed: _pressedPart == Up, up: true);
        PaintChevronCell(g, theme, downRect, hovered: _hoverPart == Down, pressed: _pressedPart == Down, up: false);
    }

    private void PaintChevronCell(Graphics g, Theme theme, Rectangle rect, bool hovered, bool pressed, bool up)
    {
        if (hovered || pressed)
        {
            using var back = new SolidBrush(pressed ? theme.PrimarySubtleStrong : theme.PrimarySubtle);
            Theme.FillRoundedRectangle(g, back, Rectangle.Inflate(rect, -1, -1),
                Math.Max(3, Theme.RadiusControl - 3));
        }

        Color color = pressed ? theme.PrimaryHover : hovered ? theme.Primary : theme.TextSecondary;
        using var pen = new Pen(color, 1.6f)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round,
            LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
        };

        int w = Math.Max(6, Math.Min(10, rect.Width - 6));
        int h = Math.Max(3, Math.Min(5, rect.Height / 4));
        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        int oy = up ? h / 2 : -h / 2;
        if (up)
        {
            g.DrawLines(pen, new[]
            {
                new Point(cx - w / 2, cy + oy),
                new Point(cx, cy - h + oy + 1),
                new Point(cx + w / 2, cy + oy),
            });
        }
        else
        {
            g.DrawLines(pen, new[]
            {
                new Point(cx - w / 2, cy + oy),
                new Point(cx, cy + h + oy - 1),
                new Point(cx + w / 2, cy + oy),
            });
        }
    }

    private Rectangle UpRect()
    {
        var box = new Rectangle(1, 1, Math.Max(2, Width - 2), Math.Max(2, Height - 2));
        var column = new Rectangle(box.Right - StepperWidth, box.Y + 1, StepperWidth - 1, box.Height - 2);
        return new Rectangle(column.Left + 1, column.Top, column.Width - 1, column.Height / 2);
    }

    private Rectangle DownRect()
    {
        var box = new Rectangle(1, 1, Math.Max(2, Width - 2), Math.Max(2, Height - 2));
        var column = new Rectangle(box.Right - StepperWidth, box.Y + 1, StepperWidth - 1, box.Height - 2);
        int half = column.Height / 2;
        return new Rectangle(column.Left + 1, column.Top + half, column.Width - 1, column.Height - half);
    }

    private static int PartAt(ThemedNumericBox box, Point location)
    {
        if (!box.Enabled)
        {
            return 0;
        }

        if (box.UpRect().Contains(location))
        {
            return Up;
        }

        return box.DownRect().Contains(location) ? Down : 0;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int part = PartAt(this, e.Location);
        if (part != _hoverPart)
        {
            _hoverPart = part;
            Cursor = part != 0 && Enabled ? Cursors.UpArrow : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverPart != 0)
        {
            _hoverPart = 0;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            _inner.Focus();
            return;
        }

        int part = PartAt(this, e.Location);
        if (part == 0)
        {
            // Click in the text area: hand the caret to the inner TextBox.
            _inner.Focus();
            return;
        }

        _pressedPart = part;
        Step(part == Up ? +1 : -1);
        _repeat.Interval = 400;
        _repeat.Stop();
        _repeat.Start();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pressedPart != 0)
        {
            _pressedPart = 0;
            _repeat.Stop();
            Commit();
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // Wheel over the control steps it, wider than NumericUpDown, which needs the wheel over the edit box.
        Step(e.Delta > 0 ? +1 : -1);
    }

    private sealed class NumberEdit : TextBox
    {
        protected override void WndProc(ref Message m)
        {
            // The inner TextBox swallows wheel messages, the same trap as NumericUpDown; forward to the outer stepper.
            if (m.Msg == WheelMessage && Parent is ThemedNumericBox owner && owner.Enabled)
            {
                owner.Step(((short)((long)m.WParam.ToInt64() >> 16)) > 0 ? +1 : -1);
                return;
            }

            base.WndProc(ref m);
        }
    }

    private void LayoutInner()
    {
        int height = Math.Max(16, Math.Min(Height - 8, _inner.PreferredHeight + 2));
        int textWidth = Math.Max(20, Width - InnerPad * 2 - StepperWidth);
        _inner.SetBounds(InnerPad + 1, (Height - height) / 2, textWidth, height);
    }

    private decimal Clamp(decimal candidate) =>
        Math.Clamp(candidate, _minimum, _maximum);

    private void Step(int direction)
    {
        if (!Enabled)
        {
            return;
        }

        decimal next = Clamp(_value + direction * _increment);
        if (next == _value)
        {
            return;
        }

        _value = next;
        ShowValue();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowValue()
    {
        _updatingText = true;
        _inner.Text = Format(_value);
        _updatingText = false;
        Invalidate();
    }

    private string Format(decimal amount) =>
        _thousandsSeparator
            ? amount.ToString("N" + Math.Max(0, DecimalPlaces), System.Globalization.CultureInfo.CurrentCulture)
            : amount.ToString("F" + Math.Max(0, DecimalPlaces), System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Clamps typed input on blur; unparsable text reverts to the last valid value.</summary>
    private void Commit()
    {
        if (_suppressCommit || _updatingText)
        {
            return;
        }

        string text = _inner.Text.Replace(" ", string.Empty).Replace(",", string.Empty).Replace("，", string.Empty);
        if (decimal.TryParse(text, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.CurrentCulture, out decimal parsed))
        {
            Value = Clamp(parsed);
            return;
        }

        // Empty or half-typed input must not become 0 and silently change "limit 3000" to "0".
        ShowValue();
    }

    /// <summary>Suppresses the blur commit while the caller writes Value programmatically.</summary>
    public IDisposable SuppressCommit()
    {
        _suppressCommit = true;
        return new SuppressScope(this);
    }

    private sealed class SuppressScope : IDisposable
    {
        private readonly ThemedNumericBox _owner;

        public SuppressScope(ThemedNumericBox owner) => _owner = owner;

        public void Dispose() => _owner._suppressCommit = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _repeat.Dispose();
            _focusAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Quick filter chips; the selection fades in over 120 ms.</summary>
public sealed class FilterChipBar : Panel
{
    private readonly AppShell _shell;
    private readonly Action<string> _onChipSelected;
    private string _activeChip = L10n.T("全部", "All");
    private int _hoverIndex = -1;
    private int _selectedIndex;
    private bool _inLayout;
    private double _selectFlash;

    private readonly List<(string Title, string Query)> _chips = new()
    {
        (L10n.T("全部", "All"), ""),
        (L10n.T("文档", "Documents"), "ext:doc,docx,pdf,txt,xlsx,pptx,md"),
        (L10n.T("图片", "Images"), "ext:png,jpg,jpeg,gif,webp,svg,bmp"),
        (L10n.T("视频", "Videos"), "ext:mp4,mkv,avi,mov,wmv,flv"),
        (L10n.T("音频", "Audio"), "ext:mp3,wav,flac,aac,ogg"),
        (L10n.T("压缩包", "Archives"), "ext:zip,rar,7z,tar,gz"),
        (L10n.T("代码", "Code"), "ext:cs,java,py,go,rs,cpp,c,h,ts,js,html,json"),
        (L10n.T("程序", "Apps"), "ext:exe,msi,bat,cmd,ps1"),
        (L10n.T("文件夹", "Folders"), "type:folder"),
        (L10n.T("今天", "Today"), "date:today"),
        (L10n.T("大于 100MB", "Over 100 MB"), "size:>100MB"),
    };

    private readonly List<Rectangle> _chipBounds = new();
    internal int LastChipRowCenter => _chipBounds.Count>0 ? _chipBounds[^1].Top+_chipBounds[^1].Height/2 : Height/2;
    private readonly Animator _flashAnim = new();

    public FilterChipBar(AppShell shell, Action<string> onChipSelected)
    {
        _shell = shell;
        _onChipSelected = onChipSelected;
        Height = 42;
        Dock = DockStyle.Top;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        MouseMove += OnChipsMouseMove;
        MouseLeave += (_, _) =>
        {
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                Invalidate();
            }
        };
        MouseClick += OnChipsMouseClick;
    }

    private void OnChipsMouseMove(object? sender, MouseEventArgs e)
    {
        int newHover = -1;
        for (int i = 0; i < _chipBounds.Count; i++)
        {
            if (_chipBounds[i].Contains(e.Location))
            {
                newHover = i;
                break;
            }
        }

        if (newHover != _hoverIndex)
        {
            _hoverIndex = newHover;
            Cursor = newHover >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    private void OnChipsMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;

        for (int i = 0; i < _chipBounds.Count; i++)
        {
            if (_chipBounds[i].Contains(e.Location))
            {
                _activeChip = _chips[i].Title;
                _selectedIndex = i;
                _flashAnim.Play(0, 1, 220, v =>
                {
                    _selectFlash = 1 - v;
                    Invalidate();
                });
                _onChipSelected(_chips[i].Query);
                Invalidate();
                return;
            }
        }
    }

    public void Reset()
    {
        _activeChip = L10n.T("全部", "All");
        _selectedIndex = 0;
        Invalidate();
    }

    public void ApplyTheme()
    {
        RelayoutChips(resizePanel: true);
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        RelayoutChips(resizePanel: true);
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RelayoutChips(resizePanel: true);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        RelayoutChips(resizePanel: true);
    }

    private void RelayoutChips(bool resizePanel)
    {
        if (Width <= 0 || _inLayout || _shell is null) return;
        _inLayout = true;
        try
        {
            var theme = _shell.Theme;
            using var dc = IsHandleCreated ? CreateGraphics() : null;
            int Px(int n) => CapsuleMetrics.Px(DeviceDpi, n);
            int side = Math.Min(Px(10), Math.Max(0, (Width - 1) / 2));
            int avail = Math.Max(1, Width - 2 * side);
            int top = Px(6), gap = Px(5);
            int h = CapsuleMetrics.Height(dc, theme, DeviceDpi);
            _chipBounds.Clear();
            int x = side, y = top;
            foreach (var chip in _chips)
            {
                int w = Math.Min(avail, CapsuleMetrics.LabelWidth(dc, theme, chip.Title) + 2 * Px(11));
                if (x != side && x + w > Width - side)
                {
                    x = side;
                    y += h + gap;
                }
                _chipBounds.Add(new Rectangle(x, y, w, h));
                x += w + gap;
            }
            int needed = y + h + top;
            if (resizePanel && Dock != DockStyle.None && Height != needed) Height = needed;
        }
        finally { _inLayout = false; }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _shell.Theme;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        if (_chipBounds.Count != _chips.Count) RelayoutChips(resizePanel: false);

        for (int i = 0; i < _chipBounds.Count && i < _chips.Count; i++)
        {
            var item = _chips[i];
            var rect = _chipBounds[i];
            bool selected = item.Title == _activeChip;
            bool hover = i == _hoverIndex;

            if (selected)
            {
                using (var brush = new SolidBrush(theme.PrimarySubtle))
                {
                    Theme.FillRoundedRectangle(g, brush, rect, rect.Height / 2);
                }

                using (var pen = new Pen(Theme.Alpha(theme.Primary, 70 + (int)(70 * _selectFlash)), 1.2f))
                {
                    Theme.DrawRoundedRectangle(g, pen, rect, rect.Height / 2);
                }
            }
            else if (hover)
            {
                using var brush = new SolidBrush(theme.SurfaceHover);
                Theme.FillRoundedRectangle(g, brush, rect, rect.Height / 2);
            }

            Color textColor = selected
                ? theme.Primary
                : (hover ? theme.TextPrimary : theme.TextSecondary);
            TextRenderer.DrawText(g, item.Title,
                selected ? theme.FontBodyMedium : theme.FontCaption,
                Rectangle.Inflate(rect, -Math.Min(rect.Width / 3, CapsuleMetrics.Px(DeviceDpi, 5)), 0), textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flashAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Right-hand inspector, fully painted (no child controls), so text never clips at 200-640px.</summary>
public sealed class DetailPreviewPanel : Panel
{
    private readonly AppShell _shell;
    private Core.Search.SearchHit? _currentHit;

    /// <summary>True for asof: snapshots; field labels warn that values are historical or approximate.</summary>
    private bool _historicalSnapshot;

    private IReadOnlyList<TagInfo> _tags = Array.Empty<TagInfo>();
    private readonly List<Rectangle> _tagRects = new();

    public event Action<string>? TagChipClicked;

    /// <summary>Fields ellipsized this paint (rect, label, full value); rebuilt each OnPaint since the set depends on width.</summary>
    private readonly List<(Rectangle Bounds, string Label, string Value)> _clipped = new();

    private readonly HoverPopup _clipTip = new();

    internal void SetTags(IReadOnlyList<TagInfo>? tags)
    {
        _tags = tags ?? Array.Empty<TagInfo>();
        _tagRects.Clear();
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        for (int i = 0; i < _tagRects.Count && i < _tags.Count; i++)
        {
            if (_tagRects[i].Contains(e.Location))
            {
                TagChipClicked?.Invoke(_tags[i].Name);
                return;
            }
        }
    }

    public DetailPreviewPanel(AppShell shell)
    {
        _shell = shell;
        Width = 320;
        AutoScroll = true;
        Dock = DockStyle.Right;
        DoubleBuffered = true;
        BackColor = shell.Theme.Surface;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public void ShowHit(Core.Search.SearchHit? hit)
    {
        if (!string.Equals(_currentHit?.Path, hit?.Path, StringComparison.Ordinal)) AutoScrollPosition = Point.Empty;
        _currentHit = hit;
        if (hit is null) { _tagRects.Clear(); SetContentHeight(0); }
        Invalidate();
    }

    public void SetHistoricalSnapshot(bool historical)
    {
        if (_historicalSnapshot == historical)
        {
            return;
        }

        _historicalSnapshot = historical;
        Invalidate();
    }

    public void ApplyTheme()
    {
        BackColor = _shell.Theme.Surface;
        Invalidate();
    }

    // The splitter already contributes an inset on this edge, so the card padding is
        // measured from the panel's own client area (14 matches the card padding).
    private int Pad => LogicalToDeviceUnits(ClientSize.Width<LogicalToDeviceUnits(300)?7:14);
    private int RightPad => LogicalToDeviceUnits(14);
    private int D(int value) => LogicalToDeviceUnits(value);
    private int _contentHeight;
    private double _reveal = 1;

    /// <summary>Drawer progress (0 collapsed, 1 open): content shifts 14px right under a surface veil.</summary>
    internal void SetReveal(double value)
    {
        double clamped = Math.Clamp(value, 0d, 1d);
        if (Math.Abs(clamped - _reveal) < 0.001) return;
        _reveal = clamped;
        Invalidate();
    }

    private void SetContentHeight(int value)
    {
        if (_contentHeight == value) return;
        _contentHeight = value;
        AutoScrollMinSize = new Size(0, value);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _shell.Theme;
        _clipped.Clear();
        g.Clear(theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        // The draggable grip is the only left-edge affordance and paints only when active.
        int scrollY = AutoScrollPosition.Y;
        int contentWidth = Math.Max(24, ClientSize.Width - Pad - RightPad);

        int shift = (int)Math.Round((1 - _reveal) * D(14));
        if (shift != 0) g.TranslateTransform(shift, 0);

        int headerTop = D(14) + scrollY;
        int headerHeight = Math.Max(LogicalToDeviceUnits(24), theme.FontSubtitle.Height + LogicalToDeviceUnits(2));
        int titleWidth = Math.Min(contentWidth, TextMetrics.Width(L10n.T("详细信息", "Details"), theme.FontSubtitle) + LogicalToDeviceUnits(6));
        TextRenderer.DrawText(g, L10n.T("详细信息", "Details"), theme.FontSubtitle,
            new Rectangle(Pad, headerTop, titleWidth, headerHeight), theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);

        if (_currentHit is null)
        {
            DrawEmpty(g, theme);
            PaintVeil(g, theme);
            return;
        }

        var hit = _currentHit;
        var icon = hit.Node.IsDirectory ? AppIcon.Folder : Icons.ForPath(hit.Path, false);
        string folderLabel = L10n.T("文件夹", "Folder");
        string ext = hit.Node.IsDirectory ? folderLabel : Path.GetExtension(hit.Path).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrEmpty(ext))
        {
            ext = L10n.T("文件", "File");
        }

        int extLeft = Pad + titleWidth + LogicalToDeviceUnits(10);
        int extWidth = Pad + contentWidth - extLeft;
        if (extWidth >= LogicalToDeviceUnits(24))
        {
            TextRenderer.DrawText(g, ext, theme.FontBody,
                new Rectangle(extLeft, headerTop, extWidth, headerHeight), theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        int y = headerTop + headerHeight + D(10);

        int tileSide = D(48);
        var tile = new Rectangle(Pad, y, tileSide, tileSide);
        using (var brush = new SolidBrush(theme.PrimarySubtle))
        {
            Theme.FillRoundedRectangle(g, brush, tile, D(Theme.RadiusControl));
        }

        int glyph = D(22);
        Icons.Draw(g, icon, new Rectangle(tile.X + (tileSide - glyph) / 2, tile.Y + (tileSide - glyph) / 2, glyph, glyph),
            theme.Primary, 1.6f);

        int nameTop = tile.Bottom + D(10);
        int nameHeight = Math.Min(TextMetrics.WrappedHeight(hit.Name, theme.FontTitle, contentWidth),
            Ui.MeasureHeight(theme.FontTitle) * 3);
        var nameRect = new Rectangle(Pad, nameTop, contentWidth, nameHeight + 2);
        TextRenderer.DrawText(g, hit.Name, theme.FontTitle,
            nameRect, theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (TextMetrics.WrappedHeight(hit.Name, theme.FontTitle, contentWidth) > nameHeight)
        {
            _clipped.Add((nameRect, L10n.T("名称", "Name"), hit.Name));
        }

        y = nameTop + nameHeight + D(6);

        int pathLine = Ui.MeasureHeight(theme.FontBody);
        var pathBox = new Rectangle(Pad, y, contentWidth, pathLine + D(18));
        using (var brush = new SolidBrush(theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, brush, pathBox, D(Theme.RadiusControl));
        }

        var pathRect = new Rectangle(pathBox.X + D(12), pathBox.Y + D(9),
            Math.Max(8, pathBox.Width - D(24)), pathLine);
        TextRenderer.DrawText(g, hit.Path, theme.FontBody, pathRect, theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        if (Ui.MeasureWidth(hit.Path, theme.FontBody) > pathRect.Width)
        {
            _clipped.Add((pathRect, L10n.T("完整路径", "Full path"), hit.Path));
        }

        y = pathBox.Bottom + D(10);

        // The asof badge makes it visible that values may be historical or approximate.
        bool missingInSnapshot = hit.NodeIndex < 0;
        if (_historicalSnapshot)
        {
            string badge = missingInSnapshot
                ? L10n.T("历史快照 · 该项在 asOf 之后已不存在", "Snapshot · No longer on disk")
                : L10n.T("历史快照 · 大小/时间可能是当前值（近似）", "Snapshot · Size and dates may be current");
            int badgeW = Math.Min(contentWidth, Ui.MeasureWidth(badge, theme.FontMicro) + D(18));
            int badgeH = Math.Max(D(22), TextMetrics.WrappedHeight(badge, theme.FontMicro, Math.Max(1, badgeW - D(12))) + D(6));
            var badgeRect = new Rectangle(Pad, y, badgeW, badgeH);
            using (var brush = new SolidBrush(missingInSnapshot ? theme.WarningSubtle : theme.PrimarySubtle))
            {
                Theme.FillRoundedRectangle(g, brush, badgeRect, 6);
            }

            using (var pen = new Pen(missingInSnapshot ? theme.Warning : theme.Primary, 1f))
            {
                Theme.DrawRoundedRectangle(g, pen, badgeRect, 6);
            }

            TextRenderer.DrawText(g, badge, theme.FontMicro, Rectangle.Inflate(badgeRect, -D(6), -D(3)),
                missingInSnapshot ? theme.Warning : theme.Primary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            y = badgeRect.Bottom + D(10);
        }

        y = DrawSectionTitle(g, theme, L10n.T("基本信息", "Overview"), y, contentWidth);
        string sizeText = hit.Node.IsDirectory
            ? "—"
            : (missingInSnapshot ? L10n.T("不可知（历史补回项）", "Unknown (historic entry)") : Ui.FormatSize(hit.Node.Size));
        string modifiedText = missingInSnapshot ? L10n.T("不可知（历史补回项）", "Unknown (historic entry)") : Ui.FormatFileTime(hit.Node.Modified);
        string createdText = missingInSnapshot ? L10n.T("不可知（USN 日志不含创建时间）", "Unknown (not in the USN journal)") : Ui.FormatFileTime(hit.Node.Created);
        y = DrawField(g, theme, L10n.T("大小", "Size"), sizeText, y, contentWidth);
        string type = hit.Node.IsDirectory ? folderLabel
            : L10n.IsEnglish ? (ext == "File" ? ext : $"{ext} file") : $"{ext} 文件";
        y = DrawField(g, theme, L10n.T("类型", "Type"), type, y, contentWidth);
        y = DrawField(g, theme, L10n.T("修改时间", "Modified"), modifiedText, y, contentWidth);
        y = DrawField(g, theme, L10n.T("创建时间", "Created"), createdText, y, contentWidth);
        y = DrawField(g, theme, L10n.T("所在磁盘", "Drive"), $"{char.ToUpperInvariant(hit.Letter)}:", y, contentWidth);

        y += D(10);
        y = DrawSectionTitle(g, theme, L10n.T("属性", "Attributes"), y, contentWidth);

        // Attribute badges show only flags the FileNode actually has; none are inferred from the name.
        var attributes = Ui.AttributesOf(hit.Node)
            .Split(L10n.IsEnglish ? ',' : '、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int chipX = Pad;
        int chipHeight = Math.Max(D(24), Ui.MeasureHeight(theme.FontMicro) + D(6));
        foreach (var attr in attributes)
        {
            (Color badgeAccent, Color badgeBack) = attr switch
            {
                "加密（EFS）" or "Encrypted (EFS)" => (theme.Danger, theme.DangerSubtle),
                "压缩" or "Compressed" or "云占位（仅联机保留）" or "Cloud placeholder"
                    or "联接/符号链接" or "Junction / symbolic link" => (theme.Primary, theme.PrimarySubtle),
                "离线（内容不在本机）" or "Offline" or "系统" or "System" => (theme.Warning, theme.WarningSubtle),
                "大小待补充" or "Size unknown" => (theme.TextMuted, theme.SecondarySurface),
                _ => (theme.TextSecondary, theme.SecondarySurface),
            };

            int dot = D(5);
            int w = D(18) + dot + D(6) + BadgeInk(g, attr, theme.FontMicro);
            w = Math.Min(w, contentWidth);
            if (chipX > Pad && chipX + w > Pad + contentWidth)
            {
                chipX = Pad;
                y += chipHeight + D(5);
            }

            var chip = new Rectangle(chipX, y, w, chipHeight);
            using (var brush = new SolidBrush(badgeBack))
            {
                Theme.FillRoundedRectangle(g, brush, chip, 6);
            }

            using (var pen = new Pen(badgeAccent, 1f))
            {
                Theme.DrawRoundedRectangle(g, pen, chip, 6);
            }

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var dotBrush = new SolidBrush(badgeAccent))
            {
                g.FillEllipse(dotBrush, chip.X + D(8), chip.Y + (chipHeight - dot) / 2, dot, dot);
            }

            var textBox = new Rectangle(chip.X + D(8) + dot + D(6), chip.Y, Math.Max(1, chip.Width - D(16) - dot - D(6)), chip.Height);
            TextRenderer.DrawText(g, attr, theme.FontMicro, textBox, badgeAccent,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            if (Ui.MeasureWidth(attr, theme.FontMicro) > textBox.Width)
                _clipped.Add((chip, L10n.T("属性", "Attributes"), attr));
            chipX += w + D(6);
        }

        if (attributes.Length != 0) y += chipHeight;

        // Tag chips query tag:"<name>"; no tags means no placeholder.
        _tagRects.Clear();
        if (_tags.Count > 0)
        {
            y += D(14);
            y = DrawSectionTitle(g, theme, L10n.T("标签", "Tags"), y, contentWidth);
            int tagX = Pad;
            int tagH = Math.Max(D(24), Ui.MeasureHeight(theme.FontMicro) + D(6));
            foreach (var tag in _tags)
            {
                Color tagColor = TagPalette.Get(theme, tag.ColorIndex);
                int dot2 = D(5);
                int w = D(18) + dot2 + D(6) + BadgeInk(g, tag.Name, theme.FontMicro);
                w = Math.Min(w, contentWidth);
                if (tagX > Pad && tagX + w > Pad + contentWidth)
                {
                    tagX = Pad;
                    y += tagH + D(5);
                }

                var rect = new Rectangle(tagX, y, w, tagH);
                _tagRects.Add(rect);
                using (var back = new SolidBrush(TagPalette.Tint(theme, tag.ColorIndex)))
                {
                    Theme.FillRoundedRectangle(g, back, rect, 6);
                }

                using (var border = new Pen(tagColor, 1f))
                {
                    Theme.DrawRoundedRectangle(g, border, rect, 6);
                }

                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var dotBrush = new SolidBrush(tagColor))
                {
                    g.FillEllipse(dotBrush, rect.X + D(8), rect.Y + (tagH - dot2) / 2, dot2, dot2);
                }

                TextRenderer.DrawText(g, tag.Name, theme.FontMicro,
                    new Rectangle(rect.X + D(8) + dot2 + D(6), rect.Y, rect.Width - D(16) - dot2 - D(6), rect.Height),
                    tagColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                tagX += w + D(6);
            }

            y += tagH;
        }

        string hint = missingInSnapshot
            ? L10n.T("该项现已不存在：只能 Ctrl+C 复制路径 · 右键「查看变更轨迹…」", "No longer on disk. Ctrl+C copies the path. Right-click for change history.")
            : _historicalSnapshot
                ? L10n.T("历史快照项：名称/位置为 asOf 时刻 · Ctrl+C 复制路径", "Snapshot name and location · Ctrl+C copies the path")
                : L10n.T("双击打开 · Ctrl+Enter 定位 · Ctrl+C 复制路径", "Double-click to open · Ctrl+Enter to locate · Ctrl+C to copy the path");
        int hintHeight = L10n.IsEnglish
            ? TextMetrics.WrappedHeight(hint, theme.FontMicro, contentWidth) + D(4)
            : Ui.MeasureHeight(theme.FontMicro) + D(4);
        y += D(10);
        bool showHint = L10n.IsEnglish || Ui.MeasureWidth(hint, theme.FontMicro) < contentWidth;
        SetContentHeight(y - scrollY + (showHint ? hintHeight : 0) + D(14));
        if (showHint)
        {
            TextRenderer.DrawText(g, hint, theme.FontMicro,
                new Rectangle(Pad, y, contentWidth, hintHeight), theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                (L10n.IsEnglish ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine) |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        PaintVeil(g, theme);
    }

    private void PaintVeil(Graphics g, Theme theme)
    {
        if (_reveal >= 0.999) return;
        g.ResetTransform();
        int alpha = (int)Math.Round((1 - _reveal) * 255);
        using var veil = new SolidBrush(Color.FromArgb(alpha, theme.Surface));
        g.FillRectangle(veil, ClientRectangle);
    }

    private void DrawEmpty(Graphics g, Theme theme)
    {
        int cx = Width / 2;
        int cy = Math.Max(120, Height / 2 - 40);

        var ring = new Rectangle(cx - 34, cy - 34, 68, 68);
        using (var brush = new SolidBrush(theme.SecondarySurface))
        {
            g.FillEllipse(brush, ring);
        }

        using (var pen = new Pen(theme.Border, 1f))
        {
            g.DrawEllipse(pen, ring);
        }

        Icons.Draw(g, AppIcon.File, new Rectangle(cx - 13, cy - 13, 26, 26), theme.TextMuted, 1.6f);

        TextRenderer.DrawText(g, L10n.T("未选择文件", "No file selected"), theme.FontBodyMedium,
            new Rectangle(Pad, cy + 48, Width - Pad - RightPad, D(22)), theme.TextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, L10n.T("在左侧列表中选择一项，这里会显示\n大小、时间、路径与文件属性", "Select a result to view its details."),
            theme.FontCaption,
            new Rectangle(Pad, cy + 48 + D(22), Width - Pad - RightPad, D(58)), theme.TextMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak |
            TextFormatFlags.NoPrefix);
    }

    private static int BadgeInk(Graphics g, string s, Font font) => TextRenderer.MeasureText(g, s, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;

    private int DrawSectionTitle(Graphics g, Theme theme, string title, int y, int width)
    {
        int h = Math.Max(D(16), Ui.MeasureHeight(theme.FontCaption));
        TextRenderer.DrawText(g, title, theme.FontCaption,
            new Rectangle(Pad, y, width, h), theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);
        return y + h + D(6);
    }

    private int DrawField(Graphics g, Theme theme, string label, string value, int y, int width)
    {
        int lineH = Math.Max(D(13), Ui.MeasureHeight(theme.FontBody));
        int rowH = lineH + D(12);
        int labelW = Math.Min(width, Ui.MeasureWidth(label, theme.FontBody) + D(4));
        TextRenderer.DrawText(g, label, theme.FontBody,
            new Rectangle(Pad, y + D(6), labelW, lineH), theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        int valueLeft = Pad + labelW + D(12);
        var valueRect = new Rectangle(valueLeft, y + D(6), Math.Max(20, Pad + width - valueLeft), lineH);
        TextRenderer.DrawText(g, value, theme.FontBody,
            valueRect, theme.TextPrimary,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        // Clipped values are recorded so the tooltip can show them in full.
        if (Ui.MeasureWidth(value, theme.FontBody) > valueRect.Width)
        {
            _clipped.Add((valueRect, label, value));
        }

        // Filled 1px band, not DrawLine: under AntiAlias a 1px pen smears the row into two
        // half-strength pixels, which reads as a 2px blur instead of a hairline.
        using var hairline = new SolidBrush(theme.Hairline);
        g.FillRectangle(hairline, Pad, y + rowH, width, 1);

        return y + rowH + D(2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        string? full = null;
        foreach (var (bounds, label, value) in _clipped)
        {
            if (bounds.Contains(e.Location))
            {
                full = label + "\n" + value;
                break;
            }
        }

        if (full is null)
        {
            _clipTip.Hide();
            return;
        }

        _clipTip.ShowAtCursor(full);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _clipTip.Hide();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clipTip.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Corner toast (3.2 s, no focus steal). Never set Opacity: WinForms then adds WS_EX_LAYERED
/// permanently and unpainted corners show the desktop; the shared popup chrome draws the edge.</summary>
public sealed class ToastWindow : Form
{
    public enum ToastAccent
    {
        Primary,
        Success,
        Warning,
        Danger,
    }

    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly Animator _anim = new();
    private readonly string _title;
    private readonly string _message;
    private readonly Action? _onAction;
    private readonly string? _actionLabel;
    private readonly Theme _theme;
    private readonly ToastAccent _accent;
    private readonly AppIcon _icon;
    private readonly float _s;
    private readonly int _titleH;
    private readonly int _msgH;
    private Point _finalLocation;
    private readonly Rectangle _actionRect;
    private bool _actionHot;

    private static readonly List<ToastWindow> Live = new();

    public ToastWindow(Theme theme, string title, string message, string? actionLabel = null,
        Action? onAction = null, Control? owner = null,
        ToastAccent accent = ToastAccent.Primary, AppIcon icon = AppIcon.Info)
    {
        _theme = theme;
        _title = title;
        _message = message;
        _actionLabel = actionLabel;
        _onAction = onAction;
        _accent = accent;
        _icon = icon;
        var dpiSource = owner ?? Form.ActiveForm;
        _s = (dpiSource is { IsHandleCreated: true } ? dpiSource.DeviceDpi : 96) / 96f;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        // Use WS_EX_TOPMOST below. Form.TopMost activates the HWND during creation.
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        BackColor = theme.Surface;
        PopupChrome.Attach(this, () => PopupChrome.Surface(theme));
        int D(int n) => Math.Max(1, (int)Math.Round(n * _s));
        int width = D(360), pad = D(14), iconTile = D(32), textLeft = pad + iconTile + D(10);
        int actionHeight = NightCommandChrome.RowHeight(D(DialogStyle.ButtonHeight), D(10), theme);
        int actionWidth = string.IsNullOrEmpty(_actionLabel) ? 0 :
            Math.Clamp(Ui.MeasureWidth(_actionLabel, theme.FontBody) + D(28), D(82), D(140));
        int textWidth = width - textLeft - pad - (actionWidth == 0 ? 0 : actionWidth + D(8));
        _titleH = Ui.MeasureHeight(theme.FontBodyMedium);
        _msgH = Math.Max(Ui.MeasureHeight(theme.FontCaption),
            TextMetrics.WrappedHeight(message, theme.FontCaption, Math.Max(40, textWidth)));
        int height = pad * 2 + Math.Max(Math.Max(iconTile, actionHeight), _titleH + D(4) + _msgH);
        Size = new Size(width, height);
        _actionRect = actionWidth == 0 ? Rectangle.Empty :
            new Rectangle(width - pad - actionWidth, (height - actionHeight) / 2, actionWidth, actionHeight);
        void SetHot(bool hot)
        {
            if (hot == _actionHot) return;
            _actionHot = hot;
            Cursor = hot ? Cursors.Hand : Cursors.Default;
            Invalidate(_actionRect);
        }
        MouseMove += (_, e) => SetHot(_onAction != null && _actionRect.Contains(e.Location));
        MouseLeave += (_, _) => SetHot(false);

        PlaceOnOwnerScreen(owner);

        _timer.Interval = 3200;
        _timer.Tick += (_, _) => { _timer.Stop(); FadeOut(); };
        _timer.Start();

        MouseClick += (_, e) =>
        {
            if (_onAction is not null && _actionLabel is not null && _actionRect.Contains(e.Location))
            {
                _onAction.Invoke();
            }

            Close();
        };

        FormClosed += (_, _) => Live.Remove(this);
    }

    /// <summary>Bottom-right of the owner's monitor (owner, then active window, then cursor); stacks upward with 8px gaps.</summary>
    private void PlaceOnOwnerScreen(Control? owner)
    {
        var anchor = owner ?? Form.ActiveForm;
        Screen screen;
        if (anchor is { IsDisposed: false, IsHandleCreated: true })
        {
            screen = Screen.FromControl(anchor);
        }
        else
        {
            screen = Screen.FromPoint(Cursor.Position);
        }

        var work = screen.WorkingArea;
        int margin = (int)Math.Round(18 * _s);
        int x = work.Right - Width - margin;
        int y = work.Bottom - Height - margin;
        foreach (var live in Live.ToArray())
        {
            if (live.IsDisposed || !live.Visible)
            {
                Live.Remove(live);
                continue;
            }

            if (Screen.FromControl(live).Equals(screen))
            {
                y -= live.Height + (int)Math.Round(8 * _s);
            }
        }

        _finalLocation = new Point(x, y);
        Location = new Point(x, y + (int)Math.Round(12 * _s));
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Live.Add(this);
        _anim.Play(0, 1, 190, v =>
        {
            Location = new Point(_finalLocation.X, _finalLocation.Y + (int)Math.Round(12 * _s * (1 - v)));
        }, null, Ease.OutCubic);
    }

    private void FadeOut()
    {
        _anim.Play(0, 1, 140, v =>
        {
            if (!IsDisposed)
            {
                Location = new Point(_finalLocation.X, _finalLocation.Y + (int)Math.Round(12 * _s * v));
            }
        }, () =>
        {
            if (!IsDisposed)
            {
                Close();
            }
        });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(_theme.Surface);

        var (tileBack, accent) = _accent switch
        {
            ToastAccent.Success => (_theme.SuccessSubtle, _theme.Success),
            ToastAccent.Warning => (_theme.WarningSubtle, _theme.Warning),
            ToastAccent.Danger => (_theme.DangerSubtle, _theme.Danger),
            _ => (_theme.PrimarySubtle, _theme.Primary),
        };

        int pad = (int)Math.Round(14 * _s);
        int iconTile = (int)Math.Round(32 * _s);
        int gap = (int)Math.Round(4 * _s);
        int textBlock = _titleH + gap + _msgH;
        int band = Math.Max(iconTile, textBlock);
        int top = Math.Max(pad, (Height - band) / 2);

        var iconRect = new Rectangle(pad, top + (band - iconTile) / 2, iconTile, iconTile);
        DialogStyle.Badge(g, iconRect, _icon, accent, tileBack);

        int textLeft = iconRect.Right + (int)Math.Round(10 * _s);
        int textWidth = (_actionRect.IsEmpty ? Width - pad : _actionRect.Left - (int)Math.Round(8 * _s)) - textLeft;
        int textTop = top + (band - textBlock) / 2;

        TextRenderer.DrawText(g, _title, _theme.FontBodyMedium,
            new Rectangle(textLeft, textTop, textWidth, _titleH), _theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, _message, _theme.FontCaption,
            new Rectangle(textLeft, textTop + _titleH + gap, textWidth, _msgH + 2), _theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (!_actionRect.IsEmpty)
        {
            var ink = NightCommandChrome.Face(g, this, Rectangle.Inflate(_actionRect, -1, -1),
                NightCommandRole.Utility, false, _actionHot ? 1 : 0, false, false);
            TextRenderer.DrawText(g, _actionLabel, _theme.FontBody, _actionRect, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Live.Remove(this);
            _timer.Dispose();
            _anim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Cursor-following tooltip in a borderless top-level window; the system ToolTip cannot follow the
/// theme at PerMonitorV2 DPI. The caller moves it on MouseMove and hides it on leave.</summary>
public sealed class HoverPopup : IDisposable
{
    public sealed class Spec
    {
        public string Title = string.Empty;
        public Color Accent;

        public int MaxWidth = 460;
        public readonly List<(string Label, string Value)> Rows = new();
        public string? Footer;

        public override bool Equals(object? obj) =>
            obj is Spec s
            && s.Title == Title
            && s.Accent == Accent
            && s.Footer == Footer
            && s.Rows.Count == Rows.Count
            && !s.Rows.Where((r, i) => r != Rows[i]).Any();

        public override int GetHashCode() => HashCode.Combine(Title, Accent, Footer, Rows.Count);
    }

    private readonly PopupSurface _form = new();
    private bool _disposed;

    public Point CursorOffset { get; set; } = new(16, 20);

    public bool IsVisible => _form.Visible;

    public void ShowAtCursor(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            Hide();
            return;
        }

        var lines = text!.Split('\n');
        var spec = new Spec { Title = lines.Length > 0 ? lines[0] : text };
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length > 0)
            {
                spec.Rows.Add((lines[i], string.Empty));
            }
        }

        ShowAtCursor(spec);
    }

    public void ShowAtCursor(Spec spec)
    {
        if (_disposed)
        {
            return;
        }

        var cursor = Cursor.Position;
        var area = TipPlacement.Prepare(_form, cursor);
        _form.SetContent(spec, Theme.Current, area.Size);
        var offset = new Point(_form.LogicalToDeviceUnits(CursorOffset.X), _form.LogicalToDeviceUnits(CursorOffset.Y));
        _form.Location = TipPlacement.Locate(cursor, offset, _form.Size, area);

        if (!_form.Visible)
        {
            _form.Show();
        }
    }

    public void Hide()
    {
        if (!_disposed && _form.Visible)
        {
            _form.Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _form.Dispose();
    }

    private sealed class PopupSurface : Form
    {
        private HoverPopup.Spec _spec = new();
        private Theme _theme = Theme.Current;

        public PopupSurface()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            // Use WS_EX_TOPMOST below. Form.TopMost activates the HWND during creation.
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Current.Surface;
            PopupChrome.Attach(this, () => PopupChrome.Menu(_theme));
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        private int _dpi;
        private Size _area;
        private int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));
        public void SetContent(HoverPopup.Spec spec, Theme theme, Size area)
        {
            bool same = ReferenceEquals(_theme, theme) && _dpi == DeviceDpi && _area == area &&
                _spec.MaxWidth == spec.MaxWidth && _spec.Equals(spec);
            _theme = theme;
            _dpi = DeviceDpi;
            _area = area;
            _spec = spec;
            if (same && Size.Width > 0)
            {
                return;
            }

            BackColor = NightFieldChrome.PopupFace(theme);

            int titleW = TextMetrics.Width(spec.Title, theme.FontBodyMedium);
            int rowsW = 0;
            foreach (var (label, value) in spec.Rows)
            {
                rowsW = Math.Max(rowsW, TextMetrics.Width(label, theme.FontCaption) +
                                      TextMetrics.Width(value, theme.FontBodyMedium) + D(26));
            }

            int footerW = spec.Footer is null ? 0 : TextMetrics.Width(spec.Footer, theme.FontCaption);
            int contentW = Math.Max(titleW, Math.Max(rowsW, footerW));
            contentW = Math.Min(contentW, D(Math.Max(240, spec.MaxWidth)));

            int lineH = Math.Max(Ui.MeasureHeight(theme.FontCaption), Ui.MeasureHeight(theme.FontBody));
            int height = D(10) + Ui.MeasureHeight(theme.FontBodyMedium) + D(5)
                         + spec.Rows.Count * (lineH + D(3))
                         + (spec.Footer is null ? 0 : D(9) + Ui.MeasureHeight(theme.FontCaption))
                         + D(12);

            Size = new Size(Math.Min(area.Width, contentW + D(36)), Math.Min(area.Height, Math.Max(D(38), height)));
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var theme = _theme;
            g.Clear(NightFieldChrome.PopupFace(theme));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            var accent = _spec.Accent == Color.Empty ? theme.Primary : _spec.Accent;
            int padX = D(14);
            int y = D(10);

            using (var bar = new SolidBrush(accent))
            {
                Theme.FillRoundedRectangle(g, bar, new Rectangle(D(5), D(8), D(3), Math.Max(D(8), Height - D(16))), D(2));
            }

            var titleRect = new Rectangle(padX, y, Width - padX * 2, Ui.MeasureHeight(theme.FontBodyMedium));
            TextRenderer.DrawText(g, _spec.Title, theme.FontBodyMedium, titleRect, theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            y = titleRect.Bottom + D(5);

            int lineH = Math.Max(Ui.MeasureHeight(theme.FontCaption), Ui.MeasureHeight(theme.FontBody));
            foreach (var (label, value) in _spec.Rows)
            {
                var rowRect = new Rectangle(padX, y, Width - padX * 2, lineH);
                if (string.IsNullOrEmpty(value))
                {
                    TextRenderer.DrawText(g, label, theme.FontCaption, rowRect, theme.TextSecondary,
                        TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                }
                else
                {
                    int labelW = Math.Min(Ui.MeasureWidth(label, theme.FontCaption), rowRect.Width / 2);
                    TextRenderer.DrawText(g, label, theme.FontCaption, new Rectangle(rowRect.X, y, labelW, lineH), theme.TextMuted,
                        TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

                    int valueW = Math.Max(1, rowRect.Width - labelW - D(14));
                    TextRenderer.DrawText(g, value, theme.FontBodyMedium,
                        new Rectangle(rowRect.Right - valueW, rowRect.Y, valueW, rowRect.Height),
                        theme.TextPrimary,
                        TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.SingleLine |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                }

                y = rowRect.Bottom + D(3);
            }

            if (_spec.Footer is not null)
            {
                y += D(3);
                using (var sep = new Pen(theme.Border, 1f))
                {
                    g.DrawLine(sep, padX, y, Width - padX, y);
                }

                y += D(6);
                var footRect = new Rectangle(padX, y, Width - padX * 2, Ui.MeasureHeight(theme.FontCaption));
                TextRenderer.DrawText(g, _spec.Footer, theme.FontCaption, footRect, theme.Primary,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
    }
}

/// <summary>Vertical stack (WPF StackPanel). Dock=Top docks children in reverse insertion order, and
/// TableLayoutPanel AutoSize rows added 64-90px of slack per card, so this lays out explicitly.</summary>
public class VStack : Panel
{
    private int _gap = 8;
    private bool _layingOut;

    public int Gap
    {
        get => _gap;
        set
        {
            if (_gap == value)
            {
                return;
            }

            _gap = value;
            PerformLayout();
        }
    }

    public VStack()
    {
        SetStyle(ControlStyles.ContainerControl | ControlStyles.OptimizedDoubleBuffer, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
    }

    private IEnumerable<Control> Items() => Controls.Cast<Control>().Where(c => c.Visible);

    private int StackHeight(int innerWidth)
    {
        int height = Padding.Vertical;
        bool first = true;
        foreach (var child in Items())
        {
            if (!first)
            {
                height += _gap;
            }

            first = false;
            height += PreferredChildHeight(child, innerWidth - child.Margin.Horizontal) + child.Margin.Vertical;
        }

        return height;
    }

    private static int PreferredChildHeight(Control child, int availableWidth)
    {
        if (child is Label label)
        {
            if (label.AutoSize)
            {
                label.AutoSize = false;
            }

            int width = Math.Max(1, availableWidth - label.Padding.Horizontal);
            int wrapped = TextMetrics.WrappedHeight(label.Text, label.Font, width);
            return Math.Max(TextMetrics.Height("Ag", label.Font), wrapped) + label.Padding.Vertical;
        }

        if (!child.AutoSize)
        {
            return Math.Max(1, child.Height);
        }

        var proposed = child.GetPreferredSize(new Size(Math.Max(1, availableWidth), int.MaxValue));
        return Math.Max(1, proposed.Height);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = proposedSize.Width > 0 && proposedSize.Width < (int.MaxValue / 2)
            ? proposedSize.Width
            : Math.Max(1, Width);
        int inner = Math.Max(1, width - Padding.Horizontal);
        return new Size(width, Math.Max(StackHeight(inner), MinimumSize.Height));
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut)
        {
            return;
        }

        _layingOut = true;
        try
        {
            int inner = Math.Max(1, Width - Padding.Horizontal);
            int y = Padding.Top;
            int measured = Padding.Vertical;
            bool first = true;

            foreach (var child in Items())
            {
                if (!first)
                {
                    y += _gap;
                    measured += _gap;
                }

                first = false;

                int childWidth = Math.Max(1, inner - child.Margin.Horizontal);
                int height = PreferredChildHeight(child, childWidth);
                child.SetBounds(Padding.Left + child.Margin.Left, y + child.Margin.Top, childWidth, height);
                y += height + child.Margin.Bottom;
                measured += height + child.Margin.Vertical;
            }

            if (AutoSize)
            {
                int target = Math.Max(measured, MinimumSize.Height);
                if (Height != target)
                {
                    Height = target;
                }
            }
        }
        finally
        {
            _layingOut = false;
        }
    }
}

/// <summary>Loading strip floating over the first rows of a grid. A translucent overlay over a 50k-row grid pushed a
/// repaint from 16 to 101 ms; Begin/End use an owner token so a superseded query cannot keep the animation on.</summary>
public sealed class SearchProgressBand : Control
{
    public const int BandHeight = 44;

    private readonly System.Windows.Forms.Timer _ticker = new() { Interval = 33 };
    private sealed class BandEntry(object owner, string label, bool canStop)
    {
        public object Owner { get; } = owner;
        public string Label { get; set; } = label;
        public bool CanStop { get; } = canStop;
        public double? Progress { get; set; }
        public long Hits { get; set; }
    }

    private readonly List<BandEntry> _owners = new();
    private long _animationStart;
    private bool _tickerDisposed, _nextShowStop = true;
    private double _angle;
    private double _sweep;
    private double? _progress;
    private long _hits;
    private string _label = L10n.T("正在检索…", "Searching…");
    private bool _busy;

    // Shared stop entry for long tasks; clicking cancels the current CTS.
    private Rectangle _stopRect;
    private object? _dispatchStopOwner;
    private bool _stopHover;

    /// <summary>Shows the Stop button; false for short non-cancellable tasks such as sorting.</summary>
    public bool ShowStop
    {
        get => _owners.Count == 0 ? _nextShowStop : _owners[^1].CanStop;
        set => _nextShowStop = value;
    }

    public event Action? StopRequested;

    public bool CanStop => _busy && ShowStop;

    internal bool IsForeground(object owner) => _dispatchStopOwner is { } selected ? ReferenceEquals(selected, owner)
            : _owners.Count != 0 && ReferenceEquals(_owners[^1].Owner, owner);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool hover = CanStop && _stopRect.Contains(e.Location);
        if (hover != _stopHover)
        {
            _stopHover = hover;
            Cursor = hover ? Cursors.Hand : Cursors.Default;
            Invalidate(_stopRect);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_stopHover)
        {
            _stopHover = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && CanStop && _stopRect.Contains(e.Location))
        {
            var previous = _dispatchStopOwner;
            _dispatchStopOwner = _owners[^1].Owner;
            try { StopRequested?.Invoke(); }
            finally { _dispatchStopOwner = previous; }
        }
    }

    public SearchProgressBand()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        TabStop = false;
        Height = BandHeight;
        // Never docked: showing the band must not move the grid. A shape change under a covered page
        // leaves stale pixels and unpainted surfaces behind.
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Visible = false;

        _ticker.Tick += (_, _) =>
        {
            long elapsed = Environment.TickCount64 - _animationStart;
            _angle = (elapsed * .5625) % 360;
            _sweep = (elapsed * .3125) % 240;
            Invalidate();
        };
    }

    public bool IsBusy => _busy;

    /// <summary>Control the band floats over; without one it covers the top of its parent.</summary>
    internal Control? OverlayTarget { get; set; }

    /// <summary>Puts the band over the first rows of its target, below the column header.</summary>
    internal void Align()
    {
        if (Parent is not { } host)
        {
            return;
        }

        if (OverlayTarget is { Parent: { } owner } target && ReferenceEquals(owner, host))
        {
            int header = target is DataGridView grid && grid.ColumnHeadersVisible ? grid.ColumnHeadersHeight : 0;
            // The rail hugs the header's lower edge; the pill keeps its own breathing room below it.
            Bounds = new Rectangle(target.Left, target.Top + header, target.Width, BandHeight);
        }
        else
        {
            Bounds = new Rectangle(0, 0, host.ClientSize.Width, BandHeight);
        }
    }

    public void Begin(object owner, string label)
    {
        int index = FindOwner(owner);
        if (index >= 0) _owners.RemoveAt(index);
        _owners.Add(new BandEntry(owner, label, _nextShowStop));
        bool wasBusy = _busy;
        _busy = true;
        RestoreForeground();
        if (!wasBusy)
        {
            Align();
            Visible = true;
            SyncTicker();
        }
        Invalidate();
    }

    public void End(object owner)
    {
        int index = FindOwner(owner);
        if (index < 0) return;
        bool wasForeground = index == _owners.Count - 1;
        _owners.RemoveAt(index);
        if (wasForeground) RestoreForeground();
        if (_owners.Count == 0) ClearBand();
        else if (wasForeground) Invalidate();
    }

    public void EndAll()
    {
        _owners.Clear();
        ClearBand();
    }

    private void ClearBand()
    {
        if (!_busy) return;
        _busy = false;
        _ticker.Stop();
        Visible = false;
        Invalidate();
    }

    private int FindOwner(object owner)
    {
        for (int i = _owners.Count - 1; i >= 0; i--)
            if (ReferenceEquals(_owners[i].Owner, owner)) return i;
        return -1;
    }

    private void RestoreForeground()
    {
        var entry = _owners.Count > 0 ? _owners[^1] : null;
        _label = entry?.Label ?? string.Empty;
        _progress = entry?.Progress;
        _hits = entry?.Hits ?? 0;
        _stopRect = Rectangle.Empty;
        if (_stopHover)
        {
            _stopHover = false;
            Cursor = Cursors.Default;
        }
    }

    public void SetLabel(object owner, string label)
    {
        int index = FindOwner(owner);
        if (index < 0 || _owners[index].Label == label) return;
        _owners[index].Label = label;
        if (index == _owners.Count - 1)
        {
            _label = label;
            if (Visible) Invalidate();
        }
    }

    public void SetProgress(double fraction)
    {
        if (_owners.Count > 0) SetProgress(_owners[^1].Owner, fraction);
    }

    public void SetProgress(object owner, double fraction)
    {
        int index = FindOwner(owner);
        if (index < 0) return;
        double? value = double.IsFinite(fraction) ? Math.Clamp(fraction, 0d, 1d) : null;
        var entry = _owners[index];
        if (entry.Progress == value) return;
        entry.Progress = value;
        if (index == _owners.Count - 1)
        {
            _progress = value;
            if (Visible) Invalidate();
        }
    }

    public void SetHits(long count)
    {
        if (_owners.Count > 0) SetHits(_owners[^1].Owner, count);
    }

    public void SetHits(object owner, long count)
    {
        int index = FindOwner(owner);
        if (index < 0 || _owners[index].Hits == count) return;
        _owners[index].Hits = count;
        if (index == _owners.Count - 1)
        {
            _hits = count;
            if (Visible) Invalidate();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncTicker();
    }

    private void SyncTicker()
    {
        if (_tickerDisposed) return;
        bool animate = _busy && Visible;
        if (animate && !_ticker.Enabled) _animationStart = Environment.TickCount64;
        _ticker.Enabled = animate;
    }

    private float DpiScale
    {
        get
        {
            int dpi = DeviceDpi > 0 ? DeviceDpi : (Parent?.DeviceDpi ?? 96);
            return Math.Clamp(dpi / 96f, 1f, 3f);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;

        // The splitter gutter can differ from the grid under this overlay.
        g.Clear(OverlayTarget is DataGridView grid ? grid.BackgroundColor : Parent?.BackColor ?? theme.Background);
        if (!_busy || Width < 40)
        {
            _stopRect = Rectangle.Empty;
            return;
        }

        float sc = DpiScale;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingQuality = CompositingQuality.GammaCorrected;

        int railH = Math.Max(1, (int)Math.Round(1 * sc));
        using (var railFill = new SolidBrush(Theme.Alpha(theme.Primary, 166)))
        {
            if (_progress is double railP)
            {
                g.FillRectangle(railFill, new Rectangle(0, 0, (int)(Width * railP), railH));
            }
            else
            {
                int w = Math.Max(60, Width / 3);
                double t = _sweep / 240d;
                int x = (int)((Width - w) * (t < 0.5 ? t * 2 : (1 - t) * 2));
                g.FillRectangle(railFill, new Rectangle(x, 0, w, railH));
            }
        }

        int pillH = Math.Max(26, (int)(27 * sc));
        int pillY = railH + Math.Max(0, (Height - railH - pillH) / 2);
        string percent = _progress is double pv ? $"{pv:P0}" : L10n.T("准备中…", "Preparing…");
        string hitsText = _hits > 0 ? $"{_hits:N0} " + L10n.T("项", _hits == 1 ? "item" : "items") : string.Empty;

        int spin = (int)(14 * sc);
        int gap = (int)(9 * sc);
        int pad = (int)(12 * sc);
        int labelMaxW = TextMetrics.Width(_label, theme.FontBodyMedium, noPadding: false);
        int percentW = TextMetrics.Width(percent, theme.FontCaption, noPadding: false);
        int hitsW = hitsText.Length > 0 ? TextMetrics.Width(hitsText, theme.FontCaption, noPadding: false) : 0;
        int barW = (int)(110 * sc);

        // Stop pill appears only for cancellable tasks; narrow widths give up the bar and hit count first.
        string stopText = L10n.T("停止", "Stop");
        int stopTextW = TextMetrics.Width(stopText, theme.FontCaption, noPadding: false);
        int stopW = ShowStop ? Math.Max((int)Math.Round(42 * sc), stopTextW + (int)Math.Round(18 * sc)) : 0;
        int stopH = Math.Max(18, (int)Math.Round(21 * sc));
        int available = Math.Max(80, Width - 8);
        int hitsPart = hitsW > 0 ? gap + hitsW + 10 : 0;
        int stopPart = ShowStop ? gap + stopW : 0;
        int labelW = labelMaxW;
        int renderBarW = barW;
        int contentW = pad + spin + gap + labelW + gap + renderBarW + gap + percentW + hitsPart + stopPart + pad;
        if (contentW > available)
        {
            int overflow = contentW - available;
            int shrink = Math.Min(overflow, renderBarW);
            renderBarW -= shrink;
            overflow -= shrink;
            if (overflow > 0)
            {
                int minLabel = (int)Math.Round(54 * sc);
                int labelShrink = Math.Min(overflow, Math.Max(0, labelW - minLabel));
                labelW -= labelShrink;
                overflow -= labelShrink;
            }

            if (overflow > 0)
            {
                hitsPart = 0;
                hitsW = 0;
                contentW = pad + spin + gap + labelW + gap + renderBarW + gap + percentW + stopPart + pad;
            }
            else
            {
                contentW = pad + spin + gap + labelW + gap + renderBarW + gap + percentW + hitsPart + stopPart + pad;
            }
        }

        int pillW = Math.Min(available, contentW);
        var pill = new Rectangle(Math.Max(4, (Width - pillW) / 2), pillY, pillW, pillH);

        using (var back = new SolidBrush(theme.Surface))
        {
            Theme.FillRoundedRectangle(g, back, pill, pillH / 2);
        }

        using (var border = new Pen(theme.Border, 1f))
        {
            Theme.DrawRoundedRectangle(g, border, new Rectangle(pill.X, pill.Y, pill.Width - 1, pill.Height - 1), pillH / 2);
        }

        var spinRect = new Rectangle(pill.X + pad, pill.Y + (pillH - spin) / 2, spin, spin);
        using (var track = new Pen(theme.Border, 2f * sc))
        {
            g.DrawEllipse(track, spinRect);
        }

        using (var arc = new Pen(theme.Primary, 2f * sc)
               {
                   StartCap = LineCap.Round,
                   EndCap = LineCap.Round,
               })
        {
            g.DrawArc(arc, spinRect, (float)_angle, 120f);
        }

        int cursor = spinRect.Right + gap;
        var labelRect = new Rectangle(cursor, pill.Y, labelW + 2, pillH);
        TextRenderer.DrawText(g, _label, theme.FontBodyMedium, labelRect, theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        cursor = labelRect.Right + gap;
        var miniBar = new Rectangle(cursor, pill.Y + (pillH - Math.Max(4, (int)(4 * sc))) / 2,
            Math.Max(0, renderBarW), Math.Max(4, (int)(4 * sc)));
        int contentRight;
        if (miniBar.Width >= (int)Math.Round(24 * sc))
        {
            // A track in the pill's own surface tone disappears; tint the primary so the bar reads whole.
            using (var mbBack = new SolidBrush(Theme.Alpha(theme.Primary, 46)))
            {
                Theme.FillRoundedRectangle(g, mbBack, miniBar, miniBar.Height / 2);
            }

            using (var mbFill = new SolidBrush(theme.Primary))
            {
                Rectangle mf;
                if (_progress is double p)
                {
                    mf = new Rectangle(miniBar.X, miniBar.Y, Math.Max(4, (int)(miniBar.Width * p)), miniBar.Height);
                }
                else
                {
                    int w = Math.Max(16, miniBar.Width / 3);
                    double t = _sweep / 240d;
                    mf = new Rectangle(miniBar.X + (int)((miniBar.Width - w) * (t < 0.5 ? t * 2 : (1 - t) * 2)),
                        miniBar.Y, w, miniBar.Height);
                }

                Theme.FillRoundedRectangle(g, mbFill, mf, mf.Height / 2);
            }

            contentRight = miniBar.Right;
        }
        else
        {
            contentRight = labelRect.Right;
        }

        var percentRect = new Rectangle(contentRight + gap, pill.Y, percentW + 2, pillH);
        TextRenderer.DrawText(g, percent, theme.FontCaption, percentRect, theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        contentRight = percentRect.Right;

        if (hitsW > 0)
        {
            var hitsRect = new Rectangle(percentRect.Right + gap, pill.Y, hitsW + 2, pillH);
            TextRenderer.DrawText(g, hitsText, theme.FontCaption, hitsRect, theme.Primary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            contentRight = hitsRect.Right;
        }

        _stopRect = Rectangle.Empty;
        if (ShowStop)
        {
            var stopRect = new Rectangle(pill.Right - pad - stopW, pill.Y + (pillH - stopH) / 2, stopW, stopH);
            if (stopRect.Left >= contentRight + 2)
            {
                _stopRect = stopRect;
                using (var stopBack = new SolidBrush(_stopHover ? theme.DangerSubtle : theme.Surface))
                {
                    Theme.FillRoundedRectangle(g, stopBack, stopRect, stopH / 2);
                }

                using (var stopBorder = new Pen(_stopHover ? theme.Danger : theme.BorderStrong, 1f))
                {
                    Theme.DrawRoundedRectangle(g, stopBorder,
                        new Rectangle(stopRect.X, stopRect.Y, stopRect.Width - 1, stopRect.Height - 1), stopH / 2);
                }

                TextRenderer.DrawText(g, stopText, theme.FontCaption, stopRect,
                    _stopHover ? theme.Danger : theme.TextSecondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tickerDisposed = true;
            _ticker.Dispose();
        }

        base.Dispose(disposing);
    }
}
