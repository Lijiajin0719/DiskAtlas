using DiskAtlas.Core;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Rules;

namespace DiskAtlas.UI;

/// <summary>Row model shared by the results, cleanup and duplicate views.</summary>
public interface IRowTarget
{
    string Path { get; }
    long Size { get; }
    char Letter { get; }
    bool IsDirectory { get; }

    /// <summary>Index node index; -1 when unknown or restored from history.</summary>
    int NodeIndex => -1;

    /// <summary>FRN; 0 when unknown, in which case NodeIndex can resolve it.</summary>
    long Frn => 0;

    /// <summary>False for rows restored from history; file actions are disabled, copying still works.</summary>
    bool Exists => true;

    /// <summary>Why the actions are disabled; shown in the menu and the status line.</summary>
    string? UnavailableReason => null;
}

public interface IRiskRow : IRowTarget
{
    RiskLevel Risk { get; set; }
    bool Protected { get; }
}

/// <summary>One menu per page, refreshed on Opening: per-click menus built window handles and
/// leaked, and targets are resolved at click time so a cached menu never acts on stale rows.</summary>
public sealed class RowActionMenu
{
    private readonly Control _owner;
    private readonly AppShell _shell;
    private readonly IndexService _service;
    private readonly Func<IReadOnlyList<IRowTarget>> _selector;
    private readonly Action? _copyAllColumns;
    private readonly Action? _refresh;
    private readonly Action<string>? _setStatus;
    private readonly Func<SearchProgressBand>? _overlayProvider;
    private readonly Action<IReadOnlyList<IRowTarget>>? _tagRequest;

    /// <summary>Null hides the batch rename item.</summary>
    private readonly Action<IReadOnlyList<IRowTarget>>? _batchRename;
    private readonly Action<IReadOnlyList<IRowTarget>>? _tagClear;

    private readonly Action? _exportAll;
    private readonly Action<IReadOnlyList<IRowTarget>>? _exportSelected;
    private readonly ContextMenuStrip _menu;
    private ToolStripMenuItem? _riskNode;
    private readonly object _bandOwner = new();
    private bool _busy;

    public RowActionMenu(
        Control owner,
        AppShell shell,
        Func<IReadOnlyList<IRowTarget>> selector,
        Action? copyAllColumns = null,
        Action? refresh = null,
        Action<string>? setStatus = null,
        bool showRiskCommands = false,
        Func<SearchProgressBand>? overlayProvider = null,
        Action<IReadOnlyList<IRowTarget>>? tagRequest = null,
        Action<IReadOnlyList<IRowTarget>>? tagClear = null,
        Action<IReadOnlyList<IRowTarget>>? batchRename = null,
        Action? exportAll = null,
        Action<IReadOnlyList<IRowTarget>>? exportSelected = null,
        bool showIndexCommands = true)
    {
        _owner = owner;
        _shell = shell;
        _service = shell.Service;
        _selector = selector;
        _copyAllColumns = copyAllColumns;
        _refresh = refresh;
        _setStatus = setStatus;
        _overlayProvider = overlayProvider;
        _tagRequest = tagRequest;
        _tagClear = tagClear;
        _batchRename = batchRename;
        _exportAll = exportAll;
        _exportSelected = exportSelected;

        _menu = ThemedMenus.Apply(new ContextMenuStrip());
        _menu.Opening += OnOpening;
        Build(showRiskCommands, showIndexCommands);
    }

    public ContextMenuStrip Menu => _menu;

    private sealed class ItemSpec
    {
        public string Text = string.Empty;
        public Action<IReadOnlyList<IRowTarget>>? Run;
        public string? Shortcut;
        public Func<IReadOnlyList<IRowTarget>, bool>? EnabledWhen;

        public Func<IReadOnlyList<IRowTarget>, string?>? DisabledReason;
        public Action<ToolStripMenuItem, IReadOnlyList<IRowTarget>>? Refresh;
        public ToolStripMenuItem? Node;
    }

    private readonly List<ItemSpec> _items = new();

    private void Build(bool showRiskCommands, bool showIndexCommands)
    {
        ItemSpec Add(string text, AppIcon glyph, Action<IReadOnlyList<IRowTarget>> run, string? shortcut = null,
                 Func<IReadOnlyList<IRowTarget>, bool>? enabledWhen = null,
                 Func<IReadOnlyList<IRowTarget>, string?>? disabledReason = null,
                 bool danger = false)
        {
            var spec = new ItemSpec
            {
                Text = text,
                Run = run,
                Shortcut = shortcut,
                EnabledWhen = enabledWhen,
                DisabledReason = disabledReason,
            };
            var node = new TintedMenuItem(text)
            {
                ShortcutKeyDisplayString = shortcut ?? string.Empty,
                Danger = danger,
                Glyph = glyph,
            };
            node.Click += (_, _) =>
            {
                var targets = Distinct();
                if (targets.Count == 0)
                {
                    return;
                }

                if (spec.EnabledWhen is not null && !spec.EnabledWhen(targets))
                {
                    return;
                }

                spec.Run?.Invoke(targets);
            };
            spec.Node = node;
            _items.Add(spec);
            _menu.Items.Add(node);
            return spec;
        }

        void Separator() => _menu.Items.Add(new ToolStripSeparator());

        Func<IReadOnlyList<IRowTarget>, bool> Any = targets => targets.Count > 0;
        Func<IReadOnlyList<IRowTarget>, bool> Single = targets => targets.Count == 1;

        // Rows restored from history do not exist on disk: actions that touch it are disabled.
        Func<IReadOnlyList<IRowTarget>, bool> AnyExisting =
            targets => targets.Count > 0 && targets.All(t => t.Exists);
        Func<IReadOnlyList<IRowTarget>, bool> SingleExisting =
            targets => targets.Count == 1 && targets[0].Exists;

        Add(L10n.T("打开", "Open"), AppIcon.Open, OpenFiles, "Enter", AnyExisting);
        Add(L10n.T("打开所在位置", "Open file location"), AppIcon.Folder, LocateFiles, "Ctrl+Enter", AnyExisting);
        Add(L10n.T("预览", "Preview"), AppIcon.Search, Preview, null, SingleExisting);
        Separator();
        Add(L10n.T("复制完整路径", "Copy full path"), AppIcon.Copy, t => FileOps.CopyText(_owner, string.Join("\n", t.Select(r => LongPaths.Display(r.Path)))), "Ctrl+C", Any);
        Add(L10n.T("复制文件名", "Copy file name"), AppIcon.Copy, t => FileOps.CopyText(_owner, string.Join("\n", t.Select(r => System.IO.Path.GetFileName(r.Path)))), null, Any);
        if (_copyAllColumns is not null)
        {
            Add(L10n.T("复制全部列", "Copy all columns"), AppIcon.Copy, _ => _copyAllColumns(), null, Any);
        }
        if (_exportAll is not null)
        {
            Add(L10n.T("导出全部结果…", "Export all results…"), AppIcon.Download, _ => _exportAll(), "Ctrl+Shift+E", Any);
        }
        if (_exportSelected is not null)
        {
            Add(L10n.T("导出选中项…", "Export selected…"), AppIcon.Download, t => _exportSelected(t), null, Any);
        }
        Separator();
        Add(L10n.T("属性", "Properties"), AppIcon.Info, t =>
        {
            if (ConfirmLimit(L10n.T("打开属性", "View properties"), t.Count, 10))
            {
                RunEach(t, 10, path => FileOps.ShowProperties(path));
            }
        }, null, AnyExisting);
        Add(L10n.T("重命名…", "Rename…"), AppIcon.File, t => Rename(t[0]), null, SingleExisting);
        // Batch rename appears only for a multi-selection.
        if (_batchRename is not null)
        {
            Add(L10n.T("批量重命名…", "Batch rename…"), AppIcon.Doc, t => _batchRename(t), null,
                t => t.Count > 1 && t.All(target => target.Exists),
                t => t.Count > 1 ? L10n.T("批量重命名要求选中项都还在磁盘上（历史快照/已删除项不能改名）", "All selected items must still exist on disk.")
                                 : L10n.T("“批量重命名…”需要至少选中 2 行（单选请用「重命名…」）", "Select at least two rows for batch rename. For one row, choose Rename."));
        }
        Add(L10n.T("选择其他程序打开…", "Open with…"), AppIcon.Open, OpenWithApp, null, SingleExisting);
        Separator();
        Add(L10n.T("查看变更轨迹…", "View file history…"), AppIcon.Clock, ShowBiography, null,
            t => t.Count == 1 && TryResolveFrn(t[0], out _),
            t => t.Count != 1
                ? L10n.T("“查看变更轨迹…”只支持单选一行", "Select one row to view file history.")
                : L10n.T("该行没有可用的索引记录（FRN），无法按文件身份追踪变更轨迹", "This row has no file reference number for tracking its history."));
        Add(L10n.T("操作预演与耗时预测…", "Preview operation and estimate time…"), AppIcon.Chart, PreviewOperation, null, AnyExisting);
        Add(L10n.T("删除前检查引用…", "Check references before deleting…"), AppIcon.Warning, CheckImpact, null, AnyExisting);
        Add(L10n.T("保存这次查找…", "Save this search…"), AppIcon.Save, SaveWorkspace, null, Any);
        if (_tagRequest is not null)
        {
            Add(L10n.T("打标签…", "Tag files…"), AppIcon.Star, t => _tagRequest(t), null, Any);
            Add(L10n.T("清除标签", "Clear tags"), AppIcon.Broom, t => _tagClear?.Invoke(t), null, Any);
        }

        Separator();
        Add(L10n.T("删除到回收站", "Move to Recycle Bin"), AppIcon.Trash, Delete, "Delete", AnyExisting, danger: true);
        Separator();
        if (showIndexCommands)
        {
            Add(L10n.T("加入索引（手动目录）", "Add folder to index"), AppIcon.Database, AddToIndex, null, SingleExisting);
        }

        Add(L10n.T("排除索引（跳过该目录）", "Exclude folder from index"), AppIcon.Filter, ExcludeFromIndex, null, AnyExisting);
        Separator();
        Add(L10n.T("加入忽略列表", "Add to ignore list"), AppIcon.Filter, t => MutateIgnore(t, add: true), null, AnyExisting);
        if (showIndexCommands)
        {
            Add(L10n.T("从忽略列表移除", "Remove from ignore list"), AppIcon.Refresh, t => MutateIgnore(t, add: false), null, AnyExisting);
        }

        Separator();
        var watch = Add(L10n.T("监控这个目录", "Watch this folder"), AppIcon.Target, ToggleWatch, null,
            t => t.Count == 1 && t[0].IsDirectory &&
                 (WatchService.Current.IsWatched(t[0].Path) || t[0].Exists),
            t => t.Count != 1
                ? L10n.T("「监控这个目录」只支持单选一行", "Select one row to watch a folder.")
                : !t[0].IsDirectory
                    ? L10n.T("「监控这个目录」只支持目录行（文件请先打开所在位置再监控其目录）", "Select a folder, or open the file location and watch that folder.")
                    : L10n.T("该行已不在磁盘上", "This item is no longer on disk."));
        watch.Refresh = (node, targets) =>
        {
            bool watched = targets.Count == 1 && WatchService.Current.IsWatched(targets[0].Path);
            node.Text = watched ? L10n.T("取消监控", "Stop watching") : L10n.T("监控这个目录", "Watch this folder");
            if (node is TintedMenuItem tinted)
            {
                tinted.Danger = watched;
            }
        };

        if (showRiskCommands)
        {
            var riskNode = new TintedMenuItem(L10n.T("更改风险等级", "Change risk level")) { Glyph = AppIcon.Warning };
            foreach (RiskLevel level in new[]
                     {
                         RiskLevel.Safe, RiskLevel.Low, RiskLevel.Medium, RiskLevel.High, RiskLevel.Forbidden,
                     })
            {
                var captured = level;
                var child = new ToolStripMenuItem(RiskLevels.Label(captured));
                child.Click += (_, _) => ApplyRisk(Distinct(), captured);
                riskNode.DropDownItems.Add(child);
            }

            // Enablement is evaluated in OnOpening: WinForms never raises DropDownOpening for a
            // disabled item, so initializing it to Enabled=false kept it greyed out forever.
            riskNode.Enabled = false;
            _menu.Items.Add(riskNode);
            _riskNode = riskNode;
        }
    }

    public void OpenDefault() => OpenFiles(Distinct());

    public void OpenLocationsDefault() => LocateFiles(Distinct());

    /// <summary>Space previews the first item when several are selected.</summary>
    private void Preview(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        var first = targets.FirstOrDefault();
        if (first is null)
        {
            return;
        }

        QuickLookOverlay.ShowFor(_shell, first.Path, _owner);
    }

    /// <summary>Failures report a concrete reason instead of only logging the result.</summary>
    /// <summary>Reports why no dialog appeared; a user cancel stays silent.</summary>
    private void OpenWithApp(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        var target = targets.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        IntPtr owner = _owner.FindForm()?.Handle ?? IntPtr.Zero;
        OpResult result = FileOps.OpenWith(target.Path, owner);
        _service.Operations.Record(L10n.T("打开方式", "Open with"), target.Path, Apply(result),
            result.Success ? string.Empty : result.Message);

        if (!result.Success)
        {
            Ui.ShowError(_owner, result.Message);
        }
    }

    /// <summary>Preview only: reports the impact without executing anything.</summary>
    private void PreviewOperation(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (targets.Count == 0)
        {
            return;
        }

        var items = targets.Select(t => (t.Path, t.Size)).ToList();
        var plan = DiskAtlas.Core.Insights.QueryAction.Preview(items, "del");
        var forecast = DiskAtlas.Core.Insights.OperationPredictor.Predict(items, isDelete: true, _service.Operations);

        var lines = new List<string>
        {
            plan.Summary,
            string.Empty,
            L10n.T("── 规模 ──", "── Scope ──"),
            (L10n.IsEnglish ? $"Files: {plan.Count:N0}" : $"文件数：{plan.Count:N0}"),
            (L10n.IsEnglish ? $"Total size: {DiskAtlas.Core.Insights.InsightFormat.Bytes(plan.TotalBytes)}" : $"合计大小：{DiskAtlas.Core.Insights.InsightFormat.Bytes(plan.TotalBytes)}"),
            (L10n.IsEnglish ? $"Folders: {plan.DirectoryCount:N0}" : $"涉及目录：{plan.DirectoryCount:N0} 个"),
        };

        if (plan.IrreversibleCount > 0)
        {
            lines.Add((L10n.IsEnglish ? $"⚠ {plan.IrreversibleCount} items are on network paths and cannot be restored from the Recycle Bin." : $"⚠ 其中 {plan.IrreversibleCount} 项位于网络路径，删除后**无法**从回收站恢复"));
        }

        lines.Add(string.Empty);
        lines.Add(L10n.T("── 耗时预测 ──", "── Estimated time ──"));
        lines.Add(forecast.Summary);

        if (plan.TopFolders.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add(L10n.T("── 主要集中目录（按体积） ──", "── Largest folders by size ──"));
            foreach (var folder in plan.TopFolders)
            {
                lines.Add((L10n.IsEnglish ? $"{DiskAtlas.Core.Insights.InsightFormat.Bytes(folder.Bytes),10}  {folder.Count,5} items  {folder.Directory}" : $"{DiskAtlas.Core.Insights.InsightFormat.Bytes(folder.Bytes),10}  {folder.Count,5} 项  {folder.Directory}"));
            }
        }

        lines.Add(string.Empty);
        lines.Add(L10n.T("提示：以上只是预估。真正执行时仍走「删除到回收站」，可随时还原。", "This is an estimate. Use Move to Recycle Bin to proceed and keep the option to restore."));

        using var form = new InsightReportForm(_shell, L10n.T("操作预演", "Operation preview"), plan.Summary, lines);
        form.ShowDialog(_owner.FindForm());
    }

    /// <summary>Heuristic reference check; a miss is not proof that the file is unused.</summary>
    private void CheckImpact(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (targets.Count == 0)
        {
            return;
        }

        var previous = _owner.Cursor;
        _owner.Cursor = Cursors.WaitCursor;

        DiskAtlas.Core.Insights.ImpactReport report;
        try
        {
            report = DiskAtlas.Core.Insights.FileInsights.AnalyzeImpact(
                targets.Select(t => t.Path).ToList());
        }
        finally
        {
            _owner.Cursor = previous;
        }

        var lines = new List<string>();

        if (report.References.Count == 0)
        {
            lines.Add((L10n.IsEnglish ? $"No references to these files were found in {report.ScannedProjects:N0} project, configuration, or web files." : $"在 {report.ScannedProjects:N0} 个工程/配置/网页文件里没有找到对这些文件的引用。"));
            lines.Add(string.Empty);
            lines.Add(L10n.T("这不等于「一定安全」：如果路径是运行时拼出来的（例如日志路径、用户配置），", "This does not guarantee that deletion is safe. Paths built at runtime, such as logs or settings,"));
            lines.Add(L10n.T("静态检查看不到。删除前建议先确认这些文件的用途。", "may not show up in this check. Verify what the files are used for before deleting."));
        }
        else
        {
            lines.Add((L10n.IsEnglish ? $"Found {report.TotalReferences:N0} references across {report.ScannedProjects:N0} candidate project files:" : $"发现 {report.TotalReferences:N0} 处引用，来自 {report.ScannedProjects:N0} 个候选工程文件："));
            lines.Add(string.Empty);

            foreach (var group in report.References
                         .GroupBy(r => r.SourcePath)
                         .OrderByDescending(g => g.Count())
                         .Take(40))
            {
                lines.Add($"[{group.First().Kind}] {group.Key}");
                foreach (var reference in group.Take(6))
                {
                    lines.Add("      ↳ " + reference.TargetPath);
                }

                if (group.Count() > 6)
                {
                    lines.Add((L10n.IsEnglish ? $"      ↳ … {group.Count() - 6} more" : $"      ↳ …另有 {group.Count() - 6} 处"));
                }
            }

            if (report.Truncated)
            {
                lines.Add(string.Empty);
                lines.Add(L10n.T("（引用过多，只列出前 40 个来源）", "(First 40 sources only)"));
            }
        }

        using var form = new InsightReportForm(_shell, L10n.T("删除前检查引用", "Check references before deleting"),
            report.References.Count == 0 ? L10n.T("未发现引用", "No references found") : (L10n.IsEnglish ? $"{report.TotalReferences:N0} references found" : $"发现 {report.TotalReferences:N0} 处引用"),
            lines);
        form.ShowDialog(_owner.FindForm());
    }

    private void SaveWorkspace(IReadOnlyList<IRowTarget> targets)
    {
        string suggested = string.IsNullOrWhiteSpace(_shell.LastQueryText) ? L10n.T("未命名现场", "Untitled search") : _shell.LastQueryText;

        string? name = _shell.Prompt(L10n.T("保存这次查找", "Save this search"), suggested, maxLength: 60);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        DiskAtlas.Core.Insights.WorkspaceStore.Save(
            name.Trim(), _shell.LastQueryText, "name", false,
            targets.Select(t => t.Path));

        _setStatus?.Invoke((L10n.IsEnglish ? $"Saved “{name.Trim()}”. Open it in Insights → Saved searches." : $"已保存查找「{name.Trim()}」，可在「索引洞察 → 已存查找」里恢复"));
    }

    private void OpenFiles(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (!ConfirmLimit(L10n.T("打开", "Open"), targets.Count, 10))
        {
            return;
        }

        var failed = new List<string>();
        int attempted = 0;
        foreach (var target in targets.Take(10))
        {
            attempted++;
            OpResult result = FileOps.Open(target.Path);
            _service.Operations.Record(L10n.T("打开", "Open"), target.Path, Apply(result), result.Success ? string.Empty : result.Message);

            if (result.Success)
            {
                // Records the path and the query only; file contents are never read.
                DiskAtlas.Core.Insights.AccessTracker.NoteOpen(target.Path);
                DiskAtlas.Core.Insights.QueryMemory.Remember(_shell.LastQueryText, target.Path);
            }
            if (!result.Success)
            {
                failed.Add(result.Message);
            }
        }

        Report(L10n.T("打开", "Open"), attempted, failed);
    }

    private void LocateFiles(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (!ConfirmLimit(L10n.T("打开所在位置", "Open file location"), targets.Count, 20))
        {
            return;
        }

        var failed = new List<string>();
        var notes = new List<string>();
        int attempted = 0;
        foreach (var target in targets.Take(20))
        {
            attempted++;
            OpResult result = FileOps.OpenLocation(target.Path);
            _service.Operations.Record(L10n.T("定位", "Open location"), target.Path, Apply(result), result.Success ? string.Empty : result.Message);
            if (!result.Success)
            {
                failed.Add(result.Message);
            }
            else if (result.Message.Length > 0)
            {
                // Degrading to the parent folder must be stated, or it reads as a successful locate.
                notes.Add(result.Message);
            }
        }

        Report(L10n.T("定位", "Open location"), attempted, failed, notes);
    }

    private void Report(string what, int attempted, List<string> failed, List<string>? notes = null)
    {
        if (attempted == 0)
        {
            return;
        }

        if (failed.Count == 0)
        {
            _setStatus?.Invoke(notes is { Count: > 0 }
                ? notes[0]
                : (L10n.IsEnglish ? $"{what}: {attempted} items submitted" : $"{what}：已提交 {attempted} 项"));
            return;
        }

        _setStatus?.Invoke((L10n.IsEnglish ? $"{what}: {failed.Count}/{attempted} items failed: {failed[0].Replace('\n', ' ')}" : $"{what}失败 {failed.Count}/{attempted} 项：{failed[0].Replace('\n', ' ')}"));
        if (failed.Count == 1 && attempted == 1)
        {
            Ui.ShowError(_owner, failed[0]);
        }
        else
        {
            Ui.ShowError(_owner, (L10n.IsEnglish ? $"{what}: {failed.Count}/{attempted} items failed:\n" : $"{what}失败 {failed.Count}/{attempted} 项：\n") +
                                string.Join("\n", failed.Take(6)));
        }
    }

    public void DeleteSelected() => Delete(Distinct());

    public void CopySelectedPaths()
    {
        var targets = Distinct();
        if (targets.Count > 0)
        {
            FileOps.CopyText(_owner, string.Join("\n", targets.Select(r => LongPaths.Display(r.Path))));
        }
    }

    public void CopySelectedNames()
    {
        var targets = Distinct();
        if (targets.Count > 0)
        {
            FileOps.CopyText(_owner, string.Join("\n", targets.Select(r => System.IO.Path.GetFileName(r.Path))));
        }
    }

    public void RenameFirstSelected()
    {
        var targets = Distinct();
        if (targets.Count == 1)
        {
            Rename(targets[0]);
        }
    }

    private SearchProgressBand? BusyOverlay => _overlayProvider?.Invoke();

    private static string Apply(OpResult result) => result.Success ? L10n.T("成功", "Succeeded") : L10n.T("失败", "Failed");

    private IReadOnlyList<IRowTarget> Distinct()
    {
        try
        {
            return _selector();
        }
        catch
        {
            return Array.Empty<IRowTarget>();
        }
    }

    /// <summary>Keeps rows that still exist and reports how many were skipped; keyboard shortcuts
    /// bypass the menu's disabled state, so this guard is required.</summary>
    private IReadOnlyList<IRowTarget> Existing(IReadOnlyList<IRowTarget> targets)
    {
        if (targets.Count == 0 || targets.All(t => t.Exists))
        {
            return targets;
        }

        var existing = targets.Where(t => t.Exists).ToList();
        if (existing.Count == 0)
        {
            _setStatus?.Invoke(targets[0].UnavailableReason
                ?? L10n.T("选中项在磁盘上已不存在（历史快照项）：只能复制路径/文件名核对", "This item is no longer on disk. You can still copy its path or name from the snapshot."));
        }
        else
        {
            _setStatus?.Invoke((L10n.IsEnglish ? $"Skipped {targets.Count - existing.Count} items that no longer exist." : $"已跳过 {targets.Count - existing.Count} 个历史快照项（asOf 之后已不存在）"));
        }

        return existing;
    }

    /// <summary>Resolves the FRN from the row or via the index; never guesses by path.</summary>
    private bool TryResolveFrn(IRowTarget target, out long frn)
    {
        frn = target.Frn;
        if (frn > 0)
        {
            return true;
        }

        char letter = char.ToUpperInvariant(target.Letter);
        if (!char.IsLetter(letter))
        {
            return false;
        }

        var volume = _service.Engine.GetVolume(letter);
        if (volume is null)
        {
            return false;
        }

        int index = target.NodeIndex;
        if (index < 0 || index >= volume.Nodes.Count)
        {
            return false;
        }

        var node = volume.Nodes[index];
        if (node.Frn <= 0)
        {
            return false;
        }

        frn = node.Frn;
        return true;
    }

    /// <summary>N4 file biography from the change log: the 7-day window, unknown parent folders
    /// and FRN reuse are all stated in the report.</summary>
    private void ShowBiography(IReadOnlyList<IRowTarget> targets)
    {
        var target = targets.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        if (!TryResolveFrn(target, out long frn))
        {
            _setStatus?.Invoke(L10n.T("无法定位该行的索引记录（FRN），无法追踪变更轨迹", "File history is unavailable because this row has no file reference number."));
            return;
        }

        if (_busy)
        {
            return;
        }

        char letter = char.ToUpperInvariant(target.Letter);
        string path = target.Path;
        bool isDirectory = target.IsDirectory;
        DateTime requestedAt = DateTime.Now;
        string name = System.IO.Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
        {
            name = path;
        }

        _busy = true;
        _setStatus?.Invoke(L10n.T("正在读取变更轨迹…", "Loading file history…"));
        BusyOverlay?.Begin(_bandOwner, L10n.T("正在读取变更轨迹…", "Loading file history…"));

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            List<FileBiography.Entry> entries;
            string summary;
            List<string> lines;
            try
            {
                entries = FileBiography.Build(_service.Engine, letter, frn, path, TimeSpan.FromDays(7));
                (summary, lines) = BuildBiographyReport(entries, letter, frn, path, name, isDirectory, requestedAt);
            }
            catch (Exception ex)
            {
                entries = new List<FileBiography.Entry>();
                summary = L10n.T("读取变更轨迹失败", "Could not read file history");
                lines = new List<string> { L10n.T("读取变更轨迹失败：", "Could not read file history: ") + ex.Message };
            }

            void Back()
            {
                _busy = false;
                BusyOverlay?.End(_bandOwner);

                if (entries.Count == 0)
                {
                    _setStatus?.Invoke(L10n.T("近 7 天没有变更记录", "No changes recorded in the last 7 days"));
                    _shell.ShowToast(
                        L10n.T("近 7 天没有变更记录", "No changes recorded in the last 7 days"),
                        (L10n.IsEnglish ? $"{name} (since {DateTime.Now - TimeSpan.FromDays(7):yyyy-MM-dd HH:mm}) " : $"{name} 在最近 7 天（{DateTime.Now - TimeSpan.FromDays(7):yyyy-MM-dd HH:mm} 起）") +
                        L10n.T("没有新建/改名/修改/删除事件。更早的变化超出变更日志保留期（7 天），无法提供——这不代表文件没变过。", "has no recorded creation, rename, modification, or deletion. This does not cover changes outside the seven-day retention period."),
                        null, null, ToastWindow.ToastAccent.Primary, AppIcon.Clock);
                    return;
                }

                _setStatus?.Invoke((L10n.IsEnglish ? $"File history: {entries.Count} events in the last 7 days" : $"变更轨迹：近 7 天 {entries.Count} 条记录"));
                using var form = new InsightReportForm(_shell, L10n.T("变更轨迹", "File history"), summary, lines);
                form.ShowDialog(_owner.FindForm());
            }

            if (_owner.InvokeRequired)
            {
                _owner.BeginInvoke(Back);
            }
            else
            {
                Back();
            }
        });
    }

    /// <summary>Renders the biography as text; pure string work, safe on a background thread.</summary>
    private static (string Summary, List<string> Lines) BuildBiographyReport(
        IReadOnlyList<FileBiography.Entry> entries, char letter, long frn,
        string path, string name, bool isDirectory, DateTime requestedAt)
    {
        DateTime windowStart = requestedAt - TimeSpan.FromDays(7);
        DateTime oldestReplayable = TimeMachine.OldestReplayable(letter);

        int segments = entries.Count == 0 ? 0 : entries.Max(e => e.Segment) + 1;
        string summary = (L10n.IsEnglish ? $"{name} · {entries.Count} changes in 7 days ({letter}: · FRN {frn:X})" : $"{name} · 近 7 天 {entries.Count} 条变更（{letter}: · FRN {frn:X}）");

        var lines = new List<string>
        {
            (L10n.IsEnglish ? $"Item: {path} ({(isDirectory ? "folder" : "file")})" : $"对象：{path}（{(isDirectory ? L10n.T("目录", "Folder") : L10n.T("文件", "File"))}）"),
            (L10n.IsEnglish ? $"Tracking key: volume {letter}: · FRN 0x{frn:X} (unique on this volume until reused)" : $"追踪键：卷 {letter}: · FRN 0x{frn:X}（NTFS 卷内唯一；文件删除后可能被重用）"),
            (L10n.IsEnglish ? $"Window: {windowStart:yyyy-MM-dd HH:mm} → {requestedAt:yyyy-MM-dd HH:mm} (journal retention: 7 days)" : $"窗口：{windowStart:yyyy-MM-dd HH:mm} → {requestedAt:yyyy-MM-dd HH:mm}（最近 7 天，变更日志保留期上限）"),
            L10n.T("可回溯下限：", "Earliest available: ") + (oldestReplayable == DateTime.MaxValue
                ? L10n.T("该卷没有任何可回放的变更记录（变更历史未启用或已被清空）", "No replayable history is available for this volume.")
                : oldestReplayable.ToString("yyyy-MM-dd HH:mm") + L10n.T("（该卷变更日志里最早的一条记录）", " (earliest record in this volume's journal)")),
            (L10n.IsEnglish ? $"Records: {entries.Count} · Generations: {segments}" : $"记录数：{entries.Count} 条 · 世代数：{segments}"),
        };

        // Newest generation first. A busy file can produce 10k events per window, so each
        // generation lists at most 2000 (first and last 1000) and states how many were omitted.
        const int SegmentListLimit = 2_000;
        const int HeadCount = SegmentListLimit / 2;

        foreach (var group in entries.GroupBy(e => e.Segment).OrderBy(g => g.Key))
        {
            if (lines[^1].Length > 0)
            {
                lines.Add(string.Empty);
            }

            lines.Add(group.Key == 0
                ? L10n.T("── 当前世代 ──", "── Current generation ──")
                : (L10n.IsEnglish ? $"── Earlier generation {group.Key} (may be a different file using the same reference) ──" : $"── 早期世代 {group.Key}（更早的同一 FRN 记录；FRN 重用时可能属于另一个文件）──"));

            var segmentEntries = group.OrderBy(e => e.Time).ToList();
            int omitted = 0;
            IEnumerable<FileBiography.Entry> shown = segmentEntries;
            if (segmentEntries.Count > SegmentListLimit)
            {
                int tailCount = SegmentListLimit - HeadCount;
                omitted = segmentEntries.Count - SegmentListLimit;
                shown = segmentEntries.Take(HeadCount)
                    .Concat(segmentEntries.Skip(segmentEntries.Count - tailCount));
            }

            int listed = 0;
            foreach (var entry in shown)
            {
                if (omitted > 0 && listed == HeadCount)
                {
                    lines.Add((L10n.IsEnglish ? $"  … {omitted:N0} middle entries omitted ({segmentEntries.Count:N0} total; showing the first and last {HeadCount:N0})" : $"  …… 省略中间 {omitted:N0} 条（该世代共 {segmentEntries.Count:N0} 条；报告只列首尾各 {HeadCount:N0} 条，完整记录仍在变更日志里可查）"));
                }

                listed++;

                string kind = entry.Kind switch
                {
                    ChangeKind.Created => L10n.T("新建", "Created"),
                    ChangeKind.Deleted => L10n.T("删除", "Deleted"),
                    ChangeKind.Renamed => L10n.T("改名", "Renamed"),
                    ChangeKind.Modified => L10n.T("修改", "Modified"),
                    _ => L10n.T("事件", "Event"),
                };
                string directory = string.IsNullOrEmpty(entry.ResolvedDir)
                    ? L10n.T("目录归属不可知（事件的父目录已被删除或不在索引中，不回填猜测值）", "Folder unknown (the parent is missing or was not indexed).")
                    : L10n.T("目录：", "Folder: ") + entry.ResolvedDir;
                string suffix = entry.IsDirectory == true ? L10n.T("（目录）", " (folder)") : string.Empty;

                lines.Add($"  {entry.Time:yyyy-MM-dd HH:mm:ss}  {kind}    {entry.Name}{suffix}");
                lines.Add($"      {directory}");
            }
        }

        lines.Add(string.Empty);
        lines.Add(L10n.T("── 说明 ──", "── Notes ──"));
        lines.Add(L10n.T("· 时间线只覆盖最近 7 天（变更日志保留期）：更早的创建/改名不可知，报告不猜测。", "• The timeline covers only the last seven days."));
        lines.Add(L10n.T("· 目录归属不可知：对应事件的父目录已被删除或不在当前索引里，只能给到事件名。", "• If an event's parent is missing, only the recorded name is shown."));
        lines.Add(L10n.T("· 改名在 USN 日志里成对记录（旧名、新名各一条），同一时刻出现两条「改名」属正常。", "• The USN journal records each rename as two entries: the old and new names."));
        lines.Add(L10n.T("· FRN 会被 NTFS 重用：按「当前世代 / 早期世代」分段展示，不把不同文件的事件硬拼成一条时间线。", "• NTFS can reuse file references. Events from different generations are shown separately."));
        lines.Add(L10n.T("· 本报告只读，不读取文件内容、不联网。", "• This report is read-only. It does not read file contents or use the network."));

        return (summary, lines);
    }

    private void OnOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_busy)
        {
            // Do not open the menu while a background task is running.
            e.Cancel = true;
            return;
        }

        var targets = Distinct();
        string? missingReason = targets.FirstOrDefault(t => !t.Exists)?.UnavailableReason;
        foreach (var spec in _items)
        {
            if (spec.Node is null)
            {
                continue;
            }

            spec.Refresh?.Invoke(spec.Node, targets);
            bool enabled = targets.Count > 0 && (spec.EnabledWhen?.Invoke(targets) ?? true);
            spec.Node.Enabled = enabled;
            if (enabled)
            {
                spec.Node.ToolTipText = string.Empty;
                continue;
            }

            // Disabled items say why: the row's own reason first, then multi-select limits.
            spec.Node.ToolTipText = spec.DisabledReason?.Invoke(targets)
                ?? missingReason
                ?? (targets.Count > 1
                    ? L10n.T("该操作只支持单选一行", "Select just one row for this action.")
                    : targets.Count == 0
                        ? string.Empty
                        : L10n.T("当前行不满足该操作的前提条件", "This item is not eligible for this action."));
        }

        if (_riskNode is not null)
        {
            bool riskable = targets.Count > 0 && targets.All(r => r is IRiskRow);
            _riskNode.Enabled = riskable;
            foreach (ToolStripMenuItem child in _riskNode.DropDownItems)
            {
                child.Enabled = riskable;
            }
        }
    }

    /// <summary>F8: batch limits (open 10, locate 20, properties 10) were a silent Take(N), so 50
    /// selected rows opened 10 windows. Ask first; cancelling does nothing.</summary>
    private bool ConfirmLimit(string what, int total, int limit)
    {
        if (total <= limit)
        {
            return true;
        }

        return Ui.Confirm(_owner, L10n.T("选中项过多", "Too many items selected"),
            (L10n.IsEnglish ? $"Selected {total} items; “{what}” can process up to {limit} at a time.\n" : $"已选中 {total} 项，而“{what}”一次最多处理 {limit} 项。\n") +
            (L10n.IsEnglish ? $"Process the first {limit} and leave the remaining selection unchanged?" : $"继续将只处理前 {limit} 项，其余保持选中不变。是否继续？")) == DialogResult.Yes;
    }

    private void RunEach(IReadOnlyList<IRowTarget> targets, int limit, Action<string> action)
    {
        foreach (var target in targets.Take(limit))
        {
            try
            {
                action(target.Path);
            }
            catch (Exception ex)
            {
                Ui.ShowError(_owner, ex.Message);
            }
        }
    }

    private void Rename(IRowTarget target)
    {
        if (!target.Exists)
        {
            _setStatus?.Invoke(target.UnavailableReason ?? L10n.T("该项已不存在，无法重命名", "This item is no longer on disk and cannot be renamed."));
            return;
        }

        string current = System.IO.Path.GetFileName(target.Path);
        string? newName = _shell.Prompt((L10n.IsEnglish ? $"Rename “{current}”" : $"重命名 “{current}”"), current, maxLength: 255);
        if (string.IsNullOrWhiteSpace(newName) || newName == current)
        {
            return;
        }

        var result = FileOps.Rename(target.Path, newName);
        _service.Operations.Record(L10n.T("重命名", "Rename"), target.Path, result.Success ? L10n.T("成功", "Succeeded") : L10n.T("失败", "Failed"), result.Message);
        if (result.Success)
        {
            RunInBackground(L10n.T("同步索引…", "Syncing index…"), () => _service.SyncOnce());
        }
        else
        {
            Ui.ShowError(_owner, result.Message);
        }
    }

    private void Delete(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (targets.Count == 0)
        {
            return;
        }

        if (!_shell.ConfirmRecycle(targets.Select(r => (r.Path, Math.Max(0, r.Size))).ToList()))
        {
            return;
        }

        var paths = targets.Select(r => r.Path).ToList();
        OpResult result = null!;
        string manifest = string.Empty;

        // Recycle-bin deletes and index removal run on a background thread; dozens of large
        // files would freeze the UI for seconds.
        RunInBackground((L10n.IsEnglish ? $"Moving {paths.Count} items to the Recycle Bin…" : $"移入回收站（{paths.Count} 项）…"), () =>
        {
            result = FileOps.RecycleToBin(paths);
            manifest = result.Success ? _shell.WriteDeleteManifest(paths, L10n.T("结果列表删除", "Deleted from results")) : string.Empty;
            _service.Operations.Record(L10n.T("删除到回收站", "Move to Recycle Bin"), (L10n.IsEnglish ? $"{paths.Count} items" : $"{paths.Count} 项"), result.Success ? L10n.T("成功", "Succeeded") : L10n.T("部分失败", "Partially failed"),
                (manifest.Length == 0 ? string.Empty : L10n.T("清单：", "Manifest: ") + manifest + L10n.T("；", "; ")) + string.Join(" | ", result.Failed));

            if (result.Success)
            {
                foreach (var target in targets)
                {
                    _service.Engine.RemoveUnder(target.Letter, target.Path);
                }

                return (L10n.IsEnglish ? $"Moved {paths.Count} items to the Recycle Bin" : $"已删除 {paths.Count} 项到回收站");
            }

            return L10n.T("删除失败：", "Deletion failed: ") + result.Message;
        }, _ =>
        {
            if (!result.Success)
            {
                Ui.ShowError(_owner,
                    result.Message + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, result.Failed.Take(10)) + Environment.NewLine + Environment.NewLine +
                    L10n.T("未删除的项目已保留，DiskAtlas 不会自动永久删除。", "Remaining items are kept. DiskAtlas does not permanently delete them automatically."));
                return;
            }

            // Success shows a toast with a link to the manifest file instead of a modal.
            string manifestPath = manifest;
            _shell.ShowToast(L10n.T("已移入回收站", "Moved to Recycle Bin"),
                (L10n.IsEnglish ? $"Moved {paths.Count} items to the Recycle Bin. The restore manifest was saved." : $"已删除 {paths.Count} 项，可从回收站还原；清单已保存。"),
                L10n.T("查看清单", "View manifest"),
                () =>
                {
                    OpResult open = FileOps.Open(manifestPath);
                    if (!open.Success)
                    {
                        _shell.ShowToast(L10n.T("清单打开失败", "Could not open manifest"), open.Message, null, null,
                            ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    }
                },
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        });
    }

    private void AddToIndex(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        var target = targets.FirstOrDefault();
        if (target is null)
        {
            return;
        }
        var config = _shell.Config;
        if (!config.IncludeDirectories.Contains(target.Path, StringComparer.OrdinalIgnoreCase))
        {
            config.IncludeDirectories.Add(target.Path);
        }

        RunInBackground(L10n.T("正在扫描并加入索引…", "Scanning and adding to the index…"), () =>
        {
            int added = _service.Engine.AddDirectory(target.Letter, target.Path, target.Letter + ":\\");
            return (L10n.IsEnglish ? $"Added {added:N0} items to the index." : $"已加入索引，新增 {added:N0} 项。");
        });
    }

    private void ExcludeFromIndex(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (targets.Count == 0)
        {
            return;
        }

        var config = _shell.Config;
        var directories = targets
            .Select(r => r.IsDirectory ? r.Path : System.IO.Path.GetDirectoryName(r.Path) ?? r.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var directory in directories)
        {
            if (!config.ExcludedDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
            {
                config.ExcludedDirectories.Add(directory);
            }
        }

        var letters = targets.Select(r => r.Letter).Distinct().ToList();
        RunInBackground(L10n.T("正在排除并重建索引片段…", "Excluding folders and updating the index…"), () =>
        {
            int total = 0;
            foreach (var letter in letters)
            {
                foreach (var directory in config.ExcludedDirectories
                             .Where(d => d.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase)))
                {
                    total += _service.Engine.RemoveUnder(letter, directory);
                }
            }

            return (L10n.IsEnglish ? $"Excluded {directories.Count} folders and removed {total:N0} indexed items. Restore them in Settings → Excluded folders." : $"已排除 {directories.Count} 个目录，移除 {total:N0} 项。如需恢复请到“设置 → 排除目录”。");
        });
    }

    private void MutateIgnore(IReadOnlyList<IRowTarget> targets, bool add)
    {
        targets = Existing(targets);
        if (targets.Count == 0)
        {
            return;
        }

        var config = _shell.Config;
        if (add)
        {
            foreach (var target in targets)
            {
                if (!config.IgnorePaths.Contains(target.Path, StringComparer.OrdinalIgnoreCase))
                {
                    config.IgnorePaths.Add(target.Path);
                }
            }
        }
        else
        {
            foreach (var target in targets)
            {
                config.IgnorePaths.RemoveAll(p =>
                    p.Equals(target.Path, StringComparison.OrdinalIgnoreCase) ||
                    p.Equals(System.IO.Path.GetDirectoryName(target.Path) ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            }
        }

        _shell.ApplyIgnoreList();
        _shell.SaveConfig();
        _refresh?.Invoke();
        _setStatus?.Invoke(add
            ? (L10n.IsEnglish ? $"Added to ignore list ({config.IgnorePaths.Count} total)" : $"已加入忽略列表（共 {config.IgnorePaths.Count} 项）")
            : (L10n.IsEnglish ? $"Removed from ignore list ({config.IgnorePaths.Count} remaining)" : $"已从忽略列表移除（剩余 {config.IgnorePaths.Count} 项）"));
    }

    private void ApplyRisk(IReadOnlyList<IRowTarget> targets, RiskLevel level)
    {
        int changed = 0;
        foreach (var target in targets)
        {
            if (target is not IRiskRow row)
            {
                continue;
            }

            // Protected system folders cannot be downgraded in the UI.
            if (row.Protected && RiskLevels.Weight(level) > RiskLevels.Weight(RiskLevel.Forbidden))
            {
                continue;
            }

            row.Risk = level;
            _shell.Service.Rules.SetRiskOverride(target.Path, level);
            changed++;
        }

        _setStatus?.Invoke((L10n.IsEnglish ? $"Set risk for {changed:N0} items to “{RiskLevels.Label(level)}” (this session only)" : $"已将 {changed:N0} 项风险等级改为“{RiskLevels.Label(level)}”（仅本次会话生效）"));
        _refresh?.Invoke();
    }

    /// <summary>Adds the folder to the singleton WatchService; AppShell throttles events to one toast per 60s.</summary>
    private void ToggleWatch(IReadOnlyList<IRowTarget> targets)
    {
        var target = targets.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        if (WatchService.Current.IsWatched(target.Path))
        {
            UnwatchDirectory(targets);
        }
        else
        {
            WatchDirectory(targets);
        }
    }

    private void WatchDirectory(IReadOnlyList<IRowTarget> targets)
    {
        var target = targets.FirstOrDefault();
        if (target is null || !target.IsDirectory)
        {
            return;
        }

        var subscription = WatchService.Current.Add(target.Path);
        if (subscription is null)
        {
            _setStatus?.Invoke(L10n.T("无法添加监控：路径无效，或已达 100 个订阅上限", "Could not add watch: invalid path or the 100-watch limit is reached."));
            _shell.ShowToast(L10n.T("无法添加监控", "Could not add watch"),
                L10n.T("路径无效，或已达 100 个订阅上限；请先在「索引洞察 → 目录监控」移除不用的监控。", "Invalid path or the 100-watch limit is reached. Remove unused watches under Insights → Folder watches."),
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        _setStatus?.Invoke(L10n.T("已加入监控：", "Now watching: ") + subscription.Path);
        _shell.ShowToast(L10n.T("已监控这个目录", "Folder watch added"),
            (L10n.IsEnglish ? $"{subscription.Path}: Creates, deletes, renames, and edits are grouped into one notification per minute." : $"{subscription.Path}：目录内的新建/删除/改名/修改会累计命中并通知（同一目录 60 秒合并一条）。"),
            L10n.T("查看监控列表", "View watched folders"), () => _shell.Main?.ShowInsightsTab("watches"),
            ToastWindow.ToastAccent.Success, AppIcon.Target);
    }

    /// <summary>No confirmation: watching can be re-added at any time.</summary>
    private void UnwatchDirectory(IReadOnlyList<IRowTarget> targets)
    {
        var target = targets.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        if (!WatchService.Current.Remove(target.Path))
        {
            _setStatus?.Invoke(L10n.T("该目录不在监控列表中（可能已被移除）", "This folder is no longer being watched."));
            return;
        }

        _setStatus?.Invoke(L10n.T("已取消监控：", "Stopped watching: ") + target.Path);
        _shell.ShowToast(L10n.T("已取消监控", "Folder watch removed"), target.Path, null, null,
            ToastWindow.ToastAccent.Success, AppIcon.Check);
    }

    /// <summary>Runs directory scans and index rebuilds on a background thread.</summary>
    private void RunInBackground(string status, Action work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _setStatus?.Invoke(status);
        BusyOverlay?.Begin(_bandOwner, status);

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string? error = null;
            try
            {
                work();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Back()
            {
                _busy = false;
                BusyOverlay?.End(_bandOwner);
                _refresh?.Invoke();
                _setStatus?.Invoke(error is null ? L10n.T("完成", "Done") : L10n.T("失败：", "Failed:") + error);
            }

            if (_owner.InvokeRequired)
            {
                _owner.BeginInvoke(Back);
            }
            else
            {
                Back();
            }
        });
    }

    private void RunInBackground(string status, Func<string> work, Action<string>? uiDone = null)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _setStatus?.Invoke(status);
        BusyOverlay?.Begin(_bandOwner, status);

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string message;
            try
            {
                message = work();
            }
            catch (Exception ex)
            {
                message = L10n.T("失败：", "Failed:") + ex.Message;
            }

            void Back()
            {
                _busy = false;
                BusyOverlay?.End(_bandOwner);
                _refresh?.Invoke();
                _setStatus?.Invoke(message);
                uiDone?.Invoke(message);
            }

            if (_owner.InvokeRequired)
            {
                _owner.BeginInvoke(Back);
            }
            else
            {
                Back();
            }
        });
    }
}
