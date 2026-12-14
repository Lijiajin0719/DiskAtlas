using DiskAtlas.Core.Insights;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Three-way choice for a data-directory change: migrate, rebuild index, or cancel.</summary>
internal sealed class DataDirModeDialog : DeskDialog
{
    public DataDirSwitchMode? Choice { get; private set; }

    public DataDirModeDialog(string source, string target, long bytes, int fileCount, bool targetHasData)
    {
        var theme = Theme.Current;

        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;
        Text = "更改数据保存位置";

        var heading = new Label
        {
            Text = "选择迁移方式",
            Font = theme.FontSubtitle,
            ForeColor = theme.TextPrimary,
            AutoSize = false,
            UseMnemonic = false,
        };

        Label Note(string text, Font font, Color color) => new()
        {
            Parent = this, Text = text, Font = font, ForeColor = color,
            AutoSize = false, UseMnemonic = false
        };
        var route = Note($"当前位置：{source}\n新位置：{target}", theme.FontCaption, theme.TextSecondary);
        var moveTitle = Note("迁移现有数据", theme.FontBodyMedium, theme.TextPrimary);
        var moveDetail = Note($"移动 {fileCount:N0} 个文件（约 {InsightFormat.Bytes(bytes)}），保留现有索引。",
            theme.FontBody, theme.TextSecondary);
        var freshTitle = Note("重新检索", theme.FontBodyMedium, theme.TextPrimary);
        var freshDetail = Note("只迁移配置和规则，在新位置重建索引。", theme.FontBody, theme.TextSecondary);
        var warning = targetHasData ? Note("新位置已有 DiskAtlas 数据，继续会覆盖这些数据。",
            theme.FontBodyMedium, theme.Danger) : null;

        var migrate = CreateButton("迁移现有数据", FluentButton.ButtonTone.Primary, DialogResult.OK);
        var fresh = CreateButton("重新检索", FluentButton.ButtonTone.Neutral, DialogResult.Yes);
        var cancel = CreateButton("取消", FluentButton.ButtonTone.Neutral, DialogResult.Cancel);

        migrate.Click += (_, _) => Choice = DataDirSwitchMode.Migrate;
        fresh.Click += (_, _) => Choice = DataDirSwitchMode.FreshIndex;

        Controls.Add(heading);
        Controls.Add(migrate);
        Controls.Add(fresh);
        Controls.Add(cancel);

        AcceptButton = migrate;
        CancelButton = cancel;
        DialogStyle.Title(heading, AppIcon.Database, targetHasData);
        DialogStyle.Layout(this, 580, d =>
        {
            int top = d.Paragraph(route, d.Heading(heading)) + d.Space;
            top = d.Paragraph(moveDetail, d.Paragraph(moveTitle, top) - d.Space) + d.Space;
            top = d.Paragraph(freshDetail, d.Paragraph(freshTitle, top) - d.Space) + d.Space;
            if (warning != null) top = d.Paragraph(warning, top) + d.Space;
            return d.Buttons(top, true, migrate, fresh, cancel);
        });
    }

    private static FluentButton CreateButton(string text, FluentButton.ButtonTone tone, DialogResult result) =>
        new() { Text = text, Tone = tone, DialogResult = result };
}
