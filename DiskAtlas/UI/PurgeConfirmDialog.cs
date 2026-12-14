namespace DiskAtlas.UI;

internal sealed class PurgeConfirmDialog : DeskDialog
{
    private readonly ThemedTextBox _confirm = new();
    private readonly FluentButton _ok = new();

    public PurgeConfirmDialog(AppShell shell, string title, string headline, IEnumerable<string> lines,
        string actionText, string confirmWord)
    {
        var theme = shell.Theme;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;
        KeyPreview = true;

        var heading = new Label
        {
            Parent = this,
            Text = headline,
            Font = theme.FontSubtitle,
            ForeColor = theme.Danger,
            BackColor = theme.Surface,
            UseMnemonic = false,
        };

        var body = new Label
        {
            Parent = this,
            Text = string.Join(Environment.NewLine, lines),
            Font = theme.FontCaption,
            ForeColor = theme.TextSecondary,
            BackColor = theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        var prompt = new Label
        {
            Parent = this,
            Text = (L10n.IsEnglish ? $"Type {confirmWord} to confirm:" : $"请输入「{confirmWord}」以确认（防误触）："),
            Font = theme.FontCaption,
            ForeColor = theme.TextPrimary,
            BackColor = theme.Surface,
            UseMnemonic = false,
        };

        _confirm.Parent = this;
        _confirm.PlaceholderText = confirmWord;
        _confirm.ApplyTheme();
        _confirm.TextChanged += (_, _) =>
        {
            _ok.Enabled = _confirm.Text.Trim() == confirmWord;
            _ok.Invalidate();
        };

        _ok.Text = actionText;
        _ok.Parent = this;
        _ok.Tone = FluentButton.ButtonTone.Danger;
        _ok.Enabled = false;
        _ok.Click += (_, _) => Accept();

        var cancel = new FluentButton
        {
            Text = L10n.T("取消", "Cancel"),
            Parent = this,
            Tone = FluentButton.ButtonTone.Neutral,
        };
        cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
            else if (e.KeyCode == Keys.Enter && _ok.Enabled && ActiveControl is not ButtonBase)
            {
                Accept();
            }
        };

        Shown += (_, _) => _confirm.FocusInput();
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(heading, AppIcon.Warning, true);
        DialogStyle.Layout(this, 600, d =>
        {
            int y = d.Paragraph(body, d.Heading(heading));
            d.Field(prompt, _confirm, d.Left, y, Ui.MeasureWidth(prompt.Text, prompt.Font) + d.Space, d.Right);
            return d.Buttons(_confirm.Bottom + d.Px(16) + d.Extra, true, _ok, cancel);
        }, shell.Main?.DeviceDpi);
    }

    private void Accept()
    {
        if (!_ok.Enabled)
        {
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
