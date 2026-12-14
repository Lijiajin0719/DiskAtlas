using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

internal sealed partial class SearchBenchDialog
{
    private enum Mode { Folders, Queries, Basket }

    private readonly SearchBenchSnapshot? _snapshot;
    private SearchBenchSnapshot? _baseline;
    private readonly List<string> _basket;
    private readonly IReadOnlyList<string> _selectedPaths;
    private readonly Label _rightTitle = Line("结果对照");
    private readonly Label _status = Line("");
    private readonly Label _leftName = Line("A");
    private readonly Label _rightName = Line("B");
    private readonly Label _metadata = Line("");
    private readonly ThemedTextBox _a = Field("DeskFolderA", "文件夹 A", "基准文件夹，如备份目录");
    private readonly ThemedTextBox _b = Field("DeskFolderB", "文件夹 B", "对比文件夹，如当前目录");
    private readonly Label _saved = Line(""), _now = Line("");
    private readonly BufferedGrid _grid = new()
    {
        Name = "DeskResults", AccessibleName = "对照结果和路径", VirtualMode = true, CompactEmpty = true,
        ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable
    };
    private FluentButton _compare = null!, _browseA = null!, _browseB = null!, _pin = null!, _clear = null!;
    private FluentButton _copyA = null!, _copyB = null!, _collect = null!, _fromMain = null!;
    private FluentButton[] _modes = [], _filters = [];
    private CancellationTokenSource? _scan;
    private FolderComparisonResult? _result;
    private IReadOnlyList<FolderComparisonRow> _rows = [], _view = [];
    private Mode _mode;

    private bool _binding;

    private void BuildComparison()
    {
        _desk.Controls.Add(_rightTitle);
        _modes =
        [
            ActionButton("DeskFolders", "文件夹", () => SelectMode(Mode.Folders)),
            ActionButton("DeskQueries", "查询结果", () => SelectMode(Mode.Queries)),
            ActionButton("DeskBasket", "收集篮", () => SelectMode(Mode.Basket))
        ];
        _desk.Controls.AddRange(_modes);
        _browseA = ActionButton("DeskBrowseA", "浏览", () => Browse(_a, "A"));
        _browseB = ActionButton("DeskBrowseB", "浏览", () => Browse(_b, "B"));
        _browseA.AccessibleName = "浏览文件夹 A";
        _browseB.AccessibleName = "浏览文件夹 B";
        _a.TextChanged += (_, _) => PathChanged();
        _b.TextChanged += (_, _) => PathChanged();
        _compare = ActionButton("DeskCompare", "开始对照", CompareFolders, true);
        _footer.Controls.Add(_compare);
        _pin = ActionButton("DeskPin", "将 B 设为 A", () =>
        {
            _baseline = _snapshot;
            PinCurrent = true;
            ClearBaseline = false;
            SelectMode(Mode.Queries);
        });
        _clear = ActionButton("DeskClear", "清空 A", () =>
        {
            _baseline = null;
            ClearBaseline = true;
            PinCurrent = false;
            SelectMode(Mode.Queries);
        });
        _fromMain = ActionButton("DeskFromMain", "收集主窗口选中项", () => Collect(_selectedPaths));
        _desk.Controls.AddRange([_leftName, _a, _browseA, _saved, _pin, _rightName, _b, _browseB, _now, _clear, _fromMain]);

        _filters = Enumerable.Range(0, 5).Select(index =>
        {
            var button = ActionButton("DeskFilter" + index, "", () => ShowFilter(index));
            button.ContentPadding = 8;
            button.CommandRole = NightCommandRole.Filter;
            return button;
        }).ToArray();
        _desk.Controls.AddRange(_filters);
        Ui.StyleGrid(_grid, Theme.Current);
        _grid.Columns.Add("status", "状态");
        _grid.Columns.Add("path", "相对路径");
        _grid.Columns.Add("sizeA", "A 大小");
        _grid.Columns.Add("sizeB", "B 大小");
        _grid.CellValueNeeded += CellValue;
        _grid.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex != 0 || e.RowIndex < 0 || e.RowIndex >= _view.Count || e.CellStyle == null) return;
            var t = Theme.Current;
            e.CellStyle.ForeColor = _view[e.RowIndex].Kind switch
            {
                FolderDifference.OnlyA => t.TextSecondary,
                FolderDifference.OnlyB => t.Primary,
                FolderDifference.Changed => t.Warning,
                _ => t.TextPrimary
            };
        };
        _grid.CurrentCellChanged += (_, _) => { if (!_binding) SelectRow(); };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete && _mode == Mode.Basket) RemoveItem();
            else if (e.Control && e.KeyCode == Keys.C)
            {
                if (_mode == Mode.Basket) CopyRows(_basket);
                else if (Current is { } row) CopyRows([row.PathA, row.PathB]);
            }
            else return;
            e.SuppressKeyPress = true;
        };
        _status.Name = "DeskCoverage";
        _status.AccessibleRole = AccessibleRole.StatusBar;
        _metadata.Name = "DeskMetadata";
        _copyA = ActionButton("DeskCopyA", "复制 A 路径", () => CopyRows([Current?.PathA]));
        _copyB = ActionButton("DeskCopyB", "复制 B 路径", () =>
            { if (_mode == Mode.Basket) CopyRows(_basket); else CopyRows([Current?.PathB]); });
        _collect = ActionButton("DeskCollect", "收藏此行", () =>
        {
            if (_mode == Mode.Basket) RemoveItem();
            else if (Current is { } row) Collect([row.PathA,row.PathB]);
        });
        _desk.Controls.AddRange([_grid, _metadata, _status, _copyA, _copyB, _collect]);
    }

    private void StyleResults()
    {
        _binding = true;
        try
        {
            int row = _grid.CurrentCellAddress.Y;
            int first = _grid.FirstDisplayedScrollingRowIndex;
            Ui.SetRowCount(_grid, 0);
            var t = Theme.Current;
            Ui.StyleGrid(_grid, t);
            _grid.MultiSelect = false;
            _grid.AllowUserToResizeColumns = false;
            var pad = new Padding(D(8), 0, D(8), 0);
            _grid.DefaultCellStyle.Padding = _grid.AlternatingRowsDefaultCellStyle.Padding = pad;
            foreach (DataGridViewColumn col in _grid.Columns)
            {
                col.SortMode = DataGridViewColumnSortMode.NotSortable;
                col.DefaultCellStyle.Padding = pad;
                col.MinimumWidth = D(col.Index switch { 0 => 70, 1 => 102, _ => 87 });
                col.FillWeight = col.Index switch { 0 => 15, 1 => 47, _ => 19 };
            }
            Ui.SetRowCount(_grid, _view.Count);
            if (row >= 0 && row < _view.Count) _grid.CurrentCell = _grid[1,row];
            if (first >= 0 && first < _view.Count) _grid.FirstDisplayedScrollingRowIndex = first;
        }
        finally { _binding = false; }
        if (_mode == Mode.Folders && _result is { Complete: false }) _status.ForeColor = Theme.Current.Warning;
    }

    private void Browse(ThemedTextBox target, string side)
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "选择文件夹 " + side, UseDescriptionForTitle = true, ShowNewFolderButton = false
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        target.Text = picker.SelectedPath;
        RevealFolderName(target);
    }

    private static void RevealFolderName(ThemedTextBox target)
    {
        if (target.Controls.OfType<TextBox>().FirstOrDefault() is not { IsHandleCreated: true } editor) return;
        editor.Select(editor.TextLength, 0);
        editor.ScrollToCaret();
    }

    private void PathChanged()
    {
        _result = null;
        if (_mode == Mode.Folders) SelectMode(Mode.Folders);
    }

    private async void CompareFolders()
    {
        if (_scan != null)
        {
            _scan.Cancel();
            _compare.Enabled = false;
            SetStatus("正在取消对照…");
            return;
        }
        if (_mode != Mode.Folders) return;
        RevealFolderName(_a);
        RevealFolderName(_b);
        using var pending = new CancellationTokenSource();
        _scan = pending;
        _result = null;
        SelectMode(Mode.Folders);
        try
        {
            var result = await FolderComparison.CompareAsync(_a.Text, _b.Text, pending.Token);
            pending.Token.ThrowIfCancellationRequested();
            _result = result;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            if (!IsDisposed && !Disposing)
            {
                _scan = null;
                SelectMode(Mode.Folders);
                SetStatus(ex.Message, true);
                _grid.EmptyTitle = "未能完成对照";
                _grid.EmptySubtitle = "检查两个目录后再试。";
                _grid.Invalidate();
            }
            return;
        }
        finally
        {
            if (_scan == pending)
            {
                _scan = null;
                if (!IsDisposed && !Disposing)
                {
                    SelectMode(Mode.Folders);
                    if (pending.IsCancellationRequested) SetStatus("已取消对照，未改动文件。");
                }
            }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _scan?.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _scan?.Cancel();
        base.Dispose(disposing);
    }

    private void SetStatus(string message, bool warning = false)
    {
        _status.Text = _status.AccessibleName = message;
        _status.ForeColor = warning ? Theme.Current.Warning : Theme.Current.TextSecondary;
    }

    private static void Caption(FluentButton button, string text)
    {
        button.Text = button.AccessibleName = text;
    }

    private void SelectMode(Mode mode)
    {
        _mode = mode;
        bool folders = mode == Mode.Folders, queries = mode == Mode.Queries, basket = mode == Mode.Basket;
        bool busy = _scan != null;
        for (int i = 0; i < _modes.Length; i++)
        {
            _modes[i].Toggled = (int)mode == i;
            _modes[i].Enabled = !busy;
        }
        Caption(_modes[2], $"收集篮 {_basket.Count}");
        _leftName.Visible = _rightName.Visible = !basket;
        _a.Visible = _b.Visible = _browseA.Visible = _browseB.Visible = _compare.Visible = folders;
        _a.Enabled = _b.Enabled = _browseA.Enabled = _browseB.Enabled = !busy;
        Caption(_compare, busy ? "取消对照" : _result == null ? "开始对照" : "重新对照");
        _compare.Enabled = busy || (!string.IsNullOrWhiteSpace(_a.Text) && !string.IsNullOrWhiteSpace(_b.Text));
        _saved.Visible = _now.Visible = _pin.Visible = _clear.Visible = queries;
        _pin.Enabled = _snapshot != null;
        _clear.Enabled = _baseline != null;
        _fromMain.Visible = basket;
        _fromMain.Enabled = _selectedPaths.Count > 0;
        _copyA.Visible = !basket;
        Caption(_copyB, basket ? "复制全部" : "复制 B 路径");
        Caption(_collect, basket ? "移除所选" : "收藏此行");
        _grid.Columns[1].HeaderText = folders ? "相对路径" : "完整路径";
        _grid.Columns[0].Visible = !basket;
        _grid.Columns[2].Visible = _grid.Columns[3].Visible = folders;
        _grid.AccessibleName = basket ? "收藏的路径" : "结果对照";
        _grid.EmptyTitle = "没有符合条件的路径";
        _grid.EmptySubtitle = "可以切换上方的筛选条件。";
        _grid.EmptyIcon = basket ? AppIcon.Star : AppIcon.Folder;
        _rows = [];

        if (folders)
        {
            if (_result is { } result)
            {
                _rows = result.Rows;
                SetStatus(result.Coverage, !result.Complete);
                if (!result.Complete)
                {
                    _grid.EmptyTitle = "只完成了部分对照";
                    _grid.EmptySubtitle = "无法确认未扫描范围内是否有差异。";
                }
                else if (_rows.Count == 0)
                {
                    _grid.EmptyTitle = "两个目录中均未找到文件";
                    _grid.EmptySubtitle = "空文件夹不单独列出。";
                }
            }
            else
            {
                _grid.EmptyTitle = busy ? "正在读取文件信息…" : "对照备份与当前目录";
                _grid.EmptySubtitle = busy ? "正在递归检查两个文件夹。" : "选择 A 和 B，点击「开始对照」。";
                SetStatus($"按相对路径对照本机文件；只读类型、大小和修改时间，不读正文。每侧最多 {FolderComparison.MaxFiles:N0} 个文件。");
            }
        }
        else if (queries)
        {
            static string Describe(SearchBenchSnapshot? data) => data == null ? "未设置" :
                $"{data.Paths.Length:N0} 条路径 · {(data.Query.Length == 0 ? "全部索引" : data.Query)}";
            _saved.Text = Describe(_baseline);
            _now.Text = Describe(_snapshot);
            if (_baseline == null || _snapshot == null)
            {
                _grid.EmptyTitle = _snapshot == null ? "还没有本次查询结果" : "保存当前结果作为基准";
                _grid.EmptySubtitle = "B 是主窗口已完成的查询结果。";
                SetStatus("把 B 设为 A 后，可直接应用左侧指令发起新查询。");
            }
            else
            {
                var a = new HashSet<string>(_baseline.Paths, StringComparer.Ordinal);
                var b = new HashSet<string>(_snapshot.Paths, StringComparer.Ordinal);
                _rows = _snapshot.Paths.Select(p => a.Contains(p)
                    ? PathRow(p, FolderDifference.Both) : PathRow(p, FolderDifference.OnlyB))
                    .Concat(_baseline.Paths.Where(p => !b.Contains(p)).Select(p => PathRow(p, FolderDifference.OnlyA))).ToArray();
                string coverage = string.Join("；", new[] { _baseline.Coverage, _snapshot.Coverage }.Where(x => x.Length > 0));
                SetStatus(coverage.Length == 0 ? "仅比较两次查询返回的完整路径，不代表文件被新增或删除。" : coverage,
                    coverage.Length > 0);
            }
        }
        else
        {
            _rows = _basket.Select(p => PathRow(p, FolderDifference.OnlyA)).ToArray();
            _grid.EmptyTitle = "收集待核对的路径";
            _grid.EmptySubtitle = "选择结果行，点击「收藏此行」。";
            SetStatus($"已收藏 {_basket.Count}/512。Ctrl+C 复制全部；Delete 只移除收集项。退出程序后清空。");
        }

        _filters[4].Visible = folders;
        for (int i = 0; i < 4; i++) _filters[i].Visible = !basket;
        int onlyB = _rows.Count(x => x.Kind == FolderDifference.OnlyB);
        int onlyA = _rows.Count(x => x.Kind == FolderDifference.OnlyA);
        int common = _rows.Count - onlyA - onlyB;
        bool partial = folders && _result is { Complete: false };
        string Number(int n) => folders && _result == null ? "—" : n.ToString("N0");
        Caption(_filters[0], "全部 " + Number(_rows.Count));
        Caption(_filters[1], "仅 B " + (partial ? "—" : Number(onlyB)));
        Caption(_filters[2], "仅 A " + (partial ? "—" : Number(onlyA)));
        Caption(_filters[3], "共同 " + Number(common));
        Caption(_filters[4], "变化 " + Number(_result?.Changed ?? 0));
        _filters[1].Enabled = _filters[2].Enabled = !partial;
        ShowFilter(0);
        Arrange();
    }

    private static FolderComparisonRow PathRow(string path, FolderDifference kind) => new(path, kind,
        kind == FolderDifference.OnlyB ? null : path, kind == FolderDifference.OnlyA ? null : path,
        null, null, null, null);

    private void ShowFilter(int index)
    {

        for (int i = 0; i < _filters.Length; i++) _filters[i].Toggled = i == index;
        _binding = true;
        try
        {
            _view = index == 0 ? _rows : _rows.Where(r => index switch
            {
                1 => r.Kind == FolderDifference.OnlyB,
                2 => r.Kind == FolderDifference.OnlyA,
                3 => r.Kind is FolderDifference.Both or FolderDifference.Changed,
                _ => r.Kind == FolderDifference.Changed
            }).ToArray();
            Ui.SetRowCount(_grid, _view.Count);
            if (_view.Count != 0) _grid.CurrentCell = _grid[1,0];
            _grid.Invalidate();
        }
        finally { _binding = false; }
        SelectRow();
    }

    private void CellValue(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _view.Count) return;
        var row = _view[e.RowIndex];
        static string SizeOf(long? size, bool folder) => size.HasValue ? Ui.FormatSize(size.Value) : folder ? "文件夹" : "—";
        e.Value = e.ColumnIndex switch
        {
            0 => row.Kind switch
            {
                FolderDifference.OnlyB => "仅 B",
                FolderDifference.OnlyA => "仅 A",
                FolderDifference.Changed => row.IsDirectoryA || row.IsDirectoryB ? "类型不同" : "有变化",
                _ => "共同"
            },
            1 => row.RelativePath,
            2 => SizeOf(row.SizeA, row.IsDirectoryA),
            3 => SizeOf(row.SizeB, row.IsDirectoryB),
            _ => ""
        };
    }

    private FolderComparisonRow? Current => _grid.CurrentCellAddress.Y is var y && y >= 0 && y < _view.Count ? _view[y] : null;

    private void SelectRow()
    {
        var item = Current;
        _copyA.Enabled = item?.PathA != null;
        _copyB.Enabled = _mode == Mode.Basket ? _basket.Count > 0 : item?.PathB != null;
        _collect.Enabled = item != null;
        string Time(DateTime? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
        _metadata.Text = item == null ? "" : _mode == Mode.Folders
            ? $"修改时间　A  {Time(item.ModifiedA)}　 B  {Time(item.ModifiedB)}" : item.RelativePath;
        _metadata.AccessibleName = _metadata.Text;
    }

    private void CopyRows(IEnumerable<string?> values)
    {
        var paths = values.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) return;
        _metadata.Text = TryCopy(string.Join(Environment.NewLine, paths))
            ? $"已复制 {paths.Length:N0} 条路径。" : "剪贴板正忙，请稍后再试。";
    }

    private void Collect(IEnumerable<string?> paths)
    {
        int before = _basket.Count;
        var known = new HashSet<string>(_basket, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (_basket.Count == 512) break;
            if (!string.IsNullOrWhiteSpace(path) && known.Add(path)) _basket.Add(path);
        }
        Caption(_modes[2], $"收集篮 {_basket.Count}");
        if (_mode == Mode.Basket) SelectMode(Mode.Basket);
        int added = _basket.Count - before;
        _metadata.Text = _basket.Count == 512 ? "收集篮已满（512 条）。" :
            added == 0 ? "路径已在收集篮中。" : $"新增 {added} 条路径，已保存在本次会话。";
    }

    private void RemoveItem()
    {
        if (Current is not { } row) return;
        _basket.Remove(row.RelativePath);
        SelectMode(Mode.Basket);
    }

    private void ArrangeResults(int h)
    {
        int pad = D(16), w = _desk.Width - 2*pad, gap = D(8);
        bool compact = _desk.Height < D(490);
        int top = compact ? D(10) : pad;
        _rightTitle.SetBounds(pad, top, w-D(280), h);
        int x = _desk.Width-pad;
        for (int i = _modes.Length-1; i >= 0; i--)
        {
            int width = D(i == 2 ? 102 : 80);
            x -= width;
            _modes[i].SetBounds(x, top, width, h);
            x -= D(6);
        }
        int y = top + h + gap;
        int fieldX = pad + D(24);
        int buttonX = _desk.Width-pad-D(76);
        _leftName.SetBounds(pad, y, D(20), h);
        _a.SetBounds(fieldX, y, buttonX-fieldX-gap, h);
        _browseA.SetBounds(buttonX, y, D(76), h);
        _fromMain.SetBounds(pad, y, D(160), h);
        _saved.SetBounds(fieldX, y, w-D(144), h);
        _pin.SetBounds(_desk.Width-pad-D(112), y, D(112), h);
        y += h+gap;
        _rightName.SetBounds(pad, y, D(20), h);
        _b.SetBounds(fieldX, y, buttonX-fieldX-gap, h);
        _browseB.SetBounds(buttonX, y, D(76), h);
        _now.SetBounds(fieldX, y, w-D(144), h);
        _clear.SetBounds(_pin.Left, y, _pin.Width, h);
        if (_mode != Mode.Basket)
        {
            y += h+gap;
            int count = _mode == Mode.Folders ? 5 : 4;
            int slot = w + D(4);
            for (int i = 0; i < count; i++)
            {
                int offset = slot*i/count;
                _filters[i].SetBounds(pad+offset, y, slot*(i+1)/count-D(4)-offset, h);
            }
            y += h+gap;
        }

        int bottom = _desk.Height - top - h;
        _collect.SetBounds(_desk.Width-pad-D(104), bottom, D(104), h);
        _copyB.SetBounds(_collect.Left-gap-D(108), bottom, D(108), h);
        _copyA.SetBounds(_copyB.Left-gap-D(108), bottom, D(108), h);
        int messageH = D(compact ? 36 : 42);
        _status.SetBounds(pad, bottom-gap-messageH, w, messageH);
        _metadata.SetBounds(pad, _status.Top-D(23), w, D(23));
        _grid.SetBounds(pad, y, w, Math.Max(h, _metadata.Top-y-D(3)));
    }
}
