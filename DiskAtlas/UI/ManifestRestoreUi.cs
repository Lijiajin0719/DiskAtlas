using DiskAtlas.Core;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Restore-from-manifest entry shared by the cleanup and log pages; skip rules live in the engine.</summary>
internal static class ManifestRestoreUi
{
    public static string ManifestsDirectory => Path.Combine(Paths.DataDir, "delete-manifests");

    public static void Run(AppShell shell, IWin32Window? owner)
    {
        string initial = Directory.Exists(ManifestsDirectory) ? ManifestsDirectory : Paths.DataDir;
        using var dialog = new OpenFileDialog
        {
            Title = "从删除清单还原",
            Filter = "删除清单 (*.txt)|*.txt|所有文件|*.*",
            InitialDirectory = initial,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return;
        }

        string manifestPath = dialog.FileName;
        int count;
        DateTime? time;
        try
        {
            count = RecycleRestorer.ReadManifestPaths(manifestPath).Count;
            time = RecycleRestorer.ReadManifestTime(manifestPath);
        }
        catch (Exception ex)
        {
            Ui.ShowError(owner, "读取删除清单失败：" + ex.Message);
            return;
        }

        if (count == 0)
        {
            Ui.ShowInfo(owner, "清单里没有可识别的已删除项（格式不符或为空）。\n请确认选择的是 DiskAtlas 生成的删除清单。");
            return;
        }

        string timeText = time.HasValue ? time.Value.ToString("yyyy-MM-dd HH:mm:ss") : "未知";
        DialogResult confirm = Ui.Confirm(owner, "从删除清单还原",
            $"清单：{manifestPath}\n生成时间：{timeText}\n将尝试还原 {count:N0} 项。\n\n" +
            "说明：\n· 只从本机回收站还原，绝不联网；\n· 删除超过 24 小时或目标已存在时会保守跳过；\n· 缺失的父目录会自动创建；\n· 还原后会列出成功/失败/跳过明细。\n\n是否开始还原？");
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        bool cancelled;
        string? error;
        RestoreResult? result = TaskProgressDialog.Run(shell, owner,
            "从删除清单还原",
            $"正在从回收站匹配并还原 {count:N0} 项…",
            (progress, ct) => RecycleRestorer.Restore(manifestPath, progress, ct),
            out cancelled,
            out error);

        if (error is not null)
        {
            Ui.ShowError(owner, "还原失败：" + error);
            return;
        }

        if (result is null)
        {
            shell.ShowToast(cancelled ? "还原已取消" : "还原未完成",
                cancelled ? "已还原的项目会保留；未处理的项目可再次运行还原。" : "没有拿到还原结果。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        var lines = new List<string>
        {
            "清单：" + manifestPath,
            "清单时间：" + timeText,
            "恢复：" + result.Restored.Count.ToString("N0") + " 项",
            "失败：" + result.Failed.Count.ToString("N0") + " 项",
            "跳过：" + result.Skipped.Count.ToString("N0") + " 项",
        };

        if (cancelled)
        {
            lines.Add("状态：用户取消（已完成部分已生效）。");
        }

        if (result.Failed.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("失败明细：");
            foreach (var (path, reason) in result.Failed)
            {
                lines.Add("  · " + path + "  —  " + reason);
            }
        }

        if (result.Skipped.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("跳过明细：");
            foreach (var (path, reason) in result.Skipped)
            {
                lines.Add("  · " + path + "  —  " + reason);
            }
        }

        if (result.Restored.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("已还原：" + string.Join("；", result.Restored.Take(20)));
            if (result.Restored.Count > 20)
            {
                lines.Add($"… 其余 {result.Restored.Count - 20:N0} 项省略");
            }
        }

        shell.ShowToast(cancelled ? "还原已取消（部分完成）" : result.Failed.Count > 0 ? "还原部分完成" : "还原完成",
            $"恢复 {result.Restored.Count:N0} 项 · 失败 {result.Failed.Count:N0} 项 · 跳过 {result.Skipped.Count:N0} 项",
            null, null,
            cancelled || result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
            cancelled || result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);

        if (owner is Form ownerForm)
        {
            using var form = new InsightReportForm(shell, "还原结果",
                $"恢复 {result.Restored.Count:N0} 项 · 失败 {result.Failed.Count:N0} 项 · 跳过 {result.Skipped.Count:N0} 项", lines);
            form.ShowDialog(ownerForm);
        }
    }
}
