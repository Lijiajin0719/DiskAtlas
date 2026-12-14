using System.Drawing.Drawing2D;
using CoreTagInfo = DiskAtlas.Core.Insights.TagInfo;
using CoreTagStore = DiskAtlas.Core.Insights.TagStore;

namespace DiskAtlas.UI;

internal sealed record TagInfo(string Name, int ColorIndex, int Count = 0);

internal sealed class TagEditResult
{
    public List<string> Selected { get; } = new();
    public string NewName { get; set; } = string.Empty;
    public int NewColorIndex { get; set; }
    public bool ClearAll { get; set; }
}

internal static class TagPalette
{
    public const int Count = 6;

    public static Color Get(Theme theme, int index) => Math.Abs(index % Count) switch
    {
        0 => theme.Primary,
        1 => theme.Success,
        2 => theme.Warning,
        3 => theme.Danger,
        4 => Theme.Blend(theme.Primary, theme.Danger, 0.45),
        5 => Theme.Blend(theme.Success, theme.Primary, 0.5),
        _ => theme.Primary,
    };

    public static Color Tint(Theme theme, int index) => Theme.Alpha(Get(theme, index), 32);

    public static string Label(Theme theme, int index) => Math.Abs(index % Count) switch
    {
        0 => L10n.T("主色", "Primary"),
        1 => L10n.T("成功", "Green"),
        2 => L10n.T("警告", "Amber"),
        3 => L10n.T("危险", "Red"),
        4 => L10n.T("紫", "Purple"),
        5 => L10n.T("青", "Cyan"),
        _ => L10n.T("主色", "Primary"),
    };
}

internal static class CapsuleMetrics
{
    internal static int Px(int dpi, int logical) => Math.Max(1, (int)Math.Round((dpi > 0 ? dpi : 96) * logical / 96d));
    internal const TextFormatFlags Flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    internal static Size Measure(Graphics? dc, string value, Font font) => dc is null
        ? TextMetrics.Measure(value, font, noPadding: true)
        : TextRenderer.MeasureText(dc, value, font, new Size(int.MaxValue, int.MaxValue), Flags);
    internal static int LabelWidth(Graphics? dc, Theme theme, string value) =>
        Math.Max(Measure(dc, value, theme.FontCaption).Width, Measure(dc, value, theme.FontBodyMedium).Width);
    internal static int Height(Graphics? dc, Theme theme, int dpi) => Math.Max(Px(dpi, 28),
        Math.Max(Measure(dc, "中Ag", theme.FontCaption).Height, Measure(dc, "中Ag", theme.FontBodyMedium).Height) + 2 * Px(dpi, 4));
}

internal sealed class TagChipList : Control
{
    private Theme _theme = Theme.Current;
    private readonly List<TagInfo> _items = new();
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Rectangle> _rects = new();
    private int _hover = -1;
    private readonly ThemedToolTip _tip = new();
    private bool _arranging;
    private int _rowHeight = 28;
    private int _gap = 6;

    public event Action<string>? ChipClicked;
    public event Action? SelectionChanged;

    public bool Selectable { get; set; }

    public TagChipList()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 32;
        BackColor = Theme.Current.Surface;
    }

    public IReadOnlyList<TagInfo> Items => _items;
    public IReadOnlyList<string> SelectedNames => _selected.ToList();

    public void SetItems(IReadOnlyList<TagInfo>? items, IEnumerable<string>? selected = null)
    {
        _items.Clear();
        if (items is not null)
        {
            _items.AddRange(items);
        }

        _selected.Clear();
        if (selected is not null)
        {
            foreach (string name in selected)
            {
                _selected.Add(name);
            }
        }

        _rects.Clear();
        Relayout();
        Invalidate();
    }

    public void SelectAll(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            _selected.Add(name);
        }

        Invalidate();
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = theme.Surface;
        Relayout();
        Invalidate();
    }

    private float S => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    private void Relayout()
    {
        if (_arranging || _items is null || _theme is null) return;
        _arranging = true;
        try
        {
            using var dc = IsHandleCreated ? CreateGraphics() : null;
            _rowHeight = CapsuleMetrics.Height(dc, _theme, DeviceDpi);
            _gap = CapsuleMetrics.Px(DeviceDpi, 5);
            int x = 0, y = 0, pad = CapsuleMetrics.Px(DeviceDpi, 10);
            int dot = CapsuleMetrics.Px(DeviceDpi, 6), gap = CapsuleMetrics.Px(DeviceDpi, 6);
            int available = Math.Max(1, ClientSize.Width);
            _rects.Clear();
            foreach (var item in _items)
            {
                int w = Math.Min(available, 2 * pad + dot + gap + CapsuleMetrics.LabelWidth(dc, _theme, item.Name));
                if (x > 0 && x + w > available) { x = 0; y += _rowHeight + _gap; }
                _rects.Add(new Rectangle(x, y, w, _rowHeight));
                x += w + _gap;
            }
            int height = y + _rowHeight;
            if (Height != height) Height = height;
        }
        finally { _arranging = false; }
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Relayout(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Relayout(); }
    protected override void Dispose(bool disposing) { if (disposing) _tip.Dispose(); base.Dispose(disposing); }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Relayout();
    }

    private int HitIndex(Point point)
    {
        for (int i = 0; i < _rects.Count; i++)
        {
            if (_rects[i].Contains(point))
            {
                return i;
            }
        }

        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hover = HitIndex(e.Location);
        if (hover != _hover)
        {
            _hover = hover;
            _tip.SetToolTip(this, hover >= 0 ? _items[hover].Name : null);
            Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0)
        {
            _hover = -1;
            _tip.SetToolTip(this, null);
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

        int index = HitIndex(e.Location);
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        var item = _items[index];
        if (Selectable)
        {
            if (!_selected.Remove(item.Name))
            {
                _selected.Add(item.Name);
            }

            SelectionChanged?.Invoke();
        }
        else
        {
            ChipClicked?.Invoke(item.Name);
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _theme;
        float s = S;
        g.Clear(Parent?.BackColor ?? theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        if (_rects.Count != _items.Count)
        {
            Relayout();
        }

        int dotSize = Math.Max(4, (int)Math.Round(6 * s));
        int pad = (int)Math.Round(10 * s);
        for (int i = 0; i < _items.Count && i < _rects.Count; i++)
        {
            var item = _items[i];
            var rect = _rects[i];
            bool selected = Selectable && _selected.Contains(item.Name);
            bool hover = i == _hover;
            Color accent = TagPalette.Get(theme, item.ColorIndex);
            Color back = selected ? TagPalette.Tint(theme, item.ColorIndex)
                : hover ? theme.SecondarySurface : theme.SecondarySurface;
            int radius = Math.Max(4, rect.Height / 2);
            using (var brush = new SolidBrush(back))
            {
                Theme.FillRoundedRectangle(g, brush, rect, radius);
            }

            using (var pen = new Pen(selected || hover ? accent : theme.Border, selected ? 1.6f : 1f))
            {
                Theme.DrawRoundedRectangle(g, pen,
                    new Rectangle(rect.X, rect.Y, rect.Width - 1, rect.Height - 1), radius);
            }

            using (var dotBrush = new SolidBrush(accent))
            {
                g.FillEllipse(dotBrush, rect.X + pad, rect.Y + (rect.Height - dotSize) / 2, dotSize, dotSize);
            }

            TextRenderer.DrawText(g, item.Name,
                selected ? theme.FontBodyMedium : theme.FontCaption,
                new Rectangle(rect.X + pad + dotSize + (int)Math.Round(6 * s), rect.Y,
                    Math.Max(0, rect.Width - pad * 2 - dotSize - (int)Math.Round(6 * s)), rect.Height),
                selected || hover ? accent : theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                CapsuleMetrics.Flags | TextFormatFlags.EndEllipsis);
        }
    }
}

internal static class TagBridge
{
    public static bool Available => true;

    public static IReadOnlyList<TagInfo> All() =>
        CoreTagStore.AllTags()
            .Select(t => new TagInfo(t.Name, ColorIndexOf(t.Name, t.Color), t.Count))
            .ToList();

    public static IReadOnlyList<TagInfo> ForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Array.Empty<TagInfo>();
        }

        var names = CoreTagStore.ListByPath(path);
        if (names.Count == 0)
        {
            return Array.Empty<TagInfo>();
        }

        // Per-row rendering: O(1) color lookup; AllTags() per row would rescan the tag table.
        return names
            .Select(name => new TagInfo(name, ColorIndexOf(name, CoreTagStore.ColorOf(name))))
            .ToList();
    }

    public static int Apply(IReadOnlyList<string> paths, IReadOnlyList<string> selected,
        string newName, int newColorIndex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(newName))
            {
                CoreTagStore.EnsureTag(newName.Trim(), newColorIndex.ToString());
                if (!selected.Any(n => string.Equals(n, newName.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    selected = selected.Concat(new[] { newName.Trim() }).ToList();
                }
            }

            foreach (string path in paths)
            {
                CoreTagStore.SetTags(path, selected);
            }

            return paths.Count;
        }
        catch
        {
            return -1;
        }
    }

    public static int Clear(IReadOnlyList<string> paths)
    {
        try
        {
            foreach (string path in paths)
            {
                CoreTagStore.SetTags(path, Array.Empty<string>());
            }

            return paths.Count;
        }
        catch
        {
            return -1;
        }
    }

    public static bool Rename(string oldName, string newName) => CoreTagStore.RenameTag(oldName, newName);

    public static bool SetColor(string name, int colorIndex) => CoreTagStore.SetTagColor(name, colorIndex.ToString());

    public static int Delete(string name) => CoreTagStore.DeleteTag(name);

    public static int ColorIndexOf(string name, string color)
    {
        if (int.TryParse(color, out int index))
        {
            return Math.Abs(index) % TagPalette.Count;
        }

        if (color.StartsWith('#') && color.Length >= 7 &&
            int.TryParse(color[1..3], System.Globalization.NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(color[3..5], System.Globalization.NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(color[5..7], System.Globalization.NumberStyles.HexNumber, null, out int b))
        {
            // Hex colors are mapped to the nearest preset by hue.
            double hue = System.Drawing.Color.FromArgb(r, g, b).GetHue();
            return (int)((hue / 360.0 * TagPalette.Count) % TagPalette.Count);
        }

        int hash = 0;
        foreach (char c in name ?? string.Empty)
        {
            hash = (hash * 31 + c) & 0x7fffffff;
        }

        return hash % TagPalette.Count;
    }
}
