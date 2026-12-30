using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DiskAtlas.Core;

namespace DiskAtlas.UI;

/// <summary>Card container clipped by a Region. Children call g.Clear(Parent.BackColor), so
/// painting the corners instead of clipping them leaves rectangular holes.</summary>
public sealed class CardPanel : Panel
{
    private int _radius = Theme.RadiusCard;
    private CornerTiles? _cornerTiles;

    public CardPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Surface;
    }

    public int Radius
    {
        get => _radius;
        set
        {
            _radius = Math.Max(0, value);
            UpdateRegion();
            Invalidate();
        }
    }

    public bool ShowBorder { get; set; } = true;

    internal bool SmoothCorners { get; init; }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        // A stale smaller region clips growing content. Clear it once during a
        // resize burst, then round the final bounds after the last size change.
        if (SmoothCorners || !IsHandleCreated) return;
        if (Region != null) Region = null;
        _roundTimer ??= CreateRoundTimer();
        _roundTimer.Stop();
        _roundTimer.Start();
    }

    private System.Windows.Forms.Timer? _roundTimer;

    private System.Windows.Forms.Timer CreateRoundTimer()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) => RefreshRegion();
        return timer;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _roundTimer?.Dispose();
            _cornerTiles?.Dispose();
        }
        base.Dispose(disposing);
    }

    internal void RefreshRegion()
    {
        _roundTimer?.Stop();
        UpdateRegion();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRegion();
    }

    private void UpdateRegion()
    {
        if (SmoothCorners || !IsHandleCreated || Width <= 0 || Height <= 0)
        {
            return;
        }

        try
        {
            using var path = Theme.CreateRoundedPath(new Rectangle(0, 0, Width, Height), _radius);
            var previous = Region;
            Region = new Region(path);
            previous?.Dispose();
        }
        catch
        {
            Region = null;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        using var brush = new SolidBrush(BackColor);
        if (SmoothCorners)
        {
            PaintSmooth(g, brush, theme);
        }
        else
        {
            g.FillRectangle(brush, ClientRectangle);
            if (ShowBorder)
            {
                using var pen = new Pen(theme.Border);
                Theme.DrawRoundedRectangle(g, pen,
                    new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1)), _radius);
            }
        }

        base.OnPaint(e);
    }

    private void PaintSmooth(Graphics g, Brush surface, Theme theme)
    {
        int width = Width, height = Height;
        if (width < 1 || height < 1) return;
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.None;
        g.FillRectangle(surface, 0, 0, width, height);
        var edge = ShowBorder ? theme.Border : BackColor;
        if (ShowBorder)
        {
            using var border = new SolidBrush(edge);
            g.FillRectangle(border, 0, 0, width, 1);
            g.FillRectangle(border, 0, height - 1, width, 1);
            g.FillRectangle(border, 0, 0, 1, height);
            g.FillRectangle(border, width - 1, 0, 1, height);
        }

        int r = Math.Min(LogicalToDeviceUnits(_radius), Math.Min(width, height) / 2);
        if (r <= 0) return;
        var key = (r, Parent?.BackColor ?? theme.Background, BackColor, edge);
        if (_cornerTiles is not { } tiles || tiles.Key != key)
        {
            _cornerTiles?.Dispose();
            _cornerTiles = tiles = new CornerTiles(key);
        }
        tiles.Draw(g, width, height);
    }

    private sealed class CornerTiles : IDisposable
    {
        internal readonly (int Radius, Color Outside, Color Surface, Color Border) Key;
        private readonly Bitmap[] _corners;

        internal CornerTiles((int Radius, Color Outside, Color Surface, Color Border) key)
        {
            Key = key;
            int r = key.Radius, outer = r * r * 64, inner = (r - 1) * (r - 1) * 64;
            var topLeft = new Bitmap(r, r);
            for (int y = 0; y < r; y++)
            for (int x = 0; x < r; x++)
            {
                int fill = 0, edge = 0;
                for (int dy = 1; dy < 8; dy += 2)
                for (int dx = 1; dx < 8; dx += 2)
                {
                    int a = (r - x) * 8 - dx, b = (r - y) * 8 - dy;
                    int distance = a * a + b * b;
                    if (distance < inner) fill++;
                    else if (distance < outer) edge++;
                }
                int outside = 16 - fill - edge;
                int Blend(int back, int body, int border) => (back * outside + body * fill + border * edge + 8) / 16;
                topLeft.SetPixel(x, y, Color.FromArgb(
                    Blend(key.Outside.R, key.Surface.R, key.Border.R),
                    Blend(key.Outside.G, key.Surface.G, key.Border.G),
                    Blend(key.Outside.B, key.Surface.B, key.Border.B)));
            }

            // Mirror one raster so opposing corners use the same edge pixels.
            _corners = [topLeft, Mirror(RotateFlipType.RotateNoneFlipX),
                Mirror(RotateFlipType.RotateNoneFlipY), Mirror(RotateFlipType.Rotate180FlipNone)];

            Bitmap Mirror(RotateFlipType flip)
            {
                var image = (Bitmap)topLeft.Clone();
                image.RotateFlip(flip);
                return image;
            }
        }

        internal void Draw(Graphics g, int width, int height)
        {
            int r = Key.Radius;
            g.DrawImageUnscaled(_corners[0], 0, 0);
            g.DrawImageUnscaled(_corners[1], width - r, 0);
            g.DrawImageUnscaled(_corners[2], 0, height - r);
            g.DrawImageUnscaled(_corners[3], width - r, height - r);
        }

        public void Dispose()
        {
            foreach (var image in _corners) image.Dispose();
        }
    }
}

public sealed class PageHeader : Control
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _meta = string.Empty;
    private Control? _trailingAction;

    internal void SetTrailingAction(Control action)
    {
        if (_trailingAction is not null) throw new InvalidOperationException("A page header has only one trailing action.");
        _trailingAction=action;
        Controls.Add(action);
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_trailingAction is null) return;
        int width=LogicalToDeviceUnits(38), height=LogicalToDeviceUnits(34);
        int right=Math.Max(0,ClientSize.Width-Padding.Right);
        _trailingAction.SetBounds(Math.Max(0,right-width),Math.Max(0,(ClientSize.Height-height)/2),width,height);
    }

    public PageHeader()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Background;
        TabStop = false;
        Height = PreferredHeight;
    }

    /// <summary>Measured from the fonts; a fixed 66px clipped title and subtitle at 150% DPI.</summary>
    public int PreferredHeight
    {
        get
        {
            var theme = Theme.Current;
            int titleH = Ui.MeasureHeight(theme.FontTitle);
            int subH = _subtitle.Length > 0 ? Ui.MeasureHeight(theme.FontCaption) : 0;
            return Padding.Top + titleH + (_subtitle.Length > 0 ? 6 + subH : 2) + Padding.Bottom + 4;
        }
    }

    public void FitToTheme()
    {
        BackColor = Theme.Current.Background;
        int wanted = PreferredHeight;
        if (Height != wanted)
        {
            Height = wanted;
        }

        Invalidate();
    }

    public string Title
    {
        get => _title;
        set { _title = value ?? string.Empty; AccessibleRole = AccessibleRole.StaticText; AccessibleName = _title; Invalidate(); }
    }

    public string Subtitle
    {
        get => _subtitle;
        set
        {
            _subtitle = value ?? string.Empty; AccessibleDescription = string.Join("  ", _subtitle, _meta);
            int wanted = PreferredHeight;
            if (Height != wanted)
            {
                Height = wanted;
            }

            Invalidate();
        }
    }

    public string Meta
    {
        get => _meta;
        set { _meta = value ?? string.Empty; AccessibleDescription = string.Join("  ", _subtitle, _meta); Invalidate(); }
    }

    public bool MetaPill { get; set; }

    public Color MetaColor { get; set; } = Color.Empty;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int Px(int n) => Math.Max(1, (int)Math.Round(n * DeviceDpi / 96d));
        int titleH = Ui.MeasureHeight(theme.FontTitle);
        int captionH = Ui.MeasureHeight(theme.FontCaption);
        int gap = _subtitle.Length > 0 ? 6 : 0;
        // Keep the same top baseline on every route; the navigation rail carries the page context.
        int left = Padding.Left;
        int right = _trailingAction is null ? Width - Padding.Right : _trailingAction.Left - Px(9);
        if (right <= left) return;
        int top = Padding.Top;
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix;
        int available = Math.Max(0, right - left);
        int pillPad = MetaPill ? Px(8) : 0;
        int metaWidth = _meta.Length == 0 ? 0 : Math.Min(available * 48 / 100,
            Ui.MeasureWidth(_meta, theme.FontCaption) + pillPad * 2 + Px(3));
        if (metaWidth < Px(32)) metaWidth = 0;
        int reserve = metaWidth > 0 ? metaWidth + Px(10) : 0;
        TextRenderer.DrawText(g, _title, theme.FontTitle,
            new Rectangle(left, top, Math.Max(0, available - (_subtitle.Length == 0 ? reserve : 0)), titleH + 2),
            theme.TextPrimary, flags);
        if (_subtitle.Length > 0)
            TextRenderer.DrawText(g, _subtitle, theme.FontCaption,
                new Rectangle(left, top + titleH + gap, Math.Max(0, available - reserve), captionH + 2),
                theme.TextSecondary, flags);
        if (metaWidth == 0) return;
        var metaColor = MetaColor.IsEmpty ? theme.TextSecondary : MetaColor;
        int metaY = _subtitle.Length > 0 ? top + titleH + gap : top + (titleH - captionH) / 2;
        if (MetaPill)
        {
            var pill = new Rectangle(right - metaWidth, metaY - 2, metaWidth, captionH + 5);
            using var brush = new SolidBrush(Theme.Blend(BackColor, metaColor, theme.IsDark ? .19 : .10));
            Theme.FillRoundedRectangle(g, brush, pill, pill.Height / 2);
        }
        TextRenderer.DrawText(g, _meta, theme.FontCaption,
            new Rectangle(right - metaWidth + pillPad, metaY, Math.Max(0, metaWidth - 2 * pillPad), captionH + 2),
            metaColor, (flags & ~TextFormatFlags.Left) | TextFormatFlags.Right);
    }
}

/// <summary>Painted status bar; StatusStrip fonts and spacing break at high DPI.</summary>
internal sealed class PageStatusLabel : Label
{
    internal event Action? ContextChanged;
    internal string FullText {get;private set;}=string.Empty;
    private bool _setting;
    internal void SetContext(string value,string? full){
        _setting=true;
        try{ Text=value; FullText=string.IsNullOrEmpty(full)?value:full; Tag=FullText; }
        finally{ _setting=false; }
        ContextChanged?.Invoke();
    }
    protected override void OnTextChanged(EventArgs e){
        if(!_setting){FullText=Text;Tag=Text;}
        base.OnTextChanged(e);if(!_setting)ContextChanged?.Invoke();
    }
}

public sealed class AppStatusBar : Control
{
    private readonly ThemedToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _memoryTimer;
    private readonly Func<DiskAtlas.Infra.ProcessMemorySnapshot> _readMemory;
    internal string WorkingSetText { get; private set; } = L10n.T("工作集 —", "Working set —");
    private string _memoryDetails = L10n.T("进程驻留内存暂不可用", "Resident memory is currently unavailable");

    private PageStatusLabel? _pageSource;
    private AppIcon _pageIcon;
    internal string PageText=>_pageSource?.Text??string.Empty;
    internal Rectangle PageInfoBounds {get;private set;}
    internal Rectangle IndexInfoBounds {get;private set;}
    internal void BindPage(PageStatusLabel? source,AppIcon icon){
        if(_pageSource!=null)_pageSource.ContextChanged-=UpdatePageContext;
        _pageSource=source;_pageIcon=icon;
        if(source!=null)source.ContextChanged+=UpdatePageContext;
        UpdatePageContext();
    }
    private void UpdatePageContext(){
        string description = $"{DisplayStatus} · {IndexCount}";
        if(_pageSource is {} page&&!string.IsNullOrWhiteSpace(page.Text))description+=" · "+page.FullText;
        if(Restricted)description+=L10n.T(" · 受限模式", " · Restricted mode");
        description += $"\n{_memoryDetails}";
        if (!string.IsNullOrEmpty(ShortcutHint)) description += $"\n{ShortcutHint}";
        if(AccessibleDescription!=description){AccessibleDescription=description;_tips.SetToolTip(this,description);}
        Invalidate();
    }
    public AppStatusBar() : this(DiskAtlas.Infra.ProcessMemorySnapshot.Read, 2_000) { }

    internal AppStatusBar(Func<DiskAtlas.Infra.ProcessMemorySnapshot> readMemory, int interval)
    {
        _readMemory = readMemory;
        _memoryTimer = new() { Interval = interval };
        _memoryTimer.Tick += (_, _) => RefreshWorkingSet();
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 38;
        TabStop = false;
        AccessibleRole = AccessibleRole.StatusBar;
        AccessibleName = L10n.T("索引状态", "Index status");
        Name = "DiskAtlasStatusBar";
    }

    public string StatusText { get; set; } = L10n.T("正在准备索引…", "Preparing the index…");

    public IndexPhase Phase { get; set; } = IndexPhase.Idle;

    public long NodeCount { get; set; }

    private string IndexCount => L10n.IsEnglish ? $"{NodeCount:N0} indexed" : $"索引 {NodeCount:N0} 项";
    private string DisplayStatus => Paused ? L10n.T("已暂停 · ", "Paused · ") + StatusText : StatusText;

    public bool Restricted { get; set; }

    public bool Paused { get; set; }

    internal void SetMemorySampling(bool enabled)
    {
        if (IsDisposed || Disposing || _memoryTimer.Enabled == enabled) return;
        if (!enabled)
        {
            _memoryTimer.Stop();
            return;
        }
        RefreshWorkingSet();
        _memoryTimer.Start();
    }

    internal static (string Text, string Details) DescribeMemory(ProcessMemorySnapshot sample)
    {
        static string Format(long? bytes) => bytes is > 0 ? $"{bytes.Value / 1_048_576d:N1} MiB" : "—";
        string total = L10n.T("工作集 ", "Working set ") + Format(sample.WorkingSetBytes);
        long? resident = sample.PrivateWorkingSetBytes <= sample.WorkingSetBytes ? sample.PrivateWorkingSetBytes : null;
        string details = L10n.T("当前进程 PID ", "Current process PID ") + Environment.ProcessId + " · " + total
            + L10n.T("（含共享页）", " (includes shared pages)") + "\n"
            + L10n.T("专用工作集 ", "Private working set ") + Format(resident)
            + L10n.T(" · 专用提交量 ", " · Private commit ") + Format(sample.PrivateCommitBytes);
        return (total, details);
    }

    private void RefreshWorkingSet()
    {
        var (text, details) = DescribeMemory(_readMemory());
        if (WorkingSetText == text && _memoryDetails == details) return;
        WorkingSetText = text;
        _memoryDetails = details;
        UpdatePageContext();
    }

    public string ShortcutHint { get; set; } = L10n.T("Ctrl+K 搜索   Ctrl+, 设置   F5 同步", "Ctrl+K Search   Ctrl+, Settings   F5 Sync");

    public void Update(string status, IndexPhase phase, long nodes, bool restricted, bool paused)
    {
        StatusText = status;
        Phase = phase;
        NodeCount = nodes;
        Restricted = restricted;
        Paused = paused;

        UpdatePageContext();
    }

    private Color DotColor(Theme theme)
    {
        if (Paused)
        {
            return theme.Warning;
        }

        return Phase switch
        {
            IndexPhase.Idle => theme.Success,
            IndexPhase.Building or IndexPhase.Rebuilding or IndexPhase.Syncing or IndexPhase.DegradedScanning => theme.Primary,
            _ => theme.TextMuted,
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        int Px(int n) => Math.Max(1, (int)Math.Round(n * DeviceDpi / 96d));
        g.Clear(theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var edge = new Pen(theme.Border))
            g.DrawLine(edge, 0, 0, Width, 0);
        int pad = Px(14), left = pad, right = Width - pad, mid = Height / 2;
        PageInfoBounds=IndexInfoBounds=Rectangle.Empty;
        if (right <= left || Height < 4) return;
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix;
        Font font = theme.FontCaption;
        int TextW(string t) => Ui.MeasureWidth(t, font) + Px(2);
        int h = Math.Min(Math.Max(1, Height - Px(10)), Math.Max(Px(23), Ui.MeasureHeight(font) + Px(5)));
        int y = (Height - h) / 2;
        var dot = DotColor(theme);

        // Reserve from the right only if a whole item fits. No hard-coded pixel reserves:
        // verbose status messages, long index counts and 200% DPI cannot collide.
        string mem = WorkingSetText;
        string count = IndexCount;
        int memW = TextW(mem) + Px(4);
        int nodeW = TextW(count) + Px(25);
        string pageText=PageText.Replace("\r", " ").Replace("\n"," ");
        int pageMin=string.IsNullOrWhiteSpace(pageText)?0:Math.Min(TextW(pageText)+Px(30),Px(165));
        int restrictW = Restricted ? TextW(L10n.T("受限模式", "Restricted mode")) + Px(14) : 0;
        int minStatus = Px(155) + (Restricted ? restrictW + Px(8) : 0);
        int hintW = ShortcutHint.Length > 0 ? TextW(ShortcutHint) + Px(14) : 0;
        if (hintW > 0 && right - left > minStatus + nodeW + pageMin + memW + hintW + Px(64))
        {
            var hint = new Rectangle(right - hintW, y, hintW, h);
            using var fill = new SolidBrush(theme.SecondarySurface);
            Theme.FillRoundedRectangle(g, fill, hint, Px(5));
            TextRenderer.DrawText(g, ShortcutHint, font, Rectangle.Inflate(hint, -Px(6), 0),
                theme.TextSecondary, flags);
            right = hint.Left - Px(13);
        }
        if (memW > 0 && right - left > minStatus + nodeW + pageMin + memW + Px(32))
        {
            TextRenderer.DrawText(g, mem, font, new Rectangle(right - memW, y, memW, h),
                theme.TextMuted, flags);
            right -= memW + Px(14);
        }
        bool drawCount = nodeW > 0 && right - left > minStatus + nodeW + Px(12);
        int countReserve = drawCount ? nodeW + Px(10) : 0;
        if (Restricted && right - left > restrictW + Px(60))
        {
            var restricted = new Rectangle(left, y, restrictW, h);
            using var wash = new SolidBrush(theme.WarningSubtle);
            Theme.FillRoundedRectangle(g, wash, restricted, Px(5));
            TextRenderer.DrawText(g, L10n.T("受限模式", "Restricted mode"), font, Rectangle.Inflate(restricted, -Px(6), 0),
                theme.Warning, flags);
            left += restrictW + Px(8);
        }
        int glyph = Px(13), gap = Px(6), innerPad = Px(8), extra = glyph + gap + 2 * innerPad;
        int available = Math.Max(0, right - left - countReserve - Math.Min(pageMin,Math.Max(0,right-left-countReserve-Px(70))));
        string status = DisplayStatus;
        int width = Math.Min(available, TextW(status) + extra);
        if (width > 0)
        {
            var field = new Rectangle(left, y, width, h);
            using var wash = new SolidBrush(Theme.Blend(theme.Surface, dot, theme.IsDark ? .18 : .10));
            Theme.FillRoundedRectangle(g, wash, field, Math.Min(Px(10), field.Height / 2));
            using var rim = new Pen(Theme.Blend(theme.Border, dot, theme.IsDark ? .32 : .20));
            Theme.DrawRoundedRectangle(g, rim, Rectangle.Inflate(field, -1, -1), Math.Min(Px(9), field.Height / 2));
            if (width > extra)
            {
                int iconLeft = left + innerPad;
                var icon = new Rectangle(iconLeft, mid - glyph / 2, glyph, glyph);
                if (Paused)
                {
                    using var ink = new SolidBrush(dot);
                    g.FillRectangle(ink, icon.Left + glyph / 4, icon.Top + glyph / 4, Px(2), glyph / 2);
                    g.FillRectangle(ink, icon.Left + glyph / 2 + Px(1), icon.Top + glyph / 4, Px(2), glyph / 2);
                }
                else
                {
                    Icons.Draw(g, Phase == IndexPhase.Idle ? AppIcon.Check : AppIcon.Refresh, icon, dot,
                        Math.Max(1.3f, DeviceDpi / 70f));
                }
                TextRenderer.DrawText(g, status, font,
                    new Rectangle(icon.Right + gap, y, Math.Max(0, width - extra), h),
                    theme.TextPrimary, flags);
            }
        }
        if (drawCount)
        {
            int x = left + width + Px(10);
            int side = Px(14);
            Icons.Draw(g, AppIcon.Database, new Rectangle(x, mid - side / 2, side, side), theme.TextMuted, 1.4f);
            int tx = x + side + Px(5);
            TextRenderer.DrawText(g, count, font, new Rectangle(tx, y, Math.Min(TextW(count),Math.Max(0,right-tx)), h),
                theme.TextSecondary, flags);
            IndexInfoBounds=new Rectangle(x,y,Math.Max(0,Math.Min(right,tx+TextW(count))-x),h);
            int begin=IndexInfoBounds.Right+Px(12),remain=right-begin;
            if(pageMin>0 && remain>Px(28)){
                int iconW=Px(13);PageInfoBounds=new Rectangle(begin,y,Math.Min(remain,TextW(pageText)+iconW+Px(6)),h);
                Icons.Draw(g,_pageIcon,new Rectangle(begin,mid-iconW/2,iconW,iconW),theme.TextSecondary,1.5f);
                TextRenderer.DrawText(g,pageText,font,new Rectangle(begin+iconW+Px(5),y,Math.Max(0,PageInfoBounds.Width-iconW-Px(5)),h),theme.TextSecondary,flags);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing){_memoryTimer.Dispose();if(_pageSource!=null)_pageSource.ContextChanged-=UpdatePageContext;_tips.Dispose();}
        base.Dispose(disposing);
    }
}

public sealed class NoticeBar : Control
{
    private bool _hoverClose;
    private string _notice = string.Empty;

    public NoticeBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 38;
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = L10n.T("关闭提示", "Dismiss notice");
        AccessibleDefaultActionDescription = L10n.T("关闭", "Close");
    }

    public event Action? CloseRequested;

    public string Notice
    {
        get => _notice;
        set { _notice = value ?? string.Empty; AccessibleDescription = _notice; Invalidate(); }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new NoticeAccessibility(this);
    private void Dismiss() { if (Enabled) CloseRequested?.Invoke(); }
    private sealed class NoticeAccessibility(NoticeBar owner) : ControlAccessibleObject(owner)
    {
        public override void DoDefaultAction() => owner.Dismiss();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Space or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyData is not (Keys.Space or Keys.Enter)) return;
        e.Handled = e.SuppressKeyPress = true;
        CloseRequested?.Invoke();
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(CloseRect); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(CloseRect); }

    private Rectangle CloseRect
    {
        get
        {
            int size = 22;
            return new Rectangle(Width - size - 10, (Height - size) / 2, size, size);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool hover = CloseRect.Contains(e.Location);
        if (hover != _hoverClose)
        {
            _hoverClose = hover;
            Cursor = hover ? Cursors.Hand : Cursors.Default;
            Invalidate(CloseRect);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverClose = false;
        Cursor = Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && CloseRect.Contains(e.Location))
        {
            CloseRequested?.Invoke();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(theme.WarningSubtle);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (var borderPen = new Pen(theme.Border, 1f))
        {
            g.DrawLine(borderPen, 0, Height - 1, Width, Height - 1);
        }

        using (var anchor = new SolidBrush(theme.Warning))
        {
            g.FillRectangle(anchor, new Rectangle(0, 0, Math.Max(1, (int)Math.Round(3 * DeviceDpi / 96d)), Height - 1));
        }

        int pad = 14;
        var iconRect = new Rectangle(pad, (Height - 14) / 2, 14, 14);
        Icons.Draw(g, AppIcon.Warning, iconRect, theme.Warning, 1.6f);

        var textRect = new Rectangle(iconRect.Right + 10, 0, CloseRect.Left - iconRect.Right - 24, Height);
        TextRenderer.DrawText(g, Notice, theme.FontCaption, textRect,
            theme.Warning,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var close = CloseRect;
        if (_hoverClose || (Focused && ShowFocusCues))
        {
            using var brush = new SolidBrush(Theme.Alpha(theme.Warning, 28));
            Theme.FillRoundedRectangle(g, brush, close, 6);
        }

        using var pen = new Pen(theme.Warning, 1.6f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, close, theme.TextPrimary, theme.WarningSubtle);
        int inset = 7;
        g.DrawLine(pen, close.Left + inset, close.Top + inset, close.Right - inset, close.Bottom - inset);
        g.DrawLine(pen, close.Right - inset, close.Top + inset, close.Left + inset, close.Bottom - inset);
    }
}

public sealed class MetricCard : Control
{
    internal bool CompactSummary { get; set; }
    private readonly Animator _flash = new();
    private readonly Animator _hoverAnim = new();
    private string _value = "—";
    private bool Actionable => Cursor == Cursors.Hand;
    private double _hoverAmount;
    private double _flashAmount;

    public MetricCard()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = false;
    }

    public string Title { get; set; } = string.Empty;

    public string Hint { get; set; } = string.Empty;

    protected override void OnCursorChanged(EventArgs e)
    {
        base.OnCursorChanged(e);
        SetStyle(ControlStyles.Selectable, Actionable);
        TabStop = Actionable;
        AccessibleRole = Actionable ? AccessibleRole.PushButton : AccessibleRole.StaticText;
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new MetricAccessibility(this);
    private sealed class MetricAccessibility(MetricCard owner) : ControlAccessibleObject(owner)
    {
        public override string? DefaultAction => owner.Actionable ? L10n.T("打开", "Open") : null;
        public override void DoDefaultAction()
        {
            if (owner.Actionable && owner.Enabled) owner.OnClick(EventArgs.Empty);
        }
    }

    protected override bool IsInputKey(Keys keyData) =>
        (Actionable && keyData is Keys.Space or Keys.Enter) || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Actionable || e.KeyData is not (Keys.Space or Keys.Enter)) return;
        e.Handled = e.SuppressKeyPress = true;
        OnClick(EventArgs.Empty);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    public AppIcon Icon { get; set; } = AppIcon.File;

    public Color Accent { get; set; } = Color.Empty;

    public string Value
    {
        get => _value;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_value, next, StringComparison.Ordinal))
            {
                return;
            }

            _value = next;
            AccessibleName = Title + L10n.T("，", ", ") + next;
            AccessibleDescription = Hint;
            _flash.Play(0, 1, 240, v =>
            {
                _flashAmount = 1 - v;
                Invalidate();
            });
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverAnim.Play(_hoverAmount, 1, 120, v => { _hoverAmount = v; Invalidate(); });
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverAnim.Play(_hoverAmount, 0, 120, v => { _hoverAmount = v; Invalidate(); });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Parent?.BackColor ?? theme.Background);

        var accent = Accent.IsEmpty ? theme.Primary : Accent;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        var border = Focused && ShowFocusCues ? theme.BorderFocus : Theme.Blend(theme.Border, accent, _hoverAmount * .43);
        Theme.DrawCard(g, rect, theme.Surface, border, Theme.RadiusCard);
        if(CompactSummary)
        {
            // Two compact metric rows preserve chart/table space on narrower pages.
            int inset=Math.Max(8,LogicalToDeviceUnits(9)), titleH=Ui.MeasureHeight(theme.FontCaption);
            var flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter;
            Icons.Draw(g,Icon,new Rectangle(inset,4,16,titleH),accent,1.4f);
            TextRenderer.DrawText(g,Title,theme.FontCaption,new Rectangle(inset+22,4,Math.Max(1,Width-inset*2-22),titleH),
                theme.TextSecondary,flags);
            TextRenderer.DrawText(g,_value,theme.FontSubtitle,new Rectangle(inset,titleH+5,Math.Max(1,Width-inset*2),Math.Max(1,Height-titleH-10)),
                Theme.Blend(theme.TextPrimary,accent,_flashAmount*.65),flags);
            if(Actionable)Icons.Draw(g,AppIcon.ChevronRight,new Rectangle(Width-inset-15,5,13,titleH),accent,1.4f);
            return;
        }

        int pad = 14;
        int tile = 28;
        var tileRect = new Rectangle(pad, pad, tile, tile);
        using (var tileBrush = new SolidBrush(Theme.Alpha(accent, theme.IsDark ? 46 : 24)))
        {
            Theme.FillRoundedRectangle(g, tileBrush, tileRect, 8);
        }

        Icons.Draw(g, Icon, new Rectangle(tileRect.X + 6, tileRect.Y + 6, 16, 16), accent, 1.7f);

        int titleLeft = tileRect.Right + 9;
        int titleRoom = Math.Max(0, Width - titleLeft - pad);
        int stamp = tile - 4;
        if (titleRoom > Ui.MeasureWidth(Title, theme.FontCaption) + stamp + 18)
        {
            // Small edition mark, not a fabricated trend. Only interactive cards get an arrow.
            var mark = new Rectangle(Width - pad - stamp, tileRect.Y + 2, stamp, stamp);
            if (Actionable)
                Icons.Draw(g, AppIcon.ChevronRight, mark, theme.Primary, 1.55f);
            else
            {
                using var line = new Pen(Theme.Blend(theme.Surface, accent, .28), 1.2f);
                int x = mark.X + 2, mid = mark.Top + mark.Height / 2;
                for (int i = 0; i < 4; i++)
                    g.DrawLine(line, x + i * 4, mid - 2, x + i * 4 + 3, mid + 2);
            }
            titleRoom -= stamp + 8;
        }
        TextRenderer.DrawText(g, Title, theme.FontCaption,
            new Rectangle(titleLeft, tileRect.Y - 1, titleRoom, tile + 2),
            theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Icon row on top, hint at the bottom, value centered; always keep 14px before the hint.
        int hintH = Ui.MeasureHeight(theme.FontMicro);
        int hintTop = Height - pad - hintH;
        int valueHeight = Ui.MeasureHeight(theme.FontDisplay);

        int regionTop = tileRect.Bottom;
        int available = hintTop - regionTop - valueHeight;
        int valueTop = regionTop + Math.Max(8, available / 2);
        valueTop = Math.Min(valueTop, hintTop - 14 - valueHeight);
        valueTop = Math.Max(valueTop, regionTop + 4);

        var valueColor = Theme.Blend(theme.TextPrimary, accent, _flashAmount * 0.85);
        TextRenderer.DrawText(g, _value, theme.FontDisplay,
            new Rectangle(pad, valueTop, Width - pad * 2, valueHeight + 2), valueColor,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (Hint.Length > 0)
        {
            TextRenderer.DrawText(g, Hint, theme.FontMicro,
                new Rectangle(pad, hintTop, Width - pad * 2, hintH + 2),
                theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flash.Dispose();
            _hoverAnim.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Night edition custom client caption. Empty caption pixels are handed back
/// to the native form hit test; the buttons remain genuine keyboard/UIA buttons.</summary>
internal sealed class NightTitleBar : Panel
{
    private readonly Form _owner;
    private readonly CaptionButton? _theme, _min, _max, _close;
    private readonly ThemedToolTip _tips = new();
    private int Px(int n) => Math.Max(1,(int)Math.Round(n*DeviceDpi/96d));

    private readonly AppShell? _shell;
    private readonly string _title;
    internal event Action? AppearanceChanged;

    public NightTitleBar(Form owner, AppShell? shell, string title = "DiskAtlas")
    {
        _owner=owner; _shell=shell; _title=title; Name="NightTitleBar"; AccessibleName=title+L10n.T(" 窗口标题栏", " title bar");
        AccessibleRole=AccessibleRole.TitleBar; TabStop=false; DoubleBuffered=true; Dock=DockStyle.Top;
        SetStyle(ControlStyles.ResizeRedraw,true);
        if (_shell is not null)
        {
            _theme = Make("CaptionTheme",L10n.T("切换外观", "Switch theme"),0,() =>
            {
                _shell.SetAppearanceMode(NextMode(_shell.Config.Theme));
                AppearanceChanged?.Invoke();
            });
            _theme.AccessibleRole = AccessibleRole.PushButton;
        }
        if (owner.ControlBox)
        {
            if (owner.MinimizeBox)
                _min = Make("CaptionMinimize",L10n.T("最小化", "Minimize"),1,()=> owner.WindowState=FormWindowState.Minimized);
            if (owner.MaximizeBox)
                _max = Make("CaptionMaximize",L10n.T("最大化", "Maximize"),2,()=>owner.WindowState = owner.WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal : FormWindowState.Maximized);
            _close = Make("CaptionClose",L10n.T("关闭", "Close"),3,owner.Close);
        }
        RefreshChrome();
    }

    private static string NextMode(string mode) => mode switch { "Light" => "Dark", "Dark" => "System", _ => "Light" };
    private static string ModeLabel(string mode) => mode switch { "Light" => L10n.T("浅色", "Light"), "Dark" => L10n.T("深色", "Dark"), _ => L10n.T("跟随系统", "System") };

    private void SyncAppearance()
    {
        if (_shell is null || _theme is null) return;
        string mode = _shell.Config.Theme;
        _theme.AppearanceMode = mode;
        string state = ModeLabel(mode);
        if (mode is not ("Light" or "Dark")) state += _shell.Theme.IsDark ? L10n.T("（深色）", " (dark)") : L10n.T("（浅色）", " (light)");
        string next = L10n.T("切换到", "Switch to ") + ModeLabel(NextMode(mode));
        _theme.AccessibleName = _theme.Text = L10n.T("外观：", "Theme: ") + state;
        _theme.AccessibleDescription = next + L10n.T("。顺序：跟随系统、浅色、深色。", ". Cycles through System, Light, and Dark.");
        _tips.SetToolTip(_theme, _theme.AccessibleName + L10n.T("；单击", " · ") + next);
    }

    private CaptionButton Make(string id,string name,int kind,Action click)
    {
        var button=new CaptionButton(kind) {Name=id,AccessibleName=name,Text=name,TabIndex=kind,FlatStyle=FlatStyle.Flat};
        button.FlatAppearance.BorderSize=0;
        button.Click+=(_,_)=>click(); Controls.Add(button); _tips.SetToolTip(button,name);
        return button;
    }

    internal bool IsMaxPoint(Point clientPoint) => _max is not null && _max.Bounds.Contains(clientPoint);
    internal void TrackMax(bool hot)
    {
        if(_max is null || _max.NonClientHover==hot) return;
        _max.NonClientHover=hot; _max.Invalidate();
    }
    internal void RefreshChrome()
    {
        if (IsDisposed) return;
        var theme=Theme.Current;
        BackColor=theme.Background;
        Height=Px(48);
        if (_max != null)
        {
            bool zoom = _owner.WindowState == FormWindowState.Maximized;
            _max.AccessibleName = _max.Text = zoom ? L10n.T("还原", "Restore") : L10n.T("最大化", "Maximize");
            _max.Zoomed = zoom;
            _tips.SetToolTip(_max, _max.Text);
        }

        SyncAppearance();
        PerformLayout(); Invalidate(true);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_close is null) return;
        int lane=Math.Max(1,Height-1),w=Px(34),h=Math.Min(lane,Px(34)), x=Width-Px(8);
        foreach (var b in new[]{_close,_max,_min,_theme})
        {
            if (b is null) continue;
            x-=w; b.SetBounds(x,(lane-h)/2,w,h); x-=Px(1);
        }
    }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x84){m.Result=(IntPtr)(-1);return;} // HTTRANSPARENT: parent resolves drag/edges
        base.WndProc(ref m);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics; var t=Theme.Current; g.Clear(BackColor);
        int lane=Math.Max(1,Height-1),s=Px(28), x=Px(12), y=(lane-s)/2;
        // Same embedded icon as the PE, taskbar, Alt-Tab and tray; choose a size-appropriate
        // frame from its original multi-resolution ICO, rather than inventing a second brand.
        g.DrawIcon(Ui.AppIcon(),new Rectangle(x,y,s,s));
        x+=s+Px(10);
        const TextFormatFlags flags=TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding|
            TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix;
        int edgeX = (_theme ?? _min ?? _max ?? _close)?.Left ?? Width;
        int word = Math.Max(1, edgeX - x - Px(10));
        TextRenderer.DrawText(g,_title,t.FontSubtitle,new Rectangle(x,0,word,lane),t.TextPrimary,flags | TextFormatFlags.EndEllipsis);
        // Intentionally one brand only; no edition subtitle, divider or faux center handle.
        using var edge=new Pen(t.Border);
        g.DrawLine(edge,0,Height-1,Width,Height-1);
    }
    protected override void Dispose(bool disposing){if(disposing){_tips.Dispose();}base.Dispose(disposing);}
    private sealed class CaptionButton(int kind) : Button
    {
        internal bool Zoomed, NonClientHover;
        internal string AppearanceMode="System";
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (kind==0 && keyData==Keys.Enter) { PerformClick(); return true; }
            return base.ProcessDialogKey(keyData);
        }
        private bool _hover;
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);_hover=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);_hover=false;Invalidate();}
        protected override void WndProc(ref Message m)
        {
            if (kind==2 && m.Msg==0x84) {m.Result=(IntPtr)(-1);return;}
            base.WndProc(ref m);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics; var t=Theme.Current; var back=Parent?.BackColor??t.Surface;
            g.Clear(back); bool hot=_hover||NonClientHover||(Focused&&ShowFocusCues);
            if(hot){using var b=new SolidBrush(kind==3 ? t.Danger:t.SidebarHover);
                Theme.FillRoundedRectangle(g,b,ClientRectangle,Math.Max(1,(int)Math.Round(7*DeviceDpi/96d)));}
            var ink=kind==3 && hot ? Color.White : t.TextSecondary;
            var save=g.Save(); g.TranslateTransform(Width/2f,Height/2f);
            float sc=DeviceDpi/96f;g.ScaleTransform(sc,sc);g.SmoothingMode=SmoothingMode.AntiAlias;
            using var pen=new Pen(ink,1.3f){StartCap=LineCap.Round,EndCap=LineCap.Round};
            if(kind==0)
            {
                if(AppearanceMode=="Light")
                {
                    g.DrawEllipse(pen,-3f,-3f,6f,6f);
                    for(int i=0;i<8;i++)
                    {
                        double a=i*Math.PI/4;float cx=(float)Math.Cos(a),cy=(float)Math.Sin(a);
                        g.DrawLine(pen,4.8f*cx,4.8f*cy,6.5f*cx,6.5f*cy);
                    }
                }
                else if(AppearanceMode=="Dark")
                {
                    using var moon=new GraphicsPath();
                    moon.AddBezier(-1.3f,-6.1f,-8.2f,-4.8f,-8.0f,4.3f,-2.2f,6.1f);
                    moon.AddBezier(-2.2f,6.1f,1.5f,7f,5.3f,4.8f,6f,1.2f);
                    moon.AddBezier(6f,1.2f,.9f,3.6f,-4.8f,-.8f,-1.3f,-6.1f);
                    moon.CloseFigure();g.DrawPath(pen,moon);
                }
                else
                {
                    // Screen + stand = follows Windows. The screen light changes with the actual OS palette.
                    g.DrawRectangle(pen,-6.2f,-4.8f,12.4f,8.4f);
                    g.DrawLine(pen,0,3.6f,0,5.8f);g.DrawLine(pen,-3,6,3,6);
                    using var screen=new SolidBrush(t.IsDark?t.Primary:t.PrimaryPressed);
                    g.FillRectangle(screen,-4.0f,-2.6f,8.0f,1.8f);
                }
            }
            else if(kind==1)g.DrawLine(pen,-5,0,5,0);
            else if(kind==2 && !Zoomed)g.DrawRectangle(pen,-4.5f,-4.5f,9,9);
            else if(kind==2){g.DrawLines(pen,new[]{new PointF(-2,-5),new PointF(5,-5),new PointF(5,2)});g.DrawRectangle(pen,-5,-2,7,7);}
            else{g.DrawLine(pen,-4.5f,-4.5f,4.5f,4.5f);g.DrawLine(pen,4.5f,-4.5f,-4.5f,4.5f);}
            g.Restore(save);
            if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-2,-2),t.BorderFocus,back);
        }
    }
}