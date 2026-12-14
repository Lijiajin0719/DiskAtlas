using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DiskAtlas.Core.Stats;

namespace DiskAtlas.UI;

public abstract class ChartControl : Control
{
    protected static readonly Color[] Palette =
    {
        Color.FromArgb(47, 107, 255),
        Color.FromArgb(14, 159, 145),
        Color.FromArgb(214, 158, 46),
        Color.FromArgb(216, 96, 86),
        Color.FromArgb(124, 108, 232),
        Color.FromArgb(58, 148, 214),
        Color.FromArgb(196, 108, 160),
        Color.FromArgb(72, 166, 126),
        Color.FromArgb(210, 126, 62),
        Color.FromArgb(102, 118, 200),
        Color.FromArgb(148, 122, 196),
        Color.FromArgb(120, 132, 150),
    };

    protected List<StatsRow> _data = new();
    protected int _limit = 10;

    public event Action<StatsRow>? SliceClicked;

    public List<StatsRow> Data
    {
        get => _data;
        set
        {
            _data = value;
            OnDataChanged();
            Invalidate();
        }
    }

    protected virtual void OnDataChanged()
    {
    }

    public int Limit
    {
        get => _limit;
        set
        {
            _limit = Math.Max(3, value);
            Invalidate();
        }
    }

    public abstract string Title { get; }

    protected List<StatsRow> Rows()
    {
        var top = _data.Where(d => d.Count > 0).OrderByDescending(d => d.Count).Take(_limit).ToList();
        long rest = _data.Where(d => d.Count > 0).Skip(_limit).Sum(d => d.Count);
        if (rest > 0)
        {
            top.Add(new StatsRow { Key = "其他", Dimension = StatsDimension.Kind, Count = rest });
        }
        return top;
    }

    protected static Color ColorAt(int index) => Palette[index % Palette.Length];

    protected virtual void OnSliceClicked(StatsRow row) => SliceClicked?.Invoke(row);

    protected override void OnMouseClick(MouseEventArgs e)
    {
        var row = RowAt(e.Location);
        if (row is not null)
        {
            OnSliceClicked(row);
        }
        base.OnMouseClick(e);
    }

    protected abstract StatsRow? RowAt(Point point);
}

/// <summary>Donut with legend; both halves size from the control bounds, so no DPI or width clips the legend.
/// Always paints a full 360-degree ring: timed entrance animations could leave sectors at 0 degrees.</summary>
public sealed class PieChartControl : ChartControl
{
    // Geometry measured in OnPaint, reused by RowAt so hit-testing matches the pixels.
    private Rectangle _pieBox = Rectangle.Empty;
    private Rectangle _legendCard = Rectangle.Empty;
    private readonly List<Rectangle> _legendRows = new();
    private int _legendItemH = 26;

    /// <summary>Rows painted last time; hit-testing and tooltips reuse them.</summary>
    private List<StatsRow> _drawn = new();

    /// <summary>Hole radius in pixels, computed in OnPaint.</summary>
    private float _holeRadius;

    /// <summary>Hole diameter ratio (0.6).</summary>
    private const double HoleRatio = 0.60;

    private readonly HoverPopup _tip = new();
    private StatsRow? _hovered;
    private bool _hoverOnLegend;

    public PieChartControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public override string Title => L10n.T("分布环形图", "Donut chart");

    protected override void OnDataChanged() => Invalidate();


    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingQuality = CompositingQuality.GammaCorrected;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rows = Rows();
        _drawn = rows;
        if (rows.Count == 0)
        {
            TextRenderer.DrawText(g, L10n.T("暂无统计数据", "No statistics yet"), theme.FontBody, ClientRectangle, theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _pieBox = Rectangle.Empty;
            _legendCard = Rectangle.Empty;
            _legendRows.Clear();
            return;
        }

        double total = rows.Sum(r => r.Count);
        if (total <= 0)
        {
            total = 1;
        }

        _legendRows.Clear();
        int outerPad = 16;

        // Legend widths are measured first, then the ring gets the remainder.
        var nameFont = theme.FontBodyMedium;
        var countFont = theme.FontBody;
        var shareFont = theme.FontCaption;

        // 48 is the smallest ring that stays legible; a larger floor overflowed short cards.
        int availH = Math.Max(48, ClientSize.Height - outerPad * 2);
        int baseItemH = Math.Max(26, Math.Max(Ui.MeasureHeight(nameFont), Ui.MeasureHeight(countFont)) + 8);

        // Row height adapts: compress to 18px and merge overflow into an "N more" row so no category
        // is dropped silently; expand up to 2x in tall windows.
        int minItemH = Math.Max(16, Ui.MeasureHeight(theme.FontCaption) + 2);
        int roomPerRow = Math.Max(1, (availH - 24) / rows.Count);
        int itemH = roomPerRow < baseItemH
            ? Math.Max(minItemH, roomPerRow)
            : Math.Min(roomPerRow, baseItemH * 2);

        int visibleRows = rows.Count;
        if (visibleRows * itemH + 24 > availH)
        {
            itemH = minItemH;
            visibleRows = Math.Max(1, (availH - 24) / itemH);
            if (visibleRows < rows.Count)
            {
                visibleRows = Math.Max(1, visibleRows - 1);   // One slot reserved for the "N more" row.
            }
        }

        _legendItemH = itemH;

        int countCol = 0;
        int nameCol = 0;
        int shareCol = 0;
        foreach (var row in rows)
        {
            // Measure with the same TextFormatFlags as drawing; TextMetrics defaults to NoPadding, so
            // right-aligned numbers lose their leading digits (",652,942").
            countCol = Math.Max(countCol, TextMetrics.Width(row.Count.ToString("N0"), countFont, noPadding: false));
            shareCol = Math.Max(shareCol, TextMetrics.Width($"{row.Count / total * 100.0:0.0}%", shareFont, noPadding: false));
            nameCol = Math.Max(nameCol, TextMetrics.Width(row.DisplayKey, nameFont, noPadding: false));
        }

        countCol += 2;
        shareCol += 2;

        int dotCol = 18;
        int legendPad = 24;
        int valueCol = countCol + 10 + shareCol;
        int wantedLegend = dotCol + 8 + Math.Min(nameCol, 160) + 14 + valueCol + legendPad;

        int available = Math.Max(240, ClientSize.Width - outerPad * 2);
        int legendWidth = Math.Clamp(wantedLegend, 210, Math.Max(210, available - 200));
        int nameWidth = Math.Max(40, legendWidth - legendPad - dotCol - 8 - 14 - valueCol);

        int pieArea = Math.Max(48, available - legendWidth - 24);
        int legendHeight = Math.Min(visibleRows, rows.Count) * itemH + 20;
        int size = Math.Min(pieArea, Math.Min(availH, Math.Max(48, legendHeight + 40)));

        int groupWidth = size + 20 + legendWidth;
        int groupX = outerPad + Math.Max(0, (available - groupWidth) / 2);
        var box = new Rectangle(groupX, (ClientSize.Height - size) / 2, size, size);
        _pieBox = box;
        _holeRadius = (float)(size * HoleRatio / 2.0);

        var surface = Parent?.BackColor ?? theme.Background;

        // Base ring first, then sectors; a 1px same-color gap replaces a dark outline between them.
        float start = -90f;
        double consumed = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            double sweep = row.Count / total * 360.0;
            double visible = Math.Max(0, Math.Min(sweep, 360.0 - consumed));
            consumed += sweep;
            if (visible <= 0)
            {
                start += (float)sweep;
                continue;
            }

            bool hot = ReferenceEquals(_hovered, row) && !_hoverOnLegend;
            var sliceBox = hot ? Inflate(box, 4) : box;

            using (var brush = new SolidBrush(ColorAt(i)))
            {
                g.FillPie(brush, sliceBox, start, (float)visible);
            }

            // Separators use the background color, inset half a pixel to avoid a dark antialiased edge.
            using (var pen = new Pen(surface, hot ? 2.5f : 1.6f)
                   {
                       StartCap = LineCap.Round,
                       EndCap = LineCap.Round,
                   })
            {
                g.DrawPie(pen, sliceBox, start, (float)visible);
            }

            start += (float)sweep;
        }

        int holeInset = (int)Math.Round(size * (1d - HoleRatio) / 2d);
        var holeBox = new Rectangle(box.X + holeInset, box.Y + holeInset, box.Width - holeInset * 2, box.Height - holeInset * 2);
        using (var holeBrush = new SolidBrush(surface))
        {
            g.FillEllipse(holeBrush, holeBox);
        }

        int maxText = Math.Max(20, holeBox.Width - 16);
        int centerY = holeBox.Y + holeBox.Height / 2;
        TextRenderer.DrawText(g, L10n.T("总对象", "Items"), shareFont,
            new Rectangle(holeBox.X, centerY - Ui.MeasureHeight(shareFont) - 8, holeBox.Width, Ui.MeasureHeight(shareFont)),
            theme.TextMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        DrawFitting(g, $"{total:N0}", theme.FontSubtitle, holeBox, maxText, theme.TextPrimary, centerY - 2);
        TextRenderer.DrawText(g, (L10n.IsEnglish ? $"{rows.Count} groups" : $"{rows.Count} 个分类"), shareFont,
            new Rectangle(holeBox.X, centerY + Ui.MeasureHeight(theme.FontSubtitle) + 2, holeBox.Width, Ui.MeasureHeight(shareFont)),
            theme.TextMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        int legendX = box.Right + 20;
        if (legendX + legendWidth > ClientSize.Width - outerPad)
        {
            legendX = Math.Max(outerPad, ClientSize.Width - outerPad - legendWidth);
        }

        // Slot count is also capped by the control height, keeping at least one "N more" slot.
        int maxSlots = Math.Max(1, (availH - 20) / itemH);
        int legendRowsToDraw = Math.Min(Math.Min(visibleRows, rows.Count), maxSlots);
        bool collapsed = legendRowsToDraw < rows.Count;
        int legendSlotCount = legendRowsToDraw + (collapsed ? 1 : 0);
        if (legendSlotCount > maxSlots)
        {
            legendSlotCount = maxSlots;
            legendRowsToDraw = Math.Max(0, maxSlots - 1);
            collapsed = legendRowsToDraw < rows.Count;
            legendSlotCount = legendRowsToDraw + (collapsed ? 1 : 0);
        }

        var cardRect = new Rectangle(
            legendX - legendPad / 2,
            Math.Max(4, (ClientSize.Height - legendSlotCount * itemH) / 2 - 10),
            legendWidth + legendPad,
            legendSlotCount * itemH + 20);
        _legendCard = cardRect;

        using (var cardBrush = new SolidBrush(theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, cardBrush, cardRect, 10);
        }

        using (var cardPen = new Pen(theme.Border, 1f))
        {
            Theme.DrawRoundedRectangle(g, cardPen, new Rectangle(cardRect.X, cardRect.Y, cardRect.Width - 1, cardRect.Height - 1), 10);
        }

        int y = cardRect.Y + 10;
        for (int i = 0; i < legendRowsToDraw; i++)
        {
            var row = rows[i];
            var rowRect = new Rectangle(cardRect.X + legendPad / 2, y, legendWidth, itemH);
            _legendRows.Add(rowRect);

            bool hot = ReferenceEquals(_hovered, row) && _hoverOnLegend;
            if (hot)
            {
                using var hoverBrush = new SolidBrush(theme.SurfaceHover);
                Theme.FillRoundedRectangle(g, hoverBrush, rowRect, 6);
            }

            using (var brush = new SolidBrush(ColorAt(i)))
            {
                g.FillEllipse(brush, rowRect.X + 2, rowRect.Y + (itemH - 10) / 2, 10, 10);
            }

            var nameRect = new Rectangle(rowRect.X + dotCol, rowRect.Y, nameWidth, itemH);
            TextRenderer.DrawText(g, row.DisplayKey, nameFont, nameRect, theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            var shareRect = new Rectangle(rowRect.Right - shareCol, rowRect.Y, shareCol, itemH);
            TextRenderer.DrawText(g, $"{row.Count / total * 100.0:0.0}%", shareFont, shareRect, theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            var countRect = new Rectangle(shareRect.X - 10 - countCol, rowRect.Y, countCol, itemH);
            TextRenderer.DrawText(g, row.Count.ToString("N0"), countFont, countRect, theme.TextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            y += itemH;
        }

        if (collapsed)
        {
            // Hidden categories merge into one summary row; counts and shares are still included.
            var rest = rows.Skip(legendRowsToDraw).ToList();
            long restCount = rest.Sum(r => r.Count);
            var restRect = new Rectangle(cardRect.X + legendPad / 2, y, legendWidth, itemH);
            using (var brush = new SolidBrush(ColorAt(legendRowsToDraw)))
            {
                g.FillEllipse(brush, restRect.X + 2, restRect.Y + (itemH - 10) / 2, 10, 10);
            }

            var restName = new Rectangle(restRect.X + dotCol, restRect.Y, nameWidth, itemH);
            TextRenderer.DrawText(g, (L10n.IsEnglish ? $"{rest.Count} more" : $"其余 {rest.Count} 类"), shareFont, restName, theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            var restShare = new Rectangle(restRect.Right - shareCol, restRect.Y, shareCol, itemH);
            TextRenderer.DrawText(g, $"{restCount / total * 100.0:0.0}%", shareFont, restShare, theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            var restCountRect = new Rectangle(restShare.X - 10 - countCol, restRect.Y, countCol, itemH);
            TextRenderer.DrawText(g, restCount.ToString("N0"), countFont, restCountRect, theme.TextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    private static Rectangle Inflate(Rectangle r, int by) => new(r.X - by, r.Y - by, r.Width + by * 2, r.Height + by * 2);

    /// <summary>Centers one line in the hole, shrinking the font until it fits.</summary>
    private static void DrawFitting(Graphics g, string text, Font font, Rectangle hole, int maxTextWidth, Color color, int centerY)
    {
        var probe = font;
        for (int attempt = 0; attempt < 5 && Ui.MeasureWidth(text, probe) > maxTextWidth; attempt++)
        {
            float next = MathF.Max(6f, probe.Size * 0.82f);
            if (Math.Abs(next - probe.Size) < 0.2f)
            {
                break;
            }

            probe = new Font(font.FontFamily, next, font.Style);
        }

        int lineHeight = Ui.MeasureHeight(probe);
        var bounds = new Rectangle(hole.X, centerY, hole.Width, lineHeight + 2);
        TextRenderer.DrawText(g, text, probe, bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        if (!ReferenceEquals(probe, font))
        {
            probe.Dispose();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (DesignMode)
        {
            return;
        }

        var row = RowAt(e.Location);
        bool onLegend = row is not null && _legendRows.Any(r => r.Contains(e.Location));
        bool changed = !ReferenceEquals(row, _hovered) || onLegend != _hoverOnLegend;

        _hovered = row;
        _hoverOnLegend = onLegend;

        if (row is null)
        {
            _tip.Hide();
        }
        else
        {
            _tip.ShowAtCursor(Describe(row));
        }

        if (changed)
        {
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = null;
        _hoverOnLegend = false;
        _tip.Hide();
        Invalidate();
    }

    /// <summary>Tooltip spec for one category: title, value rows and the click hint.</summary>
    private HoverPopup.Spec Describe(StatsRow row)
    {
        double total = Math.Max(1, _drawn.Count > 0 ? _drawn.Sum(r => r.Count) : Rows().Sum(r => r.Count));
        int index = _drawn.IndexOf(row);
        var spec = new HoverPopup.Spec
        {
            Title = row.DisplayKey,
            Accent = index >= 0 ? ColorAt(index) : Theme.Current.Primary,
            Footer = L10n.T("点击可连接到全部文件", "Click to filter files"),
        };

        spec.Rows.Add((L10n.T("对象数量", "Items"), (L10n.IsEnglish ? $"{row.Count:N0} items" : $"{row.Count:N0} 项")));
        spec.Rows.Add((L10n.T("占总量", "Share"), $"{row.Count / total * 100.0:0.0}%"));
        spec.Rows.Add((L10n.T("占用空间", "Size"), row.Bytes > 0 ? Ui.FormatSize(row.Bytes) : L10n.T("大小未知", "Unknown size")));
        if (row.Unknown > 0)
        {
            spec.Rows.Add((L10n.T("其中大小未知", "Unknown size"), (L10n.IsEnglish ? $"{row.Unknown:N0} items" : $"{row.Unknown:N0} 项")));
        }

        return spec;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override StatsRow? RowAt(Point point)
    {
        // Hit-test the rows last painted; using new data before the repaint would pick the wrong sector.
        var rows = _drawn.Count > 0 ? _drawn : Rows();
        if (rows.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < _legendRows.Count && i < rows.Count; i++)
        {
            if (_legendRows[i].Contains(point))
            {
                return rows[i];
            }
        }

        if (!_pieBox.Contains(point))
        {
            return null;
        }

        var center = new PointF(_pieBox.X + _pieBox.Width / 2f, _pieBox.Y + _pieBox.Height / 2f);
        double radius = Math.Sqrt(Math.Pow(point.X - center.X, 2) + Math.Pow(point.Y - center.Y, 2));
        if (radius > _pieBox.Width / 2.0 + 4 || radius < _holeRadius)
        {
            return null;
        }

        double angle = Math.Atan2(point.Y - center.Y, point.X - center.X) * 180.0 / Math.PI + 90.0;
        if (angle < 0)
        {
            angle += 360;
        }

        double total = rows.Sum(r => r.Count);
        if (total <= 0)
        {
            return null;
        }

        double accumulated = 0;
        foreach (var row in rows)
        {
            double sweep = row.Count / total * 360.0;
            if (angle >= accumulated && angle < accumulated + sweep)
            {
                return row;
            }

            accumulated += sweep;
        }

        return null;
    }
}

/// <summary>Horizontal bars over a faint full-width track, so small values stay comparable.
/// Hover highlights the row; clicks behave like the donut.</summary>
public sealed class BarChartControl : ChartControl
{
    private readonly HoverPopup _tip = new();
    private int _hoverIndex = -1;

    public override string Title => L10n.T("分布柱状图", "Bar chart");

    public BarChartControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rows = Rows();
        if (rows.Count == 0)
        {
            TextRenderer.DrawText(g, L10n.T("暂无统计数据", "No statistics yet"), theme.FontBody, ClientRectangle, theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        long max = rows.Max(r => r.Count);
        int padX = 16;
        int rowHeight = Math.Max(26, (ClientSize.Height - 20) / rows.Count);
        int labelWidth = Math.Min(150, Math.Max(90, ClientSize.Width / 4));
        int valueWidth = 92;
        int barMaxWidth = Math.Max(40, ClientSize.Width - padX * 2 - labelWidth - valueWidth - 16);

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            int y = 10 + i * rowHeight;
            if (y + rowHeight > ClientSize.Height) break;

            if (i == _hoverIndex)
            {
                using var hover = new SolidBrush(theme.RowHover);
                Theme.FillRoundedRectangle(g, hover,
                    new Rectangle(padX - 8, y + 2, ClientSize.Width - padX * 2 + 16, rowHeight - 4), 7);
            }

            TextRenderer.DrawText(g, row.DisplayKey, theme.FontBody,
                new Rectangle(padX, y + (rowHeight - 18) / 2, labelWidth - 12, 18), theme.TextPrimary,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            int barH = Math.Clamp(rowHeight - 14, 8, 18);
            var track = new Rectangle(padX + labelWidth, y + (rowHeight - barH) / 2, barMaxWidth, barH);
            using (var trackBrush = new SolidBrush(theme.SecondarySurface))
            {
                Theme.FillRoundedRectangle(g, trackBrush, track, barH / 2);
            }

            int width = max == 0 ? 0 : (int)((double)row.Count / max * barMaxWidth);
            var bar = new Rectangle(track.X, track.Y, Math.Max(6, width), barH);
            using (var brush = new SolidBrush(ColorAt(i)))
            {
                Theme.FillRoundedRectangle(g, brush, bar, barH / 2);
            }

            TextRenderer.DrawText(g, row.Count.ToString("N0"), theme.FontCaption,
                new Rectangle(track.Right + 10, y + (rowHeight - 18) / 2, valueWidth, 18), theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var row = RowAt(e.Location);
        int index = row is null ? -1 : Rows().IndexOf(row);
        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            Invalidate();
        }

        if (row is null)
        {
            _tip.Hide();
        }
        else
        {
            _tip.ShowAtCursor(new HoverPopup.Spec
            {
                Title = row.DisplayKey,
                Accent = ColorAt(Math.Max(0, index)),
                Rows = { (L10n.T("对象数量", "Items"), (L10n.IsEnglish ? $"{row.Count:N0} items" : $"{row.Count:N0} 项")), (L10n.T("占用空间", "Size"), row.Bytes > 0 ? Ui.FormatSize(row.Bytes) : L10n.T("大小未知", "Unknown size")) },
                Footer = L10n.T("点击可连接到全部文件", "Click to filter files"),
            });
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _tip.Hide();
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Invalidate();
        }
    }

    protected override StatsRow? RowAt(Point point)
    {
        var rows = Rows();
        if (rows.Count == 0) return null;
        int rowHeight = Math.Max(26, (ClientSize.Height - 20) / rows.Count);
        int index = (point.Y - 10) / rowHeight;
        return index >= 0 && index < rows.Count ? rows[index] : null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Treemap; tile area shows share.</summary>
public sealed class TreeMapControl : ChartControl
{
    public override string Title => L10n.T("分布树图", "Treemap");

    public TreeMapControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Current.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var theme = Theme.Current;
        var rows = Rows();
        if (rows.Count == 0)
        {
            TextRenderer.DrawText(g, L10n.T("暂无统计数据", "No statistics yet"), theme.FontBody, ClientRectangle, theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var area = new Rectangle(12, 12, Math.Max(60, ClientSize.Width - 24), Math.Max(60, ClientSize.Height - 24));
        var areas = Squarify(rows, area);

        for (int i = 0; i < areas.Count; i++)
        {
            var (row, rect) = areas[i];
            if (rect.Width <= 2 || rect.Height <= 2) continue;

            using (var brush = new SolidBrush(ColorAt(i)))
            {
                Theme.FillRoundedRectangle(g, brush, rect, 8);
            }

            if (rect.Width > 54 && rect.Height > 26)
            {
                using var nameFont = Theme.MakeFont(theme.FontBody.FontFamily.Name, 8.5f, FontStyle.Bold);
                TextRenderer.DrawText(g, row.DisplayKey, nameFont,
                    new Rectangle(rect.X + 8, rect.Y + 5, rect.Width - 16, 18),
                    Color.White, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

                if (rect.Height > 44)
                {
                    TextRenderer.DrawText(g, $"{row.Count:N0}", theme.FontMicro,
                        new Rectangle(rect.X + 8, rect.Y + 23, rect.Width - 16, 16),
                        Color.FromArgb(232, 255, 255, 255), TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }
    }

    protected override StatsRow? RowAt(Point point)
    {
        var rows = Rows();
        var area = new Rectangle(10, 10, Math.Max(60, ClientSize.Width - 20), Math.Max(60, ClientSize.Height - 20));
        var areas = Squarify(rows, area);
        foreach (var (row, rect) in areas)
        {
            if (rect.Contains(point)) return row;
        }
        return null;
    }

    private static List<(StatsRow Row, Rectangle Rect)> Squarify(List<StatsRow> rows, Rectangle area)
    {
        var result = new List<(StatsRow, Rectangle)>();
        var remaining = new List<StatsRow>(rows);
        double total = remaining.Sum(r => r.Count);
        var free = area;

        while (remaining.Count > 0 && free.Width > 4 && free.Height > 4)
        {
            bool horizontal = free.Width >= free.Height;
            double side = horizontal ? free.Width : free.Height;
            double span = horizontal ? free.Height : free.Width;
            double shareTotal = remaining.Sum(r => r.Count);
            double rowSize = side * shareTotal / total;
            rowSize = Math.Min(rowSize, horizontal ? free.Width : free.Height);

            double offset = 0;
            var placed = new List<StatsRow>();
            foreach (var row in remaining)
            {
                double fraction = row.Count / shareTotal;
                double length = span * fraction;
                if (length < 6 && placed.Count > 0) break;

                var rect = horizontal
                    ? new Rectangle((int)(free.X + rowSize), (int)(free.Y + offset), (int)rowSize, (int)length)
                    : new Rectangle((int)(free.X + offset), (int)(free.Y + rowSize), (int)length, (int)rowSize);

                var insetRect = new Rectangle(rect.X + 2, rect.Y + 2, Math.Max(1, rect.Width - 4), Math.Max(1, rect.Height - 4));
                result.Add((row, insetRect));
                offset += length;
                placed.Add(row);
                total -= row.Count;
                if (offset >= span - 1) break;
            }

            foreach (var row in placed) remaining.Remove(row);

            if (horizontal)
            {
                free = new Rectangle(free.X + (int)rowSize, free.Y, Math.Max(0, free.Width - (int)rowSize), free.Height);
            }
            else
            {
                free = new Rectangle(free.X, free.Y + (int)rowSize, free.Width, Math.Max(0, free.Height - (int)rowSize));
            }
        }

        return result;
    }
}

/// <summary>Activity heatmap: a GitHub-style day grid plus a 7x24 weekday/hour grid.
/// Shade blends SecondarySurface to Primary with sqrt perceptual compensation.</summary>
public sealed class ActivityHeatmapControl : Control
{
    public sealed record DayCell(DateTime Day, int Created, int Deleted, int Modified)
    {
        public int Total => Created + Deleted + Modified;
    }

    private readonly List<DayCell> _daily = new();
    private readonly int[,] _weekHour = new int[7, 24];
    private int _dayMax = 1;
    private int _hourMax = 1;
    private int _totalEvents;

    /// <summary>Weekday of the first day (Monday = 0); columns align by it.</summary>
    private int _firstDow;

    private readonly HoverPopup _tip = new();
    private int _hoverDay = -1;
    private int _hoverHourCell = -1; // dow * 24 + hour

    // Geometry from the last layout, reused for hit-testing.
    private Rectangle _dayGrid;
    private Rectangle _hourGrid;
    private int _dayCell;
    private int _hourCellW;
    private int _hourCellH;
    private int _dayLabelW;

    // One geometry pass shared by OnPaint and RequiredContentHeightForWidth, so they cannot drift.
    private int _pad;
    private int _gap;
    private int _titleBandH;
    private int _tickBandH;
    private int _bandGap;
    private int _sectionGap;
    private int _hourTop;
    private int _tickTop;
    private bool _strip;
    private int _stripColW;
    private int _stripBlockW;
    private int _stripCellH;
    private int _stripLineH;
    private int _stripBodyH;

    public event Action<DayCell>? DayClicked;
    public event Action<int, int>? HourClicked; // (dow 0=Monday..6, hour)

    public ActivityHeatmapControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public string Title => L10n.T("活动热力", "Activity");

    /// <summary>Minimum height to draw everything at a given width, for the AutoScroll container.</summary>
    public int RequiredContentHeightForWidth(int width)
    {
        if (_daily.Count == 0 && _totalEvents == 0)
        {
            float s = Scale;
            return Math.Max((int)Math.Round(16 * s) * 2 + Ui.MeasureHeight(Theme.Current.FontBody) * 2,
                (int)Math.Round(120 * s));
        }

        return LayoutVertical(width <= 0 ? ClientSize.Width : width, Scale);
    }

    private float Scale => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    /// <summary>Minimum height independent of the current control height, or the AutoScroll container feedback-loops.</summary>
    private int MinContentHeight(int width) => LayoutVertical(width, Scale);

    /// <summary>Single layout source; spare height is shared between gaps and cells (up to 1.6x) instead of trailing space.</summary>
    private int ComputeGeometry(int width)
    {
        float s = Scale;
        int min = LayoutVertical(width, s);
        int avail = Math.Max(ClientSize.Height, min);
        if (avail <= min)
        {
            return min;
        }

        float k = Math.Min(1.6f, avail / (float)Math.Max(1, min));
        if (k <= 1.02f)
        {
            return min;
        }

        int stretched = LayoutVertical(width, s * k);
        return stretched <= avail ? stretched : min;
    }

    /// <summary>Actual geometry computation; <paramref name="vs"/> scales vertical spacing.</summary>
    private int LayoutVertical(int width, float vs)
    {
        var theme = Theme.Current;
        float s = Scale;

        // Rhythm on a 4px grid: 16 margin, 6 under the title, 18 between sections; sized fit 1280x800 at 150%.
        _pad = (int)Math.Round(16 * s);
        _dayLabelW = (int)Math.Round(34 * s);
        _gap = Math.Max(2, (int)Math.Round(3 * vs));
        _titleBandH = Math.Max(Ui.MeasureHeight(theme.FontBodyMedium) + (int)Math.Round(2 * s),
            (int)Math.Round(22 * s));
        _tickBandH = Math.Max(Ui.MeasureHeight(theme.FontCaption), (int)Math.Round(14 * s));
        _bandGap = Math.Max(4, (int)Math.Round(6 * vs));
        _sectionGap = Math.Max(12, (int)Math.Round(18 * vs));

        int availW = Math.Max(80, width - _pad * 2 - _dayLabelW);
        int dayTitleTop = _pad;

        _strip = _daily.Count > 0 && _daily.Count <= 13;
        int dayTop = dayTitleTop + _titleBandH + _bandGap;
        if (_strip)
        {
            _stripLineH = Ui.MeasureHeight(theme.FontCaption);
            _stripCellH = Math.Max((int)Math.Round(22 * vs), (int)Math.Round(26 * vs));
            _stripColW = Math.Max(1, availW / _daily.Count);
            _stripBlockW = Math.Clamp(_stripColW - (int)Math.Round(14 * s),
                (int)Math.Round(36 * s), (int)Math.Round(160 * s));
            _stripBodyH = _stripLineH + (int)Math.Round(4 * vs) + _stripCellH +
                          (int)Math.Round(4 * vs) + _stripLineH;
            _dayCell = _stripCellH;
            _dayGrid = new Rectangle(_pad + _dayLabelW, dayTop, _stripColW * _daily.Count, _stripBodyH);
        }
        else
        {
            int totalSlots = _firstDow + Math.Max(1, _daily.Count);
            int weeks = Math.Max(1, (totalSlots + 6) / 7);
            _dayCell = Math.Clamp((availW - _gap * (weeks - 1)) / weeks,
                (int)Math.Round(4 * s), (int)Math.Round(16 * s));
            int dayGridW = weeks * (_dayCell + _gap) - _gap;
            int dayGridH = 7 * (_dayCell + _gap) - _gap;
            _dayGrid = new Rectangle(_pad + _dayLabelW, dayTop, dayGridW, dayGridH);
        }

        _hourTop = _dayGrid.Bottom + _sectionGap;
        _tickTop = _hourTop + _titleBandH + _bandGap;
        int hourGridTop = _tickTop + _tickBandH + (int)Math.Round(4 * vs);

        // Cells fill the width up to 64px; a fixed 22px left a blank right side in wide windows.
        _hourCellW = Math.Clamp((availW - _gap * 23) / 24,
            (int)Math.Round(6 * s), (int)Math.Round(64 * s));
        _hourCellH = Math.Clamp((int)Math.Round(24 * vs),
            (int)Math.Round(14 * vs), (int)Math.Round(30 * vs));
        int hourGridW = 24 * (_hourCellW + _gap) - _gap;
        int hourGridX = _pad + _dayLabelW + Math.Max(0, (availW - hourGridW) / 2);
        _hourGrid = new Rectangle(hourGridX, hourGridTop, hourGridW, 7 * (_hourCellH + _gap) - _gap);

        return _hourGrid.Bottom + _pad;
    }

    /// <summary>Loads data and repaints; weekHour is a [7,24] matrix with Monday = 0.</summary>
    public void SetData(IReadOnlyList<DayCell>? daily, int[,]? weekHour, int totalEvents)
    {
        _daily.Clear();
        if (daily is not null)
        {
            _daily.AddRange(daily);
        }

        Array.Clear(_weekHour, 0, _weekHour.Length);
        if (weekHour is not null)
        {
            for (int d = 0; d < 7; d++)
            {
                for (int h = 0; h < 24; h++)
                {
                    if (d < weekHour.GetLength(0) && h < weekHour.GetLength(1))
                    {
                        _weekHour[d, h] = weekHour[d, h];
                    }
                }
            }
        }

        _totalEvents = totalEvents;
        _dayMax = Math.Max(1, _daily.Count == 0 ? 1 : _daily.Max(c => c.Total));
        _hourMax = Math.Max(1, MaxHour());
        // The window often starts mid-week; align the grid by the first day's weekday or labels shift.
        _firstDow = _daily.Count == 0 ? 0 : ((int)_daily[0].Day.DayOfWeek + 6) % 7;
        _hoverDay = -1;
        _hoverHourCell = -1;
        Invalidate();
    }

    private int MaxHour()
    {
        int max = 1;
        for (int d = 0; d < 7; d++)
        {
            for (int h = 0; h < 24; h++)
            {
                max = Math.Max(max, _weekHour[d, h]);
            }
        }

        return max;
    }

    /// <summary>Zero maps to SecondarySurface; non-zero blends toward Primary with sqrt compensation.</summary>
    private Color Ramp(int value, int max)
    {
        var theme = Theme.Current;
        if (value <= 0)
        {
            return theme.SecondarySurface;
        }

        double t = 0.18 + 0.82 * Math.Sqrt(Math.Clamp(value / (double)max, 0, 1));
        return Theme.Blend(theme.SecondarySurface, theme.Primary, t);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        if (_daily.Count == 0 && _totalEvents == 0)
        {
            TextRenderer.DrawText(g, L10n.T("暂无活动数据", "No activity yet"), theme.FontBody, ClientRectangle, theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            _dayGrid = Rectangle.Empty;
            _hourGrid = Rectangle.Empty;
            return;
        }

        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        ComputeGeometry(ClientSize.Width);
        string[] dowLabels = { L10n.T("一", "M"), L10n.T("二", "T"), L10n.T("三", "W"), L10n.T("四", "T"), L10n.T("五", "F"), L10n.T("六", "S"), L10n.T("日", "S") };
        string[] dowFull = { L10n.T("周一", "Mon"), L10n.T("周二", "Tue"), L10n.T("周三", "Wed"), L10n.T("周四", "Thu"), L10n.T("周五", "Fri"), L10n.T("周六", "Sat"), L10n.T("周日", "Sun") };
        int right = ClientSize.Width - _pad;

        DrawSectionHeader(g, theme, L10n.T("最近 ", "Last ") + _daily.Count + L10n.T(" 天", " days"),
            _strip
                ? (L10n.IsEnglish ? $"{_daily[0].Day:MM-dd} → {_daily[^1].Day:MM-dd} · Select a day for details" : $"{_daily[0].Day:MM-dd} → {_daily[^1].Day:MM-dd} · 点一格看当天变更")
                : (L10n.IsEnglish ? $"{_daily[0].Day:MM-dd} → {_daily[^1].Day:MM-dd} · Weekly view · Select a day for details" : $"{_daily[0].Day:MM-dd} → {_daily[^1].Day:MM-dd} · 按周排列 · 点一格看当天变更"),
            _pad, right, _dayMax, L10n.T("项/日", "items/day"));

        if (_strip)
        {
            for (int i = 0; i < _daily.Count; i++)
            {
                var column = DayRect(i);
                var cell = _daily[i];
                int blockX = column.X + (column.Width - _stripBlockW) / 2;
                int blockY = column.Y + _stripLineH + (int)Math.Round(6 * s);
                var block = new Rectangle(blockX, blockY, _stripBlockW, _stripCellH);

                TextRenderer.DrawText(g, dowFull[((int)cell.Day.DayOfWeek + 6) % 7], theme.FontCaption,
                    new Rectangle(column.X, column.Y, column.Width, _stripLineH), theme.TextSecondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                using (var brush = new SolidBrush(Ramp(cell.Total, _dayMax)))
                {
                    Theme.FillRoundedRectangle(g, brush, block, Math.Max(2, (int)Math.Round(5 * s)));
                }

                if (cell.Total == 0)
                {
                    using var zeroPen = new Pen(Theme.Alpha(theme.Border, theme.IsDark ? 210 : 170), 1f);
                    Theme.DrawRoundedRectangle(g, zeroPen, block, Math.Max(2, (int)Math.Round(5 * s)));
                }

                string bottom = $"{cell.Day:MM-dd} · {cell.Total:N0}";
                TextRenderer.DrawText(g, bottom, theme.FontCaption,
                    new Rectangle(column.X, block.Bottom + (int)Math.Round(6 * s), column.Width, _stripLineH),
                    theme.TextSecondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                if (_hoverDay == i)
                {
                    using var pen = new Pen(theme.BorderFocus, 1.6f);
                    Theme.DrawRoundedRectangle(g, pen, block, Math.Max(2, (int)Math.Round(5 * s)));
                }
            }
        }
        else
        {
            int totalSlots = _firstDow + _daily.Count;
            int weeks = Math.Max(1, (totalSlots + 6) / 7);
            int dayGridW = weeks * (_dayCell + _gap) - _gap;

            string? lastMonth = null;
            for (int i = 0; i < _daily.Count; i++)
            {
                string month = _daily[i].Day.ToString(L10n.T("M月", "MM"));
                if (month == lastMonth)
                {
                    continue;
                }

                lastMonth = month;
                TextRenderer.DrawText(g, month, theme.FontCaption,
                    new Rectangle(DayRect(i).X, _pad, (int)Math.Round(34 * s), _titleBandH),
                    theme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.NoPrefix);
            }

            for (int d = 0; d < 7; d++)
            {
                if (dowLabels[d].Length == 0)
                {
                    continue;
                }

                TextRenderer.DrawText(g, dowLabels[d], theme.FontCaption,
                    new Rectangle(_dayGrid.X - _dayLabelW, _dayGrid.Y + d * (_dayCell + _gap),
                        _dayLabelW - 6, _dayCell + _gap),
                    theme.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.NoPrefix);
            }

            for (int i = 0; i < _daily.Count; i++)
            {
                var cellRect = DayRect(i);
                int value = _daily[i].Total;
                using var brush = new SolidBrush(Ramp(value, _dayMax));
                Theme.FillRoundedRectangle(g, brush, cellRect, Math.Max(1, (int)Math.Round(2 * s)));
                if (value == 0)
                {
                    // Zero-event days are nearly Surface; a 1px outline keeps the cell visible.
                    using var zeroPen = new Pen(Theme.Alpha(theme.Border, theme.IsDark ? 210 : 170), 1f);
                    Theme.DrawRoundedRectangle(g, zeroPen, cellRect, Math.Max(1, (int)Math.Round(2 * s)));
                }
            }

            if (_hoverDay >= 0 && _hoverDay < _daily.Count)
            {
                using var pen = new Pen(theme.BorderFocus, 1.6f);
                Theme.DrawRoundedRectangle(g, pen, DayRect(_hoverDay), Math.Max(1, (int)Math.Round(2 * s)));
            }
        }

        DrawSectionHeader(g, theme, L10n.T("星期 × 小时", "Day × hour"),
            (L10n.IsEnglish ? $"Last {Math.Max(1, _daily.Count)} days · Select a time slot to see changes" : $"最近 {Math.Max(1, _daily.Count)} 天累计 · 点一格下钻该时段"),
            _hourTop, right, _hourMax, L10n.T("项/格", "items/cell"));

        for (int h = 0; h < 24; h += 6)
        {
            TextRenderer.DrawText(g, h + L10n.T("时", ":00"), theme.FontCaption,
                new Rectangle(_hourGrid.X + h * (_hourCellW + _gap), _tickTop,
                    (int)Math.Round(34 * s), _tickBandH),
                theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
        }

        for (int d = 0; d < 7; d++)
        {
            if (dowLabels[d].Length == 0)
            {
                continue;
            }

            TextRenderer.DrawText(g, dowLabels[d], theme.FontCaption,
                new Rectangle(_hourGrid.X - _dayLabelW, _hourGrid.Y + d * (_hourCellH + _gap),
                    _dayLabelW - 6, _hourCellH + _gap),
                theme.TextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
        }

        for (int d = 0; d < 7; d++)
        {
            for (int h = 0; h < 24; h++)
            {
                var cellRect = HourRect(d, h);
                using var brush = new SolidBrush(Ramp(_weekHour[d, h], _hourMax));
                Theme.FillRoundedRectangle(g, brush, cellRect, Math.Max(1, (int)Math.Round(2 * s)));
                if (_weekHour[d, h] == 0)
                {
                    // Zero cells are indistinguishable from Surface; a 1px outline keeps the grid readable.
                    using var zeroPen = new Pen(Theme.Alpha(theme.Border, theme.IsDark ? 210 : 170), 1f);
                    Theme.DrawRoundedRectangle(g, zeroPen, cellRect, Math.Max(1, (int)Math.Round(2 * s)));
                }
            }
        }

        if (_hoverHourCell >= 0)
        {
            using var pen = new Pen(theme.BorderFocus, 1.6f);
            Theme.DrawRoundedRectangle(g, pen, HourRect(_hoverHourCell / 24, _hoverHourCell % 24),
                Math.Max(1, (int)Math.Round(2 * s)));
        }
    }

    /// <summary>Section header: title, caption and the legend on the right.</summary>
    private void DrawSectionHeader(Graphics g, Theme theme, string title, string caption,
        int y, int right, int max, string unit)
    {
        float s = Scale;
        int titleW = Ui.MeasureWidth(title, theme.FontBodyMedium) + 4;
        TextRenderer.DrawText(g, title, theme.FontBodyMedium,
            new Rectangle(_pad, y, titleW, _titleBandH), theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);

        int legendW = LegendWidth(theme, max, unit);
        int captionX = _pad + titleW + (int)Math.Round(10 * s);
        int captionW = right - legendW - (int)Math.Round(16 * s) - captionX;
        if (captionW > (int)Math.Round(80 * s))
        {
            TextRenderer.DrawText(g, caption, theme.FontCaption,
                new Rectangle(captionX, y, captionW, _titleBandH), theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        DrawLegend(g, theme, right, y, max, unit);
    }

    private int LegendWidth(Theme theme, int max, string unit)
    {
        float s = Scale;
        int sw = Math.Max(8, (int)Math.Round(11 * s));
        int lg = Math.Max(2, (int)Math.Round(3 * s));
        return Ui.MeasureWidth("0", theme.FontCaption) + 6 + 5 * sw + 4 * lg + 6 +
               Ui.MeasureWidth(max.ToString("N0"), theme.FontCaption) + 6 +
               Ui.MeasureWidth(unit, theme.FontCaption);
    }

    /// <summary>Legend from 0 through five shades to the peak, with unit.</summary>
    private void DrawLegend(Graphics g, Theme theme, int right, int y, int max, string unit)
    {
        float s = Scale;
        int sw = Math.Max(8, (int)Math.Round(11 * s));
        int lg = Math.Max(2, (int)Math.Round(3 * s));
        int swatchY = y + (_titleBandH - sw) / 2;

        string zero = "0";
        string peak = max.ToString("N0");
        int zeroW = Ui.MeasureWidth(zero, theme.FontCaption);
        int peakW = Ui.MeasureWidth(peak, theme.FontCaption);
        int unitW = Ui.MeasureWidth(unit, theme.FontCaption);
        int total = LegendWidth(theme, max, unit);
        int x = right - total;

        TextRenderer.DrawText(g, zero, theme.FontCaption,
            new Rectangle(x, y, zeroW, _titleBandH), theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);
        x += zeroW + 6;

        for (int i = 0; i < 5; i++)
        {
            int v = i == 0 ? 0 : (int)Math.Round(max * Math.Pow((i + 1) / 5.0, 2));
            using var brush = new SolidBrush(Ramp(v, max));
            Theme.FillRoundedRectangle(g, brush, new Rectangle(x + i * (sw + lg), swatchY, sw, sw),
                Math.Max(1, (int)Math.Round(2 * s)));
        }

        x += 5 * sw + 4 * lg + 6;
        TextRenderer.DrawText(g, peak, theme.FontCaption,
            new Rectangle(x, y, peakW + 2, _titleBandH), theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);
        x += peakW + 6;
        TextRenderer.DrawText(g, unit, theme.FontCaption,
            new Rectangle(x, y, unitW + 2, _titleBandH), theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);
    }

    private Rectangle DayRect(int index)
    {
        int gap = _gap;   // Same spacing as layout; a second value would desync drawing and hit-testing.
        if (_strip)
        {
            // Whole column is clickable in strip mode; 16px cells are hard to hit.
            return new Rectangle(_dayGrid.X + index * _stripColW, _dayGrid.Y, _stripColW, _dayGrid.Height);
        }

        // Offset by _firstDow before laying out 7 rows, so cells align with the weekday labels.
        int absolute = _firstDow + index;
        int w = absolute / 7;
        int d = absolute % 7;
        return new Rectangle(_dayGrid.X + w * (_dayCell + gap), _dayGrid.Y + d * (_dayCell + gap), _dayCell, _dayCell);
    }

    private Rectangle HourRect(int dow, int hour)
    {
        int gap = _gap;
        return new Rectangle(_hourGrid.X + hour * (_hourCellW + gap),
            _hourGrid.Y + dow * (_hourCellH + gap), _hourCellW, _hourCellH);
    }

    private int DayAt(Point p)
    {
        if (!_dayGrid.Contains(p) || _daily.Count == 0)
        {
            return -1;
        }

        for (int i = 0; i < _daily.Count; i++)
        {
            if (DayRect(i).Contains(p))
            {
                return i;
            }
        }

        return -1;
    }

    private int HourAt(Point p)
    {
        if (!_hourGrid.Contains(p))
        {
            return -1;
        }

        for (int d = 0; d < 7; d++)
        {
            for (int h = 0; h < 24; h++)
            {
                if (HourRect(d, h).Contains(p))
                {
                    return d * 24 + h;
                }
            }
        }

        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int day = DayAt(e.Location);
        int hour = day < 0 ? HourAt(e.Location) : -1;
        bool changed = day != _hoverDay || hour != _hoverHourCell;
        _hoverDay = day;
        _hoverHourCell = hour;

        if (day >= 0)
        {
            var c = _daily[day];
            _tip.ShowAtCursor(new HoverPopup.Spec
            {
                Title = c.Day.ToString("yyyy-MM-dd（ddd）"),
                Accent = Ramp(c.Total, _dayMax),
                Rows =
                {
                    (L10n.T("新建", "Created"), (L10n.IsEnglish ? $"{c.Created:N0} items" : $"{c.Created:N0} 项")),
                    (L10n.T("删除", "Deleted"), (L10n.IsEnglish ? $"{c.Deleted:N0} items" : $"{c.Deleted:N0} 项")),
                    (L10n.T("修改/改名", "Edit / rename"), (L10n.IsEnglish ? $"{c.Modified:N0} items" : $"{c.Modified:N0} 项")),
                },
                Footer = L10n.T("点击下钻该日变更记录", "View changes on this day"),
            });
        }
        else if (hour >= 0)
        {
            int d = hour / 24;
            int h = hour % 24;
            string[] dowNames = { L10n.T("周一", "Mon"), L10n.T("周二", "Tue"), L10n.T("周三", "Wed"), L10n.T("周四", "Thu"), L10n.T("周五", "Fri"), L10n.T("周六", "Sat"), L10n.T("周日", "Sun") };
            _tip.ShowAtCursor(new HoverPopup.Spec
            {
                Title = $"{dowNames[d]} {h:00}:00–{h:00}:59",
                Accent = Ramp(_weekHour[d, h], _hourMax),
                Rows = { (L10n.T("事件", "Events"), (L10n.IsEnglish ? $"{_weekHour[d, h]:N0} items" : $"{_weekHour[d, h]:N0} 项")) },
                Footer = L10n.T("点击下钻该时段变更记录", "View changes in this hour"),
            });
        }
        else
        {
            _tip.Hide();
        }

        if (changed)
        {
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _tip.Hide();
        if (_hoverDay != -1 || _hoverHourCell != -1)
        {
            _hoverDay = -1;
            _hoverHourCell = -1;
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int day = DayAt(e.Location);
        if (day >= 0)
        {
            DayClicked?.Invoke(_daily[day]);
            return;
        }

        int hour = HourAt(e.Location);
        if (hour >= 0)
        {
            HourClicked?.Invoke(hour / 24, hour % 24);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose();
        }

        base.Dispose(disposing);
    }
}
