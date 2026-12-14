using DiskAtlas.Core;
using DiskAtlas.Core.AgentStorage;

namespace DiskAtlas.UI;

public sealed partial class AgentStoragePage : UserControl
{
    internal static Func<CancellationToken, IReadOnlyList<AgentProfile>>? TestSource { get; set; }

    private readonly AppShell _shell;
    private readonly ProgramIconCache _icons = new();
    private readonly bool _isolated;
    private readonly string? _vault = AgentFileAccess.DefaultVault();
    private readonly AgentFileAccess _access;
    private readonly Func<CancellationToken, IReadOnlyList<AgentProfile>> _discover;
    private readonly PageHeader _header = new()
    {
        Title = L10n.T("AI 空间", "AI Space"),
        Subtitle = L10n.T("切换应用不重复扫描。对话正文仅在预览或核对暂存时读取。",
            "No rescans on switch. Chats are read only for previews and hold checks.")
    };
    private readonly CardPanel _headerCard = Card(), _sidebar = Card(), _profile = Card(), _detail = Card();
    private static CardPanel Card() => new() { SmoothCorners = true };
    private readonly AgentNavList _agents = new()
    {
        Name = "AgentList", AccessibleName = L10n.T("识别到的应用和数据", "Detected apps and data")
    };
    private readonly Label _apps = Caption(L10n.T("本机应用", "Local apps")), _name = Caption(), _folders = Caption(), _summary = Caption();
    private readonly Label _impact = Caption();
    private readonly DetailLine _path = new() { Name = "AgentPath", AccessibleName = L10n.T("完整路径", "Full path") };
    private readonly DetailLine _advice = new() { Name = "AgentAdvice", Badge = true };
    private readonly FluentButton _refresh = Command(L10n.T("重新扫描", "Rescan"), "AgentRefresh", FluentButton.ButtonTone.Primary);
    private readonly FluentButton _add = Command(L10n.T("指定目录", "Add folder"), "AgentAdd");
    private readonly FluentButton _locations = Command(L10n.T("查看目录", "View folders"), "AgentLocations");
    private readonly FluentButton _preview = Command(L10n.T("预览对话", "Preview chat"), "AgentPreview", FluentButton.ButtonTone.Primary);
    private readonly FluentButton _move = Command(L10n.T("移至暂存", "Put on hold"), "AgentMove");
    private readonly FluentButton _delete = Command(L10n.T("删除缓存", "Delete cache"), "AgentDelete", FluentButton.ButtonTone.Danger);
    private readonly FluentButton _reveal = Command(L10n.T("定位文件", "Show file"), "AgentReveal");
    private readonly ThemedComboBox _filter = new() { Name = "AgentFilter", AutoFit = false, AccessibleName = L10n.T("按类型筛选", "Filter by type") };
    private readonly ThemedTextBox _search = new() { Name = "AgentSearch", AccessibleName = L10n.T("筛选文件",
        "Filter files"), PlaceholderText = L10n.T("筛选文件名或路径",
        "Name or path") };
    private readonly BufferedGrid _files = new()
    {
        Name = "AgentFiles", AccessibleName = L10n.T("数据文件", "Data files"), VirtualMode = true,
        EmptyTitle = L10n.T("正在识别应用", "Finding apps"), EmptyIcon = AppIcon.Folder, CompactEmpty = true
    };
    private readonly System.Windows.Forms.Timer _typing = new() { Interval = 150 };
    private readonly List<AgentProfile> _custom = [];
    private AgentFile? _reviewed;
    private IReadOnlyList<AgentFile> _rows = [];
    private AgentFile[]? _ordered;
    private bool _working, _syncing, _ready, _loaded;
    private int _sort = 2;
    private int _badgeWidth;
    private bool _descending = true;
    private AgentProfile? Agent => _agents.SelectedItem as AgentProfile;
    private AgentFile? Selected => _files.CurrentCell is { RowIndex: var i } && (uint)i < (uint)_rows.Count ? _rows[i] : null;
    private int D(int n) => LogicalToDeviceUnits(n);

    public AgentStoragePage(AppShell shell) : this(shell, null) { }

    internal AgentStoragePage(AppShell shell, Func<CancellationToken, IReadOnlyList<AgentProfile>>? discover)
    {
        _shell = shell;
        bool isolated = Environment.GetEnvironmentVariable("QUICKFIND_UI_HEADLESS") == "1";
        _isolated = isolated || discover != null;
        _discover = discover ?? (isolated ? TestSource : null) ??
            (token => AgentCatalog.Discover(token, shell.Config.AiSearchOtherFixedDrives, shell.Service.Engine));
        if (discover != null || isolated)
        {
            _vault = null;
            _add.Enabled = false;
        }
        _access = new(_vault, AgentCatalog.MayBeRunning);
        DoubleBuffered = true;
        SuspendLayout();
        Controls.AddRange([_headerCard, _sidebar, _divider, _profile, _files, _detail]);
        WireDivider();
        _headerCard.Controls.AddRange([_header, _refresh, _add]);
        _sidebar.Controls.AddRange([_apps, _agents]);
        _profile.Controls.AddRange([_name, _folders, _locations, _filter, _search, _summary]);
        _detail.Controls.AddRange([_advice, _path, _impact, _reveal, _preview, _move, _delete]);
        _apps.Name = "AgentStatus";
        _summary.Name = "AgentSummary";
        _impact.Name = "AgentImpact";
        InstallMenus();
        _icons.Attach(this, () => _agents.Invalidate());
        _agents.DrawItem += PaintAgent;
        _agents.SelectedIndexChanged += (_, _) => { if (!_syncing) LoadAgent(); };
        _add.Click += (_, _) => AddFolder();
        _refresh.Click += (_, _) => RefreshNow();
        _locations.Click += (_, _) => Locations();
        _filter.Items.AddRange([
            L10n.T("全部文件", "All files"), L10n.T("会话", "Chats"), L10n.T("缓存", "Cache"),
            L10n.T("配置与凭据", "Settings"), L10n.T("数据库", "Database"), L10n.T("日志", "Logs"),
            L10n.T("其他", "Other"), L10n.T("已暂存", "Held files"), L10n.T("可清理缓存", "Cache to clear")
        ]);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => { if (!_syncing) ApplyFilter(); };
        _search.TextChanged += (_, _) => { if (!_syncing) { _typing.Stop(); _typing.Start(); } };
        _typing.Tick += (_, _) => { _typing.Stop(); ApplyFilter(); };
        _files.AllowUserToAddRows = false;
        foreach (var (key, title, width) in new[] { ("relative", L10n.T("文件名", "File name"), 340), ("category", L10n.T("类型", "Type"), 110),
            ("size", L10n.T("大小", "Size"), 108), ("modified", L10n.T("修改时间", "Modified"), 165), ("advice", L10n.T("清理建议", "Advice"), 126) })
            _files.Columns.Add(new DataGridViewTextBoxColumn { Name = key, HeaderText = title, Tag = width });
        _files.Columns[4].DisplayIndex = 2;
        _files.CellValueNeeded += CellValue;
        _files.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex is not (1 or 4) || (uint)e.RowIndex >= (uint)_rows.Count || e.CellStyle == null) return;
            var row = _rows[e.RowIndex];
            var theme = _shell.Theme;
            e.CellStyle.ForeColor = e.ColumnIndex == 4 ? AdviceColor(Recommend(row, Agent)) : row.Held ? theme.Warning : row.Kind switch
            {
                AgentKind.Chat => theme.Primary,
                AgentKind.Settings or AgentKind.Database => theme.Warning, _ => theme.TextSecondary
            };
        };
        _files.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.ColumnIndex < 0 || e.Button != MouseButtons.Left) return;
            _descending = _sort == e.ColumnIndex ? !_descending : e.ColumnIndex >= 2;
            _sort = e.ColumnIndex;
            _ordered = null;
            ApplyFilter();
        };
        _files.CurrentCellChanged += (_, _) => { if (!_syncing) Detail(); };
        _files.CellMouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && _preview.Enabled) Preview(); };
        _preview.Click += (_, _) => Preview();
        _move.Click += (_, _) => Transfer();
        _delete.Click += (_, _) => DeleteCache();
        _reveal.Click += (_, _) => { if (Selected is { } file) Locate(file.FullPath); };
        foreach (var label in new Control[] { _name, _folders, _summary, _path, _impact })
            Ui.UseFollowTip(label, () => label.Tag as string ?? label.Text);
        Ui.UseFollowTip(_advice, () => _impact.Tag as string);
        Ui.UseFollowTip(_agents, () =>
        {
            int index = _agents.IndexFromPoint(_agents.PointToClient(MousePosition));
            return index >= 0 && _agents.Items[index] is AgentProfile row ? row.Name : null;
        });
        _ready = true;
        ApplyTheme();
        ResumeLayout(true);
    }

    private static Label Caption(string text = "") => new()
    {
        Text = text, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft
    };

    private static FluentButton Command(string title, string name, FluentButton.ButtonTone tone = FluentButton.ButtonTone.Neutral)
        => new() { Text = title, Name = name, Tone = tone, Cursor = Cursors.Hand };

    public void ApplyTheme()
    {
        var t = _shell.Theme;
        BackColor = t.Background;
        _divider.ApplyTheme();
        _header.Padding = new Padding(D(4), D(10), D(8), D(10));
        _header.FitToTheme();
        _headerCard.BackColor = _header.BackColor = t.Surface;
        foreach (var card in new[] { _sidebar, _profile, _detail })
        {
            card.BackColor = t.Surface;
            foreach (Control child in card.Controls)
            {
                child.BackColor = t.Surface;
                child.ForeColor = t.TextSecondary;
                child.Font = t.FontBody;
            }
        }
        _apps.Font = _name.Font = t.FontSubtitle;
        _apps.ForeColor = _name.ForeColor = _path.ForeColor = t.TextPrimary;
        _summary.Font = _folders.Font = _impact.Font = _advice.Font = t.FontCaption;
        _agents.ItemHeight = Math.Max(D(55), t.FontBodyMedium.Height + t.FontCaption.Height + D(15));
        _search.Font = t.FontBody;
        _search.ApplyTheme();
        foreach (var b in new[] { _add, _refresh, _locations, _preview, _move, _reveal, _delete })
        {
            DialogStyle.Command(b);
            b.Height = DialogStyle.Height(this);
            b.FitToContent();
        }
        Ui.StyleGrid(_files, t);
        _files.MultiSelect = false;
        _files.Columns[0].MinimumWidth = D(126);
        int typeWidth = Ui.MeasureWidth(L10n.T("配置与凭据", "Settings"), t.FontBody);
        int adviceWidth = Ui.MeasureWidth(_files.Columns[4].HeaderText, t.FontBodyMedium);
        int badgeWidth = Ui.MeasureWidth(AdviceText(Advice.Protected), _advice.Font);
        if (L10n.IsEnglish)
        {
            int CellWidth(string text) => TextMetrics.Width(text, t.FontBody, noPadding: false);
            typeWidth = Math.Max(CellWidth("Database"), CellWidth("Held files"));
            foreach (var value in Enum.GetValues<Advice>())
            {
                string text = AdviceText(value);
                badgeWidth = Math.Max(badgeWidth, Ui.MeasureWidth(text, _advice.Font));
                adviceWidth = Math.Max(adviceWidth, CellWidth(text));
            }
        }
        _badgeWidth = badgeWidth + D(14);
        _files.Columns[1].MinimumWidth = typeWidth + D(36);
        _files.Columns[4].MinimumWidth = adviceWidth + D(36);
        _files.Columns[2].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        _files.AlternatingRowsDefaultCellStyle.Alignment = DataGridViewContentAlignment.NotSet;
        Detail();
        _agents.Invalidate();
        PerformLayout();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (_ready) ApplyTheme();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (!_ready) return;
        int gap = D(10), inset = D(14), w = ClientSize.Width, h = ClientSize.Height;
        int edge = D(w < D(580) ? 9 : 12), frame = Math.Max(1, w - 2 * edge);
        int command = _refresh.Height, line = Math.Max(D(22), _name.Font.Height + D(4));
        int head = Math.Max(_header.PreferredHeight + 2, command + 2 * gap);
        _headerCard.SetBounds(edge, edge, frame, head);
        _refresh.Location = new(Math.Max(inset, frame - inset - _refresh.Width), (head - command) / 2);
        _add.Location = new(Math.Max(inset, _refresh.Left - _add.Width - gap), _refresh.Top);
        _header.SetBounds(inset, 1, Math.Max(1, _add.Left - gap - inset), head - 2);
        int body = _headerCard.Bottom + gap;
        int sidebar = ListWidth(frame);
        _sidebar.SetBounds(edge, body, sidebar, Math.Max(1, h - edge - body));
        _apps.SetBounds(inset, gap, sidebar - 2 * inset, line);
        _agents.SetBounds(D(5), _apps.Bottom + D(6), sidebar - D(10), Math.Max(1, _sidebar.Height - _apps.Bottom - inset));
        _divider.SetBounds(_sidebar.Right, body, gap, _sidebar.Height);
        int x = _divider.Right, width = Math.Max(1, w - edge - x), inside = Math.Max(1, width - 2 * inset);
        int row = Math.Max(command, _search.Height);
        _profile.SetBounds(x, body, width, 3 * gap + 2 * line + row);
        _locations.Location = new(width - inset - _locations.Width, gap);
        int span = Math.Max(1, _locations.Left - gap - inset);
        _name.SetBounds(inset, gap, span, line);
        _folders.SetBounds(inset, _name.Bottom, span, line);
        int top = _folders.Bottom + gap;
        _filter.SetBounds(inset, top, D(L10n.IsEnglish ? 145 : 136), row);
        int searchWidth = Math.Clamp(inside / 3, D(110), D(280));
        _search.SetBounds(_filter.Right + gap, top, Math.Min(searchWidth, Math.Max(1, width - _filter.Right - gap - inset)), row);
        _summary.SetBounds(_search.Right + gap, top, Math.Max(1, width - _search.Right - gap - inset), row);
        _summary.TextAlign = ContentAlignment.MiddleRight;
        int pathLine = Math.Max(D(21), _path.Font.Height + D(4));
        int noteLine = Math.Max(D(17), _impact.Font.Height + D(3));
        int detailHeight = D(24) + pathLine + noteLine + command;
        _detail.SetBounds(x, Math.Max(body, h - edge - detailHeight), width, detailHeight);
        _advice.SetBounds(inset, D(8), _badgeWidth, pathLine);
        _path.SetBounds(_advice.Right + D(8), D(8), Math.Max(1, width - inset - _advice.Right - D(8)), pathLine);
        _impact.SetBounds(inset, _path.Bottom + D(2), inside, noteLine);
        _reveal.Location = new(inset, _impact.Bottom + D(6));
        _delete.Location = new(width - inset - _delete.Width, _reveal.Top);
        int slot = _delete.Width + D(8);
        _move.Location = new(width - inset - _move.Width - (Selected?.Kind == AgentKind.Chat ? 0 : slot), _reveal.Top);
        _preview.Location = new(_move.Left - _preview.Width - D(8), _reveal.Top);
        _files.SetBounds(x, _profile.Bottom + gap, width, Math.Max(1, _detail.Top - _profile.Bottom - 2 * gap));
    }

    private void PaintAgent(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _agents.Items.Count || _agents.Items[e.Index] is not AgentProfile agent) return;
        var t = _shell.Theme;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        var g = e.Graphics;
        var card = Rectangle.Inflate(e.Bounds, -D(3), -D(3));
        if (card.Width <= 0 || card.Height <= 0) return;
        var hover = (e.State & DrawItemState.HotLight) != 0;
        if (selected || hover)
        {
            using var bg = new SolidBrush(selected ? t.PrimarySubtle : Theme.Blend(t.Surface, t.Primary, .06));
            Theme.FillRoundedRectangle(g, bg, card, D(8));
        }
        if ((e.State & DrawItemState.Focus) != 0)
        {
            using var outline = new Pen(t.BorderFocus);
            Theme.DrawRoundedRectangle(g, outline, Rectangle.Inflate(card, -1, -1), D(8));
        }
        int size = D(28);
        var box = new Rectangle(card.X + D(7), card.Y + (card.Height - size) / 2, size, size);
        if (agent.Id is not ("gemini" or "opencode" or "codebuddy" or "copilot-cli") &&
            agent.Executable?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true)
            g.DrawImage(_icons.Get(agent.Executable, size), box);
        else if (!AgentBrandIcons.Draw(g, agent.Id, box))
        {
            int number = Math.Max(0, Array.FindIndex(AgentCatalog.Products, p => p.Id == agent.Id));
            Color[] palette = [Color.FromArgb(43, 93, 174), Color.FromArgb(157, 74, 48), Color.FromArgb(110, 73, 170), Color.FromArgb(16, 111, 102)];
            using var fill = new SolidBrush(palette[number % palette.Length]);
            Theme.FillRoundedRectangle(g, fill, box, D(7));
            var initials = agent.Id switch { "claude" => "CC", "claude-desktop" => "Cl", "code" => "VS", "chatgpt" => "GP", _ => agent.Name[..Math.Min(2, agent.Name.Length)] };
            TextRenderer.DrawText(g, initials, t.FontBodyMedium, box, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        int left = box.Right + D(9);
        int textHeight = t.FontBodyMedium.Height + t.FontCaption.Height + D(3);
        var line = new Rectangle(left, card.Y + (card.Height - textHeight) / 2, Math.Max(1, card.Right - left - D(4)), t.FontBodyMedium.Height);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, agent.Name, t.FontBodyMedium, line, selected ? t.Primary : t.TextPrimary, flags);
        line.Y = line.Bottom + D(3);
        line.Height = t.FontCaption.Height;
        var state = agent.LegacyVaultOnly ? L10n.T("原版暂存", "Legacy holds") :
            agent.Candidate ? L10n.T("待核实 · 只读", "Unverified · Read-only") :
            agent.ReadOnly ? L10n.T("指定目录 · 只读", "Custom · Read-only") :
            agent.Executable == null ? L10n.T("仅发现数据", "Data only") :
            agent.Roots.Length == 0 ? L10n.T("仅发现程序", "App only") : L10n.T("程序与数据", "App and data");
        TextRenderer.DrawText(g, state, t.FontCaption, line, t.TextSecondary, flags);

    }


    private AgentFile[] Order(AgentFile[] files, int column, bool descending, AgentProfile agent)
    {
        if (column == 2 && descending) return files;
        var sorted = column switch
        {
            0 => files.OrderBy(f => Path.GetFileName(f.Relative), StringComparer.OrdinalIgnoreCase),
            1 => files.OrderBy(f => f.Held ? 7 : (int)f.Kind),
            2 => files.OrderBy(f => f.Size),
            4 => files.OrderBy(f => AdviceText(Recommend(f, agent)), StringComparer.Ordinal),
            _ => files.OrderBy(f => f.Updated)
        };
        var result = sorted.ToArray();
        if (descending) Array.Reverse(result);
        return result;
    }

    private async void ApplyFilter(AgentFile? select = null)
    {
        _unpack?.Cancel();
        if (_all == null || Agent is not { } agent || !_snapshots.TryGetValue(agent, out var snapshot) || snapshot == null) return;
        int filter = _filter.SelectedIndex, column = _sort;
        bool descending = _descending;
        string term = _search.Text.Trim();
        var selected = select ?? Selected;
        var cached = _ordered;
        using var work = _unpack = new CancellationTokenSource();
        try
        {
            var result = snapshot.PackedBytes == 0 ? Filter() : await Task.Run(Filter, work.Token);
            if (!_ready || work.IsCancellationRequested || Agent != agent ||
                !_snapshots.TryGetValue(agent, out var same) || snapshot != same) return;
            _ordered = result.Ordered;
            ShowRows(result.View, result.Index, column, descending);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        finally { if (_unpack == work) _unpack = null; }

        (AgentFile[] Ordered, IReadOnlyList<AgentFile> View, int Index) Filter()
        {
            var ordered = cached ?? Order(snapshot.Read(agent.Id, _vault, work.Token), column, descending, agent);
            List<AgentFile>? visible = filter == 0 && term.Length == 0 ? null : [];
            int index = 0;
            for (int i = 0; i < ordered.Length; i++)
            {
                if (i % 256 == 0) work.Token.ThrowIfCancellationRequested();
                var file = ordered[i];
                if (filter == 8)
                {
                    if (file.Kind != AgentKind.Cache || Recommend(file, agent) is not (Advice.Clear or Advice.Delete)) continue;
                }
                else if (filter != 0 && (file.Held ? 7 : 1 + (int)file.Kind) != filter) continue;
                if (term.Length != 0 && !file.Relative.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                if (selected == file) index = visible?.Count ?? i;
                visible?.Add(file);
            }
            return (ordered, visible is null ? ordered : visible, index);
        }
    }

    private void ShowRows(IReadOnlyList<AgentFile> rows, int index, int column, bool descending)
    {
        if (_all == null) return;
        _syncing = true;
        try
        {
            _rows = rows;
            _summary.Text = L10n.IsEnglish ? $"{rows.Count:N0} / {_all.Count:N0}" : $"{rows.Count:N0} / {_all.Count:N0} 项";
            _files.EmptyTitle = _all.Count == 0 ? L10n.T("未发现可列出的文件", "No local files found") : L10n.T("没有匹配的文件", "No matching files");
            _files.EmptySubtitle = _all.Count == 0 ? L10n.T("部分应用只在云端保留对话，或仅保存加密数据库。",
                "Some apps store chats only in the cloud or in encrypted databases.") : L10n.T("请更改分类或筛选关键词。",
                "Try another file type or filter.");
            foreach (DataGridViewColumn col in _files.Columns)
                col.HeaderCell.SortGlyphDirection = col.Index == column ? (descending ? SortOrder.Descending : SortOrder.Ascending) : SortOrder.None;
            Ui.SetRowCount(_files, rows.Count);
            if (rows.Count > 0) _files.CurrentCell = _files[0, Math.Clamp(index, 0, rows.Count - 1)];
            _files.Invalidate();
        }
        finally { _syncing = false; }
        Detail();
    }

    private void CellValue(object? sender, DataGridViewCellValueEventArgs e)
    {
        if ((uint)e.RowIndex >= (uint)_rows.Count) return;
        var file = _rows[e.RowIndex];
        e.Value = e.ColumnIndex switch
        {
            0 => Path.GetFileName(file.Relative),
            1 => file.Category,
            2 => Ui.FormatSize(file.Size),
            3 => file.Updated.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            4 => AdviceText(Recommend(file, Agent)),
            _ => ""
        };
    }

    private enum Advice { Details, Protected, Keep, ReadOnly, Review, Restore, Clear, Delete }

    private Advice Recommend(AgentFile file, AgentProfile? agent)
    {
        if (file.Kind is AgentKind.Database or AgentKind.Settings) return Advice.Protected;
        if (file.Kind is not (AgentKind.Chat or AgentKind.Cache) || agent == null) return Advice.Keep;
        if (AgentFileAccess.Restriction(agent, file, _vault).Length != 0) return Advice.ReadOnly;
        if (file.Kind == AgentKind.Chat) return file.Held ? Advice.Restore : Advice.Review;
        if (file.Held) return file.Updated < DateTime.UtcNow.AddHours(-24) ? Advice.Delete : Advice.Restore;
        return Advice.Clear;
    }

    private static string AdviceText(Advice advice) => advice switch
    {
        Advice.Protected => L10n.T("禁止删除", "Do not delete"),
        Advice.Keep => L10n.T("建议保留", "Keep"),
        Advice.ReadOnly => L10n.T("仅查看", "Read-only"),
        Advice.Review => L10n.T("先核对", "Review first"),
        Advice.Restore => L10n.T("可还原", "Restorable"),
        Advice.Clear => L10n.T("可清理", "Can clear"),
        Advice.Delete => L10n.T("可删除", "Can delete"),
        _ => L10n.T("文件详情", "File details")
    };

    private Color AdviceColor(Advice action) => action switch
    {
        Advice.Protected => _shell.Theme.Danger,
        Advice.Clear or Advice.Delete => _shell.Theme.Success,
        Advice.Review or Advice.Restore => _shell.Theme.Primary,
        _ => _shell.Theme.TextSecondary
    };

    private void Detail()
    {
        var file = Selected;
        var action = file == null ? Advice.Details : Recommend(file, Agent);
        string restriction = Agent is { } profile && file != null ? AgentFileAccess.Restriction(profile, file, _vault) : "";
        if (restriction.Length == 0 && file is { Kind: AgentKind.Chat } && file != _reviewed)
            restriction = L10n.T("请先预览并核对会话。", "Preview and verify the chat first.");
        _advice.Text = AdviceText(action);
        _advice.ForeColor = AdviceColor(action);
        _path.Text = file?.FullPath ?? L10n.T("选中文件后可在此查看完整路径", "Select a file to see its full path");
        var prefix = L10n.IsEnglish && restriction.Length != 0 ? restriction + " " : restriction;
        _impact.Text = file switch
        {
            null => L10n.T("右键查看文件操作。暂存可还原，不会释放磁盘空间。", "Right-click for actions. Held files can be restored but still use disk space."),
            { Held: true } when action == Advice.Delete => L10n.T("已暂存。可还原，或在确认不再需要后永久删除这份缓存。",
                "You can restore this held cache file or permanently delete it if no longer needed."),
            { Held: true } => restriction.Length > 0 ? restriction : L10n.T("已暂存。还原不会覆盖同名文件。",
                "On hold. Restoring never overwrites existing files."),
            { Kind: AgentKind.Settings } => L10n.T("可能包含账号、密钥和应用设置。删除会影响登录或使用。",
                "May contain accounts, keys, or preferences. Deletion can disrupt sign-in or app features."),
            { Kind: AgentKind.Database } => L10n.T("可能包含会话和索引。请在原应用中管理。", "May contain chats and indexes. Manage it in the original app."),
            { Kind: AgentKind.Cache } when action == Advice.Clear => L10n.T("退出应用后先暂存，再确认删除。下次启动可能需要重新下载。",
                "Quit the app, put the cache on hold, then confirm deletion. The app may download it again."),
            { Kind: AgentKind.Cache } => prefix + L10n.T("缓存应由原应用管理。", "Manage this cache in the original app."),
            { Kind: AgentKind.Chat } => prefix + L10n.T("移走会话可能影响续聊或回退。", "Moving a chat can prevent resuming or reverting it."),
            { Kind: AgentKind.Log } => L10n.T("日志可用于排查故障，建议在原应用中清理。", "Logs can help diagnose issues. Clear them in the original app."),
            _ => L10n.T("可能包含工作区、附件或模型。用途未确认，请在原应用内管理。",
                "May include workspaces, attachments, or models. Manage unknown files in the original app.")
        };
        _impact.Tag = file == null ? _impact.Text : prefix + file.Impact;
        _move.Text = file?.Held == true ? L10n.T("还原文件", "Restore") : L10n.T("移至暂存", "Put on hold");
        _move.AccessibleName = _move.Text;
        _preview.Visible = file?.Kind == AgentKind.Chat;
        _delete.Visible = file?.Kind != AgentKind.Chat;
        _preview.Enabled = !_working && file?.Kind == AgentKind.Chat;
        _move.Enabled = !_working && !_isolated && file != null && restriction.Length == 0;
        _delete.Enabled = !_working && !_isolated && action == Advice.Delete;
        _reveal.Enabled = !_working && !_isolated && file != null;
        PerformLayout();
    }

    private sealed class DetailLine : Control
    {
        internal bool Badge { get; init; }
        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Badge)
            {
                var t = Theme.Current;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(Theme.Blend(t.Surface, ForeColor, .10));
                Theme.FillRoundedRectangle(e.Graphics, brush, ClientRectangle, LogicalToDeviceUnits(6));
            }
            var align = Badge ? TextFormatFlags.HorizontalCenter : TextFormatFlags.PathEllipsis | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, align |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ready)
        {
            _ready = false;
            CancelScans();
            _agentMenu.Dispose();
            _fileMenu.Dispose();
            _snapshots.Clear();
            _typing.Dispose();
            _icons.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class TranscriptDialog : DeskDialog
    {
        internal TranscriptDialog(string name, string note, string text, int dpi)
        {
            var t = Theme.Current;
            Text = name + L10n.T(" · 会话预览", " · Chat preview");
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            var title = new Label { Parent = this, Text = L10n.T("会话预览",
                "Chat preview"), Font = t.FontSubtitle, ForeColor = t.TextPrimary, BackColor = t.Surface };
            DialogStyle.Title(title, AppIcon.Doc);
            var scope = new Label { Parent = this, Text = note, Font = t.FontCaption, ForeColor = t.TextSecondary, BackColor = t.Surface };
            var body = new RichTextBox
            {
                Parent = this, AccessibleName = L10n.T("对话正文", "Chat text"), ReadOnly = true, BorderStyle = BorderStyle.None,
                DetectUrls = false, WordWrap = true, BackColor = t.SecondarySurface, ForeColor = t.TextPrimary,
                Font = t.FontBody, ScrollBars = RichTextBoxScrollBars.Vertical, Text = text
            };
            var close = new FluentButton { Parent = this, Text = L10n.T("关闭", "Close"), DialogResult = DialogResult.Cancel };
            CancelButton = close;
            DialogStyle.Layout(this, 510, d =>
            {
                int top = d.Paragraph(scope, d.Heading(title), 3);
                body.SetBounds(d.Left, top, d.Span, d.Px(160) + d.Extra);
                return d.Buttons(body.Bottom + d.Px(16), true, close);
            }, dpi, new Size(720, 500));
        }
    }
}
