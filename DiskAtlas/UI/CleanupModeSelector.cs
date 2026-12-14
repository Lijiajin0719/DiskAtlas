namespace DiskAtlas.UI;

/// <summary>Cleanup page modes; Rules is the default.</summary>
internal enum CleanupMode
{
    Rules = 0,
    Projects = 1,
    Orphans = 2,
    EmptyFolders = 3,
    RecycleBin = 4,
    Privacy = 5,
}

/// <summary>Custom-painted segmented selector; all metrics derive from DeviceDpi.</summary>
internal sealed class CleanupModeSelector : Control
{
    private readonly (CleanupMode Mode, string Text)[] Segments =
    {
        (CleanupMode.Rules, L10n.T("规则清理", "Rules")),
        (CleanupMode.Projects, L10n.T("项目占用", "Projects")),
        (CleanupMode.Orphans, L10n.T("安装残留", "Leftovers")),
        (CleanupMode.EmptyFolders, L10n.T("空文件夹", "Empty folders")),
        (CleanupMode.RecycleBin, L10n.T("回收站", "Recycle Bin")),
        (CleanupMode.Privacy, L10n.T("敏感自查", "Privacy")),
    };

    private Theme _theme = Theme.Current;
    private int _selected;
    private int _hover = -1;
    private Rectangle[] _rects = Array.Empty<Rectangle>();

    public event Action<CleanupMode>? SelectionChanged;

    public CleanupModeSelector()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 32;
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
        AccessibleRole = AccessibleRole.PageTabList;
        AccessibleName = L10n.T("清理模式", "Cleanup mode");
    }

    /// <summary>Stretch segments across the track (default true); the track then aligns with the page content edges.</summary>
    public bool Stretch { get; set; } = true;

    public CleanupMode SelectedMode => Segments[Math.Clamp(_selected, 0, Segments.Length - 1)].Mode;

    public void SetSelected(CleanupMode mode, bool raise = false)
    {
        int index = Array.FindIndex(Segments, s => s.Mode == mode);
        if (index < 0 || _selected == index)
        {
            return;
        }

        _selected = index;
        Invalidate();
        if (raise)
        {
            SelectionChanged?.Invoke(mode);
        }
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = theme.Background;
        Invalidate();
    }

    private float S => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    /// <summary>Width for the current DPI and font, for parent layout.</summary>
    public int PreferredWidth
    {
        get
        {
            float s = S;
            int pad = (int)Math.Round(10 * s);
            int gap = (int)Math.Round(2 * s);
            int width = (int)Math.Round(8 * s) * 2;
            for (int i = 0; i < Segments.Length; i++)
            {
                width += TextMetrics.Width(Segments[i].Text, _theme.FontBodyMedium, noPadding: false) + pad * 2;
                if (i < Segments.Length - 1)
                {
                    width += gap;
                }
            }

            return width;
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = S;
        int pad = (int)Math.Round(10 * s);
        int gap = (int)Math.Round(2 * s);
        _rects = new Rectangle[Segments.Length];

        if (Stretch && Width > 0)
        {
            // Equal widths, centered text; 3px inset at both track ends.
            int outer = Math.Max(2, (int)Math.Round(3 * s));
            int usable = Math.Max(1, Width - outer * 2);
            int segment = Math.Max(1, usable / Segments.Length);
            int x = outer;
            for (int i = 0; i < Segments.Length; i++)
            {
                int w = i == Segments.Length - 1 ? Math.Max(1, Width - outer - x) : segment;
                _rects[i] = new Rectangle(x, 0, w, Height);
                x += w;
            }

            return;
        }

        int x2 = (int)Math.Round(8 * s);
        for (int i = 0; i < Segments.Length; i++)
        {
            int w = TextMetrics.Width(Segments[i].Text, _theme.FontBodyMedium, noPadding: false) + pad * 2;
            _rects[i] = new Rectangle(x2, 0, w, Height);
            x2 += w + gap;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hover = -1;
        for (int i = 0; i < _rects.Length; i++)
        {
            if (_rects[i].Contains(e.Location))
            {
                hover = i;
                break;
            }
        }

        if (hover != _hover)
        {
            _hover = hover;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0)
        {
            _hover = -1;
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

        for (int i = 0; i < _rects.Length; i++)
        {
            if (!_rects[i].Contains(e.Location) || i == _selected)
            {
                continue;
            }

            Focus();
            _selected = i;
            Invalidate();
            SelectionChanged?.Invoke(Segments[i].Mode);
            return;
        }
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        int next=e.KeyCode switch {Keys.Left=>Math.Max(0,_selected-1),Keys.Right=>Math.Min(Segments.Length-1,_selected+1),Keys.Home=>0,Keys.End=>Segments.Length-1,_=>-1};
        if(next<0){base.OnKeyDown(e);return;}
        SetSelected(Segments[next].Mode,true);e.Handled=e.SuppressKeyPress=true;
    }
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _theme;
        float s = S;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (_rects.Length == 0)
        {
            OnLayout(new LayoutEventArgs(this, string.Empty));
        }

        var track = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        int radius = Height / 2;
        using (var back = new SolidBrush(theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, back, track, radius);
        }

        using var border = new Pen(theme.Border, 1f);
        Theme.DrawRoundedRectangle(g, border, track, radius);

        for (int i = 0; i < _rects.Length && i < Segments.Length; i++)
        {
            int inset = Math.Max(2, (int)Math.Round(3 * s));
            var rect = Rectangle.Inflate(_rects[i], -inset, -inset);
            bool selected = i == _selected;
            bool hover = i == _hover;
            Color textColor = NightCommandChrome.Face(g,this,rect,NightCommandRole.Filter,
                selected,hover?1:0,false,Focused&&ShowFocusCues&&selected);
            TextRenderer.DrawText(g, Segments[i].Text, selected ? theme.FontBodyMedium : theme.FontBody,
                _rects[i], textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }
}
