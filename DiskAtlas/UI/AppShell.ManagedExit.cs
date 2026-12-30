using DiskAtlas.Core;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class AppShell
{
    private sealed record ExitPlan(ExitWorkRegistry.Drain Work, bool Stop, bool RestoreFloating);
    private ExitPlan? _exitPlan;
    private bool _askingExit, _closing;

    public void RaiseExit()
    {
        if (Main is not { IsHandleCreated: true, IsDisposed: false } main) return;
        // Leave the native menu or FormClosing message before opening or tearing down windows.
        try { main.BeginInvoke((Action)RequestExit); }
        catch (InvalidOperationException) { }
    }

    private async void RequestExit()
    {
        if (_askingExit || _closing || _exitPlan != null) return;
        if (Config.ContentIndexEnabled) Service.Content.AdmitPendingOcrForExit(Service.Engine);
        var work = Service.ExitWork.BeginDrain();
        Service.SetExitDrain(true);
        if (!work.HadWork)
        {
            await FinishExitAsync(null, work, saveFileIndex: !Service.IsBusy);
            return;
        }

        DialogResult choice;
        _askingExit = true;
        try
        {
            using var dialog = new ModernModalDialog(
                L10n.T("有任务正在运行", "Indexing or searching is still running"),
                L10n.T("可以让当前任务在系统托盘继续运行，全部完成并保存后自动退出；也可以停止任务，保留已经保存的索引。",
                    "Keep the current work running in the tray. DiskAtlas exits when the jobs finish and save, or you can stop them and keep the saved index."),
                DialogIcon.Info,
                [
                    (L10n.T("后台继续，完成后退出", "Keep working and exit when done"), DialogResult.Yes),
                    (L10n.T("停止任务并退出", "Stop work and exit"), DialogResult.No),
                    (L10n.T("返回软件", "Return to DiskAtlas"), DialogResult.Cancel)
                ]) { Name = "ManagedRebuildExitPrompt" };
            if (Main is { Visible: true } owner) choice = dialog.ShowDialog(owner);
            else
            {
                dialog.StartPosition = FormStartPosition.CenterScreen;
                choice = dialog.ShowDialog();
            }
        }
        catch (Exception ex)
        {
            EndDrain(work);
            _log.Warn(ex.Message);
            return;
        }
        finally { _askingExit = false; }

        if (choice is not (DialogResult.Yes or DialogResult.No))
        {
            EndDrain(work);
            return;
        }
        var plan = new ExitPlan(work, choice == DialogResult.No, Floating?.Visible == true);
        _exitPlan = plan;
        _progressBackgrounded = true;
        ReleaseProgress();
        Main?.Hide();
        Floating?.Hide();
        Tray.SetManagedExit(plan.Stop ? 2 : 1);
        RefreshTray();
        if (plan.Stop) Service.ExitWork.Cancel(work);
        else
        {
            Service.ExitWork.Continue(work);
            Tray.ShowBalloon("DiskAtlas", L10n.T("任务在后台继续，完成保存后自动退出。", "Current work continues in the tray. DiskAtlas will exit after saving."));
        }

        await work.Done.ConfigureAwait(false);
        PostToUi(() => FinishManagedExit(plan));
    }

    private async void FinishManagedExit(ExitPlan plan)
    {
        if (!ReferenceEquals(_exitPlan, plan) || _closing) return;
        if (!plan.Stop && plan.Work.Failure is { } error)
        {
            ReopenAfterExitProblem(plan, error);
            return;
        }

        if (!plan.Stop && plan.Work.ContentWork && Config.ContentIndexEnabled &&
            Service.Content.OcrEnabled && Service.Content.PendingOcr > 0)
        {
            ReopenAfterExitProblem(plan, L10n.T("还有未完成的 OCR 任务。", "Some OCR work is still pending."));
            return;
        }
        await FinishExitAsync(plan, plan.Work, saveFileIndex: !plan.Stop && Service.Volumes.NeedsCheckpoint);
    }

    internal void StopForWindowsShutdown()
    {
        var current = Service.ExitWork.BeginDrain();
        Service.SetExitDrain(true);
        Service.ExitWork.Cancel(current);
    }

    private void EndDrain(ExitWorkRegistry.Drain work)
    {
        Service.ExitWork.Reopen(work);
        Service.SetExitDrain(false);
    }

    private void CancelScheduledExit()
    {
        if (_exitPlan is not { Stop: false } plan) return;
        ClearExitPlan(plan);
        if (plan.RestoreFloating && Floating is { IsDisposed: false } floating) floating.Show();
        Tray.ShowBalloon("DiskAtlas", L10n.T("已取消自动退出，当前任务继续。", "Automatic exit canceled. Current work continues."));
    }

    private void ClearExitPlan(ExitPlan plan)
    {
        if (!ReferenceEquals(_exitPlan, plan)) return;
        _exitPlan = null;
        EndDrain(plan.Work);
        Tray.SetManagedExit(0);
        RefreshTray();
    }

    private void ReopenAfterExitProblem(ExitPlan plan, string detail)
    {
        ClearExitPlan(plan);
        ShowMain();
        var title = L10n.T("未自动退出", "DiskAtlas did not exit");
        Tray.ShowBalloon(title, detail);
        ShowToast(title, detail, null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
    }

    private async Task FinishExitAsync(ExitPlan? plan, ExitWorkRegistry.Drain work, bool saveFileIndex)
    {
        if (_closing || (plan != null && !ReferenceEquals(_exitPlan, plan))) return;
        _closing = true;
        try
        {
            Main?.SaveWindowSettingsForExit();
            Config.Save(Paths.ConfigFile);

            if (plan != null)
                await Service.FinishExitPersistenceAsync(saveFileIndex, drainContent: true,
                    checkpointContent: !plan.Stop && work.ContentWork).ConfigureAwait(false);
            else if (saveFileIndex)
                await Service.FinishExitPersistenceAsync(true).ConfigureAwait(false);

            PostToUi(() =>
            {
                if (plan != null && !ReferenceEquals(_exitPlan, plan))
                {
                    _closing = false;
                    return;
                }
                ShutdownProcess();
            });
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                _closing = false;
                if (plan != null)
                {
                    if (ReferenceEquals(_exitPlan, plan)) ReopenAfterExitProblem(plan, ex.Message);
                }
                else
                {
                    EndDrain(work);
                    ShowMain();
                    Ui.ShowError(Main, L10n.T("退出前未能保存：", "Could not save before exit: ") + ex.Message);
                }
            });
        }
    }

    private void ShutdownProcess()
    {
        try
        {
            try { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            try { Application.RemoveMessageFilter(_wheelBridge); } catch { }
            try { UnregisterGlobalHotkey(); } catch { }
            try { InstanceChannel.Stop(); } catch { }
            ReleaseProgress();
            Tray.Dispose();
            // Persistence is complete. WinForms child disposal can synchronously wait for UI work.
            // The process owns these windows and Windows releases them on exit.
        }
        finally { Environment.Exit(0); }
    }
}
