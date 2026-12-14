using DiskAtlas.Core;

namespace DiskAtlas.UI;

internal sealed class OperationBanner : Panel
{
    private readonly Label _title = new();
    private readonly FluentButton _preview = new();
    private readonly FluentButton _execute = new();
    private readonly Theme _theme;

    public event Action? PreviewRequested;
    public event Action? ExecuteRequested;

    public OperationBanner(AppShell shell)
    {
        _theme = shell.Theme;
        Dock = DockStyle.Top;
        Height = 44;
        Visible = false;
        BackColor = shell.Theme.Background;

        _title.AutoSize = false;
        _title.BackColor = shell.Theme.Background;
        _title.ForeColor = shell.Theme.Warning;
        _title.Font = shell.Theme.FontCaption;
        _title.AutoEllipsis = true;
        _title.UseMnemonic = false;
        _title.Text = L10n.T("这是一条操作指令。", "This query includes a file operation.");
        Controls.Add(_title);

        _preview.Text = L10n.T("预演", "Preview");
        _preview.Height = 28;
        _preview.Tone = FluentButton.ButtonTone.Neutral;
        _preview.Click += (_, _) => PreviewRequested?.Invoke();
        Controls.Add(_preview);

        _execute.Text = L10n.T("执行…", "Run…");
        _execute.Height = 28;
        _execute.Tone = FluentButton.ButtonTone.Danger;
        _execute.Click += (_, _) => ExecuteRequested?.Invoke();
        Controls.Add(_execute);

        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
    }

    public void ApplyTheme(Theme theme)
    {
        BackColor = theme.Background;
        _title.ForeColor = theme.Warning;
        _title.BackColor = theme.Background;
        _preview.Invalidate();
        _execute.Invalidate();
        Invalidate();
    }

    public void SetOperation(QueryOperation? operation, int count, long bytes)
    {
        if (operation is null)
        {
            Visible = false;
            return;
        }

        string action = operation.Describe();
        string size = bytes > 0 ? L10n.T(" · 合计 ", " · Total ") + Core.Insights.InsightFormat.Bytes(bytes) : string.Empty;
        _title.Text = (L10n.IsEnglish ? $"Operation: {action} ({count:N0} matches{size}). Recycling and same-volume moves can be undone." : $"这是一条操作指令：将{action}（命中 {count:N0} 项{size}）。执行只进回收站/仅同卷移动，可撤销。");
        _execute.Enabled = count > 0;
        _preview.Enabled = count > 0;
        Visible = true;
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int padX = (int)Math.Round(14 * s);
        int padY = (int)Math.Round(6 * s);
        int gap = (int)Math.Round(8 * s);
        int btnH = Math.Max(26, (int)Math.Round(28 * s));
        int executeW = Math.Max(78, Ui.MeasureWidth(L10n.T("执行…", "Run…"), _theme.FontBody) + (int)Math.Round(34 * s));
        int previewW = Math.Max(68, Ui.MeasureWidth(L10n.T("预演", "Preview"), _theme.FontBody) + (int)Math.Round(34 * s));

        _execute.Size = new Size(executeW, btnH);
        _preview.Size = new Size(previewW, btnH);
        int right = Width - padX;
        _execute.Location = new Point(right - executeW, (Height - btnH) / 2);
        _preview.Location = new Point(_execute.Left - gap - previewW, (Height - btnH) / 2);
        _title.SetBounds(padX, padY, Math.Max(40, _preview.Left - gap - padX), Math.Max(1, Height - padY * 2));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int padX = (int)Math.Round(14 * s);
        var band = new Rectangle(0, (int)Math.Round(3 * s), Width, Height - (int)Math.Round(6 * s));
        using (var back = new SolidBrush(_theme.WarningSubtle))
        {
            Theme.FillRoundedRectangle(g, back, band, Math.Max(4, (int)Math.Round(8 * s)));
        }

        using (var bar = new SolidBrush(_theme.Warning))
        {
            Theme.FillRoundedRectangle(g, bar,
                new Rectangle(padX - (int)Math.Round(6 * s), band.Y + (int)Math.Round(8 * s),
                    Math.Max(2, (int)Math.Round(3 * s)), Math.Max(4, band.Height - (int)Math.Round(16 * s))),
                2);
        }

        base.OnPaint(e);
    }
}
