namespace DiskAtlas.UI;

internal sealed class PathDiagnoseDialog : DeskDialog
{
    private readonly ThemedTextBox _input = new();
    private readonly FluentButton _browse = new();
    private readonly FluentButton _ok = new();
    private readonly FluentButton _cancel = new();
    private readonly Label _error = new();

    public PathDiagnoseDialog(AppShell shell, string? initialPath = null)
    {
        var theme = shell.Theme;
        Text = L10n.T("诊断一个路径", "Check a path");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;

        var title = new Label
        {
            Parent = this,
            Text = L10n.T("检查检索范围", "Check search coverage"),
            Font = theme.FontSubtitle,
            ForeColor = theme.TextPrimary,
            BackColor = theme.Surface,
            UseMnemonic = false,
        };

        var description = new Label
        {
            Parent = this,
            Text = L10n.T("输入文件或文件夹路径，查看是否被排除、为什么搜不到和处理建议。诊断不会修改文件。", "Enter a file or folder path to see why it is missing and what to do next. Nothing will be changed."),
            Font = theme.FontCaption,
            ForeColor = theme.TextSecondary,
            BackColor = theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        _input.Parent = this;
        _input.PlaceholderText = L10n.T(@"例如 D:\projects 或 \\server\share\报表.xlsx", @"e.g. D:\projects or \\server\share\report.xlsx");
        _input.ApplyTheme();
        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            _input.Text = initialPath;
        }

        _browse.Text = L10n.T("浏览", "Browse");
        _browse.Parent = this;
        _browse.Tone = FluentButton.ButtonTone.Neutral;
        _browse.Click += (_, _) => Browse();

        _error.Parent = this;
        _error.Font = theme.FontCaption;
        _error.ForeColor = theme.Warning;
        _error.BackColor = theme.Surface;
        _error.AutoSize = false;
        _error.Visible = false;
        _error.UseMnemonic = false;

        _ok.Text = L10n.T("诊断", "Check");
        _ok.Parent = this;
        _ok.Tone = FluentButton.ButtonTone.Primary;
        _ok.Click += (_, _) => Accept();

        _cancel.Text = L10n.T("取消", "Cancel");
        _cancel.Parent = this;
        _cancel.Tone = FluentButton.ButtonTone.Neutral;
        _cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
            else if (e.KeyCode == Keys.Enter && ActiveControl is not ButtonBase)
            {
                Accept();
            }
        };

        title.Tag = description;
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(title, AppIcon.Target);
        DialogStyle.Layout(this, 600, d =>
        {
            int y = d.Paragraph(description, d.Heading(title));
            d.InlineButton(y, _browse);
            _input.AccessibleName = L10n.T("文件或文件夹路径", "File or folder path");
            _input.SetBounds(d.Left, y, _browse.Left - d.Space - d.Left, d.Row);
            int bottom = d.Paragraph(_error, _input.Bottom + d.Space);
            return d.Buttons(bottom + d.Extra, true, _ok, _cancel);
        }, shell.Main?.DeviceDpi);
    }

    public string PathText => _input.Text.Trim();

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _input.FocusInput();
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = L10n.T("选择要诊断的目录（也可以直接在输入框粘贴文件路径）", "Choose a folder or paste a file path in the text box"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _input.Text = dialog.SelectedPath;
            _error.Visible = false;
        }
    }

    private void Accept()
    {
        if (PathText.Length == 0)
        {
            _error.Text = L10n.T("请先输入或选择一个路径。", "Enter or select a path first.");
            _error.Visible = true;
            _input.FocusInput();
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
