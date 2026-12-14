using DiskAtlas.Core;

namespace DiskAtlas.UI;

public sealed class LogPage : UserControl
{
    private readonly AppShell _shell;
    private readonly PageHeader _header = new();
    private readonly FlowLayoutPanel _topBar = new();
    private readonly ThemedComboBox _filter = new(){AccessibleName="日志级别"};
    private readonly BufferedGrid _grid = new();
    // These surfaces belong to native controls, not the parent's Paint; retheme them even while hidden.
    private Panel _gridHost = null!;
    private CardPanel _gridCard = null!, _txCard = null!;
    private FlowLayoutPanel _txBar = null!;
    private Label _txTitle = null!;
    private readonly FluentButton _open = new();
    private readonly FluentButton _clear = new();
    private readonly FluentButton _autoRefresh = new();
    private bool _autoRefreshEnabled = true;

    private readonly FluentButton _restore = new();
    private readonly FluentButton _txToggle = new();
    private readonly Panel _txHost = new();
    private readonly BufferedGrid _txGrid = new();
    private readonly FluentButton _txRefresh = new();
    private readonly FluentButton _txUndo = new();
    private readonly FluentButton _txManifest = new();
    private List<DiskAtlas.Core.Insights.OperationTransaction> _transactions = new();
    private bool _transactionsVisible;

    private readonly List<LogRow> _rows = new();
    private readonly System.Windows.Forms.Timer _timer = new();

    private sealed class LogRow
    {
        public DateTime Time { get; init; }
        public string Level { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    public LogPage(AppShell shell)
    {
        _shell = shell;
        DoubleBuffered = true;

        BuildLayout();
        ApplyTheme();

        _timer.Interval = 3000;
        _timer.Tick += (_, _) =>
        {
            if (_autoRefreshEnabled)
            {
                RefreshNow();
            }
        };
        _timer.Start();

        RefreshNow();
    }

    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = "运行日志";
        _header.Subtitle = "索引、检索与文件操作的本地记录；只写本机，不包含任何上传内容";
        _header.Padding = new Padding(18, 12, 18, 6);

        _topBar.Dock = DockStyle.Top;
        _topBar.AutoSize = true;
        _topBar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _topBar.WrapContents = true;
        _topBar.Padding = new Padding(16, 10, 16, 10);
        _topBar.BackColor = _shell.Theme.Background;

        _filter.Parent = _topBar;
        _filter.Margin = new Padding(0, 1, 10, 8);
        _filter.Height = 32;
        _filter.Items.AddRange(new object[] { "全部日志 (全部级别)", "仅警告/错误 (WARN/ERROR/FATAL)", "文件操作与变更记录" });
        _filter.FitToContent();
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => RefreshNow();

        _open.Text = "打开数据目录";
        _open.Parent = _topBar;
        _open.Margin = new Padding(0, 0, 8, 8);
        _open.Height = 32;
        _open.Tone = FluentButton.ButtonTone.Neutral;
        _open.Cursor = Cursors.Hand;
        _open.Click += (_, _) => _shell.OpenDataDirectory();

        _clear.Text = "清空视图";
        _clear.Parent = _topBar;
        _clear.Margin = new Padding(0, 0, 8, 8);
        _clear.Height = 32;
        _clear.Tone = FluentButton.ButtonTone.Neutral;
        _clear.Click += (_, _) =>
        {
            _rows.Clear();
            _grid.RowCount = 0;
            _grid.Invalidate();
        };

        _restore.Text = "从删除清单还原…";
        _restore.Parent = _topBar;
        _restore.Margin = new Padding(0, 0, 8, 8);
        _restore.Height = 32;
        _restore.Tone = FluentButton.ButtonTone.Neutral;
        _restore.Click += (_, _) => ManifestRestoreUi.Run(_shell, FindForm());

        _txToggle.Text = "操作事务";
        _txToggle.Parent = _topBar;
        _txToggle.Margin = new Padding(0, 0, 8, 8);
        _txToggle.Height = 32;
        _txToggle.Tone = FluentButton.ButtonTone.Neutral;
        _txToggle.Click += (_, _) => ToggleTransactions();

        _autoRefresh.Text = "暂停自动刷新";
        _autoRefresh.Parent = _topBar;
        _autoRefresh.Margin = new Padding(0, 0, 8, 8);
        _autoRefresh.Height = 32;
        _autoRefresh.Tone = FluentButton.ButtonTone.Neutral;
        _autoRefresh.Toggled = true;
        _autoRefresh.Cursor = Cursors.Hand;
        _autoRefresh.Click += (_, _) =>
        {
            _autoRefreshEnabled = !_autoRefreshEnabled;
            _autoRefresh.Toggled = _autoRefreshEnabled;
            _autoRefresh.Text = _autoRefreshEnabled ? "暂停自动刷新" : "继续自动刷新";
            _autoRefresh.Invalidate();
            if (_autoRefreshEnabled)
            {
                RefreshNow();   // Refreshes at once instead of waiting for the next 3 s tick.
            }

            _shell.ShowToast(_autoRefreshEnabled ? "日志自动刷新已恢复" : "日志自动刷新已暂停",
                _autoRefreshEnabled ? "每 3 秒自动读取最新日志。" : "当前视图保持不动；点「继续自动刷新」恢复（手动筛选仍会立即刷新）。",
                null, null,
                _autoRefreshEnabled ? ToastWindow.ToastAccent.Primary : ToastWindow.ToastAccent.Warning,
                AppIcon.Info);
        };

        _grid.Parent = this;
        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;
        // Time column must fit "yyyy-MM-dd HH:mm:ss" at 150% DPI.
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "记录时间", FillWeight = 210 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "level", HeaderText = "级别 / 结果", FillWeight = 120 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "source", HeaderText = "来源 / 操作", FillWeight = 150 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "message", HeaderText = "日志与详细说明", FillWeight = 620 });

        _grid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
            {
                e.Value = string.Empty;
                return;
            }

            var row = _rows[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => row.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                1 => row.Level,
                2 => row.Source,
                3 => row.Message,
                _ => string.Empty,
            };
        };

        _grid.CellFormatting += OnCellFormatting;
        _grid.CellPainting += OnLevelCellPainting;
        _grid.EmptyIcon = AppIcon.Doc;
        _grid.EmptyTitle = "暂无日志";
        _grid.EmptySubtitle = "索引启动、检索异常、删除到回收站等操作都会在这里留下记录。";

        _gridCard = new CardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(1),
            BackColor = _shell.Theme.Surface,
        };
        _gridCard.Controls.Add(_grid);

        _gridHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 10, 16, 10),
            BackColor = _shell.Theme.Background,
        };
        _gridHost.Controls.Add(_gridCard);

        // Collapsed by default; the 214px bottom host leaves the rest to the grid.
        _txHost.Dock = DockStyle.Bottom;
        _txHost.Height = 214;
        _txHost.Padding = new Padding(16, 0, 16, 10);
        _txHost.BackColor = _shell.Theme.Background;
        _txHost.Visible = false;

        _txCard = new CardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(1),
            BackColor = _shell.Theme.Surface,
        };

        _txBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 40,
            AutoSize = false,
            WrapContents = false,
            Padding = new Padding(10, 6, 6, 2),
            BackColor = _shell.Theme.Surface,
        };

        _txTitle = new Label
        {
            Text = "操作事务 · 最近 24 小时（可撤销删除/移动）",
            AutoSize = true,
            Font = _shell.Theme.FontCaption,
            ForeColor = _shell.Theme.TextSecondary,
            BackColor = _shell.Theme.Surface,
            Margin = new Padding(4, 8, 16, 4),
            UseMnemonic = false,
        };
        _txBar.Controls.Add(_txTitle);

        void AddTxButton(FluentButton button, string text, Action click)
        {
            button.Text = text;
            button.Parent = _txBar;
            button.Height = 28;
            button.Margin = new Padding(0, 4, 8, 2);
            button.Tone = FluentButton.ButtonTone.Neutral;
            button.Click += (_, _) => click();
            _txBar.Controls.Add(button);
        }

        AddTxButton(_txRefresh, "刷新", RefreshTransactions);
        AddTxButton(_txManifest, "查看删除清单", OpenSelectedManifest);
        AddTxButton(_txUndo, "撤销所选", UndoSelectedTransaction);
        _txUndo.Tone = FluentButton.ButtonTone.Danger;
        _txUndo.Enabled = false;
        _txManifest.Enabled = false;

        _txGrid.Parent = _txCard;
        _txGrid.Dock = DockStyle.Fill;
        _txGrid.VirtualMode = true;
        _txGrid.AllowUserToAddRows = false;
        _txGrid.AllowUserToDeleteRows = false;
        _txGrid.ReadOnly = true;
        _txGrid.RowHeadersVisible = false;
        _txGrid.MultiSelect = false;
        _txGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _txGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "time", HeaderText = "时间", FillWeight = 150 });
        _txGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "kind", HeaderText = "类型", FillWeight = 80 });
        _txGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "state", HeaderText = "状态", FillWeight = 150 });
        _txGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "count", HeaderText = "项数", FillWeight = 70 });
        _txGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "id", HeaderText = "事务 ID", FillWeight = 300 });
        _txGrid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _transactions.Count)
            {
                e.Value = string.Empty;
                return;
            }

            var tx = _transactions[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => tx.LocalTime.ToString("MM-dd HH:mm:ss"),
                1 => tx.KindLabel,
                2 => tx.StateLabel,
                3 => tx.Items.Count.ToString("N0"),
                4 => tx.Id,
                _ => string.Empty,
            };
        };
        _txGrid.SelectionChanged += (_, _) =>
        {
            var tx = SelectedTransaction();
            _txUndo.Enabled = tx is not null;
            _txManifest.Enabled = tx?.ManifestPath is not null && File.Exists(tx.ManifestPath);
        };

        _txCard.Controls.Add(_txGrid);
        _txCard.Controls.Add(_txBar);
        _txHost.Controls.Add(_txCard);

        Controls.Add(_gridHost);
        Controls.Add(_txHost);
        Controls.Add(_topBar);
        Controls.Add(_header);
        NightPageCards.Install(this,_header,_topBar).Body(_gridHost).Body(_txHost);
        ResumeLayout(false);
    }

    private void OnCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count) return;
        if (_grid.Columns[e.ColumnIndex].Name == "level")
        {
            var row = _rows[e.RowIndex];
            var theme = _shell.Theme;
            if (row.Level is "ERROR" or "CRASH" or "FATAL" or "失败" or "部分失败")
            {
                e.CellStyle!.ForeColor = theme.Danger;
                e.CellStyle.Font = theme.FontBodyMedium;
            }
            else if (row.Level is "WARN" or "警告")
            {
                e.CellStyle!.ForeColor = theme.Warning;
                e.CellStyle.Font = theme.FontBodyMedium;
            }
            else if (row.Level is "成功" or "OK")
            {
                e.CellStyle!.ForeColor = theme.Success;
                e.CellStyle.Font = theme.FontBodyMedium;
            }
            else
            {
                e.CellStyle!.ForeColor = theme.TextSecondary;
            }
        }
    }

    /// <summary>Parsing ~2000 lines costs 80-150 ms, so it runs on the thread pool; only the newest generation is applied.</summary>
    public void RefreshNow()
    {
        if (!Visible)
        {
            return;
        }

        int generation = ++_refreshGeneration;
        int filter = _filter.SelectedIndex;

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var rows = BuildRows(filter);

            void Apply()
            {
                if (generation != _refreshGeneration || IsDisposed)
                {
                    return;
                }

                _rows.Clear();
                _rows.AddRange(rows);
                Ui.SetRowCount(_grid, _rows.Count);
                _grid.Invalidate();
            }

            if (IsDisposed)
            {
                return;
            }

            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(Apply);
                }
                else
                {
                    Apply();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    private int _refreshGeneration;

    /// <summary>Pure computation; safe to call off the UI thread.</summary>
    private List<LogRow> BuildRows(int filter)
    {
        var rows = new List<LogRow>(512);
        if (filter != 2)
        {
            foreach (var line in Infra.Log.Current.Memory)
            {
                var row = Parse(line);
                if (row is null) continue;
                if (filter == 1 && row.Level is not ("ERROR" or "WARN" or "CRASH" or "FATAL"))
                {
                    continue;
                }
                rows.Add(row);
            }

            return rows;
        }

        foreach (var entry in _shell.Service.Operations.Entries.OrderByDescending(e => e.Time).Take(500))
        {
            rows.Add(new LogRow
            {
                Time = entry.Time,
                Level = entry.Result,
                Source = entry.Operation,
                Message = entry.Path + " " + entry.Detail,
            });
        }

        return rows;
    }

    private static LogRow? Parse(string line)
    {
        if (line.Length < 24) return null;
        if (!DateTime.TryParse(line.AsSpan(0, 19), out var stamp)) return null;

        int levelStart = line.IndexOf('[', 19);
        int levelEnd = line.IndexOf(']', levelStart < 0 ? 19 : levelStart);
        string level = levelStart >= 0 && levelEnd > levelStart
            ? line.Substring(levelStart + 1, levelEnd - levelStart - 1)
            : "INFO";
        string rest = levelEnd + 1 < line.Length ? line.Substring(levelEnd + 1).Trim() : string.Empty;

        return new LogRow { Time = stamp, Level = level, Source = string.Empty, Message = rest };
    }

    private void OnLevelCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.ColumnIndex < 0 ||
            e.ColumnIndex >= _grid.Columns.Count || _grid.Columns[e.ColumnIndex].Name != "level")
        {
            return;
        }

        var theme = _shell.Theme;
        var g = e.Graphics!;
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        e.PaintBackground(e.CellBounds, selected);

        var row = _rows[e.RowIndex];
        (Color back, Color fore) = row.Level switch
        {
            "ERROR" or "CRASH" or "FATAL" or "失败" or "部分失败" => (theme.DangerSubtle, theme.Danger),
            "WARN" or "警告" => (theme.WarningSubtle, theme.Warning),
            "成功" or "OK" => (theme.SuccessSubtle, theme.Success),
            _ => (theme.SurfaceHover, theme.TextSecondary),
        };

        int width = Math.Max(46, Ui.MeasureWidth(row.Level, theme.FontCaption) + 20);
        var pill = new Rectangle(e.CellBounds.X + 12, e.CellBounds.Y + (e.CellBounds.Height - 20) / 2,
            Math.Min(width, Math.Max(20, e.CellBounds.Width - 24)), 20);
        using (var brush = new SolidBrush(back))
        {
            Theme.FillRoundedRectangle(g, brush, pill, 10);
        }

        using (var pen = new Pen(Theme.Alpha(fore, 110), 1f))
        {
            Theme.DrawRoundedRectangle(g, pen, pill, 10);
        }

        TextRenderer.DrawText(g, row.Level, theme.FontCaption, pill, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        e.Handled = true;
    }


    private void ToggleTransactions()
    {
        _transactionsVisible = !_transactionsVisible;
        _txHost.Visible = _transactionsVisible;
        _txToggle.Toggled = _transactionsVisible;
        _txToggle.Text = _transactionsVisible ? "收起操作事务" : "操作事务";
        _txToggle.Invalidate();
        if (_transactionsVisible)
        {
            RefreshTransactions();
        }
    }

    private void RefreshTransactions()
    {
        try
        {
            _transactions = DiskAtlas.Core.Insights.OperationTransactionStore.ListRecent(TimeSpan.FromHours(24));
        }
        catch (Exception ex)
        {
            _transactions = new List<DiskAtlas.Core.Insights.OperationTransaction>();
            _shell.ShowToast("读取操作事务失败", ex.Message, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
        }

        Ui.SetRowCount(_txGrid, _transactions.Count);
        _txGrid.Invalidate();
        var tx = SelectedTransaction();
        _txUndo.Enabled = tx is not null;
        _txManifest.Enabled = tx?.ManifestPath is not null && File.Exists(tx.ManifestPath);
    }

    private DiskAtlas.Core.Insights.OperationTransaction? SelectedTransaction()
    {
        if (_txGrid.SelectedRows.Count == 0)
        {
            return null;
        }

        int index = _txGrid.SelectedRows[0].Index;
        return index >= 0 && index < _transactions.Count ? _transactions[index] : null;
    }

    private void OpenSelectedManifest()
    {
        var tx = SelectedTransaction();
        if (tx?.ManifestPath is null || !File.Exists(tx.ManifestPath))
        {
            return;
        }

        var result = FileOps.Open(tx.ManifestPath);
        if (!result.Success)
        {
            _shell.ShowToast("无法打开删除清单", result.Message.Length > 0 ? result.Message : tx.ManifestPath,
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Warning);
        }
    }

    private void UndoSelectedTransaction()
    {
        var tx = SelectedTransaction();
        if (tx is null)
        {
            return;
        }

        if (Ui.Confirm(FindForm(), "撤销这次操作",
                $"事务：{tx.Id}\n类型：{tx.KindLabel} · 状态：{tx.StateLabel}\n项数：{tx.Items.Count:N0}\n\n" +
                "撤销会尽量把项目恢复到操作前的位置（删除从回收站还原，移动移回原目录）。\n是否继续？")
            != DialogResult.Yes)
        {
            return;
        }

        bool cancelled;
        string? error;
        var undo = TaskProgressDialog.Run(_shell, FindForm(), "撤销操作",
            $"正在撤销事务 {tx.Id}（{tx.Items.Count:N0} 项）…",
            (progress, ct) => DiskAtlas.Core.Insights.OperationTransactionStore.Undo(tx.Id, progress, ct),
            out cancelled,
            out error);

        if (error is not null)
        {
            Ui.ShowError(FindForm(), "撤销失败：" + error);
            return;
        }

        if (undo is null)
        {
            _shell.ShowToast(cancelled ? "撤销已取消" : "撤销未完成",
                cancelled ? "已完成撤销的项目会保留。" : "没有拿到撤销结果。",
                null, null, ToastWindow.ToastAccent.Warning, AppIcon.Info);
            RefreshTransactions();
            return;
        }

        var lines = new List<string>
        {
            "事务：" + tx.Id,
            "恢复：" + undo.Restored.ToString("N0") + " 项",
            "失败：" + undo.Failed.Count.ToString("N0") + " 项",
            "跳过：" + undo.Skipped.ToString("N0") + " 项",
            string.Empty,
            "说明：" + undo.Message,
        };

        if (undo.Failed.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("失败明细：");
            foreach (var (path, reason) in undo.Failed)
            {
                lines.Add("  · " + path + "  —  " + reason);
            }
        }

        _shell.ShowToast(undo.Failed.Count > 0 ? "撤销部分完成" : "撤销完成",
            undo.Message, null, null,
            undo.Failed.Count > 0 ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
            undo.Failed.Count > 0 ? AppIcon.Warning : AppIcon.Check);

        using var report = new InsightReportForm(_shell, "撤销结果",
            $"恢复 {undo.Restored:N0} 项 · 失败 {undo.Failed.Count:N0} 项 · 跳过 {undo.Skipped:N0} 项", lines);
        report.ShowDialog(FindForm());
        RefreshTransactions();
    }

    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        BackColor = theme.Background;
        _header.FitToTheme();
        _topBar.BackColor = theme.Background;
        _topBar.Invalidate();

        _filter.BackColor = theme.Surface;
        _filter.ForeColor = theme.TextPrimary;

        _open.BackColor = theme.Surface;
        _open.ForeColor = theme.TextPrimary;

        _clear.BackColor = theme.Surface;
        _clear.ForeColor = theme.TextPrimary;

        _restore.BackColor = theme.Surface;
        _restore.ForeColor = theme.TextPrimary;
        _autoRefresh.BackColor = theme.Surface;
        _autoRefresh.ForeColor = theme.TextPrimary;
        _txToggle.BackColor = theme.Surface;
        _txToggle.ForeColor = theme.TextPrimary;
        _txRefresh.BackColor = theme.Surface;
        _txRefresh.ForeColor = theme.TextPrimary;
        _txUndo.BackColor = theme.Surface;
        _txUndo.ForeColor = theme.TextPrimary;
        _txManifest.BackColor = theme.Surface;
        _txManifest.ForeColor = theme.TextPrimary;
        _txHost.BackColor = theme.Background;
        _gridHost.BackColor = theme.Background;
        _gridCard.BackColor = theme.Surface;
        _txCard.BackColor = theme.Surface;
        _txBar.BackColor = theme.Surface;
        _txTitle.BackColor = theme.Surface;
        _txTitle.ForeColor = theme.TextSecondary;
        _txTitle.Font = theme.FontCaption;
        Ui.StyleGrid(_grid, theme);
        Ui.StyleGrid(_txGrid, theme);
        _grid.Invalidate();
        _txGrid.Invalidate();
        NightPageCards.RefreshOn(this);
    }
}
