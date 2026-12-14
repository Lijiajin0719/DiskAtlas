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

        Add("打开", AppIcon.Open, OpenFiles, "Enter", AnyExisting);
        Add("打开所在位置", AppIcon.Folder, LocateFiles, "Ctrl+Enter", AnyExisting);
        Add("预览", AppIcon.Search, Preview, null, SingleExisting);
        Separator();
        Add("复制完整路径", AppIcon.Copy, t => FileOps.CopyText(_owner, string.Join("\n", t.Select(r => LongPaths.Display(r.Path)))), "Ctrl+C", Any);
        Add("复制文件名", AppIcon.Copy, t => FileOps.CopyText(_owner, string.Join("\n", t.Select(r => System.IO.Path.GetFileName(r.Path)))), null, Any);
        if (_copyAllColumns is not null)
        {
            Add("复制全部列", AppIcon.Copy, _ => _copyAllColumns(), null, Any);
        }
        if (_exportAll is not null)
        {
            Add("导出全部结果…", AppIcon.Download, _ => _exportAll(), "Ctrl+Shift+E", Any);
        }
        if (_exportSelected is not null)
        {
            Add("导出选中项…", AppIcon.Download, t => _exportSelected(t), null, Any);
        }
        Separator();
        Add("属性", AppIcon.Info, t =>
        {
            if (ConfirmLimit("打开属性", t.Count, 10))
            {
                RunEach(t, 10, path => FileOps.ShowProperties(path));
            }
        }, null, AnyExisting);
        Add("重命名…", AppIcon.File, t => Rename(t[0]), null, SingleExisting);
        // Batch rename appears only for a multi-selection.
        if (_batchRename is not null)
        {
            Add("批量重命名…", AppIcon.Doc, t => _batchRename(t), null,
                t => t.Count > 1 && t.All(target => target.Exists),
                t => t.Count > 1 ? "批量重命名要求选中项都还在磁盘上（历史快照/已删除项不能改名）"
                                 : "“批量重命名…”需要至少选中 2 行（单选请用「重命名…」）");
        }
        Add("选择其他程序打开…", AppIcon.Open, OpenWithApp, null, SingleExisting);
        Separator();
        Add("查看变更轨迹…", AppIcon.Clock, ShowBiography, null,
            t => t.Count == 1 && TryResolveFrn(t[0], out _),
            t => t.Count != 1
                ? "“查看变更轨迹…”只支持单选一行"
                : "该行没有可用的索引记录（FRN），无法按文件身份追踪变更轨迹");
        Add("操作预演与耗时预测…", AppIcon.Chart, PreviewOperation, null, AnyExisting);
        Add("删除前检查引用…", AppIcon.Warning, CheckImpact, null, AnyExisting);
        Add("保存这次查找…", AppIcon.Save, SaveWorkspace, null, Any);
        if (_tagRequest is not null)
        {
            Add("打标签…", AppIcon.Star, t => _tagRequest(t), null, Any);
            Add("清除标签", AppIcon.Broom, t => _tagClear?.Invoke(t), null, Any);
        }

        Separator();
        Add("删除到回收站", AppIcon.Trash, Delete, "Delete", AnyExisting, danger: true);
        Separator();
        if (showIndexCommands)
        {
            Add("加入索引（手动目录）", AppIcon.Database, AddToIndex, null, SingleExisting);
        }

        Add("排除索引（跳过该目录）", AppIcon.Filter, ExcludeFromIndex, null, AnyExisting);
        Separator();
        Add("加入忽略列表", AppIcon.Filter, t => MutateIgnore(t, add: true), null, AnyExisting);
        if (showIndexCommands)
        {
            Add("从忽略列表移除", AppIcon.Refresh, t => MutateIgnore(t, add: false), null, AnyExisting);
        }

        Separator();
        var watch = Add("监控这个目录", AppIcon.Target, ToggleWatch, null,
            t => t.Count == 1 && t[0].IsDirectory &&
                 (WatchService.Current.IsWatched(t[0].Path) || t[0].Exists),
            t => t.Count != 1
                ? "「监控这个目录」只支持单选一行"
                : !t[0].IsDirectory
                    ? "「监控这个目录」只支持目录行（文件请先打开所在位置再监控其目录）"
                    : "该行已不在磁盘上");
        watch.Refresh = (node, targets) =>
        {
            bool watched = targets.Count == 1 && WatchService.Current.IsWatched(targets[0].Path);
            node.Text = watched ? "取消监控" : "监控这个目录";
            if (node is TintedMenuItem tinted)
            {
                tinted.Danger = watched;
            }
        };

        if (showRiskCommands)
        {
            var riskNode = new TintedMenuItem("更改风险等级") { Glyph = AppIcon.Warning };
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
        _service.Operations.Record("打开方式", target.Path, Apply(result),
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
            "── 规模 ──",
            $"文件数：{plan.Count:N0}",
            $"合计大小：{DiskAtlas.Core.Insights.InsightFormat.Bytes(plan.TotalBytes)}",
            $"涉及目录：{plan.DirectoryCount:N0} 个",
        };

        if (plan.IrreversibleCount > 0)
        {
            lines.Add($"⚠ 其中 {plan.IrreversibleCount} 项位于网络路径，删除后**无法**从回收站恢复");
        }

        lines.Add(string.Empty);
        lines.Add("── 耗时预测 ──");
        lines.Add(forecast.Summary);

        if (plan.TopFolders.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("── 主要集中目录（按体积） ──");
            foreach (var folder in plan.TopFolders)
            {
                lines.Add($"{DiskAtlas.Core.Insights.InsightFormat.Bytes(folder.Bytes),10}  {folder.Count,5} 项  {folder.Directory}");
            }
        }

        lines.Add(string.Empty);
        lines.Add("提示：以上只是预估。真正执行时仍走「删除到回收站」，可随时还原。");

        using var form = new InsightReportForm(_shell, "操作预演", plan.Summary, lines);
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
            lines.Add($"在 {report.ScannedProjects:N0} 个工程/配置/网页文件里没有找到对这些文件的引用。");
            lines.Add(string.Empty);
            lines.Add("这不等于「一定安全」：如果路径是运行时拼出来的（例如日志路径、用户配置），");
            lines.Add("静态检查看不到。删除前建议先确认这些文件的用途。");
        }
        else
        {
            lines.Add($"发现 {report.TotalReferences:N0} 处引用，来自 {report.ScannedProjects:N0} 个候选工程文件：");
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
                    lines.Add($"      ↳ …另有 {group.Count() - 6} 处");
                }
            }

            if (report.Truncated)
            {
                lines.Add(string.Empty);
                lines.Add("（引用过多，只列出前 40 个来源）");
            }
        }

        using var form = new InsightReportForm(_shell, "删除前检查引用",
            report.References.Count == 0 ? "未发现引用" : $"发现 {report.TotalReferences:N0} 处引用",
            lines);
        form.ShowDialog(_owner.FindForm());
    }

    private void SaveWorkspace(IReadOnlyList<IRowTarget> targets)
    {
        string suggested = string.IsNullOrWhiteSpace(_shell.LastQueryText) ? "未命名现场" : _shell.LastQueryText;

        string? name = _shell.Prompt("保存这次查找", suggested, maxLength: 60);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        DiskAtlas.Core.Insights.WorkspaceStore.Save(
            name.Trim(), _shell.LastQueryText, "name", false,
            targets.Select(t => t.Path));

        _setStatus?.Invoke($"已保存查找「{name.Trim()}」，可在「索引洞察 → 已存查找」里恢复");
    }

    private void OpenFiles(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (!ConfirmLimit("打开", targets.Count, 10))
        {
            return;
        }

        var failed = new List<string>();
        int attempted = 0;
        foreach (var target in targets.Take(10))
        {
            attempted++;
            OpResult result = FileOps.Open(target.Path);
            _service.Operations.Record("打开", target.Path, Apply(result), result.Success ? string.Empty : result.Message);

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

        Report("打开", attempted, failed);
    }

    private void LocateFiles(IReadOnlyList<IRowTarget> targets)
    {
        targets = Existing(targets);
        if (!ConfirmLimit("打开所在位置", targets.Count, 20))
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
            _service.Operations.Record("定位", target.Path, Apply(result), result.Success ? string.Empty : result.Message);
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

        Report("定位", attempted, failed, notes);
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
                : $"{what}：已提交 {attempted} 项");
            return;
        }

        _setStatus?.Invoke($"{what}失败 {failed.Count}/{attempted} 项：{failed[0].Replace('\n', ' ')}");
        if (failed.Count == 1 && attempted == 1)
        {
            Ui.ShowError(_owner, failed[0]);
        }
        else
        {
            Ui.ShowError(_owner, $"{what}失败 {failed.Count}/{attempted} 项：\n" +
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

    private static string Apply(OpResult result) => result.Success ? "成功" : "失败";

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
                ?? "选中项在磁盘上已不存在（历史快照项）：只能复制路径/文件名核对");
        }
        else
        {
            _setStatus?.Invoke($"已跳过 {targets.Count - existing.Count} 个历史快照项（asOf 之后已不存在）");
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
            _setStatus?.Invoke("无法定位该行的索引记录（FRN），无法追踪变更轨迹");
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
        _setStatus?.Invoke("正在读取变更轨迹…");
        BusyOverlay?.Begin(_bandOwner, "正在读取变更轨迹…");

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
                summary = "读取变更轨迹失败";
                lines = new List<string> { "读取变更轨迹失败：" + ex.Message };
            }

            void Back()
            {
                _busy = false;
                BusyOverlay?.End(_bandOwner);

                if (entries.Count == 0)
                {
                    _setStatus?.Invoke("近 7 天没有变更记录");
                    _shell.ShowToast(
                        "近 7 天没有变更记录",
                        $"{name} 在最近 7 天（{DateTime.Now - TimeSpan.FromDays(7):yyyy-MM-dd HH:mm} 起）" +
                        "没有新建/改名/修改/删除事件。更早的变化超出变更日志保留期（7 天），无法提供——这不代表文件没变过。",
                        null, null, ToastWindow.ToastAccent.Primary, AppIcon.Clock);
                    return;
                }

                _setStatus?.Invoke($"变更轨迹：近 7 天 {entries.Count} 条记录");
                using var form = new InsightReportForm(_shell, "变更轨迹", summary, lines);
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
        string summary = $"{name} · 近 7 天 {entries.Count} 条变更（{letter}: · FRN {frn:X}）";

        var lines = new List<string>
        {
            $"对象：{path}（{(isDirectory ? "目录" : "文件")}）",
            $"追踪键：卷 {letter}: · FRN 0x{frn:X}（NTFS 卷内唯一；文件删除后可能被重用）",
            $"窗口：{windowStart:yyyy-MM-dd HH:mm} → {requestedAt:yyyy-MM-dd HH:mm}（最近 7 天，变更日志保留期上限）",
            "可回溯下限：" + (oldestReplayable == DateTime.MaxValue
                ? "该卷没有任何可回放的变更记录（变更历史未启用或已被清空）"
                : oldestReplayable.ToString("yyyy-MM-dd HH:mm") + "（该卷变更日志里最早的一条记录）"),
            $"记录数：{entries.Count} 条 · 世代数：{segments}",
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
                ? "── 当前世代 ──"
                : $"── 早期世代 {group.Key}（更早的同一 FRN 记录；FRN 重用时可能属于另一个文件）──");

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
                    lines.Add($"  …… 省略中间 {omitted:N0} 条（该世代共 {segmentEntries.Count:N0} 条；报告只列首尾各 {HeadCount:N0} 条，完整记录仍在变更日志里可查）");
                }

                listed++;

                string kind = entry.Kind switch
                {
                    ChangeKind.Created => "新建",
                    ChangeKind.Deleted => "删除",
                    ChangeKind.Renamed => "改名",
                    ChangeKind.Modified => "修改",
                    _ => "事件",
                };
                string directory = string.IsNullOrEmpty(entry.ResolvedDir)
                    ? "目录归属不可知（事件的父目录已被删除或不在索引中，不回填猜测值）"
                    : "目录：" + entry.ResolvedDir;
                string suffix = entry.IsDirectory == true ? "（目录）" : string.Empty;

                lines.Add($"  {entry.Time:yyyy-MM-dd HH:mm:ss}  {kind}    {entry.Name}{suffix}");
                lines.Add($"      {directory}");
            }
        }

        lines.Add(string.Empty);
        lines.Add("── 说明 ──");
        lines.Add("· 时间线只覆盖最近 7 天（变更日志保留期）：更早的创建/改名不可知，报告不猜测。");
        lines.Add("· 目录归属不可知：对应事件的父目录已被删除或不在当前索引里，只能给到事件名。");
        lines.Add("· 改名在 USN 日志里成对记录（旧名、新名各一条），同一时刻出现两条「改名」属正常。");
        lines.Add("· FRN 会被 NTFS 重用：按「当前世代 / 早期世代」分段展示，不把不同文件的事件硬拼成一条时间线。");
        lines.Add("· 本报告只读，不读取文件内容、不联网。");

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
                    ? "该操作只支持单选一行"
                    : targets.Count == 0
                        ? string.Empty
                        : "当前行不满足该操作的前提条件");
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

        return Ui.Confirm(_owner, "选中项过多",
            $"已选中 {total} 项，而“{what}”一次最多处理 {limit} 项。\n" +
            $"继续将只处理前 {limit} 项，其余保持选中不变。是否继续？") == DialogResult.Yes;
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
            _setStatus?.Invoke(target.UnavailableReason ?? "该项已不存在，无法重命名");
            return;
        }

        string current = System.IO.Path.GetFileName(target.Path);
        string? newName = _shell.Prompt($"重命名 “{current}”", current, maxLength: 255);
        if (string.IsNullOrWhiteSpace(newName) || newName == current)
        {
            return;
        }

        var result = FileOps.Rename(target.Path, newName);
        _service.Operations.Record("重命名", target.Path, result.Success ? "成功" : "失败", result.Message);
        if (result.Success)
        {
            RunInBackground("同步索引…", () => _service.SyncOnce());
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
        RunInBackground($"移入回收站（{paths.Count} 项）…", () =>
        {
            result = FileOps.RecycleToBin(paths);
            manifest = result.Success ? _shell.WriteDeleteManifest(paths, "结果列表删除") : string.Empty;
            _service.Operations.Record("删除到回收站", $"{paths.Count} 项", result.Success ? "成功" : "部分失败",
                (manifest.Length == 0 ? string.Empty : "清单：" + manifest + "；") + string.Join(" | ", result.Failed));

            if (result.Success)
            {
                foreach (var target in targets)
                {
                    _service.Engine.RemoveUnder(target.Letter, target.Path);
                }

                return $"已删除 {paths.Count} 项到回收站";
            }

            return "删除失败：" + result.Message;
        }, _ =>
        {
            if (!result.Success)
            {
                Ui.ShowError(_owner,
                    result.Message + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, result.Failed.Take(10)) + Environment.NewLine + Environment.NewLine +
                    "未删除的项目已保留，DiskAtlas 不会自动永久删除。");
                return;
            }

            // Success shows a toast with a link to the manifest file instead of a modal.
            string manifestPath = manifest;
            _shell.ShowToast("已移入回收站",
                $"已删除 {paths.Count} 项，可从回收站还原；清单已保存。",
                "查看清单",
                () =>
                {
                    OpResult open = FileOps.Open(manifestPath);
                    if (!open.Success)
                    {
                        _shell.ShowToast("清单打开失败", open.Message, null, null,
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

        RunInBackground("正在扫描并加入索引…", () =>
        {
            int added = _service.Engine.AddDirectory(target.Letter, target.Path, target.Letter + ":\\");
            return $"已加入索引，新增 {added:N0} 项。";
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
        RunInBackground("正在排除并重建索引片段…", () =>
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

            return $"已排除 {directories.Count} 个目录，移除 {total:N0} 项。如需恢复请到“设置 → 排除目录”。";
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
            ? $"已加入忽略列表（共 {config.IgnorePaths.Count} 项）"
            : $"已从忽略列表移除（剩余 {config.IgnorePaths.Count} 项）");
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

        _setStatus?.Invoke($"已将 {changed:N0} 项风险等级改为“{RiskLevels.Label(level)}”（仅本次会话生效）");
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
            _setStatus?.Invoke("无法添加监控：路径无效，或已达 100 个订阅上限");
            _shell.ShowToast("无法添加监控",
                "路径无效，或已达 100 个订阅上限；请先在「索引洞察 → 目录监控」移除不用的监控。",
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        _setStatus?.Invoke("已加入监控：" + subscription.Path);
        _shell.ShowToast("已监控这个目录",
            $"{subscription.Path}：目录内的新建/删除/改名/修改会累计命中并通知（同一目录 60 秒合并一条）。",
            "查看监控列表", () => _shell.Main?.ShowInsightsTab("watches"),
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
            _setStatus?.Invoke("该目录不在监控列表中（可能已被移除）");
            return;
        }

        _setStatus?.Invoke("已取消监控：" + target.Path);
        _shell.ShowToast("已取消监控", target.Path, null, null,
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
                _setStatus?.Invoke(error is null ? "完成" : "失败：" + error);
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
                message = "失败：" + ex.Message;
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
