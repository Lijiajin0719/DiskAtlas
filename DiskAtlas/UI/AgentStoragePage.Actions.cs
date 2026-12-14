using DiskAtlas.Core;
using DiskAtlas.Core.AgentStorage;

namespace DiskAtlas.UI;

public sealed partial class AgentStoragePage
{
    private readonly ContextMenuStrip _agentMenu = ThemedMenus.Apply(new());
    private readonly ContextMenuStrip _fileMenu = ThemedMenus.Apply(new());

    private void InstallMenus()
    {
        static TintedMenuItem Add(ContextMenuStrip menu, string title, AppIcon icon, Action run)
        {
            var item = new TintedMenuItem(title) { Glyph = icon, Danger = icon == AppIcon.Trash };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
            return item;
        }

        _agents.ContextMenuStrip = _agentMenu;
        _files.ContextMenuStrip = _fileMenu;
        bool onApp = true, onFile = true;
        AgentProfile? appTarget = null;
        AgentFile? fileTarget = null;
        _agents.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || _working) return;
            int row = _agents.IndexFromPoint(e.Location);
            onApp = row >= 0;
            if (onApp) _agents.SelectItem(row, false);
        };
        _files.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || _working) return;
            var hit = _files.HitTest(e.X, e.Y);
            onFile = hit.RowIndex >= 0 && hit.ColumnIndex >= 0;
            if (onFile) _files.CurrentCell = _files[hit.ColumnIndex, hit.RowIndex];
        };
        _agents.KeyDown += (_, _) => onApp = true;
        _files.KeyDown += (_, _) => onFile = true;
        bool SameApp() => !_working && appTarget != null && ReferenceEquals(appTarget, Agent);
        bool SameFile() => !_working && fileTarget != null && ReferenceEquals(fileTarget, Selected);

        Add(_agentMenu, "查看程序与数据目录", AppIcon.Info, () => { if (SameApp()) Locations(); });
        var locateApp = Add(_agentMenu, "定位程序", AppIcon.Open, () =>
        {
            if (SameApp() && !_isolated && Agent?.Executable is { } path) Locate(path);
        });
        var copyApp = Add(_agentMenu, "复制程序路径", AppIcon.Copy, () =>
        {
            if (SameApp() && !_isolated && Agent?.Executable is { } path) FileOps.CopyText(this, path);
        });
        var copyRoots = Add(_agentMenu, "复制数据目录", AppIcon.Folder, () =>
        {
            if (SameApp() && !_isolated && Agent is { Roots.Length: > 0 } agent)
                FileOps.CopyText(this, string.Join(Environment.NewLine, agent.Roots));
        });
        _agentMenu.Items.Add(new ToolStripSeparator());
        var held = Add(_agentMenu, "查看已暂存文件", AppIcon.Archive, () =>
        {
            if (!SameApp()) return;
            _search.Clear();
            _filter.SelectedIndex = 7;
        });
        _agentMenu.Opening += (_, e) =>
        {
            appTarget = Agent;
            e.Cancel = !onApp || !SameApp();
            onApp = true;
            locateApp.Enabled = copyApp.Enabled = !_isolated && appTarget?.Executable != null;
            copyRoots.Enabled = !_isolated && appTarget?.Roots.Length > 0;
            held.Enabled = appTarget != null && !appTarget.ReadOnly && _all != null;
        };

        var reveal = Add(_fileMenu, "在资源管理器中定位", AppIcon.Folder, () => { if (SameFile()) _reveal.PerformClick(); });
        var preview = Add(_fileMenu, "预览对话", AppIcon.Doc, () => { if (SameFile()) _preview.PerformClick(); });
        var copyPath = Add(_fileMenu, "复制完整路径", AppIcon.Copy, () =>
        {
            if (SameFile() && !_isolated) FileOps.CopyText(this, fileTarget!.FullPath);
        });
        var copyName = Add(_fileMenu, "复制文件名", AppIcon.Copy, () =>
        {
            if (SameFile() && !_isolated) FileOps.CopyText(this, Path.GetFileName(fileTarget!.FullPath));
        });
        _fileMenu.Items.Add(new ToolStripSeparator());
        Add(_fileMenu, "查看清理建议", AppIcon.Info, () =>
        {
            if (SameFile()) Ui.ShowInfo(this, $"{_impact.Text}\n\n{fileTarget!.Impact}\n\n{fileTarget.FullPath}");
        });
        var move = Add(_fileMenu, "移至暂存", AppIcon.Archive, () => { if (SameFile()) _move.PerformClick(); });
        var remove = Add(_fileMenu, "永久删除暂存缓存…", AppIcon.Trash, () => { if (SameFile()) _delete.PerformClick(); });
        _fileMenu.Opening += (_, e) =>
        {
            fileTarget = Selected;
            e.Cancel = !onFile || !SameFile();
            onFile = true;
            if (e.Cancel) return;
            Detail();
            reveal.Enabled = _reveal.Enabled;
            preview.Enabled = _preview.Enabled;
            copyPath.Enabled = copyName.Enabled = !_isolated;
            move.Text = _move.Text;
            move.Enabled = _move.Enabled;
            move.ToolTipText = move.Enabled ? "" : _impact.Text;
            remove.Enabled = _delete.Enabled;
            remove.ToolTipText = remove.Enabled ? "永久删除，不进入回收站。" : "只能删除通过安全检查的已暂存缓存。";
        };
    }

    private void AddFolder()
    {
        using var picker = new FolderBrowserDialog { Description = "选择应用的数据目录（仅本次查看）", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var path = Path.TrimEndingDirectorySeparator(picker.SelectedPath);
        if (!AgentPaths.Folder(path)) { Ui.ShowError(this, "请选择本机固定磁盘内的普通文件夹，不能使用盘符根目录、链接或网络共享。"); return; }
        string leaf = Path.GetFileName(path);
        var product = AgentCatalog.Products.FirstOrDefault(p => p.Id.Equals(leaf.TrimStart('.'), StringComparison.OrdinalIgnoreCase));
        var custom = new AgentProfile(product.Id ?? "other", leaf, null, [path], true);
        int existing = _agents.Items.Cast<AgentProfile>().ToList().FindIndex(a => a.Roots.Contains(path, StringComparer.OrdinalIgnoreCase));
        if (existing < 0)
        {
            _custom.Add(custom);
            existing = _agents.Items.Add(custom);
            _pending.Insert(0, custom);
            UpdateProgress();
        }
        _agents.SelectedIndex = existing;
    }

    private void Locations()
    {
        if (Agent is not { } agent) return;
        var lines = new List<string> { "程序位置", agent.Executable ?? "暂未定位到安装入口。只有数据时，不代表应用仍然安装。", "", "数据目录" };
        if (agent.Roots.Length == 0) lines.Add("未发现本地数据");
        lines.AddRange(agent.Roots);
        lines.AddRange(["", "显示的是已识别文件的逻辑大小，不包含安装目录或云端数据。数据库、工作区和配置不提供正文预览。"]);
        using var dialog = new InsightReportForm(_shell, agent.Name + " · 目录", "路径仅在本机显示。可复制到资源管理器查看。", lines);
        dialog.ShowDialog(FindForm());
    }

    private void Locate(string path)
    {
        if (!AgentPaths.Folder(Path.GetDirectoryName(path))) { Ui.ShowError(this, "文件夹已变化或无法验证。"); return; }
        var result = FileOps.OpenLocation(path);
        if (!result.Success) Ui.ShowError(this, "未能在资源管理器中定位文件。");
    }

    private async void Preview()
    {
        if (Agent is not { } profile || Selected is not { Kind: AgentKind.Chat } file || _working) return;
        Busy(true);
        try
        {
            var content = await Task.Run(() => _access.Preview(profile, file, CancellationToken.None));
            if (IsDisposed || !Visible || Agent != profile || Selected != file) return;
            string note = content.Messages == 0 ? "未识别到可显示的正文。文件可能是增量记录、不完整或超过预览范围。" :
                $"提取 {content.Messages} 段正文。仅显示可识别的文本，工具记录和附件不在预览内。";
            if (content.Truncated) note = "已截断，仅预览文件开头。 " + note;
            using var dialog = new TranscriptDialog(profile.Name, note, content.Text, DeviceDpi);
            dialog.ShowDialog(FindForm());
            if (content.Messages > 0) _reviewed = file;
        }
        catch (Exception ex) when (AgentPaths.Expected(ex)) { if (!IsDisposed && Visible) Ui.ShowError(this, "无法安全读取该会话，请刷新后重试。"); }
        finally { if (!IsDisposed) Busy(false); }
    }

    private async void Transfer()
    {
        if (Agent is not { } profile || Selected is not { } file || _working || !_move.Enabled || _isolated) return;
        Busy(true);
        try
        {
            var ticket = await Task.Run(() => _access.Prepare(profile, file, CancellationToken.None));
            if (IsDisposed || !Visible || Agent != profile || Selected != file) return;
            string title = file.Held ? "还原到原目录" : "从应用目录移至暂存";
            string reason = file.Held ? "还原不会覆盖同名文件。建议退出原应用后再继续。" :
                file.Impact + "\n请确认已关闭原应用及命令行会话。暂存仍占磁盘空间，稍后可在「已暂存」中还原或定位文件。";
            if (Ui.Confirm(this, title, $"{profile.Name}  ·  {Ui.FormatSize(file.Size)}\n{file.FullPath}\n\n{reason}\n\n目标：{ticket.Target}") != DialogResult.Yes) return;
            await Task.Run(() => _access.Commit(ticket));
            if (IsDisposed) return;
            await UpdateFile(profile, file, profile.LegacyVaultOnly ? null : ticket.Target);
            if (IsDisposed) return;
            if (Visible) _shell.ShowToast(file.Held ? "已还原文件" : "已移至暂存",
                file.Held ? "文件已回到原目录。" : file.Kind == AgentKind.Cache ? "可还原文件，或选中已暂存的缓存再次确认删除。" : "在「已暂存」中可还原或定位文件。暂存不会释放磁盘空间。", null, null,
                ToastWindow.ToastAccent.Primary, AppIcon.Folder);
        }
        catch (Exception ex) when (AgentPaths.Expected(ex))
        {
            if (!IsDisposed && Visible) Ui.ShowError(this, ex is IOException ? ex.Message : "无法安全移动该文件。");
        }
        finally { if (!IsDisposed) Busy(false); }
    }

    private void Busy(bool value)
    {
        _working = value;
        _files.Enabled = _agents.Enabled = _filter.Enabled = _search.Enabled = _refresh.Enabled = !value;
        _add.Enabled = !value && !_isolated;
        Detail();
    }

    private async void DeleteCache()
    {
        if (_working || _isolated || !_delete.Enabled || Agent is not { } profile ||
            Selected is not { Held: true, Kind: AgentKind.Cache } file) return;
        Busy(true);
        try
        {
            var ticket = await Task.Run(() => _access.Prepare(profile, file, CancellationToken.None));
            if (!Confirm("核对暂存缓存", $"{profile.Name}  ·  {Ui.FormatSize(file.Size)}\n{file.FullPath}\n\n仅删除这一份暂存缓存。再次启动应用时，可能需要重新下载或生成。", "继续"))
                return;
            if (!Confirm("永久删除这份缓存？", $"{file.FullPath}\n\n文件不进入回收站，删除后无法还原。", "永久删除"))
                return;
            await Task.Run(() => _access.DeleteHeldCache(ticket));
            if (IsDisposed) return;
            await UpdateFile(profile, file, null);
            if (!IsDisposed && Visible) _shell.ShowToast("已删除暂存缓存", $"{profile.Name}  ·  {Ui.FormatSize(file.Size)}",
                null, null, ToastWindow.ToastAccent.Primary, AppIcon.Trash);
        }
        catch (Exception ex) when (AgentPaths.Expected(ex))
        {
            if (!IsDisposed && Visible) Ui.ShowError(this, ex is IOException ? ex.Message : "无法安全删除该缓存。");
        }
        finally { if (!IsDisposed) Busy(false); }

        bool Confirm(string title, string text, string action)
        {
            if (IsDisposed || !Visible || Agent != profile || !ReferenceEquals(Selected, file)) return false;
            using var dialog = new ModernModalDialog(title, text, DialogIcon.Warning, action, "取消");
            dialog.AcceptButton = dialog.CancelButton;
            dialog.ActiveControl = dialog.CancelButton as Control;
            return dialog.ShowDialog(FindForm()) == DialogResult.OK && !IsDisposed &&
                Visible && Agent == profile && ReferenceEquals(Selected, file);
        }
    }
}
