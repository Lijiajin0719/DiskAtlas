using DiskAtlas.Core;
using DiskAtlas.Core.Insights;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Content for the four extra cleanup modes (projects, leftovers, empty folders, recycle insights);
/// scans run on worker threads and deletions go to the Recycle Bin.</summary>
internal sealed class CleanupModesControl : UserControl
{
    private readonly AppShell _shell;
    private readonly IndexService _service;
    private readonly AppConfig _config;
    private readonly Action<string, string> _setSummary;

    private readonly FlowLayoutPanel _toolbar = new();
    private readonly Panel _gridHost = new();
    private readonly BufferedGrid _grid = new();
    private readonly CardPanel _gridCard = new();

    private DetailsPanelHost? _details;
    internal DetailsPanelHost? ActiveDetails => _details;
    private readonly Panel _chartHost = new();
    private readonly SimpleBarChart _chart = new();

    private readonly FluentButton _scan = new();
    private readonly FluentButton _cancel = new();
    private readonly FluentButton _primaryAction = new();
    private readonly FluentButton _open = new();
    private readonly FluentButton _reveal = new();
    private readonly FluentButton _purgeOld = new();

    private CleanupMode _mode = CleanupMode.Projects;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _busy;
    private object? _bandOwner;
    private SearchProgressBand? _band;

    private List<ProjectInfo> _projects = new();
    private List<OrphanCandidate> _orphans = new();
    private List<EmptyFolder> _emptyFolders = new();
    private RecycleBinSummary? _recycle;
    private List<PrivacyFinding> _privacy = new();
    private readonly List<(string Group, string Name, long Bytes, int Count)> _recycleRows = new();

    private SearchProgressBand Band => _band ??= Ui.AttachProgressBand(_grid.Parent ?? this, _grid);

    private sealed class Row
    {
        public string A = string.Empty;
        public string B = string.Empty;
        public string C = string.Empty;
        public string D = string.Empty;
        public string E = string.Empty;
        public string F = string.Empty;
    }

    private readonly List<Row> _rows = new();

    public CleanupModesControl(AppShell shell, Action<string, string> setSummary)
    {
        _shell = shell;
        _service = shell.Service;
        _config = shell.Config;
        _setSummary = setSummary;
        DoubleBuffered = true;
        BackColor = shell.Theme.Background;
        BuildLayout();
        ApplyTheme();
    }

    public CleanupMode Mode => _mode;

    private void BuildLayout()
    {
        SuspendLayout();

        _toolbar.Dock = DockStyle.Top;
        _toolbar.AutoSize = true;
        _toolbar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _toolbar.WrapContents = true;
        _toolbar.Padding = new Padding(16, 10, 16, 10);
        // Toolbar sits in a white command card, so its back color must match the card, not the page.
        _toolbar.BackColor = _shell.Theme.Surface;

        void AddButton(FluentButton button, string text, Action click, bool primary = false)
        {
            button.Text = text;
            button.Height = 32;
            button.Margin = new Padding(0, 0, 8, 6);
            button.Tone = primary ? FluentButton.ButtonTone.Primary : FluentButton.ButtonTone.Neutral;
            button.Cursor = Cursors.Hand;
            button.Click += (_, _) => click();
            _toolbar.Controls.Add(button);
        }

        AddButton(_scan, "扫描", () => StartScan(force: true), primary: true);
        AddButton(_cancel, "停止", StopCurrent);
        _cancel.Enabled = false;
        AddButton(_open, "打开目录", OpenSelectedDirectory);
        AddButton(_reveal, "只看这个目录里的文件", RevealSelectedDirectory);
        // Attached once per instance; wiring it twice ran delete actions twice.
        AddButton(_primaryAction, "清理构建产物…", ExecutePrimaryAction);
        // Permanent delete exists only in RecycleBin mode and is gated by a config switch.
        AddButton(_purgeOld, "清空回收站里的老物件…", PurgeOldEntries);

        _chartHost.Dock = DockStyle.Top;
        _chartHost.Height = 176;
        _chartHost.Padding = new Padding(16, 6, 16, 6);
        _chartHost.BackColor = _shell.Theme.Background;
        _chartHost.Visible = false;
        // Host height follows the actual month count; beyond the cap it scrolls.
        _chartHost.AutoScroll = true;
        _chart.Dock = DockStyle.Top;
        _chart.ApplyTheme(_shell.Theme);
        _chartHost.Controls.Add(_chart);

        _grid.Parent = this;
        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = true;
        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                OpenSelectedDirectory();
            }
        };
        _grid.SelectionChanged += (_, _) => UpdateActionAvailability();
        // Use the grid's native context menu path; manual PointToScreen+Show offsets the menu from the cursor.
        _grid.CellContextMenuStripNeeded += OnCellContextMenuStripNeeded;
        _grid.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right)
            {
                return;
            }

            var info = _grid.HitTest(e.X, e.Y);
            if (info.RowIndex < 0 || info.RowIndex >= _rows.Count)
            {
                return;
            }

            // Right-click on an unselected row moves the selection first, so the menu applies to that row.
            if (!_grid.Rows[info.RowIndex].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[info.RowIndex].Selected = true;
            }
        };

        _gridCard.Dock = DockStyle.Fill;
        _gridCard.Padding = new Padding(1);
        _gridCard.BackColor = _shell.Theme.Surface;
        _gridCard.Controls.Add(_grid);

        _details = new DetailsPanelHost(_shell, _gridCard, () =>
        {
            if (_grid.SelectedRows.Count == 0 || _grid.SelectedRows[0].Index < 0 ||
                _grid.SelectedRows[0].Index >= _rows.Count)
            {
                return null;
            }
            return _rows[_grid.SelectedRows[0].Index].A;
        });
        _details.TrackRows(_grid);
        _grid.SelectionChanged += (_, _) => _details.Refresh();

        _gridHost.Dock = DockStyle.Fill;
        _gridHost.Padding = new Padding(16, 0, 16, 8);
        _gridHost.BackColor = _shell.Theme.Background;
        _gridHost.Controls.Add(_gridCard);

        Controls.Add(_gridHost);
        Controls.Add(_chartHost);
        Controls.Add(_toolbar);
        ResumeLayout(performLayout: true);
    }

    /// <summary>Switches mode: cancels old work, rebuilds toolbar/columns/empty state and restores data.</summary>
    public void SetMode(CleanupMode mode)
    {
        if (_mode == mode)
        {
            return;
        }

        ShowMode(mode);
    }

    internal Control CommandToolbar => _toolbar;

    internal void JoinCommandBand(NightPageCards band)
    {
        band.AddRow(_toolbar);
        band.Body(_gridHost).Body(_chartHost,0,6);
        band.ApplyColors();
    }

    public void ShowMode(CleanupMode mode)
    {
        CancelScans();
        _mode = mode;
        ApplyModeUi();
        ShowModeData();
    }

    /// <summary>Called when the host page hides: stops backend scans and hides the progress band.</summary>
    public void CancelScans()
    {
        if (_bandOwner is CancellationTokenSource) StopScan();
        else CancelCurrent();
    }

    private void StopScan()
    {
        ++_generation;
        CancelCurrent();
        _cts = null;
        _busy = false;
        EndBand();
        UpdateActionAvailability();
    }

    private void ApplyModeUi()
    {
        _toolbar.SuspendLayout();
        _scan.Text = ModeScanText();
        _chartHost.Visible = _mode == CleanupMode.RecycleBin;
        foreach (Control control in _toolbar.Controls)
        {
            if (control is FluentButton button)
            {
                button.Visible = true;
            }
        }

        // Permanent delete entry appears only in RecycleBin mode.
        _purgeOld.Visible = _mode == CleanupMode.RecycleBin;
        _purgeOld.Text = PurgeButtonText();
        _purgeOld.Tone = FluentButton.ButtonTone.Danger;

        switch (_mode)
        {
            case CleanupMode.Projects:
                _open.Visible = true;
                _reveal.Visible = true;
                _primaryAction.Text = "清理构建产物…";
                _primaryAction.Tone = FluentButton.ButtonTone.Danger;
                _primaryAction.Visible = true;
                break;
            case CleanupMode.Orphans:
                _open.Visible = true;
                _reveal.Visible = false;
                _primaryAction.Text = "删除所选到回收站";
                _primaryAction.Tone = FluentButton.ButtonTone.Danger;
                _primaryAction.Visible = true;
                break;
            case CleanupMode.EmptyFolders:
                _open.Visible = true;
                _reveal.Visible = true;
                _primaryAction.Text = "删除所选空文件夹";
                _primaryAction.Tone = FluentButton.ButtonTone.Danger;
                _primaryAction.Visible = true;
                break;
            case CleanupMode.RecycleBin:
                _open.Visible = true;
                _reveal.Visible = false;
                _primaryAction.Text = "在资源管理器中打开回收站";
                _primaryAction.Tone = FluentButton.ButtonTone.Neutral;
                _primaryAction.Visible = true;
                break;
            case CleanupMode.Privacy:
                _open.Visible = true;
                _reveal.Visible = true;
                _primaryAction.Text = "把所选位置加入忽略";
                _primaryAction.Tone = FluentButton.ButtonTone.Neutral;
                _primaryAction.Visible = true;
                break;
        }

        _toolbar.ResumeLayout(performLayout: true);
        ConfigureColumns();
        ConfigureEmptyState();
        // Button visibility changed, so the wrapped height did too; lay out now (see RelayoutToolbar).
        RelayoutToolbar();
        _grid.Invalidate();
        _chart.Invalidate();
    }

    /// <summary>FlowLayoutPanel AutoSize caches the wrap computed at 0 width while hidden and is not
    /// re-run when the host becomes visible; re-measure, toggle AutoSize and lay out the subtree.</summary>
    private void RelayoutToolbar()
    {
        if (IsDisposed || _toolbar.IsDisposed)
        {
            return;
        }

        foreach (Control control in _toolbar.Controls)
        {
            if (control is FluentButton button && !button.IsDisposed)
            {
                button.FitToContent();
            }
        }

        _toolbar.SuspendLayout();
        _toolbar.AutoSize = false;
        _toolbar.AutoSize = true;
        _toolbar.ResumeLayout(performLayout: true);
        _toolbar.PerformLayout();
    }

    /// <summary>Call after the host turns visible to lay out at the real size; retries once if the width is still 0.</summary>
    public void ForceRelayout()
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(new Action(ForceRelayout));
            return;
        }

        SuspendLayout();
        RelayoutToolbar();
        _gridHost.PerformLayout();
        ResumeLayout(performLayout: true);
        PerformLayout();
        Invalidate(true);
        _grid.Invalidate();

        // Width can still be 0 right after becoming visible; retry on the next message loop.
        if (Width <= 1 && !IsDisposed)
        {
            BeginInvoke(new Action(RelayoutToolbar));
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            ForceRelayout();
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // Host resize (drag, maximize, page restore) must re-measure the toolbar wrap.
        RelayoutToolbar();
    }

    private string ModeScanText() => _mode switch
    {
        CleanupMode.Projects => "扫描项目",
        CleanupMode.Orphans => "扫描安装残留",
        CleanupMode.EmptyFolders => "扫描空文件夹",
        CleanupMode.RecycleBin => "分析回收站",
        CleanupMode.Privacy => "扫描敏感文件",
        _ => "扫描",
    };

    private void ConfigureColumns()
    {
        _grid.Columns.Clear();
        switch (_mode)
        {
            case CleanupMode.Projects:
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "项目路径", FillWeight = 380 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "类型", FillWeight = 150 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "c", HeaderText = "总大小", FillWeight = 100 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "d", HeaderText = "构建产物", FillWeight = 110 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "e", HeaderText = "最后活动", FillWeight = 140 });
                break;
            case CleanupMode.Orphans:
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "残留路径", FillWeight = 380 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "置信度", FillWeight = 90 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "c", HeaderText = "判定证据", FillWeight = 360 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "d", HeaderText = "最后修改", FillWeight = 150 });
                break;
            case CleanupMode.EmptyFolders:
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "空文件夹路径", FillWeight = 500 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "大小", FillWeight = 100 });
                break;
            case CleanupMode.Privacy:
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "文件 / 目录", FillWeight = 400 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "类别", FillWeight = 140 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "c", HeaderText = "暴露等级", FillWeight = 110 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "d", HeaderText = "位置", FillWeight = 150 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "e", HeaderText = "大小", FillWeight = 90 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "f", HeaderText = "建议", FillWeight = 340 });
                break;
            case CleanupMode.RecycleBin:
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "a", HeaderText = "分组", FillWeight = 120 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "b", HeaderText = "名称", FillWeight = 420 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "c", HeaderText = "大小", FillWeight = 120 });
                _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "d", HeaderText = "条数", FillWeight = 90 });
                break;
        }

        Ui.StyleGrid(_grid, _shell.Theme);
    }

    private void ConfigureEmptyState()
    {
        (_grid.EmptyIcon, _grid.EmptyTitle, _grid.EmptySubtitle) = _mode switch
        {
            CleanupMode.Projects => (AppIcon.Folder, "尚未扫描项目",
                "点「扫描项目」从索引里识别项目根（.git/package.json/*.sln 等），聚合占用与构建产物大小。只读扫描。"),
            CleanupMode.Orphans => (AppIcon.Target, "尚未扫描安装残留",
                "点「扫描安装残留」比对已安装程序与常见安装目录，按置信度列出疑似卸载残留；只给建议，不自动勾选。"),
            CleanupMode.EmptyFolders => (AppIcon.Folder, "尚未扫描空文件夹",
                "点「扫描空文件夹」列出不含文件/子目录的目录；删除前会再次复检为空，全部进回收站。"),
            CleanupMode.RecycleBin => (AppIcon.Trash, "尚未分析回收站",
                "点「分析回收站」只读统计总量/条数、月度趋势、原目录 Top20 与 SID 分布；不提供永久删除。"),
            CleanupMode.Privacy => (AppIcon.Warning, "尚未自查敏感文件",
                "点「扫描敏感文件」按名称与所在路径找出密钥、密码库、明文凭证、证件扫描件等；"
                + "只看文件名与路径，不读任何文件内容，也不联网。"),
            _ => (AppIcon.Broom, "尚未扫描", string.Empty),
        };
    }

    private void ShowModeData()
    {
        RebuildRows();
        switch (_mode)
        {
            case CleanupMode.Projects when _projects.Count == 0:
                _setSummary("项目占用：点「扫描项目」开始（只读）",
                    "阶段3·C3 项目占用：扫描项目根并聚合占用/构建产物大小；只读，不会修改任何文件。");
                break;
            case CleanupMode.Orphans when _orphans.Count == 0:
                _setSummary("安装残留：点「扫描安装残留」开始（只读建议）",
                    "阶段3·C3 安装残留：基于已安装程序清单与目录特征识别疑似卸载残留，按置信度排序；删除需二次确认且受保护路径会被拒绝。");
                break;
            case CleanupMode.EmptyFolders when _emptyFolders.Count == 0:
                _setSummary("空文件夹：点「扫描空文件夹」开始（只读）",
                    "阶段3·C2 空文件夹：只列出不含任何文件与子目录的目录；删除时二次确认并在执行前复检为空。");
                break;
            case CleanupMode.Privacy when _privacy.Count == 0:
                _setSummary("敏感文件自查：点「扫描敏感文件」开始（只看名称与路径，不读内容）",
                    "阶段4·P1 敏感文件自查：按内置模式（密钥/密码库/明文凭证/口令命名/证件/财务/浏览器与钱包数据）"
                    + "在索引里找可能含敏感信息的文件，并按暴露面分级；不读任何文件内容，不联网，也不自动勾选删除。");
                break;
            case CleanupMode.RecycleBin when _recycle is null:
                _setSummary("回收站洞察：点「分析回收站」开始（只读，不提供永久删除）",
                    "统计回收站总量、条数、月度趋势和原目录分布。");
                break;
            default:
                string summary = $"{ModeScanText()}：{_rows.Count:N0} 条";
                _setSummary(summary, summary);
                break;
        }
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            e.Value = string.Empty;
            return;
        }

        var row = _rows[e.RowIndex];
        e.Value = e.ColumnIndex switch
        {
            0 => row.A,
            1 => row.B,
            2 => row.C,
            3 => row.D,
            4 => row.E,
            _ => row.F,
        };
    }

    private void RebuildRows()
    {
        _rows.Clear();
        switch (_mode)
        {
            case CleanupMode.Projects:
                foreach (var project in _projects)
                {
                    _rows.Add(new Row
                    {
                        A = project.RootPath,
                        B = project.Kind,
                        C = Ui.FormatSize(project.TotalBytes),
                        D = project.BuildArtifactBytes > 0
                            ? $"{Ui.FormatSize(project.BuildArtifactBytes)}（{project.BuildArtifactItems:N0} 项）"
                            : "—",
                        E = project.LastActivityLocal == DateTime.MinValue ? "—" : project.LastActivityLocal.ToString("yyyy-MM-dd HH:mm"),
                    });
                }

                break;
            case CleanupMode.Orphans:
                foreach (var orphan in _orphans)
                {
                    _rows.Add(new Row
                    {
                        A = orphan.Path,
                        B = orphan.Confidence,
                        C = orphan.Evidence.Count == 0 ? "—" : string.Join("；", orphan.Evidence.Take(3)),
                        D = orphan.LastModified == DateTime.MinValue ? "—" : orphan.LastModified.ToString("yyyy-MM-dd HH:mm"),
                    });
                }

                break;
            case CleanupMode.EmptyFolders:
                foreach (var folder in _emptyFolders)
                {
                    _rows.Add(new Row { A = folder.Path, B = folder.Size is { } size ? Ui.FormatSize(size) : "—" });
                }

                break;
            case CleanupMode.Privacy:
                foreach (var finding in _privacy)
                {
                    _rows.Add(new Row
                    {
                        A = finding.Path,
                        B = finding.Pattern.Category,
                        C = PrivacySweep.LevelLabel(finding.Level)
                          + (finding.IsDirectory ? "（目录）" : string.Empty),
                        D = finding.Exposure.Length > 0 ? finding.Exposure : "本地目录",
                        E = finding.IsDirectory ? "—" : Ui.FormatSize(finding.Size),
                        F = finding.Pattern.Advice,
                    });
                }

                break;
            case CleanupMode.RecycleBin:
                foreach (var row in _recycleRows)
                {
                    _rows.Add(new Row
                    {
                        A = row.Group,
                        B = row.Name,
                        C = Ui.FormatSize(row.Bytes),
                        D = row.Count > 0 ? row.Count.ToString("N0") : "—",
                    });
                }

                break;
        }

        Ui.SetRowCount(_grid, _rows.Count);
        _grid.Invalidate();
        UpdateActionAvailability();
    }

    private void UpdateActionAvailability()
    {
        bool hasSelection = _grid.SelectedRows.Count > 0;
        _primaryAction.Enabled = _mode switch
        {
            CleanupMode.Projects => hasSelection,
            CleanupMode.Orphans or CleanupMode.EmptyFolders => hasSelection && !_busy,
            CleanupMode.Privacy => hasSelection && !_busy,
            CleanupMode.RecycleBin => true,
            _ => false,
        };
        _purgeOld.Enabled = _mode == CleanupMode.RecycleBin && _recycle is not null && !_busy;
        _scan.Enabled = !_busy;
        _cancel.Enabled = _busy;
        _open.Enabled = hasSelection;
        _reveal.Enabled = hasSelection;
    }


    private int PurgeAgeDays() => Math.Clamp(_config.RecyclePurgeAgeDays, 1, 3650);

    private string PurgeButtonText() =>
        _config.AllowPermanentRecyclePurge
            ? $"永久删除 {PurgeAgeDays()} 天前的项…"
            : "永久删除（默认关闭）";

    /// <summary>Purges Recycle Bin items older than N days. The only permanent-delete path: config switch,
    /// preview, typed confirmation, age proof, and a purge manifest.</summary>
    private void PurgeOldEntries()
    {
        if (_recycle is null || _busy)
        {
            return;
        }

        int days = PurgeAgeDays();
        if (!_config.AllowPermanentRecyclePurge)
        {
            _shell.ShowToast("永久删除默认关闭",
                $"回收站页默认只读。确实需要按年龄清理时，请到「索引与设置 → 清理与回收站」打开"
                + "「允许永久删除回收站中超过 N 天的项」再试；平时建议直接用系统回收站的还原/清空。",
                "去设置", () =>
                {
                    _shell.ShowMain();
                    _shell.Main?.ShowPage("settings");
                },
                ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        var targets = RecycleBinInsights.OlderThan(_recycle, days);
        if (targets.Count == 0)
        {
            _setSummary($"没有已满 {days} 天的回收站项",
                _recycle.EntriesTruncated
                    ? $"回收站条目超过明细跟踪上限（{RecycleBinInsights.MaxTrackedEntries:N0} 条），"
                      + "为避免「看不全却删了」，本页不做批量永久删除"
                    : $"当前回收站里没有删除已满 {days} 天的项；时间未知的项永远不列入清理范围。");
            return;
        }

        long bytes = targets.Sum(entry => Math.Max(0, entry.Size));
        var oldest = targets[0];
        var lines = new List<string>
        {
            $"将永久删除 {targets.Count:N0} 项 · 合计 {Ui.FormatSize(bytes)}（不进回收站、无法撤销）",
            $"门槛：删除时间早于 {DateTime.UtcNow.AddDays(-days):yyyy-MM-dd HH:mm}（UTC）",
            $"最早一条：{oldest.OriginalPath}（{oldest.DeletedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}）",
            string.Empty,
            "清单（按删除时间升序，最多列 200 项）：",
        };
        foreach (var entry in targets.Take(200))
        {
            lines.Add($"  · {entry.DeletedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {Ui.FormatSize(Math.Max(0, entry.Size))}  {entry.OriginalPath}");
        }

        if (targets.Count > 200)
        {
            lines.Add($"  … 其余 {targets.Count - 200:N0} 项见留痕文件");
        }

        using (var report = new InsightReportForm(_shell, "回收站永久删除预演",
                   $"{targets.Count:N0} 项 · {Ui.FormatSize(bytes)}", lines))
        {
            report.ShowDialog(FindForm());
        }

        using var confirm = new PurgeConfirmDialog(_shell, "确认永久删除",
            "这些项目将被彻底删除，不进回收站、无法撤销",
            new[]
            {
                $"数量：{targets.Count:N0} 项 · 合计 {Ui.FormatSize(bytes)}",
                $"门槛：已在回收站里待满 {days} 天（时间未知的项不在范围内）",
                "本次动作会写一份留痕文件（数据目录 purge-manifests\\*.txt），列出每个被删项的原始路径与大小。",
                "如果你只是想腾空间，优先考虑系统回收站的「清空」——那至少还能逐项确认。",
            },
            "永久删除", "永久删除");
        if (confirm.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        RunPurge(targets, days);
    }

    private void RunPurge(List<RecycleEntryInfo> targets, int days)
    {
        _busy = true;
        UpdateActionAvailability();
        CancelCurrent();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var owner = new object();
        _bandOwner = owner;
        Band.ShowStop = true;
        Band.Begin(owner, $"正在永久删除 {targets.Count:N0} 项…");
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (p.Total > 0)
            {
                Band.SetProgress(owner, (double)p.Done / p.Total);
            }

            Band.SetHits(owner, p.Done);
        });

        _ = Task.Run(() =>
        {
            RecyclePurgeResult? result = null;
            string? error = null;
            try
            {
                result = RecyclePurger.Purge(targets, progress, token);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                _busy = false;
                EndBand();
                UpdateActionAvailability();
                if (error is not null || result is null)
                {
                    _shell.ShowToast("清理失败", error ?? "未知错误", null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    return;
                }

                _shell.ShowToast(result.Cancelled ? "清理已取消（部分执行）" : "回收站已清理",
                    $"永久删除 {result.Purged:N0} 项 · 释放 {Ui.FormatSize(result.FreedBytes)}"
                    + (result.Failed.Count > 0 ? $"，{result.Failed.Count:N0} 项失败" : string.Empty)
                    + (result.Skipped.Count > 0 ? $"，{result.Skipped.Count:N0} 项未动" : string.Empty)
                    + "。这是不可撤销的操作。",
                    result.ManifestPath.Length > 0 ? "看留痕" : null,
                    result.ManifestPath.Length > 0 ? () => FileOps.Open(result.ManifestPath) : null,
                    result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                    result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);

                StartScan(force: true);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }


    private void StartScan(bool force)
    {
        if (_busy || IsDisposed || Disposing || !IsHandleCreated) return;

        CancelCurrent();
        var mode = _mode;
        var ignored = mode == CleanupMode.Privacy ? _config.PrivacyIgnored.ToArray() : null;
        var request = _cts = new CancellationTokenSource();
        var token = request.Token;
        int generation = ++_generation;
        _busy = true;
        UpdateActionAvailability();
        _bandOwner = request;
        Band.ShowStop = false;
        Band.Begin(request, ModeScanText() + "…");

        bool Current() => generation == _generation && _mode == mode && _cts == request && !IsDisposed && !Disposing;
        long lastUpdate = 0;
        var progress = new Progress<double>(value =>
        {
            if (token.IsCancellationRequested || !IsHandleCreated) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastUpdate) < 50) return;
            Interlocked.Exchange(ref lastUpdate, now);
            void Report()
            {
                if (Current()) Band.SetProgress(request, value);
            }
            try
            {
                if (InvokeRequired) BeginInvoke(Report);
                else Report();
            }
            catch (InvalidOperationException) when (!IsHandleCreated || token.IsCancellationRequested) { }
        });

        _ = Task.Run(() =>
        {
            object? result = null;
            string? error = null;
            try
            {
                token.ThrowIfCancellationRequested();
                using var scan = _shell.Searches.Begin();
                result = mode switch
                {
                    CleanupMode.Projects => ProjectLens.Scan(_service.Engine, progress, token),
                    CleanupMode.Orphans => OrphanDetector.Scan(_service.Engine, progress, token),
                    CleanupMode.EmptyFolders => EmptyFolderPruner.ScanDetailed(
                        _service.Engine,
                        new EmptyFolderScanOptions { Rules = _service.Rules, ExcludeRecentDays = 0 },
                        progress,
                        token),
                    CleanupMode.RecycleBin => RecycleBinInsights.Scan(null, token),
                    CleanupMode.Privacy => PrivacySweep.Scan(_service.Engine, progress, token, ignoredPrefixes: ignored),
                    _ => null,
                };
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }

            void Done()
            {
                request.Dispose();
                if (!Current()) return;
                _cts = null;
                _busy = false;
                EndBand();
                UpdateActionAvailability();
                if (error != null || token.IsCancellationRequested || result == null)
                {
                    string text = error == null ? "扫描已停止" : "扫描失败：" + error;
                    _setSummary(text, text);
                    return;
                }

                ApplyScanResult(result);
            }

            try { BeginInvoke(Done); }
            catch (InvalidOperationException) { if (token.IsCancellationRequested) request.Dispose(); }
        });
    }

    private void EndBand()
    {
        if (_bandOwner is { } owner)
        {
            Band.End(owner);
            _bandOwner = null;
        }
    }

    private void ApplyScanResult(object? result)
    {
        switch (_mode)
        {
            case CleanupMode.Projects when result is List<ProjectInfo> projects:
                _projects = projects;
                RebuildRows();
                _setSummary(
                    $"项目占用：{projects.Count:N0} 个项目 · 构建产物合计 {Ui.FormatSize(projects.Sum(p => p.BuildArtifactBytes))}",
                    $"阶段3·C3 项目占用：识别到 {projects.Count:N0} 个项目根"
                    + (ProjectLens.LastScanTruncated ? "（已达 5000 个项目上限，结果为截断值）" : string.Empty)
                    + "；构建产物目录（node_modules/obj/bin/dist…）可预演后清理，删除进回收站并记事务可撤销。");
                break;
            case CleanupMode.Orphans when result is OrphanScanResult orphan:
                _orphans = orphan.Candidates;
                RebuildRows();
                _setSummary(
                    $"安装残留：{orphan.Candidates.Count:N0} 个疑似残留 · 已比对 {orphan.InstalledAppsScanned:N0} 个已安装程序",
                    $"阶段3·C3 安装残留：扫描 {orphan.CandidateDirectoriesScanned:N0} 个候选目录，命中 {orphan.Candidates.Count:N0} 个疑似残留"
                    + (orphan.Truncated ? "（已截断）" : string.Empty) + "；只给建议不自动勾选，删除需二次确认。"
                    + (orphan.Note.Length > 0 ? " " + orphan.Note : string.Empty));
                break;
            case CleanupMode.EmptyFolders when result is EmptyFolderScanResult empty:
                _emptyFolders = empty.Folders;
                RebuildRows();
                _setSummary($"空文件夹：{empty.Folders.Count:N0} 个可清理空目录",
                    $"阶段3·C2 空文件夹：列出 {empty.Folders.Count:N0} 个不含任何文件/子目录的目录"
                    + (empty.Truncated ? "（已截断）" : string.Empty) + "；删除时二次确认并在执行前复检为空，全部进回收站。");
                break;
            case CleanupMode.Privacy when result is PrivacyScanResult privacy:
                _privacy = privacy.Findings;
                RebuildRows();
                _setSummary(
                    $"敏感文件自查：{privacy.Findings.Count:N0} 处命中 · 高危 {privacy.CountAt(PrivacyLevel.High):N0} · 中危 {privacy.CountAt(PrivacyLevel.Medium):N0} · 低危 {privacy.CountAt(PrivacyLevel.Low):N0}",
                    $"阶段4·P1 敏感文件自查（{privacy.ScannedAt:yyyy-MM-dd HH:mm}）：遍历 {privacy.ScannedNodes:N0} 个索引节点，"
                    + $"用 {privacy.PatternsUsed} 条模式命中 {privacy.Findings.Count:N0} 项"
                    + (privacy.Truncated ? $"（已达 {PrivacySweep.MaxFindings:N0} 条上限，只列出等级/体积最高的部分）" : string.Empty)
                    + "。全程只看文件名与路径，没有读取任何文件内容；"
                    + "等级由「模式基础等级 + 位置（桌面/下载/同步盘升一档）」共同决定。"
                    + (_config.PrivacyIgnored.Count > 0
                        ? $" 已忽略 {_config.PrivacyIgnored.Count} 个目录前缀。"
                        : " 想永久不提示某些目录，选中一行点「把所选位置加入忽略」。"));
                break;
            case CleanupMode.RecycleBin when result is RecycleBinSummary recycle:
                _recycle = recycle;
                _recycleRows.Clear();
                foreach (var bucket in recycle.ByAge)
                {
                    _recycleRows.Add(("按年龄", bucket.Label, bucket.Bytes, bucket.Count));
                }

                foreach (var bucket in recycle.ByMonth)
                {
                    _recycleRows.Add(("按月份", bucket.Label, bucket.Bytes, bucket.Count));
                }

                foreach (var bucket in recycle.TopDirectories)
                {
                    _recycleRows.Add(("原目录 Top", bucket.Label, bucket.Bytes, bucket.Count));
                }

                foreach (var bucket in recycle.BySid)
                {
                    _recycleRows.Add(("用户 SID", bucket.Label, bucket.Bytes, bucket.Count));
                }

                foreach (var bucket in recycle.BySizeBucket)
                {
                    _recycleRows.Add(("大小档", bucket.Label, bucket.Bytes, bucket.Count));
                }

                _chart.SetData(recycle.ByMonth.Select(b => (b.Label, b.Bytes, b.Count)).ToList());
                // Host height follows the row count; one row per month is structural, not luck.
                _chartHost.Height = Math.Clamp(_chart.PreferredHeightForRows + 12, 150, 470);
                RebuildRows();
                int older = RecycleBinInsights.OlderThan(recycle, PurgeAgeDays()).Count;
                _setSummary(
                    $"回收站：{recycle.TotalCount:N0} 项 · 合计 {Ui.FormatSize(recycle.TotalBytes)} · 扫描 {recycle.RootsScanned} 个回收站根",
                    $"阶段3·C2 回收站洞察（{recycle.ScannedAt:yyyy-MM-dd HH:mm}）：按年龄分档 "
                    + string.Join(" / ", recycle.ByAge.Where(b => b.Count > 0).Select(b => $"{b.Label} {b.Count:N0} 项"))
                    + (older > 0 ? $"；其中 {older:N0} 项已超过 {PurgeAgeDays()} 天" : string.Empty)
                    + (recycle.Note.Length > 0 ? "；" + recycle.Note : string.Empty)
                    + (_config.AllowPermanentRecyclePurge
                        ? "。永久删除入口已在设置中开启，按钮会先列清单并要求输入确认词"
                        : "。本页默认只读、不提供永久删除；确有需要请到「索引与设置 → 清理与回收站」显式开启"));
                break;
        }

        UpdateActionAvailability();
    }


    private ProjectInfo? SelectedProject()
    {
        if (_grid.SelectedRows.Count == 0)
        {
            return null;
        }

        int index = _grid.SelectedRows[0].Index;
        return index >= 0 && index < _projects.Count ? _projects[index] : null;
    }

    private OrphanCandidate? SelectedOrphan()
    {
        if (_grid.SelectedRows.Count == 0)
        {
            return null;
        }

        int index = _grid.SelectedRows[0].Index;
        return index >= 0 && index < _orphans.Count ? _orphans[index] : null;
    }

    private PrivacyFinding? SelectedPrivacyFinding()
    {
        if (_grid.SelectedRows.Count == 0)
        {
            return null;
        }

        int index = _grid.SelectedRows[0].Index;
        return index >= 0 && index < _privacy.Count ? _privacy[index] : null;
    }

    private EmptyFolder? SelectedEmptyFolder()
    {
        if (_grid.SelectedRows.Count == 0)
        {
            return null;
        }

        int index = _grid.SelectedRows[0].Index;
        return index >= 0 && index < _emptyFolders.Count ? _emptyFolders[index] : null;
    }

    private void OpenSelectedDirectory()
    {
        string? path = _mode switch
        {
            CleanupMode.Projects => SelectedProject()?.RootPath,
            CleanupMode.Orphans => SelectedOrphan()?.Path,
            CleanupMode.EmptyFolders => SelectedEmptyFolder()?.Path,
            CleanupMode.Privacy => SelectedPrivacyFinding()?.Path,
            _ => null,
        };
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var result = Directory.Exists(path) ? FileOps.Open(path) : FileOps.OpenLocation(path);
        if (!result.Success)
        {
            _setSummary("打开失败：" + result.Message, result.Message);
        }
    }

    private void RevealSelectedDirectory()
    {
        string? path = _mode switch
        {
            CleanupMode.Projects => SelectedProject()?.RootPath,
            CleanupMode.EmptyFolders => SelectedEmptyFolder()?.Path,
            CleanupMode.Privacy => PrivacyRevealDirectory(),
            _ => null,
        };
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            return;
        }

        _shell.ShowMain();
        _shell.Main?.ShowSearch("从用途清理下钻", $"path:\"{path}\"");
    }

    private void CleanupBuildArtifacts()
    {
        var project = SelectedProject();
        if (project is null || _busy)
        {
            return;
        }

        var candidates = ProjectLens.CleanupCandidates(project);
        var hits = ProjectLens.ToDeleteHits(project);
        if (hits.Count == 0)
        {
            _setSummary("该项目没有可清理的构建产物目录（或索引节点已失效）",
                "构建产物目录未进入索引 / NodeIndex 失效时不会执行；可先对项目重新索引。");
            return;
        }

        long bytes = candidates.Sum(c => c.Bytes);
        var lines = new List<string>
        {
            "项目：" + project.RootPath,
            "可回收构建产物目录：" + candidates.Count.ToString("N0") + " 个 · 合计 " + Ui.FormatSize(bytes),
            string.Empty,
            "目录清单（按大小降序，最多列 20 个）：",
        };
        foreach (var candidate in candidates.Take(20))
        {
            lines.Add($"  · {candidate.Path}（{candidate.Label}）：{Ui.FormatSize(candidate.Bytes)} / {candidate.Items:N0} 项");
        }

        lines.Add(string.Empty);
        lines.Add("这是预演，没有改动任何文件。确认后将把上述构建产物目录移入回收站（可撤销）。");
        using (var report = new InsightReportForm(_shell, "构建产物清理预演",
                   $"{candidates.Count:N0} 个目录 · {Ui.FormatSize(bytes)}", lines))
        {
            report.ShowDialog(FindForm());
        }

        if (Ui.Confirm(FindForm(), "清理构建产物",
                $"将把 {candidates.Count:N0} 个构建产物目录（{Ui.FormatSize(bytes)}）移入回收站。\n\n"
                + "· 只进回收站，可撤销/还原；\n· 受保护路径与卷根会被安全闸拒绝；\n· 该操作会写事务，可在运行日志的「操作事务」里撤销。\n\n是否继续？")
            != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        UpdateActionAvailability();
        CancelCurrent();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var owner = new object();
        _bandOwner = owner;
        Band.ShowStop = true;
        Band.Begin(owner, "正在清理构建产物…");
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (p.Total > 0)
            {
                Band.SetProgress(owner, (double)p.Done / p.Total);
            }

            Band.SetHits(owner, p.Done);
        });
        var operation = new QueryOperation { Kind = QueryOperationKind.Delete };

        _ = Task.Run(() =>
        {
            BatchResult? result = null;
            string? error = null;
            try
            {
                result = BatchOperation.Execute(_service.Engine, _config, hits, operation, progress, token, _service.Rules);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                _busy = false;
                EndBand();
                UpdateActionAvailability();
                if (error is not null || result is null)
                {
                    _shell.ShowToast("清理构建产物失败", error ?? "未知错误", null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    return;
                }

                if (result.Rejected)
                {
                    _shell.ShowToast("操作未执行", result.RejectReason, null, null,
                        ToastWindow.ToastAccent.Warning, AppIcon.Warning);
                    _setSummary("操作未执行：" + result.RejectReason, result.RejectReason);
                    return;
                }

                _shell.ShowToast(result.Cancelled ? "清理已取消（部分执行）" : "构建产物已清理",
                    $"已移入回收站 {result.Executed:N0} 项"
                    + (result.FailedCount > 0 ? $"，{result.FailedCount:N0} 项失败（见报告）" : "。")
                    + (result.TransactionId is null ? string.Empty : " 可撤销。"),
                    result.TransactionId is null ? null : "撤销",
                    result.TransactionId is null ? null : () => UndoTransaction(result.TransactionId),
                    ToastWindow.ToastAccent.Success, AppIcon.Check);

                var reportLines = new List<string>
                {
                    "项目：" + project.RootPath,
                    "成功移入回收站：" + result.Executed.ToString("N0") + " 项",
                    "失败：" + result.FailedCount.ToString("N0") + " 项",
                };
                if (result.TransactionId is not null) reportLines.Add("事务：" + result.TransactionId);
                if (result.ManifestPath is not null) reportLines.Add("删除清单：" + result.ManifestPath);
                if (result.FailedCount > 0)
                {
                    reportLines.Add(string.Empty);
                    reportLines.Add("失败明细：");
                    foreach (var (path, reason) in result.Failed)
                    {
                        reportLines.Add("  · " + path + "  —  " + reason);
                    }
                }

                using var form = new InsightReportForm(_shell, "构建产物清理结果",
                    $"成功 {result.Executed:N0} 项 · 失败 {result.FailedCount:N0} 项", reportLines);
                form.ShowDialog(FindForm());
                StartScan(force: true);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void UndoTransaction(string transactionId)
    {
        _shell.ShowToast("正在撤销…", "撤销构建产物清理事务：" + transactionId,
            null, null, ToastWindow.ToastAccent.Primary, AppIcon.Refresh);
        _ = Task.Run(() =>
        {
            UndoResult? result = null;
            string? error = null;
            try
            {
                result = OperationTransactionStore.Undo(transactionId);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                if (error is not null || result is null)
                {
                    _shell.ShowToast("撤销失败", error ?? "未知错误", null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    return;
                }

                _shell.ShowToast(result.Failed.Count > 0 ? "撤销部分完成" : "撤销完成",
                    result.Message + (result.Failed.Count > 0 ? $"（{result.Failed.Count:N0} 项失败）" : string.Empty),
                    null, null,
                    result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                    result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);
                StartScan(force: true);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void DeleteSelectedOrphans()
    {
        var paths = _grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Index)
            .Where(i => i >= 0 && i < _orphans.Count)
            .Select(i => _orphans[i].Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0 || _busy)
        {
            return;
        }

        if (Ui.Confirm(FindForm(), "删除安装残留",
                $"将把 {paths.Count:N0} 个疑似安装残留目录移入回收站。\n\n"
                + "· 只进回收站，可还原；\n· 受保护路径会被拒绝并逐项说明；\n· 这只是建议，请确认它们确实不再需要。\n\n是否继续？")
            != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        UpdateActionAvailability();
        var owner = new object();
        _bandOwner = owner;
        Band.ShowStop = false;
        Band.Begin(owner, "正在删除安装残留…");
        _ = Task.Run(() =>
        {
            OpResult? result = null;
            string? error = null;
            try
            {
                result = FileOps.RecycleToBin(paths);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                _busy = false;
                EndBand();
                UpdateActionAvailability();
                if (error is not null || result is null)
                {
                    _shell.ShowToast("删除失败", error ?? "未知错误", null, null,
                        ToastWindow.ToastAccent.Danger, AppIcon.Warning);
                    return;
                }

                _shell.ShowToast(result.Success ? "已移入回收站" : "部分删除失败",
                    result.Message + (result.Failed.Count > 0 ? $"（{result.Failed.Count:N0} 项失败）" : string.Empty),
                    null, null,
                    result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                    result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);
                StartScan(force: true);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void DeleteSelectedEmptyFolders()
    {
        var folders = _grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Index)
            .Where(i => i >= 0 && i < _emptyFolders.Count)
            .Select(i => _emptyFolders[i])
            .ToList();
        if (folders.Count == 0 || _busy)
        {
            return;
        }

        if (Ui.Confirm(FindForm(), "删除空文件夹",
                $"将把 {folders.Count:N0} 个空文件夹移入回收站。\n\n"
                + "· 删除前会再次确认目录为空（执行瞬间又有文件写入的目录会被跳过）；\n"
                + "· 全部进回收站，可还原；\n· 受保护路径会被拒绝。\n\n是否继续？")
            != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        UpdateActionAvailability();
        CancelCurrent();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var owner = new object();
        _bandOwner = owner;
        Band.ShowStop = true;
        Band.Begin(owner, "正在删除空文件夹…");
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            if (p.Total > 0) Band.SetProgress(owner, (double)p.Done / p.Total);
            Band.SetHits(owner, p.Done);
        });
        _ = Task.Run(() =>
        {
            EmptyFolderDeleteResult? result = null;
            string? error = null;
            try
            {
                result = EmptyFolderPruner.Delete(folders, progress, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            void Done()
            {
                _busy = false;
                EndBand();
                UpdateActionAvailability();
                if (error is not null || result is null)
                {
                    _shell.ShowToast("删除空文件夹失败", error ?? "已取消", null, null,
                        ToastWindow.ToastAccent.Warning, AppIcon.Warning);
                    StartScan(force: true);
                    return;
                }

                _shell.ShowToast("空文件夹已处理",
                    $"已删除 {result.Deleted:N0} 个 · 跳过 {result.Skipped.Count:N0} 个 · 失败 {result.Failed.Count:N0} 个",
                    null, null,
                    result.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                    result.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);
                StartScan(force: true);
            }

            try
            {
                if (InvokeRequired) BeginInvoke(Done);
                else Done();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private void ExecutePrimaryAction()
    {
        switch (_mode)
        {
            case CleanupMode.Projects:
                CleanupBuildArtifacts();
                break;
            case CleanupMode.Orphans:
                DeleteSelectedOrphans();
                break;
            case CleanupMode.EmptyFolders:
                DeleteSelectedEmptyFolders();
                break;
            case CleanupMode.Privacy:
                IgnoreSelectedPrivacyLocations();
                break;
            case CleanupMode.RecycleBin:
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "shell:RecycleBinFolder",
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    _shell.ShowToast("无法打开回收站", ex.Message, null, null,
                        ToastWindow.ToastAccent.Warning, AppIcon.Warning);
                }

                break;
        }
    }

    /// <summary>Scope "only files in this folder": a file hit drills down to its parent folder.</summary>
    private string? PrivacyRevealDirectory()
    {
        var finding = SelectedPrivacyFinding();
        if (finding is null)
        {
            return null;
        }

        if (finding.IsDirectory)
        {
            return finding.Path;
        }

        try
        {
            return System.IO.Path.GetDirectoryName(finding.Path);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Adds the selected folders to the privacy ignore list and rescans; this only affects the privacy report.</summary>
    private void IgnoreSelectedPrivacyLocations()
    {
        var directories = _grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Index)
            .Where(i => i >= 0 && i < _privacy.Count)
            .Select(i => PrivacyDirectoryOf(_privacy[i]))
            .Where(path => !string.IsNullOrEmpty(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (directories.Count == 0)
        {
            return;
        }

        int added = 0;
        foreach (string directory in directories)
        {
            bool known = _config.PrivacyIgnored.Any(existing =>
                string.Equals(PathUtil.Normalize(existing), PathUtil.Normalize(directory), StringComparison.OrdinalIgnoreCase));
            if (known)
            {
                continue;
            }

            _config.PrivacyIgnored.Add(directory);
            added++;
        }

        _config.Save(Paths.ConfigFile);
        _shell.ShowToast(added > 0 ? "已加入自查忽略" : "这些目录已在忽略列表里",
            added > 0
                ? $"敏感文件自查不再报告这 {added} 个目录下的内容（只影响自查页，检索与清理照旧）。想撤销请到「索引与设置 → 敏感文件自查」。"
                : "没有新增忽略项；当前忽略列表可在「索引与设置 → 敏感文件自查」查看。",
            null, null, ToastWindow.ToastAccent.Primary, AppIcon.Info);
        StartScan(force: true);
    }

    private static string? PrivacyDirectoryOf(PrivacyFinding finding)
    {
        if (finding.IsDirectory)
        {
            return finding.Path;
        }

        try
        {
            return System.IO.Path.GetDirectoryName(finding.Path);
        }
        catch
        {
            return null;
        }
    }


    private RowActionMenu? _rowMenu;
    private ContextMenuStrip? _aggregateMenu;

    /// <summary>Rows reuse RowActionMenu. "Change risk level" and "Batch rename" are intentionally
    /// absent: the data has no risk field and no stable node identity; a disabled item would be worse.</summary>
    private RowActionMenu RowMenu => _rowMenu ??= new RowActionMenu(
        this, _shell, SelectedTargets,
        copyAllColumns: CopySelectedRowColumns,
        refresh: RefreshAfterMenu,
        setStatus: text => _setSummary(text, text),
        showRiskCommands: false,
        overlayProvider: () => Band,
        tagRequest: RequestTags,
        tagClear: ClearTags);

    /// <summary>Target object for the right-clicked row; aggregated recycle-bin rows return null.</summary>
    private IRowTarget? TargetOf(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rows.Count)
        {
            return null;
        }

        return _mode switch
        {
            CleanupMode.Projects when rowIndex < _projects.Count => new PathRow(
                _projects[rowIndex].RootPath, true, _projects[rowIndex].RootNodeIndex,
                _projects[rowIndex].TotalBytes, _projects[rowIndex].Letter),
            CleanupMode.Orphans when rowIndex < _orphans.Count => new PathRow(
                _orphans[rowIndex].Path, true, -1, 0, LetterOf(_orphans[rowIndex].Path)),
            CleanupMode.EmptyFolders when rowIndex < _emptyFolders.Count => new PathRow(
                _emptyFolders[rowIndex].Path, true, -1, _emptyFolders[rowIndex].Size ?? 0,
                LetterOf(_emptyFolders[rowIndex].Path)),
            CleanupMode.Privacy when rowIndex < _privacy.Count => new PathRow(
                _privacy[rowIndex].Path, _privacy[rowIndex].IsDirectory, -1, _privacy[rowIndex].Size,
                LetterOf(_privacy[rowIndex].Path)),
            _ => null,
        };
    }

    private IReadOnlyList<IRowTarget> SelectedTargets()
    {
        var list = new List<IRowTarget>();
        foreach (DataGridViewRow row in _grid.SelectedRows)
        {
            var target = TargetOf(row.Index);
            if (target is not null)
            {
                list.Add(target);
            }
        }

        return list;
    }

    private static char LetterOf(string path) =>
        path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0])
            ? char.ToUpperInvariant(path[0])
            : '\0';

    private void OnCellContextMenuStripNeeded(object? sender, DataGridViewCellContextMenuStripNeededEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            e.ContextMenuStrip = null;
            return;
        }

        e.ContextMenuStrip = _mode == CleanupMode.RecycleBin
            ? BuildAggregateMenu(e.RowIndex)
            : RowMenu.Menu;
    }

    /// <summary>Recycle-bin rows are aggregates, so only copy/open/reveal actions apply; delete or rename
    /// would imply deleting the whole bucket.</summary>
    private ContextMenuStrip BuildAggregateMenu(int rowIndex)
    {
        var menu = _aggregateMenu ??= ThemedMenus.Apply(new ContextMenuStrip());
        menu.Items.Clear();
        if (rowIndex < 0 || rowIndex >= _recycleRows.Count)
        {
            return menu;
        }

        var (group, name, bytes, count) = _recycleRows[rowIndex];
        bool isDirectoryRow = group.StartsWith("原目录", StringComparison.Ordinal)
            && Path.IsPathRooted(name);

        void Add(string text, Action run)
        {
            var node = new ToolStripMenuItem(text);
            node.Click += (_, _) => run();
            menu.Items.Add(node);
        }

        if (isDirectoryRow)
        {
            Add("打开这个目录", () =>
            {
                var result = FileOps.Open(name);
                _setSummary(result.Success ? "已打开：" + name : result.Message, result.Message);
            });
            Add("只看这个目录里的文件", () =>
            {
                _shell.ShowMain();
                _shell.Main?.ShowSearch("从回收站洞察下钻", $"path:\"{name}\"");
            });
            Add("在资源管理器中定位", () =>
            {
                var result = FileOps.OpenLocation(name);
                _setSummary(result.Success ? "已定位：" + name : result.Message, result.Message);
            });
            menu.Items.Add(new ToolStripSeparator());
            Add("复制原目录路径", () => FileOps.CopyText(this, LongPaths.Display(name)));
        }

        Add("复制这一行", () => FileOps.CopyText(this,
            $"{group}\t{name}\t{Ui.FormatSize(bytes)}\t{(count > 0 ? count.ToString("N0") : "—")}"));
        Add("打开系统回收站", OpenRecycleBin);
        return menu;
    }

    private void OpenRecycleBin()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "shell:RecycleBinFolder",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _shell.ShowToast("无法打开回收站", ex.Message, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
        }
    }

    private void CopySelectedRowColumns()
    {
        var lines = _grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Index)
            .Where(i => i >= 0 && i < _rows.Count)
            .OrderBy(i => i)
            .Select(i => string.Join("\t", new[]
            {
                _rows[i].A, _rows[i].B, _rows[i].C, _rows[i].D, _rows[i].E, _rows[i].F,
            }.Where(part => !string.IsNullOrEmpty(part))))
            .ToList();
        if (lines.Count > 0)
        {
            FileOps.CopyText(this, string.Join(Environment.NewLine, lines));
        }
    }

    private void RefreshAfterMenu()
    {
        _grid.Invalidate();
        UpdateActionAvailability();
    }

    private void RequestTags(IReadOnlyList<IRowTarget> targets)
    {
        var paths = targets.Select(target => target.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        var applied = TagBridge.ForPath(paths[0]).Select(tag => tag.Name).ToList();
        string title = paths.Count > 1 ? $"打标签（{paths.Count:N0} 项）" : "打标签";
        using var dialog = new TagEditDialog(_shell, title, TagBridge.All(), applied);
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        if (dialog.Result.ClearAll)
        {
            ClearTags(targets);
            return;
        }

        if (dialog.Result.Selected.Count == 0 && string.IsNullOrWhiteSpace(dialog.Result.NewName))
        {
            _shell.ShowToast("未改动标签", "没有勾选标签，也没有输入新标签名。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            return;
        }

        int affected = TagBridge.Apply(paths, dialog.Result.Selected,
            dialog.Result.NewName, dialog.Result.NewColorIndex);
        if (affected < 0)
        {
            _shell.ShowToast("标签保存失败", "标签库写入被拒绝（数据目录不可写或条目已达上限）。",
                null, null, ToastWindow.ToastAccent.Danger, AppIcon.Warning);
            return;
        }

        _grid.Invalidate();
        _setSummary($"已为 {affected:N0} 项打上标签",
            "标签会跟随改名/移动；在检索页用 tag:\"名字\" 可以把这些项再捞出来。");
    }

    private void ClearTags(IReadOnlyList<IRowTarget> targets)
    {
        var paths = targets.Select(target => target.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            return;
        }

        int affected = TagBridge.Clear(paths);
        _grid.Invalidate();
        _setSummary(affected < 0 ? "标签清除失败" : $"已清除 {affected:N0} 项的标签",
            affected < 0 ? "标签库写入被拒绝（数据目录不可写）。" : "只清除标签，不动任何文件。");
    }

    /// <summary>Adapts a cleanup candidate to the row-menu target shape (path, folder flag, volume, size).</summary>
    private sealed class PathRow : IRowTarget
    {
        public PathRow(string path, bool isDirectory, int nodeIndex, long size, char letter)
        {
            Path = path;
            Directory = isDirectory;
            Node = nodeIndex;
            Bytes = size;
            Drive = letter;
        }

        private string Path { get; }

        private bool Directory { get; }

        private int Node { get; }

        private long Bytes { get; }

        private char Drive { get; }

        string IRowTarget.Path => Path;
        bool IRowTarget.IsDirectory => Directory;
        int IRowTarget.NodeIndex => Node;
        long IRowTarget.Size => Bytes;
        char IRowTarget.Letter => Drive;
    }

    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        _toolbar.BackColor = theme.Surface;
        _gridCard.BackColor = theme.Surface;
        _details?.ApplyTheme();
        _gridHost.BackColor = theme.Background;
        _chartHost.BackColor = theme.Background;
        _chart.ApplyTheme(theme);
        Ui.StyleGrid(_grid, theme);
        Invalidate(true);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // The stop pill is wired once: OnLoad runs once per instance, and Band needs _grid already parented.
        Band.StopRequested -= StopCurrent;
        Band.StopRequested += StopCurrent;
        ApplyTheme();
        // First real show: lay out once at the settled width.
        ForceRelayout();
    }

    /// <summary>Cancels the backend task; the CTS is never disposed while workers may still read its token.</summary>
    private void StopCurrent()
    {
        if (_bandOwner is CancellationTokenSource)
        {
            StopScan();
            _setSummary("扫描已停止", "扫描已停止");
        }
        else CancelCurrent();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (!Disposing && !IsDisposed && _bandOwner is CancellationTokenSource) StopScan();
        base.OnHandleDestroyed(e);
    }

    private void CancelCurrent()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _band?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Recycle-bin monthly trend as a horizontal list: 30 months gave 50px-wide bars whose labels
/// clipped; columns size to measured text and no month is dropped.</summary>
internal sealed class SimpleBarChart : Control
{
    /// <summary>Max rows per column before wrapping to another column.</summary>
    private const int MaxRowsSingleColumn = 12;

    private const int RowHeightBaseline = 24;
    private const int TitleHeightBaseline = 32;
    private const int PadBaseline = 14;
    private const int GapBaseline = 10;
    private const int ColumnGapBaseline = 24;
    private const int BottomBaseline = 12;

    private Theme _theme = Theme.Current;
    private List<Entry> _data = new();
    private int _rowH = RowHeightBaseline;
    private int _pad = PadBaseline;
    private int _gap = GapBaseline;
    private int _colGap = ColumnGapBaseline;
    private int _titleH = TitleHeightBaseline;
    private int _labelW = 80;
    private int _valueW = 140;
    private int _columns = 1;
    private int _columnW;
    private int _contentH;
    private string _longestLabel = string.Empty;
    private string _longestValue = string.Empty;
    private long _max = 1;

    private readonly struct Entry
    {
        public Entry(string label, long bytes, int count)
        {
            Label = label;
            Bytes = bytes;
            Count = count;
        }

        public string Label { get; }
        public long Bytes { get; }
        public int Count { get; }
    }

    public SimpleBarChart()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 160;
    }

    public int RowCountForAudit => _data.Count;
    public int LabelColumnWidthForAudit => _labelW;
    public int ValueColumnWidthForAudit => _valueW;
    public int ContentHeightForAudit => _contentH;
    public int ColumnsForAudit => _columns;
    public string LongestLabelForAudit => _longestLabel;
    public string LongestValueForAudit => _longestValue;
    public Font LabelFontForAudit => _theme.FontCaption;
    public Font ValueFontForAudit => _theme.FontCaption;

    public void SetData(List<(string Label, long Bytes, int Count)> data)
    {
        _data = new List<Entry>(data?.Count ?? 0);
        if (data is not null)
        {
            foreach (var (label, bytes, count) in data)
            {
                _data.Add(new Entry(label, bytes, count));
            }
        }

        MeasureColumns();
        Invalidate();
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = theme.Background;
        MeasureColumns();
        Invalidate();
    }

    /// <summary>Height for the AutoScroll host; extra rows wrap into columns instead of growing forever.</summary>
    public int PreferredHeightForRows => _contentH;

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Column count follows available width; narrow windows fall back to one column.
        if (_data.Count > 0)
        {
            MeasureColumns();
        }
    }

    private void MeasureColumns()
    {
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        _rowH = Math.Max(18, (int)Math.Round(RowHeightBaseline * s));
        _pad = (int)Math.Round(PadBaseline * s);
        _gap = (int)Math.Round(GapBaseline * s);
        _colGap = (int)Math.Round(ColumnGapBaseline * s);
        _titleH = (int)Math.Round(TitleHeightBaseline * s);

        // Both column widths come from measured text, never fixed guesses, so nothing is clipped.
        int labelW = TextMetrics.Width("未知", _theme.FontCaption) + 2 * _gap;
        int valueW = TextMetrics.Width("999.99 GB · 999,999 项", _theme.FontCaption) + 2 * _gap;
        _longestLabel = "未知";
        _longestValue = "999.99 GB · 999,999 项";
        _max = 1;
        foreach (var entry in _data)
        {
            int w = TextMetrics.Width(entry.Label, _theme.FontCaption) + 2 * _gap;
            if (w > labelW)
            {
                labelW = w;
                _longestLabel = entry.Label;
            }

            string value = $"{Ui.FormatSize(entry.Bytes)} · {entry.Count:N0} 项";
            int vw = TextMetrics.Width(value, _theme.FontCaption) + 2 * _gap;
            if (vw > valueW)
            {
                valueW = vw;
                _longestValue = value;
            }

            if (entry.Bytes > _max)
            {
                _max = entry.Bytes;
            }
        }

        _labelW = labelW;
        _valueW = valueW;

        // Column count: 12 rows max per column, capped by width; 30 months becomes 12 rows x 3 columns.
        int availW = Math.Max(120, Width - _pad * 2);
        int minColumnW = _labelW + _valueW + (int)Math.Round(80 * s);
        int maxByWidth = Math.Max(1, (availW + _colGap) / (minColumnW + _colGap));
        int wanted = (int)Math.Ceiling(_data.Count / (double)MaxRowsSingleColumn);
        _columns = Math.Clamp(wanted, 1, maxByWidth);
        _columnW = _columns == 1 ? availW : (availW - (int)(_columns - 1) * _colGap) / _columns;
        int rows = Math.Max(1, (int)Math.Ceiling(_data.Count / (double)_columns));
        _contentH = _pad + _titleH + rows * _rowH + (int)Math.Round(BottomBaseline * s);
        Height = _contentH;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = _theme;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int radius = (int)Math.Round(8 * s);
        var card = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Math.Max(Height, _contentH) - 1));
        using (var back = new SolidBrush(theme.Surface))
        {
            Theme.FillRoundedRectangle(g, back, card, radius);
        }

        using (var pen = new Pen(theme.Border, 1f))
        {
            Theme.DrawRoundedRectangle(g, pen, card, radius);
        }

        var titleRect = new Rectangle(_pad, _pad, Math.Max(1, Width - _pad * 2), _titleH);
        TextRenderer.DrawText(g, "回收站月度趋势", theme.FontBodyMedium, titleRect, theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        if (_data.Count == 0)
        {
            var body = new Rectangle(_pad, titleRect.Bottom, Math.Max(1, Width - _pad * 2), _rowH * 2);
            TextRenderer.DrawText(g, "还没有月度数据：点「分析回收站」后显示", theme.FontCaption,
                body, theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            return;
        }

        long total = 0;
        foreach (var entry in _data)
        {
            total += entry.Bytes;
        }

        string totalText = $"{_data.Count} 个月 · 合计 {Ui.FormatSize(total)}";
        TextRenderer.DrawText(g, totalText, theme.FontCaption, titleRect, theme.TextMuted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

        int rowsPerColumn = (int)Math.Ceiling(_data.Count / (double)_columns);
        for (int i = 0; i < _data.Count; i++)
        {
            int column = i / rowsPerColumn;
            int row = i % rowsPerColumn;
            int originX = _pad + column * (_columnW + _colGap);
            var entry = _data[i];
            var rowRect = new Rectangle(originX, titleRect.Bottom + (int)Math.Round(2 * s) + row * _rowH,
                _columnW, _rowH);

            TextRenderer.DrawText(g, entry.Label, theme.FontCaption,
                new Rectangle(rowRect.X, rowRect.Y, _labelW, rowRect.Height), theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            int barLeft = rowRect.X + _labelW + _gap;
            int barRight = Math.Max(barLeft + 8, rowRect.Right - _valueW - _gap);
            int trackH = Math.Max(6, (int)Math.Round(8 * s));
            var track = new Rectangle(barLeft, rowRect.Top + (rowRect.Height - trackH) / 2,
                Math.Max(4, barRight - barLeft), trackH);
            using (var trackBrush = new SolidBrush(theme.PrimarySubtle))
            {
                Theme.FillRoundedRectangle(g, trackBrush, track, trackH / 2);
            }

            int fill = Math.Max(trackH, (int)Math.Round(track.Width * (double)entry.Bytes / _max));
            fill = Math.Min(fill, track.Width);
            var bar = new Rectangle(track.X, track.Y, fill, track.Height);
            using (var barBrush = new SolidBrush(entry.Bytes >= _max ? theme.PrimaryHover : theme.Primary))
            {
                Theme.FillRoundedRectangle(g, barBrush, bar, trackH / 2);
            }

            string value = $"{Ui.FormatSize(entry.Bytes)} · {entry.Count:N0} 项";
            var valueRect = new Rectangle(barRight + _gap, rowRect.Y,
                Math.Max(1, rowRect.Right - (barRight + _gap)), rowRect.Height);
            TextRenderer.DrawText(g, value, theme.FontCaption, valueRect, theme.TextPrimary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }
}