using System.Drawing.Drawing2D;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class FullTextPage
{
    private const TextFormatFlags Line = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

    private static void Round(Graphics g, Rectangle rect, int radius, Color fill, Color edge = default)
    {
        if (rect.Width < 3 || rect.Height < 3) return;
        rect.Width--; rect.Height--;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.CreateRoundedPath(rect, radius);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        if (edge.IsEmpty) return;
        using var pen = new Pen(edge);
        g.DrawPath(pen, path);
    }

    private sealed class Surface : Panel
    {
        internal bool Header;
        internal bool ClipHostedChildren;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                if (ClipHostedChildren) p.Style |= 0x02000000; // WS_CLIPCHILDREN
                return p;
            }
        }
        internal int HeaderHeight;
        internal bool Card;
        internal bool Status;
        internal Color Dot;
        internal int[] Dividers = [];
        internal Surface()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var t = Theme.Current;
            var g = e.Graphics;
            if (Card)
            {
                g.Clear(t.Background);
                var rect = ClientRectangle;
                var radius = Status ? Height / 2 : LogicalToDeviceUnits(12);
                Round(g, rect, radius, t.Surface, t.Border);
                if (Header && Width > 3 && Height > 3)
                {
                    rect.Width--; rect.Height--;
                    using var path = Theme.CreateRoundedPath(rect, radius);
                    var state = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    using var fill = new SolidBrush(t.HeaderSurface);
                    g.FillRectangle(fill, 1, 1, Width - 2, HeaderHeight);
                    g.Restore(state);
                }
                if (Status)
                {
                    int d = LogicalToDeviceUnits(7);
                    using var dot = new SolidBrush(Dot);
                    g.FillEllipse(dot, LogicalToDeviceUnits(11), (Height - d) / 2, d, d);
                }
            }
            if (Dividers.Length > 0)
            {
                using var pen = new Pen(t.Border);
                foreach (int y in Dividers) g.DrawLine(pen, 1, y, Width - 2, y);
            }
            base.OnPaint(e);
        }
    }

    private enum PreviewGlyph { None, Float, Open }

    private sealed class Command : Button
    {
        internal bool Ghost, Primary, Arrow, Pill, Active, More;
        internal PreviewGlyph Glyph;
        internal string Caption = string.Empty;
        internal List<string> Items = new();
        private int _selection = -1;
        internal Action? SelectionChanged;
        internal int SelectedIndex
        {
            get => _selection;
            set
            {
                if (value < 0 || value >= Items.Count) return;
                _selection = value;
                Text = Items[value];
                AccessibleName = $"{Caption} {Text}";
                Invalidate();
            }
        }

        private bool _hover, _down;
        internal Command()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Items.Count == 0) return;
            var menu = ThemedMenus.Apply(new ContextMenuStrip());
            for (int i = 0; i < Items.Count; i++)
            {
                int index = i;
                var item = new ToolStripMenuItem(Items[i].Replace("&", "&&")) { Checked = i == SelectedIndex };
                item.Click += (_, _) =>
                {
                    if (index == SelectedIndex) return;
                    SelectedIndex = index;
                    SelectionChanged?.Invoke();
                };
                menu.Items.Add(item);
            }
            DisposePopupAfterClose(this, menu);
            menu.Show(this, 0, Height);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _down = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _down = false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var t = Theme.Current;
            int D(int i) => LogicalToDeviceUnits(i);
            var bg = Parent?.BackColor ?? t.Background;
            g.Clear(bg);
            if (Width < 4 || Height < 4) return;
            bool hot = Enabled && _hover;
            var ink = !Enabled ? t.TextMuted : Primary ? Color.White : Active ? t.Primary :
                Ghost && !hot ? t.TextSecondary : t.TextPrimary;
            var fill = Primary ? (_down ? t.PrimarySolidPressed : hot ? t.PrimarySolidHover : t.PrimarySolid)
                : _down || Active ? t.PrimarySubtle : hot ? t.SurfaceHover : Ghost ? bg : Pill ? t.SecondarySurface : t.Surface;
            var border = Focused && ShowFocusCues ? t.BorderFocus : Ghost || Primary ? Color.Empty : Active ? t.Primary : t.Border;
            Round(g, ClientRectangle, Pill ? Height / 2 : D(Height >= D(40) ? 11 : 8), fill, border);
            if (Glyph != PreviewGlyph.None)
            {
                var state = g.Save();
                float scale = D(16) / 24f;
                g.TranslateTransform((Width-D(16))/2f,(Height-D(16))/2f);
                g.ScaleTransform(scale,scale);
                using var pen = new Pen(ink, 1.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (Glyph == PreviewGlyph.Float)
                {
                    using var frame = Theme.CreateRoundedPath(new Rectangle(4,5,16,14),2);
                    g.DrawPath(pen,frame);
                    g.DrawLines(pen, new Point[] { new(14,5), new(14,11), new(20,11) });
                }
                else
                {
                    g.DrawLines(pen, new Point[] { new(14,5), new(19,5), new(19,10) });
                    g.DrawLine(pen,19,5,11,13);
                    g.DrawLines(pen, new Point[] { new(11,6), new(7,6), new(5,8), new(5,17), new(7,19), new(16,19), new(18,17), new(18,13) });
                }
                g.Restore(state);
                return;
            }
            if (More)
            {
                using var brush = new SolidBrush(ink);
                for (int i = -1; i <= 1; i++) g.FillEllipse(brush, Width / 2 + i * D(4) - D(1), Height / 2 - D(1), D(2), D(2));
                return;
            }
            int left = D(3), right = D(3);
            if (Arrow)
            {
                right = D(23);
                var x = Width - D(15);
                using var brush = new SolidBrush(t.TextMuted);
                g.FillPolygon(brush, new Point[] { new(x-D(3), Height/2-D(1)), new(x+D(3), Height/2-D(1)), new(x, Height/2+D(2)) });
            }
            if (Caption.Length > 0)
            {
                left = D(Pill ? 12 : 9);
                int w = TextMetrics.Width(Caption, Font);
                TextRenderer.DrawText(g, Caption, Font, new Rectangle(left, 0, w + D(2), Height), t.TextSecondary, Line);
                left += w + D(6);
            }
            var r = new Rectangle(left, 0, Width-left-right, Height);
            if (r.Width > 0) TextRenderer.DrawText(g, Text, Font, r, ink, Line | TextFormatFlags.HorizontalCenter);
        }
    }

    private sealed class FilterEditor : TextBox
    {
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg is not (0x318 or 0x317) || m.WParam == 0 || Focused || TextLength > 0 || PlaceholderText.Length == 0) return;
            using var g = Graphics.FromHdc(m.WParam);
            using var fill = new SolidBrush(BackColor);
            g.FillRectangle(fill, ClientRectangle);
            TextRenderer.DrawText(g, PlaceholderText, Font, ClientRectangle, Theme.Current.TextMuted, Line);
        }
    }

    private sealed class EditFrame : Panel
    {
        internal readonly TextBox Editor = new FilterEditor() { BorderStyle = BorderStyle.None };
        internal Label? Counter;
        internal string Caption = string.Empty;
        internal bool Compact;
        internal bool Outlined;
        internal EditFrame()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            Controls.Add(Editor);
            Editor.GotFocus += (_, _) => RefreshStyle();
            Editor.LostFocus += (_, _) => RefreshStyle();
            MouseDown += (_, _) => Editor.Focus();
            Cursor = Cursors.IBeam;
        }
        internal void RefreshStyle()
        {
            var theme = Theme.Current;
            Editor.BackColor = Editor.Focused || Outlined ? theme.Surface : theme.SecondarySurface;
            Editor.ForeColor = theme.TextPrimary;
            if (Counter != null) Counter.BackColor = Editor.BackColor;
            BackColor = theme.Surface;
            PerformLayout();
            Invalidate();
        }
        private int CaptionWidth => Caption.Length == 0 ? 0 : TextMetrics.Width(Caption, Font) + LogicalToDeviceUnits(6);
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Editor == null) return;
            int pad = LogicalToDeviceUnits(Compact ? 6 : 11);
            int counter = 0;
            if (Counter != null)
            {
                counter = Math.Min(Width / 2, TextMetrics.Width(Counter.Text, Counter.Font) + LogicalToDeviceUnits(5));
                Counter.SetBounds(Width - pad - counter, 2, counter, Math.Max(1, Height - 4));
                counter += LogicalToDeviceUnits(5);
            }
            int left = pad + CaptionWidth;
            int h = Editor.PreferredHeight;
            Editor.SetBounds(left, (Height-h)/2, Math.Max(1, Width-left-pad-counter), h);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var t = Theme.Current;
            var g = e.Graphics;
            g.Clear(t.Surface);
            Round(g, ClientRectangle, Caption.Length > 0 ? Height/2 : LogicalToDeviceUnits(Compact ? 6 : 8),
                Editor.BackColor, Editor.Focused || Outlined ? t.BorderFocus : t.Border);
            if (Caption.Length > 0)
                TextRenderer.DrawText(g, Caption, Font, new Rectangle(LogicalToDeviceUnits(11), 0, CaptionWidth, Height), t.TextSecondary, Line);
            base.OnPaint(e);
        }
    }
}
