namespace DiskAtlas.UI;

public sealed class OnboardingWindow : DeskDialog
{
    public OnboardingWindow(Theme theme, Rectangle? ownerBounds = null, int? ownerDpi = null)
    {
        Text = L10n.T("欢迎使用 DiskAtlas", "Welcome to DiskAtlas");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = ControlBox = MaximizeBox = MinimizeBox = false;
        BackColor = theme.Surface;
        Font = theme.FontBody;

        var owner = ownerBounds ?? Screen.PrimaryScreen!.WorkingArea;
        var area = Screen.FromRectangle(owner).WorkingArea;
        var guide = new Panel { AutoScroll = true, TabStop = false, BackColor = theme.Surface };
        var start = new FluentButton
        {
            Name = "StartUsing", Text = L10n.T("开始使用", "Get started"), Tone = FluentButton.ButtonTone.Primary,
            DialogResult = DialogResult.OK, TabIndex = 0
        };
        Controls.AddRange([guide, start]);
        AcceptButton = start;
        ActiveControl = start;

        var rows = new List<(Label Title, Label Detail)>();
        void AddTip(AppIcon icon, string title, string detail, Color accent)
        {
            var label = new Label
            {
                Text = title, Font = theme.FontBodyMedium, ForeColor = theme.TextPrimary,
                UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft, TabStop = false
            };
            var note = new Label
            {
                Text = detail, Font = theme.FontBody, ForeColor = theme.TextSecondary,
                UseMnemonic = false, TabStop = false
            };
            label.Paint += (_, e) =>
            {
                int side = label.Height;
                DialogStyle.Badge(e.Graphics, new Rectangle(0, 0, side, side), icon, accent,
                    Theme.Blend(theme.Surface, accent, .12));
            };
            rows.Add((label, note));
            guide.Controls.AddRange([label, note]);
        }

        AddTip(AppIcon.Database, L10n.T("首次建立索引", "Building your first index"), L10n.T("索引在后台建立。下次启动时会直接加载已有索引。", "DiskAtlas indexes your files in the background and reuses the index next time you open the app."), theme.Primary);
        AddTip(AppIcon.Search, L10n.T("按名称或条件查找", "Search by name or filter"), L10n.T("输入 *.pdf 查找 PDF 文件，输入 报告|总结 查找名称包含任一关键词的文件。", "Try *.pdf to find PDFs, or report|summary to find files with either word in their name."), theme.Success);
        AddTip(AppIcon.Bolt, L10n.T("随时回到搜索", "Get back to search"), L10n.T("双击托盘图标打开主窗口。按 Ctrl+F 聚焦搜索框，按 F1 查看快捷键。", "Double-click the tray icon to reopen DiskAtlas. Press Ctrl+F to start a search or F1 for shortcuts."), theme.Warning);

        DialogStyle.Layout(this, 550, d =>
        {
            int side = Math.Max(d.Px(30), Ui.MeasureHeight(theme.FontBodyMedium) + d.Px(4));
            int indent = side + d.Px(12);
            int width = d.Span - indent - SystemInformation.VerticalScrollBarWidth;
            int y = 0;
            foreach (var (title, note) in rows)
            {
                if (y > 0) y += d.Px(16);
                title.Padding = new Padding(indent, 0, 0, 0);
                title.SetBounds(0, y, d.Span - SystemInformation.VerticalScrollBarWidth, side);
                int h = TextMetrics.WrappedHeight(note.Text, note.Font, width) + d.Px(4);
                note.SetBounds(indent, title.Bottom + d.Px(2), width, h);
                y = note.Bottom;
            }

            int available = area.Height - d.Top - d.Row - d.Px(64);
            guide.SetBounds(d.Left, d.Top, d.Span, Math.Min(y, Math.Max(d.Px(72), available)));
            return d.Buttons(guide.Bottom + d.Px(16), true, start);
        }, ownerDpi);

        Location = new Point(
            Math.Clamp(owner.Left + (owner.Width - Width) / 2, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(owner.Top + (owner.Height - Height) / 2, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    protected override bool ProcessDialogKey(Keys keyData) =>
        keyData == Keys.Escape || base.ProcessDialogKey(keyData);
}
