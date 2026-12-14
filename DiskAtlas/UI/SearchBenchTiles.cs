using System.Drawing.Drawing2D;

namespace DiskAtlas.UI;

internal sealed partial class SearchBenchDialog
{
    private sealed class StudioPanel : Panel
    {
        private readonly bool _card;
        internal StudioPanel(bool card = false)
        {
            _card = card;
            DoubleBuffered = card;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(_card ? Parent?.BackColor ?? Theme.Current.Background : BackColor);
            if (!_card || Width < 3 || Height < 3) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(BackColor);
            Theme.FillRoundedRectangle(g, brush, ClientRectangle, LogicalToDeviceUnits(Theme.RadiusCard));
        }
    }

    private sealed class RecipeTile : Button
    {
        private readonly (AppIcon Icon, string Hint)[] Art =
        [
            (AppIcon.Doc, L10n.T("7 天内修改", "Last 7 days")), (AppIcon.Disk, L10n.T("512 MB 起", "512 MB+")),
            (AppIcon.Image, L10n.T("今天创建", "Created today")), (AppIcon.Code, L10n.T("7 天内修改", "Last 7 days")),
            (AppIcon.Clock, L10n.T("回看 3 天前", "3 days ago")), (AppIcon.Search, L10n.T("不附加条件", "No filters"))
        ];
        private readonly int _index;
        private bool _hot, _selected;
        internal bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                AccessibleDescription = Art[_index].Hint + (value ? L10n.T("，已选择", ", selected") : "");
                Invalidate();
            }
        }

        internal RecipeTile(int index, string title)
        {
            _index = index;
            Name = $"DeskRecipe{index}";
            AccessibleName = Text = title;
            AccessibleDescription = Art[index].Hint;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            TabStop = true;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 6 || Height < 6) return;
            int D(int n) => LogicalToDeviceUnits(n);
            var g = e.Graphics;
            var t = Theme.Current;
            g.Clear(t.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var ink = _index switch
            {
                1 => t.Warning,
                2 => t.Success,
                3 => t.IsDark ? Color.FromArgb(183, 156, 255) : Color.FromArgb(120, 78, 183),
                4 => t.IsDark ? Color.FromArgb(107, 203, 221) : Color.FromArgb(16, 108, 134),
                _ => t.Primary
            };
            Color fill = Selected ? t.PrimarySubtle : _hot ? t.SurfaceHover : Theme.Blend(t.Surface, t.SecondarySurface, .5);
            using var path = Theme.CreateRoundedPath(new Rectangle(1, 1, Width-3, Height-3), D(Theme.RadiusCard));
            using var face = new SolidBrush(fill);
            using var edge = new Pen(Selected || Focused ? t.Primary : _hot ? t.BorderStrong : t.Border,
                Selected || Focused ? D(2) : 1);
            g.FillPath(face, path);
            g.DrawPath(edge, path);
            int side = D(Width < D(155) ? 26 : 32);
            int x = D(Width < D(155) ? 9 : 13);
            var badge = new Rectangle(x, (Height-side)/2, side, side);
            DialogStyle.Badge(g, badge, Art[_index].Icon, ink, Theme.Blend(fill, ink, .14));
            int textX = badge.Right + D(9);
            int gap = D(3), h1 = t.FontBodyMedium.Height, h2 = t.FontCaption.Height;
            bool hint = Height >= h1+h2+gap+D(8);
            int y = (Height-h1-(hint ? h2+gap : 0))/2;
            int w = Width - textX - D(7);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, Text, t.FontBodyMedium, new Rectangle(textX,y,w,h1), t.TextPrimary, flags);
            if (hint)
                TextRenderer.DrawText(g, Art[_index].Hint, t.FontCaption,
                    new Rectangle(textX, y+h1+gap, w, h2), t.TextSecondary, flags);
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle,-D(4),-D(4)), t.BorderFocus, fill);
        }
    }
}
