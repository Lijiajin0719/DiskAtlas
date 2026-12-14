using DiskAtlas.Core.Insights;

namespace DiskAtlas.UI;

/// <summary>Report window with a scrollable, copyable body; shared by preview, impact and history views.</summary>
public sealed class InsightReportForm : DeskDialog
{
    private readonly AppShell _shell;
    private readonly RichTextBox _body = new();
    private readonly Label _summary = new();

    public InsightReportForm(AppShell shell, string title, string summary,
        IReadOnlyList<string> lines, string? primaryText = null, Action? primaryAction = null)
    {
        _shell = shell;

        Text = title;
        // Resizable: reports can run thousands of lines with WordWrap off.
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = true;
        MaximizeBox = true;
        ShowInTaskbar = false;
        BackColor = shell.Theme.Surface;
        Font = shell.Theme.FontBody;
        var titleLabel = new Label
        {
            Parent = this,
            Text = L10n.T("报告内容", "Report"),
            Font = shell.Theme.FontSubtitle,
            ForeColor = shell.Theme.TextPrimary,
            AutoEllipsis = true,
        };
        DialogStyle.Title(titleLabel, AppIcon.Doc);
        _summary.Parent = this;
        _summary.UseMnemonic = false;
        _summary.Text = summary;
        _summary.Font = shell.Theme.FontCaption;
        _summary.ForeColor = shell.Theme.TextSecondary;
        _summary.BackColor = shell.Theme.Surface;
        _summary.AutoEllipsis = true;

        _body.Parent = this;
        _body.AccessibleName = title;
        _body.ReadOnly = true;
        _body.BorderStyle = BorderStyle.None;
        _body.BackColor = shell.Theme.SecondarySurface;
        _body.ForeColor = shell.Theme.TextPrimary;
        _body.Font = shell.Theme.FontCode;
        _body.WordWrap = false;
        _body.DetectUrls = false;
        _body.ScrollBars = RichTextBoxScrollBars.Both;
        _body.Text = lines.Count == 0
            ? L10n.T("（没有需要展示的内容）", "(Nothing to show)")
            : string.Join(Environment.NewLine, lines);

        var close = new FluentButton { Parent = this, Text = L10n.T("关闭", "Close") };
        close.Click += (_, _) => Close();
        var copy = new FluentButton { Parent = this, Text = L10n.T("复制全部", "Copy all") };
        copy.Click += (_, _) => CopyAll();

        FluentButton? primary = null;
        if (primaryText is not null && primaryAction is not null)
        {
            primary = new FluentButton { Parent = this, Text = primaryText, Tone = FluentButton.ButtonTone.Primary };
            primary.Click += (_, _) =>
            {
                primaryAction();
                Close();
            };
        }

        DialogStyle.Layout(this, 560, d =>
        {
            int top = d.Paragraph(_summary, d.Heading(titleLabel), 2);
            _body.SetBounds(d.Left, top, d.Span, d.Px(150) + d.Extra);
            int y = _body.Bottom + d.Px(16);
            d.Buttons(y, false, copy);
            return primary is null ? d.Buttons(y, true, close) : d.Buttons(y, true, primary, close);
        }, shell.Main?.DeviceDpi, new Size(720, 460));

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        };
    }

    private void CopyAll()
    {
        try
        {
            Clipboard.SetText(_body.Text);
            _summary.Text = L10n.T("已复制到剪贴板", "Copied to clipboard");
        }
        catch
        {
            _summary.Text = L10n.T("复制失败（剪贴板被其他程序占用）", "Clipboard busy. Copy failed.");
        }
    }

    /// <summary>Fills content after the window is shown, so callers can open first and load later.</summary>
    public void SetContent(string summary, IReadOnlyList<string> lines)
    {
        if (IsDisposed)
        {
            return;
        }

        _summary.Text = summary;
        _body.Text = lines.Count == 0
            ? L10n.T("（没有需要展示的内容）", "(Nothing to show)")
            : string.Join(Environment.NewLine, lines);
        _body.SelectionStart = 0;
        _body.SelectionLength = 0;
    }
}
