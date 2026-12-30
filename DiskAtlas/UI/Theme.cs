using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DiskAtlas.UI;

public sealed class Theme
{
    public string Name { get; set; } = "Dark";

    public Color Background { get; set; }
    public Color Surface { get; set; }
    public Color SecondarySurface { get; set; }
    public Color SurfaceHover { get; set; }

    /// <summary>Darker than the card surface, so white or transparent images keep an edge.</summary>
    public Color ImageCanvas { get; set; }

    /// <summary>One step darker than Border; input hover and card separation.</summary>
    public Color BorderStrong { get; set; }

    public Color Border { get; set; }
    public Color BorderFocus { get; set; }

    public Color TextPrimary { get; set; }
    public Color TextSecondary { get; set; }
    public Color TextMuted { get; set; }

    public Color Primary { get; set; }
    public Color PrimaryHover { get; set; }
    public Color PrimaryPressed { get; set; }

    /// <summary>Solid primary fills; white label text stays at AA contrast in both themes.</summary>
    public Color PrimarySolid { get; set; }
    public Color PrimarySolidHover { get; set; }
    public Color PrimarySolidPressed { get; set; }
    public Color PrimarySubtle { get; set; }
    public Color PrimarySubtleStrong { get; set; }
    public Color Danger { get; set; }
    public Color DangerSubtle { get; set; }
    public Color Warning { get; set; }
    public Color WarningSubtle { get; set; }
    public Color Success { get; set; }
    public Color SuccessSubtle { get; set; }

    public Color Sidebar { get; set; }
    public Color SidebarBorder { get; set; }
    public Color SidebarHover { get; set; }
    public Color SidebarText { get; set; }
    public Color SidebarMuted { get; set; }

    public Color RowHover { get; set; }
    public Color HeaderSurface { get; set; }

    public Color HighlightBack { get; set; }

    public Color HighlightText { get; set; }

    public Color Hairline => Blend(Surface, Primary, 0.07);

    // Aliases kept for existing call sites.
    public Color Back { get => Background; set => Background = value; }
    public Color Control { get => Surface; set => Surface = value; }
    public Color PanelBack { get => SecondarySurface; set => SecondarySurface = value; }
    public Color Text { get => TextPrimary; set => TextPrimary = value; }
    public Color TextDim { get => TextSecondary; set => TextSecondary = value; }
    public Color Accent { get => Primary; set => Primary = value; }
    public Color GridBack { get => Surface; set => Surface = value; }
    public Color GridAlternate { get => SecondarySurface; set => SecondarySurface = value; }
    public Color GridHeader { get => HeaderSurface; set => HeaderSurface = value; }
    public Color Selection { get => PrimarySubtle; set => PrimarySubtle = value; }
    public Color Highlight { get => Warning; set => Warning = value; }
    public Color Ok { get => Success; set => Success = value; }
    public Color Warn { get => Warning; set => Warning = value; }

    public const int Space1 = 4;
    public const int Space2 = 8;
    public const int Space3 = 12;
    public const int Space4 = 16;
    public const int Space5 = 20;
    public const int Space6 = 24;
    public const int Space8 = 32;

    public const int RadiusControl = 6;
    public const int RadiusCard = 8;
    public const int RadiusOverlay = 14;
    public const int RadiusPill = 999;

    public const int ControlHeight = 32;
    public const int ControlHeightLarge = 38;
    public const int RowHeightDefault = 34;
    public const int HeaderHeight = 34;

    public Font FontMicro { get; set; } = CreateFont("Microsoft YaHei UI", 8f);
    public Font FontCaption { get; set; } = CreateFont("Microsoft YaHei UI", 8.5f);
    public Font FontBody { get; set; } = CreateFont("Microsoft YaHei UI", 9.5f);
    public Font FontBodyMedium { get; set; } = CreateFont("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
    public Font FontSubtitle { get; set; } = CreateFont("Microsoft YaHei UI", 11f, FontStyle.Bold);
    public Font FontTitle { get; set; } = CreateFont("Microsoft YaHei UI", 13.5f, FontStyle.Bold);
    public Font FontDisplay { get; set; } = CreateFont("Microsoft YaHei UI", 16.5f, FontStyle.Bold);
    public Font FontCode { get; set; } = CreateFont("Consolas", 9f);

    public Font Font { get => FontBody; set => FontBody = value; }

    /// <summary>GDI font handles convert points to pixels at the primary screen DPI, so point sizes are
    /// pre-multiplied to keep physical size equal across monitors with different scaling.</summary>
    private static readonly float DefaultDpi = ResolveDefaultDpi();

    /// <summary>Primary screen DPI; GDI font handles convert points at this value.</summary>
    public static float BaseDpi => DefaultDpi;

    public static float FontScale { get; private set; } = 1f;

    private float _fontScale = 1f;

    private static float ResolveDefaultDpi()
    {
        try
        {
            using var desktop = Graphics.FromHwnd(IntPtr.Zero);
            return desktop.DpiX > 0 ? desktop.DpiX : 96f;
        }
        catch
        {
            return 96f;
        }
    }

    /// <summary>Rebuilds fonts and drops the measurement cache when the monitor DPI changes.</summary>
    public static void SetDpi(int dpi)
    {
        if (dpi <= 0)
        {
            return;
        }

        float scale = dpi / DefaultDpi;
        if (Math.Abs(scale - FontScale) < 0.001f)
        {
            return;
        }

        FontScale = scale;
        Current.RebuildFonts(scale);
        TextMetrics.Invalidate();
    }

    /// <summary>Creates a font at the current scale, for sizes outside the token ramp.</summary>
    public static Font MakeFont(string family, float points, FontStyle style = FontStyle.Regular)
        => CreateFont(family, points * FontScale, style);

    private static bool _fontRetryExhausted;

    /// <summary>
    /// GDI+ font creation can fail transiently when the session is short of desktop heap or commit,
    /// so retry briefly, then fall back through other installed families and the stock GDI font.
    /// </summary>
    public static Font CreateFont(string family, float points, FontStyle style = FontStyle.Regular)
    {
        Exception? failure = null;
        int attempts = _fontRetryExhausted ? 1 : 4;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (TryCreateFont(family, points, style, out failure) is { } preferred)
            {
                return preferred;
            }

            if (attempt + 1 < attempts)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
        }

        foreach (string fallback in family.Equals("Consolas", StringComparison.OrdinalIgnoreCase)
                     ? new[] { "Courier New", "Microsoft YaHei UI", "Segoe UI" }
                     : new[] { "Microsoft YaHei", "Segoe UI", "Arial" })
        {
            if (TryCreateFont(fallback, points, style, out _) is { } available)
            {
                return available;
            }
        }

        try
        {
            Font system = SystemFonts.MessageBoxFont;
            if (system is not null)
            {
                var familyFromSystem = system.FontFamily;
                FontStyle resolved = familyFromSystem.IsStyleAvailable(style) ? style : FontStyle.Regular;
                return new Font(familyFromSystem, points, resolved);
            }
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException)
        {
        }

        try
        {
            IntPtr stock = GetStockObject(17); // DEFAULT_GUI_FONT
            if (stock != IntPtr.Zero)
            {
                using var nativeFont = Font.FromHfont(stock);
                return new Font(nativeFont.FontFamily, points, style);
            }
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException)
        {
        }

        try
        {
            using var generic = FontFamily.GenericSansSerif;
            return new Font(generic, points, style);
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException)
        {
            _fontRetryExhausted = true;
            throw failure ?? ex;
        }
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    private static Font? TryCreateFont(string family, float points, FontStyle style, out Exception? failure)
    {
        try
        {
            failure = null;
            return new Font(family, points, style);
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException)
        {
            failure = ex;
            return null;
        }
    }

    private readonly Dictionary<float,Font[]> _fontSets = new();

    private void RebuildFonts(float scale)
    {
        if (Math.Abs(scale - _fontScale) < 0.001f)
        {
            return;
        }

        if (_fontSets.Count < 8)
            _fontSets[_fontScale]=[FontMicro,FontCaption,FontBody,FontBodyMedium,FontSubtitle,FontTitle,FontDisplay,FontCode];
        if (_fontSets.TryGetValue(scale,out var set))
        {
            FontMicro=set[0]; FontCaption=set[1]; FontBody=set[2]; FontBodyMedium=set[3];
            FontSubtitle=set[4]; FontTitle=set[5]; FontDisplay=set[6]; FontCode=set[7];
            _fontScale=scale;
            return;
        }
        float ratio = scale / _fontScale;
        FontMicro = Rescale(FontMicro, ratio);
        FontCaption = Rescale(FontCaption, ratio);
        FontBody = Rescale(FontBody, ratio);
        FontBodyMedium = Rescale(FontBodyMedium, ratio);
        FontSubtitle = Rescale(FontSubtitle, ratio);
        FontTitle = Rescale(FontTitle, ratio);
        FontDisplay = Rescale(FontDisplay, ratio);
        FontCode = Rescale(FontCode, ratio);
        _fontScale = scale;
    }

    private static Font Rescale(Font font, float ratio)
        => CreateFont(font.Name, font.SizeInPoints * ratio, font.Style);

    public bool IsDark => Name.Equals("Dark", StringComparison.OrdinalIgnoreCase);

    public static Theme Dark() => new()
    {
        Name = "Dark",
        Background = Color.FromArgb(14, 20, 32),
        Surface = Color.FromArgb(22, 30, 46),
        SecondarySurface = Color.FromArgb(29, 38, 56),
        ImageCanvas = Color.FromArgb(17, 24, 39),
        SurfaceHover = Color.FromArgb(36, 48, 68),
        Border = Color.FromArgb(38, 50, 71),
        BorderStrong = Color.FromArgb(58, 74, 99),
        BorderFocus = Color.FromArgb(91, 141, 239),
        TextPrimary = Color.FromArgb(232, 238, 249),
        TextSecondary = Color.FromArgb(169, 182, 204),
        TextMuted = Color.FromArgb(124, 138, 163),
        Primary = Color.FromArgb(91, 141, 239),
        PrimaryHover = Color.FromArgb(122, 165, 245),
        PrimaryPressed = Color.FromArgb(74, 120, 208),
        PrimarySolid = Color.FromArgb(91, 141, 239),
        PrimarySolidHover = Color.FromArgb(122, 165, 245),
        PrimarySolidPressed = Color.FromArgb(74, 120, 208),
        PrimarySubtle = Color.FromArgb(27, 42, 71),
        PrimarySubtleStrong = Color.FromArgb(34, 53, 90),
        Danger = Color.FromArgb(240, 121, 139),
        DangerSubtle = Color.FromArgb(58, 31, 39),
        Warning = Color.FromArgb(240, 180, 91),
        WarningSubtle = Color.FromArgb(51, 41, 26),
        Success = Color.FromArgb(79, 178, 134),
        SuccessSubtle = Color.FromArgb(22, 48, 42),
        Sidebar = Color.FromArgb(22, 30, 46),
        SidebarBorder = Color.FromArgb(38, 50, 71),
        SidebarHover = Color.FromArgb(36, 48, 68),
        SidebarText = Color.FromArgb(232, 238, 249),
        SidebarMuted = Color.FromArgb(169, 182, 204),
        RowHover = Color.FromArgb(36, 48, 68),
        HeaderSurface = Color.FromArgb(29, 38, 56),
        HighlightBack = Color.FromArgb(51, 41, 26),
        HighlightText = Color.FromArgb(240, 180, 91),
    };

    public static Theme Light() => new()
    {
        Name = "Light",
        Background = Color.FromArgb(242, 245, 250),
        Surface = Color.FromArgb(255, 255, 255),
        SecondarySurface = Color.FromArgb(238, 242, 248),
        ImageCanvas = Color.FromArgb(232, 237, 245),
        SurfaceHover = Color.FromArgb(228, 234, 244),
        Border = Color.FromArgb(216, 224, 236),
        BorderStrong = Color.FromArgb(182, 195, 214),
        BorderFocus = Color.FromArgb(61, 111, 216),
        TextPrimary = Color.FromArgb(22, 32, 47),
        TextSecondary = Color.FromArgb(74, 90, 114),
        TextMuted = Color.FromArgb(122, 137, 161),
        Primary = Color.FromArgb(61, 111, 216),
        PrimaryHover = Color.FromArgb(47, 95, 196),
        PrimaryPressed = Color.FromArgb(41, 83, 168),
        PrimarySolid = Color.FromArgb(61, 111, 216),
        PrimarySolidHover = Color.FromArgb(47, 95, 196),
        PrimarySolidPressed = Color.FromArgb(41, 83, 168),
        PrimarySubtle = Color.FromArgb(227, 236, 252),
        PrimarySubtleStrong = Color.FromArgb(207, 224, 250),
        Danger = Color.FromArgb(194, 65, 91),
        DangerSubtle = Color.FromArgb(251, 228, 233),
        Warning = Color.FromArgb(169, 112, 26),
        WarningSubtle = Color.FromArgb(253, 241, 220),
        Success = Color.FromArgb(46, 139, 99),
        SuccessSubtle = Color.FromArgb(225, 243, 234),
        Sidebar = Color.FromArgb(255, 255, 255),
        SidebarBorder = Color.FromArgb(216, 224, 236),
        SidebarHover = Color.FromArgb(228, 234, 244),
        SidebarText = Color.FromArgb(22, 32, 47),
        SidebarMuted = Color.FromArgb(74, 90, 114),
        RowHover = Color.FromArgb(228, 234, 244),
        HeaderSurface = Color.FromArgb(228, 234, 244),
        HighlightBack = Color.FromArgb(253, 241, 220),
        HighlightText = Color.FromArgb(169, 112, 26),
    };

    /// <summary>Fallback theme for painted controls without an AppShell.</summary>
    public static Theme Current { get; private set; } = FromName("System");

    public static Theme FromName(string name, Font? font = null)
    {
        var theme = name switch
        {
            "Dark" => Dark(),
            "Light" => Light(),
            _ => SystemIsLight() ? Light() : Dark(),
        };
        if (font is not null)
        {
            theme.FontBody = font;
        }

        // Apply the current monitor's font scale, or a theme switch resets sizes after moving screens.
        theme.RebuildFonts(FontScale);
        return theme;
    }

    public static Theme SetCurrent(string name)
    {
        Current = FromName(name);
        // A theme switch rebuilds every font, so the measurement cache must be dropped too.
        TextMetrics.Invalidate();
        NativeScrollbars.RefreshOpen();
        return Current;
    }

    public static bool SystemIsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            object? value = key?.GetValue("AppsUseLightTheme");
            if (value is int number)
            {
                return number > 0;
            }
        }
        catch
        {
        }

        return false;
    }


    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    /// <summary>Applies dark title bar, Win11 rounding and border color to native frames.</summary>
    public void ApplyFormWindowAttributes(Form form)
    {
        NativeScrollbars.AttachTree(form);
        if (!form.IsHandleCreated)
        {
            return;
        }

        try
        {
            int darkMode = IsDark ? 1 : 0;
            Native.Win32.DwmSetWindowAttribute(form.Handle, Native.Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
            int corners = Native.Win32.DWMWCP_ROUNDED;
            Native.Win32.DwmSetWindowAttribute(form.Handle, Native.Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
        }
        catch
        {
        }

        // These three attributes need Windows 11 22H2+; failures leave the default look.
        TrySetColor(form.Handle, DWMWA_CAPTION_COLOR, Surface);
        TrySetColor(form.Handle, DWMWA_BORDER_COLOR, Border);
        TrySetColor(form.Handle, DWMWA_TEXT_COLOR, TextPrimary);
    }

    private static void TrySetColor(IntPtr handle, int attribute, Color color)
    {
        try
        {
            int value = color.R | (color.G << 8) | (color.B << 16);
            Native.Win32.DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }
        catch
        {
        }
    }

    public void Apply(Control root)
    {
        ApplyCore(root);
        NormalizeLabelBackgrounds(root);
    }

    /// <summary>Re-syncs label back colors from the parent: pages recolor containers after the first
    /// pass, which would leave labels on stale colors.</summary>
    private void NormalizeLabelBackgrounds(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is Label)
            {
                child.BackColor = child.Parent?.BackColor ?? Background;
            }

            NormalizeLabelBackgrounds(child);
        }
    }

    private void ApplyCore(Control root)
    {
        root.Font = FontBody;
        root.ForeColor = TextPrimary;

        if (root is Form form)
        {
            form.BackColor = Background;
            ApplyFormWindowAttributes(form);
        }
        else if (root is SplitContainer split)
        {
            split.BackColor = Background;
            split.Panel1.BackColor = Background;
            split.Panel2.BackColor = Background;
        }
        else if (root is StatusStrip or MenuStrip or ToolStrip)
        {
            root.BackColor = Surface;
        }
        else if (root is ListView or DataGridView or ListBox or TextBoxBase or RichTextBox)
        {
            root.BackColor = Surface;
        }
        else if (root is Panel)
        {
            root.BackColor = Background;
        }
        else if (root is Label)
        {
            // Labels inherit the parent's color; a flat Surface fill left white patches in toolbars.
            root.BackColor = root.Parent?.BackColor ?? Background;
        }
        else if (root is UserControl)
        {
            // Page bodies use the canvas color, not the card surface.
            root.BackColor = Background;
        }
        else
        {
            root.BackColor = Surface;
        }

        if (root is StatusStrip status)
        {
            foreach (ToolStripItem item in status.Items)
            {
                item.ForeColor = TextSecondary;
                item.BackColor = Surface;
            }
        }

        if (root is MenuStrip menu)
        {
            foreach (ToolStripItem item in menu.Items)
            {
                item.ForeColor = TextPrimary;
                item.BackColor = Surface;
            }
        }

        if (root is ToolStrip strip)
        {
            strip.Renderer = new StripRenderer(Surface, Border, TextPrimary, TextSecondary);
            foreach (ToolStripItem item in strip.Items)
            {
                item.ForeColor = TextPrimary;
                item.BackColor = Surface;
            }
        }

        foreach (Control child in root.Controls)
        {
            ApplyCore(child);
        }
    }


    public static GraphicsPath CreateRoundedPath(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }

        int d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        int r = rect.Right;
        int b = rect.Bottom;

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(r - d, rect.Y, d, d, 270, 90);
        path.AddArc(r - d, b - d, d, d, 0, 90);
        path.AddArc(rect.X, b - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRoundedRectangle(Graphics g, Brush brush, Rectangle rect, int radius)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var path = CreateRoundedPath(rect, radius);
        g.FillPath(brush, path);
    }

    /// <summary>Draws a rounded border. A 1px pen straddles the path, so the rect is inset with
    /// PixelOffsetMode.Half to avoid a dark fringe in the dark theme.</summary>
    public static void DrawRoundedRectangle(Graphics g, Pen pen, Rectangle rect, int radius)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingQuality = CompositingQuality.GammaCorrected;

        var previous = pen.Alignment;
        try
        {
            pen.Alignment = PenAlignment.Inset;
            using var path = CreateRoundedPath(rect, radius);
            g.DrawPath(pen, path);
        }
        finally
        {
            pen.Alignment = previous;
        }
    }

    public static void DrawCard(Graphics g, Rectangle rect, Color fill, Color border, int radius = RadiusCard)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using (var brush = new SolidBrush(fill))
        {
            FillRoundedRectangle(g, brush, rect, radius);
        }

        using var pen = new Pen(border, 1f);
        DrawRoundedRectangle(g, pen, new Rectangle(rect.X, rect.Y, rect.Width - 1, rect.Height - 1), radius);
    }

    public void DrawBadge(Graphics g, string text, Rectangle bounds, Color bg, Color fg, Font? font = null)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(bg);
        FillRoundedRectangle(g, brush, bounds, bounds.Height / 2);
        TextRenderer.DrawText(g, text, font ?? FontCaption, bounds, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    public static Color Alpha(Color color, int alpha) =>
        Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

    public static Color Blend(Color from, Color to, double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return Color.FromArgb(
            (int)Math.Round(from.A + (to.A - from.A) * t),
            (int)Math.Round(from.R + (to.R - from.R) * t),
            (int)Math.Round(from.G + (to.G - from.G) * t),
            (int)Math.Round(from.B + (to.B - from.B) * t));
    }

    private sealed class StripRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color _back;
        private readonly Color _border;
        private readonly Color _text;
        private readonly Color _textDim;

        public StripRenderer(Color back, Color border, Color text, Color textDim)
        {
            _back = back;
            _border = border;
            _text = text;
            _textDim = textDim;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(_back);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(_border);
            e.Graphics.DrawLine(pen, 0, e.AffectedBounds.Bottom - 1, e.AffectedBounds.Width, e.AffectedBounds.Bottom - 1);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? _text : _textDim;
            base.OnRenderItemText(e);
        }
    }
}

internal static class NativeScrollbars
{
    private sealed class Registration
    {
        internal nint Handle;
        internal bool Dark, Bound;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, Registration> Seen = new();
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint hwnd, string? scheme, string? classes);
    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(nint hwnd, nint rect, nint region, uint flags);

    // No owner drawing or input interception; native scrollbar hit targets, repeat and UIA stay intact.
    internal static void AttachTree(Control root)
    {
        if (root.IsDisposed || root.Disposing) return;
        var item = Seen.GetOrCreateValue(root);
        if (!item.Bound)
        {
            item.Bound = true;
            if (root is ScrollableControl or DataGridView || root.HasChildren)
                root.ControlAdded += ChildAdded;
            if (root is ScrollBar or ListBox or ListView or TreeView or TextBoxBase or ScrollableControl)
            {
                root.HandleCreated += HandleReady;
                root.HandleDestroyed += HandleGone;
                root.SystemColorsChanged += HandleReady;
            }
        }
        ApplyOne(root, item);
        foreach (Control child in root.Controls) AttachTree(child);
    }

    internal static void RefreshOpen()
    {
        // Only for explicit appearance changes; no timer or global event hook.
        foreach (Form form in Application.OpenForms)
            if (!form.InvokeRequired && Seen.TryGetValue(form, out _)) AttachTree(form);
    }

    private static void ChildAdded(object? sender, ControlEventArgs e) { if (e.Control is { } child) AttachTree(child); }
    private static void HandleReady(object? sender, EventArgs e)
    {
        if (sender is Control c && Seen.TryGetValue(c, out var item)) ApplyOne(c, item);
    }
    private static void HandleGone(object? sender, EventArgs e)
    {
        if (sender is Control c && Seen.TryGetValue(c, out var item)) { item.Handle = 0; item.Dark = false; }
    }

    private static void ApplyOne(Control c, Registration item)
    {
        if (!c.IsHandleCreated || c.IsDisposed || c.Disposing) return; // never realize a hidden page for theming
        bool scrollHost = c is ScrollBar or ListBox or ListView or TreeView
            or TextBoxBase { Multiline: true } or ScrollableControl { AutoScroll: true };
        if (!scrollHost) return;
        bool dark = Theme.Current.IsDark && Application.RenderWithVisualStyles && !SystemInformation.HighContrast;
        nint hwnd = c.Handle;
        if (item.Handle == hwnd && item.Dark == dark) return;
        bool previous = item.Handle == hwnd && item.Dark;
        item.Handle = hwnd;
        item.Dark = dark; // SetWindowTheme can synchronously deliver WM_THEMECHANGED.
        if (!dark && !previous) return;
        // Optional per-HWND association; unsupported themes stay native, no private uxtheme ordinals.
        if (SetWindowTheme(hwnd, dark ? "DarkMode_Explorer" : null, null) < 0)
        {
            item.Dark = previous;
            return;
        }
        RedrawWindow(hwnd, 0, 0, 0x0001 | 0x0400); // INVALIDATE | FRAME (also handles nonclient bars)
    }
}
