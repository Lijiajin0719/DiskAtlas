using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DiskAtlas.UI;

/// <summary>Hotkey cheat sheet overlay; avoids Opacity, which forces WS_EX_LAYERED.</summary>
public sealed class HotkeyHelpOverlay : DeskDialog
{
    private static HotkeyHelpOverlay? _instance;

    private readonly Theme _theme;
    private readonly Animator _anim = new();
    private readonly Point _finalLocation;
    private readonly int _rowH, _keyColW, _visibleRows;
    private readonly DialogStyle.Sheet _sheet;
    private readonly FluentButton _close;
    private int _firstRow;

    private static readonly (string Keys, string What)[] Rows =
    {
        ("Ctrl + K / Ctrl + F", "打开文件检索并聚焦搜索框"),
        ("Ctrl + ,", "索引与设置页"),
        ("Ctrl + 1 ~ Ctrl + 8", "切换检索、统计、设置等页面"),
        ("Ctrl + 9 / Ctrl + 0", "打开 AI 空间 / 后台管理"),
        ("Ctrl + Q", "退出"),
        ("F5", "刷新 AI 空间或后台管理；其他页面同步索引"),
        ("Ctrl + Shift + R", "后台全盘重建索引"),
        ("Ctrl + Shift + B", "显示 / 隐藏悬浮球"),
        ("F1 / ?", "打开本快捷键速查"),
        ("Esc", "关闭弹窗、清空输入或返回文件检索"),
        ("空格", "预览选中的文件"),
        ("Enter / 双击", "打开"),
        ("Ctrl + Enter", "打开所在目录并选中"),
        ("F2 / Delete", "重命名 / 删除到回收站"),
        ("Ctrl + C / Ctrl + Shift + C", "复制完整路径 / 文件名"),
        ("Ctrl + Shift + E", "导出当前结果集（CSV/TSV/纯路径/JSON/EFU）"),
        ("表头单击 / Ctrl + 表头单击", "按列排序 / 设置二级排序"),
        ("表头右键", "列显隐、列顺序、按相关度排序（最匹配）"),
    };

    /// <summary>True while an overlay is open; MainForm checks it for layered Esc handling.</summary>
    public static bool IsOpen => _instance is { IsDisposed: false, Visible: true };

    public static bool CloseIfOpen()
    {
        if (!IsOpen)
        {
            return false;
        }

        _instance!.Close();
        return true;
    }

    public static void Toggle(Form owner)
    {
        if (IsOpen)
        {
            _instance!.Close();
            return;
        }

        var overlay = new HotkeyHelpOverlay(owner);
        _instance = overlay;
        overlay.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_instance, overlay))
            {
                _instance = null;
            }
        };
        overlay.Show(owner);
    }

    private HotkeyHelpOverlay(Form owner)
    {
        Text = AccessibleName = "快捷键速查";
        Icon = Ui.AppIcon();
        _theme = Theme.Current;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        BackColor = _theme.Background;
        Font = _theme.FontBody;
        InstallSheet();
        PopupChrome.Attach(this, () => PopupChrome.Desk(Theme.Current));

        int dpi = owner.DeviceDpi;
        int D(int n) => owner.LogicalToDeviceUnits(n);
        var work = Screen.FromControl(owner).WorkingArea;
        _keyColW = Rows.Max(item => Ui.MeasureWidth(item.Keys, _theme.FontCaption)) + D(20);
        int descW = Rows.Max(item => Ui.MeasureWidth(item.What, _theme.FontBody));
        int width = Math.Min(work.Width - D(16), Math.Max(D(620), _keyColW + descW + D(96)));
        _sheet = new DialogStyle.Sheet(dpi, width, 0, false);
        _rowH = Math.Max(_sheet.Row, Ui.MeasureHeight(_theme.FontCaption) + D(12));
        _close = new FluentButton { Text = "关闭", AutoFit = false, Name = "HotkeyClose" };
        DialogStyle.Command(_close);
        _close.Click += (_, _) => Close();
        Controls.Add(_close);
        int footer = _sheet.Row + 2 * _sheet.FooterGap;
        int available = work.Height - D(32) - TableTop - footer;
        _visibleRows = Math.Clamp(available / _rowH, 1, Rows.Length);
        int height = _sheet.Buttons(TableTop + _visibleRows * _rowH + D(16), true, _close);
        SetSheetBounds(_sheet.Card(height));
        ClientSize = new Size(width, height);
        AccessibleDescription = string.Join(Environment.NewLine, Rows.Select(row => row.Keys + "：" + row.What));

        int x = owner.Left + (owner.Width - width) / 2;
        int y = owner.Top + (owner.Height - height) / 2;
        _finalLocation = new Point(
            Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - width - 8)),
            Math.Clamp(y, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - height - 8)));
        Location = new Point(_finalLocation.X, _finalLocation.Y + D(12));

        KeyDown += (_, e) =>
        {
            switch (e.KeyCode)
            {
                case Keys.Escape:
                case Keys.F1: Close(); break;
                case Keys.Down: ScrollBy(1); break;
                case Keys.Up: ScrollBy(-1); break;
                case Keys.PageDown: ScrollBy(_visibleRows); break;
                case Keys.PageUp: ScrollBy(-_visibleRows); break;
                case Keys.Home: ScrollBy(-Rows.Length); break;
                case Keys.End: ScrollBy(Rows.Length); break;
                default: return;
            }
            e.Handled = e.SuppressKeyPress = true;
        };
        Deactivate += (_, _) => { if (!Disposing && !IsDisposed) Close(); };
    }

    private int TableTop => _sheet.Top + _sheet.Row + _sheet.Space;

    private void ScrollBy(int rows)
    {
        int next = Math.Clamp(_firstRow + rows, 0, Rows.Length - _visibleRows);
        if (next == _firstRow) return;
        _firstRow = next;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollBy(-Math.Sign(e.Delta) * 3);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW keeps it out of Alt+Tab
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _anim.Play(0, 1, 160, v =>
        {
            Location = new Point(_finalLocation.X, _finalLocation.Y + (int)Math.Round(_sheet.Px(12) * (1 - v)));
        }, null, Ease.OutCubic);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var d = _sheet;
        var tile = new Rectangle(d.Left, d.Top + (d.Row - d.Px(30)) / 2, d.Px(30), d.Px(30));
        DialogStyle.Badge(g, tile, AppIcon.Info, _theme.Primary, _theme.PrimarySubtle);
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, Text, _theme.FontSubtitle,
            new Rectangle(tile.Right + d.Space, d.Top, d.Span - tile.Width - d.Space, d.Row),
            _theme.TextPrimary, flags);

        int capH = Math.Max(d.Px(24), Ui.MeasureHeight(_theme.FontCaption) + d.Px(6));
        int left = d.Left + _keyColW + d.Px(16);
        using var capBrush = new SolidBrush(_theme.SecondarySurface);
        using var capPen = new Pen(_theme.Border);
        for (int i = 0; i < _visibleRows; i++)
        {
            var (keys, what) = Rows[_firstRow + i];
            int y = TableTop + i * _rowH;
            int capW = Math.Min(_keyColW, Ui.MeasureWidth(keys, _theme.FontCaption) + d.Px(20));
            var cap = new Rectangle(d.Left, y + (_rowH - capH) / 2, capW, capH);
            Theme.FillRoundedRectangle(g, capBrush, cap, d.Px(Theme.RadiusControl));
            Theme.DrawRoundedRectangle(g, capPen, cap, d.Px(Theme.RadiusControl));
            TextRenderer.DrawText(g, keys, _theme.FontCaption, cap, _theme.TextPrimary,
                flags | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(g, what, _theme.FontBody,
                new Rectangle(left, y, Math.Max(1, d.Right - left), _rowH), _theme.TextSecondary, flags);
        }

        string hint = _visibleRows < Rows.Length
            ? $"{_firstRow + 1}–{_firstRow + _visibleRows} / {Rows.Length}　滚轮或 ↑ ↓ 浏览"
            : "按 Esc 或点击窗口外部关闭";
        TextRenderer.DrawText(g, hint, _theme.FontCaption,
            new Rectangle(d.Outer, _close.Top, _close.Left - d.Outer - d.Space, d.Row),
            _theme.TextSecondary, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _anim.Dispose();
        }

        base.Dispose(disposing);
    }
}
