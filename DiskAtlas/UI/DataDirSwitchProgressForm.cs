namespace DiskAtlas.UI;

/// <summary>Startup progress window shown while a recorded data-directory switch is applied.</summary>
internal sealed class DataDirSwitchProgressForm : DeskDialog
{
    private readonly ProgressStrip _bar = new();

    public DataDirSwitchProgressForm(string title, string message)
    {
        var theme = Theme.Current;

        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ControlBox = false;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;
        Text = title;

        var heading = new Label
        {
            Text = L10n.T("请等待迁移完成", "Moving data. Please wait…"),
            Font = theme.FontSubtitle,
            ForeColor = theme.TextPrimary,
            AutoSize = false,
            UseMnemonic = false,
        };

        var body = new Label
        {
            Text = message,
            Font = theme.FontCaption,
            ForeColor = theme.TextSecondary,
            AutoSize = false,
            UseMnemonic = false,
        };

        _bar.ApplyTheme(theme);

        Controls.Add(heading);
        Controls.Add(body);
        Controls.Add(_bar);
        DialogStyle.Title(heading, AppIcon.Database);
        DialogStyle.Layout(this, 540, d =>
        {
            int top = d.Paragraph(body, d.Heading(heading), 2);
            _bar.SetBounds(d.Left, top + d.Space, d.Span, d.Px(6));
            return _bar.Bottom + d.Left;
        });
    }

    public void SetProgress(double fraction) => _bar.Value = fraction;
}
