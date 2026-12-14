using DiskAtlas.Core;
using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

internal sealed class OperationConfirmDialog : DeskDialog
{
    private readonly ThemedTextBox _confirm = new();
    private readonly FluentButton _ok = new();
    private readonly QueryOperation _operation;
    private readonly bool _isDelete;

    public OperationConfirmDialog(AppShell shell, QueryOperation operation, int count, long bytes)
    {
        _operation = operation;
        _isDelete = operation.Kind == QueryOperationKind.Delete;

        var theme = shell.Theme;
        Text = _isDelete ? L10n.T("确认移入回收站", "Confirm recycle") : L10n.T("确认移动", "Confirm move");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;

        string size = bytes > 0 ? L10n.T("，合计 ", " · Total ") + Core.Insights.InsightFormat.Bytes(bytes) : string.Empty;
        string action = operation.Describe();

        var title = new Label
        {
            Parent = this,
            Text = _isDelete ? L10n.T("确认要把这些项目移入回收站？", "Move these items to the Recycle Bin?") : L10n.T("确认要移动这些项目？", "Move these items?"),
            Font = theme.FontSubtitle,
            ForeColor = theme.TextPrimary,
            BackColor = theme.Surface,
            UseMnemonic = false,
        };

        var summary = new Label
        {
            Parent = this,
            Text = (L10n.IsEnglish ? $"Operation: {action}\nScope: All {count:N0} matches for this query{size}\n" : $"操作：{action}\n范围：当前查询全部命中 {count:N0} 项{size}\n") +
                   (_isDelete
                       ? L10n.T("安全说明：项目进入回收站（只进回收站，绝不永久删除），可用「撤销」或删除清单还原。", "Items go to the Recycle Bin, not permanent deletion. Use Undo or the deletion manifest to restore them.")
                       : L10n.T("安全说明：仅同卷移动；目标目录必须已存在；源目录内目标名冲突的项会逐项失败。", "Moves stay on the same volume. The destination must already exist. Items with name conflicts are skipped.")),
            Font = theme.FontCaption,
            ForeColor = theme.TextSecondary,
            BackColor = theme.Surface,
            AutoSize = false,
            UseMnemonic = false,
        };

        _ok.Text = _isDelete ? L10n.T("移入回收站", "Move to Recycle Bin") : L10n.T("移动", "Move");
        _ok.Parent = this;
        _ok.Tone = _isDelete ? FluentButton.ButtonTone.Danger : FluentButton.ButtonTone.Primary;
        _ok.Enabled = !_isDelete;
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

        Label detail;
        if (_isDelete)
        {
            detail = new Label
            {
                Parent = this,
                Text = L10n.T("请输入「删除」以确认（防误触）：", "Type DELETE to confirm:"),
                Font = theme.FontCaption,
                ForeColor = theme.TextPrimary,
                BackColor = theme.Surface,
                UseMnemonic = false,
            };

            _confirm.Parent = this;
            _confirm.PlaceholderText = L10n.DeleteWord;
            _confirm.ApplyTheme();
            _confirm.TextChanged += (_, _) =>
            {
                _ok.Enabled = _confirm.Text.Trim() == L10n.DeleteWord;
                _ok.Invalidate();
            };
        }
        else
        {
            detail = new Label
            {
                Parent = this,
                Text = L10n.T("目标目录：", "Destination: ") + (operation.TargetDirectory ?? L10n.T("(未指定)", "(not set)")),
                Font = theme.FontCaption,
                ForeColor = theme.TextSecondary,
                BackColor = theme.Surface,
                AutoSize = false,
                UseMnemonic = false,
            };
        }
        KeyPreview = true;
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

        Shown += (_, _) =>
        {
            if (_isDelete)
            {
                _confirm.FocusInput();
            }
            else
            {
                _ok.Focus();
            }
        };
        Ui.MakeDialogResizable(this);
        DialogStyle.Title(title, _isDelete ? AppIcon.Trash : AppIcon.Folder, _isDelete);
        DialogStyle.Layout(this, 600, d =>
        {
            int y = d.Paragraph(summary, d.Heading(title));
            if (_isDelete)
            {
                d.Field(detail, _confirm, d.Left, y, Ui.MeasureWidth(detail.Text, detail.Font) + d.Space, d.Right);
                y = _confirm.Bottom + d.Space;
            }
            else y = d.Paragraph(detail, y);
            return d.Buttons(y + d.Space + d.Extra, true, _ok, cancel);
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
