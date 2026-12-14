using DiskAtlas.Core.Insights;

namespace DiskAtlas.UI;

internal sealed class SuggestionLayer : Control
{
    private IReadOnlyList<Suggestion> _items = Array.Empty<Suggestion>();
    private Theme _theme = Theme.Current;
    private int _selected = -1;
    private int _hover = -1;
    private bool _hoverDelete;
    private bool _hoverFooter;

    private bool _historyFooter;

    public event Action? Activated;

    public event Action<Suggestion>? DeleteRequested;

    public event Action? ClearHistoryRequested;

    public SuggestionLayer()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        // Not selectable: taking focus raises LostFocus on the search box and hides this layer.
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        BackColor = NightFieldChrome.PopupFace(Theme.Current);
    }

    public int Count => _items.Count;

    public IReadOnlyList<Suggestion> Items => _items;

    public int CountOf(SuggestionKind kind)
    {
        int total = 0;
        foreach (var item in _items)
        {
            if (item.Kind == kind)
            {
                total++;
            }
        }

        return total;
    }

    public int SelectedIndex => _selected;

    public Suggestion? Selected =>
        _selected >= 0 && _selected < _items.Count ? _items[_selected] : null;

    // The popup is measured before its first HWND exists. Its field already knows the monitor.
    internal int AnchorDpi { get; set; }
    private float S => (AnchorDpi > 0 ? AnchorDpi : DeviceDpi) / 96f;
    private int D(int n) => Math.Max(1, (int)Math.Round(n * S));

    public int RowHeight => NightCommandChrome.RowHeight(D(DialogStyle.ButtonHeight), D(10), _theme);

    private int PadY => Math.Max(4, (int)Math.Round(6 * S));

    public int FooterHeight => RowHeight;

    /// <summary>Gutter reserved even while × is hidden, so the text does not shift.</summary>
    private int DeleteGutter => Math.Max(24, (int)Math.Round(28 * S));

    public int PreferredHeightFor(int count) =>
        count <= 0 ? 0 : PadY * 2 + count * RowHeight + (_historyFooter ? FooterHeight : 0);

    private static bool Deletable(Suggestion item) => item.Kind == SuggestionKind.History;

    private static bool HasHistory(IReadOnlyList<Suggestion> items)
    {
        foreach (var item in items)
        {
            if (Deletable(item))
            {
                return true;
            }
        }

        return false;
    }

    private Rectangle FooterRect() => _historyFooter
        ? new Rectangle(1, PadY + _items.Count * RowHeight, Math.Max(1, Width - 2), FooterHeight)
        : Rectangle.Empty;

    private Rectangle DeleteRect(int index)
    {
        var row = RowRect(index);
        int d = Math.Max(18, (int)Math.Round(20 * S));
        int padX = (int)Math.Round(12 * S);
        int left = row.Right - padX - DeleteGutter + (DeleteGutter - d) / 2;
        return new Rectangle(left, row.Y + (row.Height - d) / 2, d, d);
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = NightFieldChrome.PopupFace(theme);
        Invalidate();
    }

    public void SetItems(IReadOnlyList<Suggestion>? items, int selected = -1)
    {
        _items = items ?? Array.Empty<Suggestion>();
        _selected = _items.Count == 0 ? -1 : Math.Clamp(selected, -1, _items.Count - 1);
        _hover = -1;
        _hoverDelete = false;
        _hoverFooter = false;
        _historyFooter = HasHistory(_items);
        Height = Math.Max(1, PreferredHeightFor(_items.Count));
        Invalidate();
    }

    public void MoveSelection(int delta)
    {
        if (_items.Count == 0)
        {
            return;
        }

        int next = _selected < 0
            ? (delta > 0 ? 0 : _items.Count - 1)
            : (_selected + delta + _items.Count) % _items.Count;
        _selected = next;
        Invalidate();
    }

    public void ClearSelection()
    {
        _selected = -1;
        _hover = -1;
        _hoverDelete = false;
        _hoverFooter = false;
        Invalidate();
    }

    /// <summary>Drops trailing rows instead of the footer, so clear-history stays visible.</summary>
    public void TrimToFit(int maxHeight)
    {
        if (_items.Count == 0 || maxHeight <= 0 || PreferredHeightFor(_items.Count) <= maxHeight)
        {
            return;
        }

        var list = new List<Suggestion>(_items);
        while (list.Count > 1 && HeightOf(list) > maxHeight)
        {
            list.RemoveAt(list.Count - 1);
        }

        _items = list;
        _historyFooter = HasHistory(_items);
        _selected = Math.Min(_selected, _items.Count - 1);
        _hover = Math.Min(_hover, _items.Count - 1);
        Height = Math.Max(1, PreferredHeightFor(_items.Count));
        Invalidate();
    }

    private int HeightOf(IReadOnlyList<Suggestion> items) =>
        PadY * 2 + items.Count * RowHeight + (HasHistory(items) ? FooterHeight : 0);

    private Rectangle RowRect(int index) =>
        new(1, PadY + index * RowHeight, Math.Max(1, Width - 2), RowHeight);

    private bool DeleteVisible(int index) =>
        Deletable(_items[index]) && (index == _hover || index == _selected);

    public bool IsDeletable(int index) =>
        index >= 0 && index < _items.Count && Deletable(_items[index]);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hover = -1;
        bool hoverDelete = false;
        for (int i = 0; i < _items.Count; i++)
        {
            if (RowRect(i).Contains(e.Location))
            {
                hover = i;
                hoverDelete = Deletable(_items[i]) && DeleteRect(i).Contains(e.Location);
                break;
            }
        }

        bool hoverFooter = _historyFooter && FooterRect().Contains(e.Location);

        if (hover != _hover || hoverDelete != _hoverDelete || hoverFooter != _hoverFooter)
        {
            _hover = hover;
            _hoverDelete = hoverDelete;
            _hoverFooter = hoverFooter;
            Cursor = hover >= 0 || hoverFooter ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0 || _hoverDelete || _hoverFooter)
        {
            _hover = -1;
            _hoverDelete = false;
            _hoverFooter = false;
            Cursor = Cursors.Default;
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

        if (_historyFooter && FooterRect().Contains(e.Location))
        {
            ClearHistoryRequested?.Invoke();
            return;
        }

        for (int i = 0; i < _items.Count; i++)
        {
            if (!RowRect(i).Contains(e.Location))
            {
                continue;
            }

            // The × hit wins over activating the row and leaves selection unchanged; only while drawn.
            if (Deletable(_items[i]) && (i == _hover || i == _selected) && DeleteRect(i).Contains(e.Location))
            {
                DeleteRequested?.Invoke(_items[i]);
                return;
            }

            _selected = i;
            Invalidate();
            Activated?.Invoke();
            return;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _theme;
        float s = S;
        g.Clear(NightFieldChrome.PopupFace(theme));
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (_items.Count == 0)
        {
            return;
        }

        var rowsHost = new Rectangle(1, PadY, Math.Max(1, Width - 2), Math.Max(1, Height - PadY * 2));
        var oldClip = g.Clip;
        g.SetClip(rowsHost);

        int iconSize = Math.Max(14, (int)Math.Round(17 * s));
        int padX = (int)Math.Round(12 * s);
        var detailFont = theme.FontMicro;
        var bodyFont = theme.FontBody;

        for (int i = 0; i < _items.Count; i++)
        {
            var rect = RowRect(i);
            if (i == _selected || i == _hover)
            {
                using var highlight = new SolidBrush(theme.PrimarySubtle);
                Theme.FillRoundedRectangle(g, highlight, Rectangle.Inflate(rect, -D(4), -D(2)), D(Theme.RadiusControl));
            }

            var icon = IconOf(_items[i].Kind);
            var iconSeed = new Rectangle(rect.X + padX, rect.Y + (rect.Height - iconSize) / 2, iconSize, iconSize);
            Icons.Draw(g, icon, iconSeed,
                i == _selected ? theme.Primary : theme.TextSecondary, Math.Max(1.4f, 1.7f * s));

            int textLeft = iconSeed.Right + (int)Math.Round(10 * s);
            int gutter = Deletable(_items[i]) ? DeleteGutter : 0;
            int detailW = string.IsNullOrEmpty(_items[i].Detail)
                ? 0
                : Math.Min(Width / 2, TextMetrics.Width(_items[i].Detail, detailFont) + (int)Math.Round(8 * s));
            int textW = Math.Max(20, rect.Right - textLeft - padX - detailW - gutter);
            TextRenderer.DrawText(g, _items[i].Text, bodyFont,
                new Rectangle(textLeft, rect.Y, textW, rect.Height), theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (detailW > 0)
            {
                TextRenderer.DrawText(g, _items[i].Detail, detailFont,
                    new Rectangle(rect.Right - padX - gutter - detailW, rect.Y, detailW, rect.Height), theme.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            if (DeleteVisible(i))
            {
                var del = DeleteRect(i);
                bool hot = i == _hover && _hoverDelete;
                if (hot)
                {
                    using var dangerBack = new SolidBrush(theme.DangerSubtle);
                    Theme.FillRoundedRectangle(g, dangerBack, del, Math.Max(4, (int)Math.Round(6 * s)));
                }

                int inset = Math.Max(4, (int)Math.Round(5 * s));
                var cross = Rectangle.Inflate(del, -inset, -inset);
                using var pen = new Pen(hot ? theme.Danger : theme.TextMuted, Math.Max(1.5f, 1.7f * s))
                {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                };
                g.DrawLine(pen, cross.Left, cross.Top, cross.Right, cross.Bottom);
                g.DrawLine(pen, cross.Right, cross.Top, cross.Left, cross.Bottom);
            }
        }

        g.Clip = oldClip;

        if (_historyFooter)
        {
            DrawFooter(g, theme, s, padX, iconSize);
        }
    }

    private void DrawFooter(Graphics g, Theme theme, float s, int padX, int iconSize)
    {
        var footer = FooterRect();
        if (footer.Width <= 0 || footer.Height <= 0)
        {
            return;
        }

        using (var line = new Pen(theme.Border, 1f))
        {
            g.DrawLine(line, footer.X + padX / 2, footer.Y, footer.Right - padX / 2, footer.Y);
        }

        var row = Rectangle.Inflate(footer, -D(4), -D(2));
        if (_hoverFooter)
        {
            using var back = new SolidBrush(theme.DangerSubtle);
            Theme.FillRoundedRectangle(g, back, row, D(Theme.RadiusControl));
        }

        var color = _hoverFooter ? theme.Danger : theme.TextMuted;
        var seed = new Rectangle(footer.X + padX, footer.Y + (footer.Height - iconSize) / 2, iconSize, iconSize);
        Icons.Draw(g, AppIcon.Trash, seed, color, Math.Max(1.4f, 1.7f * s));

        int textLeft = seed.Right + (int)Math.Round(10 * s);
        TextRenderer.DrawText(g, ClearHistoryLabel, theme.FontBody,
            new Rectangle(textLeft, footer.Y, Math.Max(20, footer.Right - textLeft - padX), footer.Height), color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    /// <summary>Asserted by tests; keep the literal stable.</summary>
    public static string ClearHistoryLabel => L10n.T("清空搜索历史", "Clear search history");

    private static AppIcon IconOf(SuggestionKind kind) => kind switch
    {
        SuggestionKind.History => AppIcon.Clock,
        SuggestionKind.Workspace => AppIcon.Star,
        SuggestionKind.Directory => AppIcon.Folder,
        SuggestionKind.Opened => AppIcon.Doc,
        SuggestionKind.Command => AppIcon.Bolt,
        _ => AppIcon.Search,
    };
}

/// <summary>
/// Non-activating host for the suggestion list. The shadow lives in its own layered window, so it falls on
/// the search box instead of the list erasing it the way an in-page margin would.
/// </summary>
internal sealed class SuggestionPopup : Form
{
    private readonly SuggestionLayer _layer;
    private Form? _owner;

    public event Action? RepositionRequested;

    public event Action? DismissRequested;

    public SuggestionPopup(SuggestionLayer layer)
    {
        _layer = layer;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        MaximizeBox = MinimizeBox = false;
        Padding = Padding.Empty;
        BackColor = NightFieldChrome.PopupFace(Theme.Current);
        Controls.Add(layer);
        layer.Dock = DockStyle.Fill;
        layer.Visible = false;
        PopupChrome.Attach(this, () => PopupChrome.Menu(Theme.Current));
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080; // NOACTIVATE | TOOLWINDOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InstantPopup.Apply(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21)
        {
            m.Result = (nint)3; // MA_NOACTIVATE: the search box keeps the keyboard.
            return;
        }

        if (m.Msg == 0x02e0)
        {
            m.Result = 0; // Keep the fixed physical grid; Windows' first-show scale would shrink it.
            return;
        }

        base.WndProc(ref m);
    }

    public void Present(Form owner, Rectangle bounds)
    {
        BackColor = NightFieldChrome.PopupFace(Theme.Current);
        _layer.Visible = true;
        if (!ReferenceEquals(_owner, owner))
        {
            Unhook();
            _owner = owner;
            owner.Move += OnOwnerMoved;
            owner.Resize += OnOwnerMoved;
            owner.Deactivate += OnOwnerDeactivated;
        }

        // Create the window where it belongs: a popup first shown at the default origin adopts the
        // primary monitor's DPI and would then render its chrome at the wrong scale.
        Location = bounds.Location;
        _ = Handle;
        Bounds = bounds;
        if (!Visible)
        {
            Show(owner);
            InstantPopup.PaintNow(this);
        }
    }

    public void Dismiss()
    {
        Unhook();
        if (Visible)
        {
            Hide();
        }

        _layer.Visible = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Unhook();
        }

        base.Dispose(disposing);
    }

    private void Unhook()
    {
        if (_owner is null)
        {
            return;
        }

        _owner.Move -= OnOwnerMoved;
        _owner.Resize -= OnOwnerMoved;
        _owner.Deactivate -= OnOwnerDeactivated;
        _owner = null;
    }

    private void OnOwnerMoved(object? sender, EventArgs e) => RepositionRequested?.Invoke();

    private void OnOwnerDeactivated(object? sender, EventArgs e) => DismissRequested?.Invoke();
}
