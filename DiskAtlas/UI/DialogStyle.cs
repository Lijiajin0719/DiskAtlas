namespace DiskAtlas.UI;

internal static class DialogStyle
{
    internal const int Gap = 8, RowGap = 6, Inset = 20, ButtonHeight = Theme.ControlHeight + 2;

    internal static int Height(Control owner) => NightCommandChrome.RowHeight(
        owner.LogicalToDeviceUnits(ButtonHeight), owner.LogicalToDeviceUnits(10), Theme.Current);

    internal static void PaintCard(Graphics g, Rectangle bounds, Theme theme, int radius)
    {
        if (bounds.Width < 2 || bounds.Height < 2) return;
        var saved = g.Save();
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(theme.Surface);
        Theme.FillRoundedRectangle(g, fill, bounds, radius);
        g.Restore(saved);
    }

    internal static void Command(FluentButton button)
    {
        button.CommandRole = button.Tone switch
        {
            FluentButton.ButtonTone.Primary => NightCommandRole.Primary,
            FluentButton.ButtonTone.Neutral => NightCommandRole.Utility,
            _ => NightCommandRole.Ordinary
        };
        button.Font = button.Tone == FluentButton.ButtonTone.Primary
            ? Theme.Current.FontBodyMedium : Theme.Current.FontBody;
        button.ContentPadding = 28;
        button.TabStop = true;
        button.AccessibleName ??= button.Text;
    }

    internal static void Badge(Graphics g, Rectangle rect, AppIcon icon, Color ink, Color fill)
    {
        using var brush = new SolidBrush(fill);
        Theme.FillRoundedRectangle(g, brush, rect, Math.Max(1, rect.Height * Theme.RadiusCard / 30));
        int inset = rect.Height / 5;
        Icons.Draw(g, icon, Rectangle.Inflate(rect, -inset, -inset), ink, Math.Max(1.5f, rect.Height / 20f));
    }

    internal static void Title(Label label, AppIcon icon, bool warning = false)
    {
        label.Name = "DialogTitle";
        label.TextAlign = ContentAlignment.MiddleLeft;
        label.UseMnemonic = false;
        label.Paint += (_, e) =>
        {
            var t = Theme.Current;
            int edge = Math.Min(label.Height, label.LogicalToDeviceUnits(30));
            var box = new Rectangle(0, (label.Height - edge) / 2, edge, edge);
            Badge(e.Graphics, box, icon, warning ? t.Danger : t.Primary,
                warning ? Theme.Blend(t.Surface, t.Danger, .12) : t.PrimarySubtle);
        };
    }

    // The owner already selected monitor-scaled fonts. WinForms can scale them a second time on first show.
    internal static void BindFonts(Form form)
    {
        static Font[] Roles(Theme t) =>
            [t.FontMicro, t.FontCaption, t.FontBody, t.FontBodyMedium, t.FontSubtitle, t.FontTitle, t.FontDisplay, t.FontCode];
        var roles = Roles(Theme.Current);
        var faces = new List<(Control Control, Font Font, int Role)>();
        void Collect(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is NightTitleBar) continue;
                if (c is Label or TextBoxBase or ListBox or ButtonBase)
                    faces.Add((c, c.Font, Array.IndexOf(roles, c.Font)));
                else if (c.HasChildren && c is not DataGridView) Collect(c);
            }
        }
        Collect(form);
        void Apply()
        {
            var current = Roles(Theme.Current);
            foreach (var (c, font, role) in faces)
            {
                var target = role < 0 ? font : current[role];
                if (!c.IsDisposed && !c.Font.Equals(target)) c.Font = target;
            }
        }
        form.Load += (_, _) => Apply();
        if (form is DeskDialog) form.DpiChanged += (_, _) => Apply();
    }

    internal readonly record struct ListRow(string Name, string Detail, Color Accent);

    internal static void DrawRow(ThemedListBox list, DrawItemEventArgs e, ListRow row)
    {
        var t = Theme.Current;
        var g = e.Graphics;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        int D(int n) => list.LogicalToDeviceUnits(n);
        using var surface = new SolidBrush(t.Surface);
        g.FillRectangle(surface, e.Bounds);
        var card = Rectangle.Inflate(e.Bounds, -D(1), -D(2));
        if (card.Width <= D(50) || card.Height < D(8)) return;
        var saved = g.Save();
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(selected ? t.PrimarySubtle : Theme.Blend(t.Surface, t.SecondarySurface, .58));
        Theme.FillRoundedRectangle(g, fill, card, D(Theme.RadiusControl));
        using var dot = new SolidBrush(row.Accent);
        g.FillEllipse(dot, card.Left + D(12), card.Top + (card.Height - D(8)) / 2, D(8), D(8));
        g.Restore(saved);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        int left = card.Left + D(30), right = card.Right - D(12);
        int detail = Math.Min((right - left) / 2, Ui.MeasureWidth(row.Detail, t.FontCaption) + D(2));
        int name = Math.Max(1, right - detail - D(10) - left);
        TextRenderer.DrawText(g, row.Name, selected ? t.FontBodyMedium : t.FontBody,
            new Rectangle(left, card.Top, name, card.Height), selected ? t.Primary : t.TextPrimary, flags);
        TextRenderer.DrawText(g, row.Detail, t.FontCaption,
            new Rectangle(right - detail, card.Top, detail, card.Height), t.TextSecondary, flags | TextFormatFlags.Right);
        if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
    }

    internal static void StyleList(ThemedListBox list, Func<int, ListRow?> describe)
    {
        list.ApplyTheme();
        if (SystemInformation.HighContrast)
        {
            list.BackColor = SystemColors.Window;
            list.ForeColor = SystemColors.WindowText;
            return;
        }
        list.DialogRow = describe;
        list.DrawMode = DrawMode.OwnerDrawFixed;
        void Fit() => list.ItemHeight = Math.Max(list.LogicalToDeviceUnits(38),
            Ui.MeasureHeight(list.Font) + list.LogicalToDeviceUnits(6));
        list.HandleCreated += (_, _) => Fit();
        list.DpiChangedAfterParent += (_, _) => Fit();
        Fit();
    }

    internal static void Layout(DeskDialog form, int logicalWidth, Func<Sheet, int> arrange,
        int? ownerDpi = null, Size? preferred = null)
    {
        form.InstallSheet();
        bool resizable = form.FormBorderStyle == FormBorderStyle.Sizable;
        bool caption = form.FormBorderStyle != FormBorderStyle.None;
        foreach (var b in form.Controls.OfType<FluentButton>())
        {
            b.AutoFit = false;
            Command(b);
        }

        foreach (var check in form.Controls.OfType<ThemedCheckBox>()) check.AutoFit = false;
        BindFonts(form);
        bool busy = false;
        Size design = Size.Empty;
        void Reflow(bool reset)
        {
            if (busy || form.IsDisposed || form.Disposing || form.WindowState == FormWindowState.Minimized) return;
            busy = true;
            form.SuspendLayout();
            try
            {
                int dpi = form.IsHandleCreated ? form.DeviceDpi : ownerDpi ?? form.DeviceDpi;
                Sheet sheet;
                if (reset)
                {
                    sheet = new Sheet(dpi, (int)Math.Round(logicalWidth * dpi / 96d), 0, caption);
                    design = new Size(sheet.Width, arrange(sheet));
                    var area = (form.Owner is { } owner && !form.Visible
                        ? Screen.FromControl(owner) : Screen.FromRectangle(form.Bounds)).WorkingArea;
                    int w = Math.Min(design.Width, area.Width), h = Math.Min(design.Height, area.Height);
                    var minimum = new Size(w, h);
                    if (preferred is Size larger)
                    {
                        w = Math.Max(w, Math.Min(sheet.Px(larger.Width), area.Width));
                        h = Math.Max(h, Math.Min(sheet.Px(larger.Height), area.Height));
                    }
                    form.MinimumSize = Size.Empty;
                    form.AutoScrollMinSize = minimum != design ? design : Size.Empty;
                    form.AutoScroll = minimum != design;
                    if (form.IsHandleCreated) form.Size = new Size(w, h);
                    else form.ClientSize = new Size(w, h);
                    if (resizable) form.MinimumSize = preferred is null ? form.Size : minimum;
                    form.SetSheetBounds(sheet.Card(design.Height));
                }
                if (resizable && form.ClientSize.Width >= design.Width && form.ClientSize.Height >= design.Height)
                {
                    var client = form.ClientSize;
                    if (reset && client == design) return;
                    sheet = new Sheet(dpi, client.Width, client.Height - design.Height, caption, client.Height);
                    arrange(sheet);
                    form.SetSheetBounds(sheet.Card(client.Height));
                }
            }
            finally { form.ResumeLayout(true); busy = false; }
        }

        Reflow(true);
        form.Load += (_, _) =>
        {
            Reflow(true);
            if (form.StartPosition == FormStartPosition.CenterParent && form.Owner is { } owner)
            {
                var r = Screen.FromControl(owner).WorkingArea;
                form.Location = new Point(
                    Math.Clamp(owner.Left + (owner.Width - form.Width) / 2, r.Left, Math.Max(r.Left, r.Right - form.Width)),
                    Math.Clamp(owner.Top + (owner.Height - form.Height) / 2, r.Top, Math.Max(r.Top, r.Bottom - form.Height)));
            }
        };
        form.DpiChanged += (_, _) =>
        {
            if (form.IsHandleCreated && !form.Disposing) form.BeginInvoke(() => Reflow(true));
        };
        if (resizable) form.ClientSizeChanged += (_, _) => Reflow(false);
    }

    internal sealed class Sheet(int dpi, int width, int extra, bool caption, int height = 0)
    {
        private bool _footer;
        public int Width => width;
        public int Extra => extra;
        public int Px(int value) => (int)Math.Round(value * dpi / 96d);
        public int Outer => Px(14);
        public int CardTop => (caption ? Px(48) : 0) + Px(10);
        public int Top => CardTop + Px(16);
        public int Left => Outer + Px(16);
        public int Right => Width - Left;
        public int Span => Width - 2 * Left;
        public int Space => Px(Gap);
        public int FooterGap => Px(14);
        public int Row => NightCommandChrome.RowHeight(Px(ButtonHeight), Px(10), Theme.Current);
        public Rectangle Card(int bottom) => Rectangle.FromLTRB(Outer, CardTop, Width - Outer,
            bottom - (_footer ? Row + 2 * FooterGap : Outer));

        public int Heading(Label label)
        {
            int h = Math.Max(Px(30), Ui.MeasureHeight(label.Font) + Px(4));
            label.Padding = new Padding(Px(30) + Space, 0, 0, 0);
            label.SetBounds(Left, Top, Span, h);
            return label.Bottom + Px(RowGap);
        }

        public int Paragraph(Label label, int top, int lines = 1)
        {
            int h = Math.Max(Ui.MeasureHeight(label.Font) * lines,
                TextMetrics.WrappedHeight(label.Text, label.Font, Span)) + Px(4);
            label.SetBounds(Left, top, Span, h);
            return label.Bottom + Space;
        }

        public void Field(Label label, Control input, int x, int y, int labelWidth, int right)
        {
            label.TextAlign = ContentAlignment.MiddleLeft;
            int measured = TextRenderer.MeasureText(label.Text, label.Font, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            label.SetBounds(x, y, Math.Max(labelWidth, measured + Px(4)), Row);
            input.SetBounds(label.Right + Space, y, right - label.Right - Space, Row);
            input.AccessibleName ??= label.Text.TrimEnd('：');
        }

        private int ButtonWidth(FluentButton b) => Math.Max(b.MinimumSize.Width, Math.Max(Px(82),
            TextRenderer.MeasureText(b.Text, b.Font, Size.Empty, TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + Px(b.ContentPadding)));

        public void InlineButton(int top, FluentButton b)
        {
            int w = ButtonWidth(b);
            b.SetBounds(Right - w, top, w, Row);
        }

        public int Buttons(int cardBottom, bool alignRight, params FluentButton[] buttons)
        {
            _footer = true;
            int y = height > 0 ? height - Row - FooterGap : cardBottom + FooterGap;
            int x = alignRight ? Width - Outer : Outer;
            foreach (var b in buttons)
            {
                int w = ButtonWidth(b);
                b.CornerBackdrop = Theme.Current.Background;
                b.SetBounds(alignRight ? x - w : x, y, w, Row);
                x += (w + Space) * (alignRight ? -1 : 1);
            }
            return y + Row + FooterGap;
        }
    }
}
