using DiskAtlas.Core;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Settings page: page header, one scrolling card grid and a pinned action bar.</summary>
public sealed class SettingsPage : UserControl
{
    private readonly AppShell _shell;
    private readonly IndexService _service;
    private readonly AppConfig _config;

    private readonly PageHeader _header = new();
    private readonly Panel _scroll = new();
    private readonly SettingsCardGrid _grid = new();
    private readonly SettingsActionBar _bar = new();

    private CheckBox _autoStart = new();
    private CheckBox _minimizeToTray = new();
    private CheckBox _aiSearchOtherFixedDrives = new();
    private CheckBox _backgroundAutoRefresh = new();
    private HotkeyCaptureBox _hotkey = new();
    private Label _hotkeyStatus = new();
    private CheckBox _floatingEnabled = new();
    private CheckBox _floatingTopMost = new();
    private CheckBox _floatingBadge = new();
    private ThemedNumericBox _opacity = new();
    private ComboBox _theme = new();
    private Label _dataDir = new();
    private Label _dataDirHint = new();
    private FluentButton _changeDataDir = new();
    private FluentButton _restoreDataDir = new();
    private FluentButton _cancelDataDirSwitch = new();
    private Label _ruleHitSummary = null!;

    private ThemedListBox _volumes = new();
    private SettingsListFrame _volumesFrame = null!;
    private ThemedNumericBox _maxMft = new();
    private CheckBox _enableUsnSync = new();
    private ThemedNumericBox _syncInterval = new();
    private ThemedNumericBox _maxResults = new();
    private ThemedNumericBox _debounce = new();
    private CheckBox _showHidden = new();
    private CheckBox _showSystem = new();

    private CheckBox _chineseAssist = new();

    private CheckBox _allowPurge = new();
    private ThemedNumericBox _purgeAge = new();

    private CheckBox _rowColoring = new();

    private ThemedListBox _privacyIgnored = new();

    private ThemedListBox _excluded = new();
    private ThemedListBox _included = new();
    private ThemedListBox _ignored = new();
    private readonly ColumnToggleList _columns = new();

    private TextBox _rules = new();
    private Label _rulesStatus = new();
    private Label _maxResultsHint = new();
    private Label _volumesEmptyHint = new();

    private SettingsDisclosureRow _rulesSummary = new();
    private VStack _rulesBody = new();
    private CodeEditorPanel _rulesEditor = new();

    // UiAudit locates this button by its caption; keep the text as is.
    private FluentButton _reindex = new();
    private FluentButton _cancelReindex = new();
    private FluentButton _saveRebuildButton = new();
    private Label _reindexStatus = new();

    private readonly List<Action> _metricActions = new();
    private readonly List<Label> _primaryLabels = new();
    private readonly List<Label> _secondaryLabels = new();
    private float _scale = 1f;
    private int _lastDpi = -1;
    private bool _metricsApplied;
    private bool _maxResultsHintWarning;
    private bool _opacityClampedOnLoad;
    private bool _loading;

    public SettingsPage(AppShell shell)
    {
        _shell = shell;
        _service = shell.Service;
        _config = shell.Config;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _grid.SuspendLayout();
        try
        {
            BuildLayout();
            LoadState();
            ApplyTheme();
        }
        finally
        {
            _grid.ResumeLayout(true);
        }

        _service.PhaseChanged += OnIndexPhaseChanged;
        Disposed += (_, _) => _service.PhaseChanged -= OnIndexPhaseChanged;
    }

    /// <summary>Card grid, exposed for layout probes.</summary>
    public SettingsCardGrid CardGrid => _grid;

    public bool IsTwoColumnLayout => _grid.IsTwoColumn;

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible || _loading || _config is null) return;
        _loading = true;
        try
        {
            _aiSearchOtherFixedDrives.Checked = _config.AiSearchOtherFixedDrives;
            _backgroundAutoRefresh.Checked = _config.BackgroundAutoRefresh;
        }
        finally
        {
            _loading = false;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        // DeviceDpi is 96 during construction while fonts already scale, so all Px() sizes are redone
        // once the handle exists.
        RunMetrics();

        // Parent size is not final at handle creation; recalibrate once the message loop runs.
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    RunMetrics();
                }
            }));
        }
        catch
        {
        }

        // Toast when a stored opacity value had to be clamped.
        if (_opacityClampedOnLoad)
        {
            _opacityClampedOnLoad = false;
            int saved = _config.FloatingWindowOpacity;
            int effective = (int)_opacity.Value;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed)
                    {
                        _shell.ShowToast("不透明度已调整",
                            $"保存值 {saved}% 超出允许范围，已按 {effective}% 生效（允许 50–100%）。");
                    }
                }));
            }
            catch
            {
            }
        }
    }

    private void OnIndexPhaseChanged(DiskAtlas.Core.IndexPhase phase, string status)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (!IsDisposed)
            {
                UpdatePhaseVisuals();
            }
        });
    }

    private void StartReindex()
    {
        if (_service.IsBusy)
        {
            Ui.ShowInfo(this, "索引任务已在进行中，请等待完成或点“取消重建”。");
            return;
        }

        SaveSettings();
        _shell.SaveConfig();
        _shell.Rebuild();
        _service.Operations.Record("重新索引", $"{_service.Engine.VolumeCount} 个卷", "已启动");
    }


    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = "索引与设置";
        _header.Subtitle = "索引范围、检索行为、悬浮窗与清理规则；改动即时生效";
        _header.MetaPill = true;
        _header.Padding = new Padding(18, 12, 18, 6);

        _scroll.Dock = DockStyle.Fill;
        _scroll.AutoScroll = true;
        // Bottom padding keeps the last card clear of the pinned action bar.
        _scroll.Padding = new Padding(16, 8, 16, 72);
        _scroll.BackColor = _shell.Theme.Background;

        _grid.Dock = DockStyle.Top;
        _grid.BackColor = _shell.Theme.Background;
        _scroll.Controls.Add(_grid);

        _bar.Dock = DockStyle.Bottom;

        // Dock order is the reverse of the Controls index: add the Fill scroll host first, or the
        // header and footer end up stacked over the content.
        Controls.Add(_scroll);
        Controls.Add(_header);
        Controls.Add(_bar);

        BuildIndexCard();
        BuildPathFilterCard();
        BuildSearchCard();
        BuildAppearanceCard();
        BuildStartupCard();
        BuildUtilityCards();
        BuildColumnsCard();
        BuildStorageCard();
        BuildRulesCard();
        BuildCleanupCard();

        AddBarButton("暂停 / 恢复索引", () =>
        {
            _service.Paused = !_service.Paused;
            _shell.RefreshTray();
            _shell.ShowToast(_service.Paused ? "索引已暂停" : "索引已恢复",
                _service.Paused ? "后台索引与增量同步已停止，可随时恢复。" : "后台索引与增量同步继续运行。",
                null, null,
                _service.Paused ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                _service.Paused ? AppIcon.Info : AppIcon.Check);
        });
        AddBarButton("立即保存索引", () =>
        {
            _service.SaveIndex();
            _shell.ShowToast("索引已立即保存", "已写入本地磁盘，下次启动直接加载。",
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        });
        AddBarButton("保存并重建索引", () => OnSaveAndRebuild(this, EventArgs.Empty), isPrimary: true,
            assign: button => _saveRebuildButton = button);

        ResumeLayout(false);
    }


    private void BuildIndexCard()
    {
        var card = AddCard("索引范围", AppIcon.Disk, rightColumn: false);

        AddDescription(card,
            "勾选参与索引的卷；固定磁盘优先使用 MFT / USN 全量索引，非 NTFS 卷自动降级为目录扫描。");

        _volumes.SelectionMode = SelectionMode.MultiExtended;
        _volumes.IntegralHeight = false;
        _volumes.AutoSize = false;
        _volumesFrame = new SettingsListFrame(_volumes);
        AddToCard(card, _volumesFrame);
        _metricActions.Add(() =>
        {
            _volumes.ApplyTheme();
            FitListHeight(_volumes, 2, 8);
            _volumesFrame.ApplyMetrics(_scale, _shell.Theme);
            _volumesFrame.Margin = new Padding(0, 0, 0, Px(6));
        });

        // Keep two rows for an empty volume list so it does not collapse to a line.
        _volumesEmptyHint = CreateDescriptionLabel("未发现可索引的卷：请确认磁盘已连接，或应用是否具备读取权限。");
        _volumesEmptyHint.Visible = false;
        AddToCard(card, _volumesEmptyHint);
        _metricActions.Add(() => _volumesEmptyHint.Margin = new Padding(0, 0, 0, Px(6)));

        var volumeButtons = AddButtonRow(card);
        AddActionButton(volumeButtons, "全选固定磁盘", () =>
        {
            for (int i = 0; i < _volumes.Items.Count; i++)
            {
                var selectedVolume = (_volumes.Items[i] as VolumesBindingData)?.Volume;
                if (selectedVolume is not null && selectedVolume.IsFixed)
                {
                    _volumes.SetSelected(i, true);
                }
            }
        });
        AddActionButton(volumeButtons, "清空选择", () => _volumes.ClearSelected());

        AddNumericRow(card, "MFT 最大索引记录数（条）：", out _maxMft, 10_000, 8_000_000);

        _enableUsnSync = AddCheckRow(card, "启用后台自动增量同步",
            "实时追踪文件变动；关闭后零后台开销。");
        _enableUsnSync.CheckedChanged += (_, _) =>
        {
            // Load-time suppression: programmatic assignment must not save config or start timers.
            if (_loading)
            {
                return;
            }

            _config.EnableUsnSync = _enableUsnSync.Checked;
            if (_enableUsnSync.Checked) _service.StartSyncTimer();
            else _service.StopSyncTimer();
            _config.Save(Paths.ConfigFile);
        };

        AddNumericRow(card, "增量同步轮询间隔（毫秒）：", out _syncInterval, 500, 60_000);

        var reindexRow = AddButtonRow(card);
        _reindex = AddActionButton(reindexRow, "重新索引", StartReindex, isPrimary: true);
        _cancelReindex = AddActionButton(reindexRow, "取消重建", () => _shell.CancelRunningBuild());
        _cancelReindex.Enabled = false;

        _reindexStatus = CreateDescriptionLabel("重建会重新读取各卷 MFT / USN 并覆盖本地索引，期间检索仍可使用。");
        AddToCard(card, _reindexStatus);
        _metricActions.Add(() => _reindexStatus.Margin = new Padding(0, 0, 0, 0));
    }


    private void BuildPathFilterCard()
    {
        var card = AddCard("目录排除与过滤", AppIcon.Filter, rightColumn: false);

        AddListSection(card, "排除目录（不建立索引，不出现在结果中）", out _excluded,
            _config.ExcludedDirectories, maxRows: 6);
        AddListSection(card, "手动索引目录（针对非 NTFS / U 盘 / 网络驱动器）", out _included,
            _config.IncludeDirectories, maxRows: 6);
        AddListSection(card, "全局忽略列表（检索与清理建议均跳过）", out _ignored,
            _config.IgnorePaths, maxRows: 6);
    }


    private void BuildSearchCard()
    {
        var card = AddCard("检索控制与结果", AppIcon.Search, rightColumn: false);

        AddNumericRow(card, "最大检索结果数：", out _maxResults, MinResults, MaxResultsCeiling, 10_000m);

        _maxResultsHint = CreateDescriptionLabel(
            $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。");
        AddToCard(card, _maxResultsHint);
        _metricActions.Add(() => _maxResultsHint.Margin = new Padding(0, 0, 0, Px(6)));

        _maxResults.Leave += (_, _) => CommitMaxResults();
        _maxResults.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                CommitMaxResults();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        AddNumericRow(card, "实时输入防抖（毫秒）：", out _debounce, 0, 2000);

        _showHidden = AddCheckRow(card, "显示隐藏文件 / 隐藏目录");
        _showSystem = AddCheckRow(card, "显示系统文件 / 系统保护对象");
        _showHidden.CheckedChanged += (_, _) => OnVisibilityChanged();
        _showSystem.CheckedChanged += (_, _) => OnVisibilityChanged();

        _chineseAssist = AddCheckRow(card, "中文增强检索（拼音首字母 / 简繁互通 / 英文词形）",
            "默认开启：拼音首字母、简繁写法、英文词形会补充命中；关闭后只做字面匹配。检索页状态行会提示补充结果条数。");
        var tagsRow = AddButtonRow(card);
        AddActionButton(tagsRow, "管理标签…", () =>
        {
            using var dialog = new TagManageDialog(_shell);
            dialog.ShowDialog(FindForm());
        });
        _chineseAssist.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.ChineseSearchAssist = _chineseAssist.Checked;
            _config.Save(Paths.ConfigFile);
        };

        _rowColoring = AddCheckRow(card, "结果行条件着色",
            "按自定义条件给结果行染浅色底（条件复用检索语法：size:/ext:/path:/tag: 等）。"
            + "只在可见行渲染时判定，不影响排序与结果集；默认关闭。");
        var colorRuleButtons = AddButtonRow(card);
        AddActionButton(colorRuleButtons, "着色规则…", () =>
        {
            using var dialog = new ColorRuleDialog(_shell);
            dialog.ShowDialog(FindForm());
        });
        _rowColoring.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.RowColoring = _rowColoring.Checked;
            _config.Save(Paths.ConfigFile);
            _shell.Main?.ApplyTheme();
        };
    }


    private void BuildAppearanceCard()
    {
        var card = AddCard("外观与悬浮窗", AppIcon.Target, rightColumn: true);

        AddComboRow(card, "界面主题：", out _theme, "跟随系统", "Dark 深色", "Light 浅色");
        _theme.SelectedIndexChanged += (_, _) =>
        {
            // Loading must not apply the theme or save config.
            if (_loading)
            {
                return;
            }

            _config.Theme = _theme.SelectedIndex switch { 1 => "Dark", 2 => "Light", _ => "System" };
            _shell.ApplyTheme();
            _shell.SaveConfig();
        };

        _floatingEnabled = AddCheckRow(card, "启用桌面悬浮球", "与侧栏开关同步；关闭球后仍可以从侧栏打开快捷检索面板。");
        _floatingEnabled.Name = "SettingsFloatingSwitch";
        bool syncingBall = false;
        void ReflectBall(bool enabled)
        {
            if (IsDisposed) return;
            syncingBall = true;
            try { _floatingEnabled.Checked = enabled; }
            finally { syncingBall = false; }
        }
        _floatingEnabled.CheckedChanged += (_,_) =>
        {
            if (!_loading && !syncingBall) _shell.SetFloatingEnabled(_floatingEnabled.Checked);
        };
        _shell.FloatingEnabledChanged += ReflectBall;
        Disposed += (_,_) => _shell.FloatingEnabledChanged -= ReflectBall;
        _floatingTopMost = AddCheckRow(card, "悬浮窗置顶显示", "Always on Top：悬浮球始终位于其它窗口之上。");
        _floatingTopMost.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.FloatingWindowTopMost = _floatingTopMost.Checked;
            _shell.ApplyFloatingWindowSettings();
            _shell.SaveConfig();
        };
        _floatingBadge = AddCheckRow(card, "显示悬浮球新增角标", "关闭后悬浮球不再显示右上角的新增计数；计数仍会累计，随时打开可查看。");
        _floatingBadge.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.FloatingBadgeEnabled = _floatingBadge.Checked;
            _shell.ApplyFloatingBadgeSetting();
            _shell.SaveConfig();
        };

        // Mirrors the runtime clamp of 50-100; out-of-range stored values are clamped and toasted.
        AddNumericRow(card, "悬浮球不透明度（%）：", out _opacity, 50, 100);
        _opacity.ValueChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.FloatingWindowOpacity = (int)_opacity.Value;
            _shell.ApplyFloatingWindowSettings();
            _shell.SaveConfig();
        };

        AddDescription(card, "悬浮窗快捷键 Ctrl+Shift+B；不透明度越低越不干扰视线。");
    }


    private void BuildStartupCard()
    {
        var card = AddCard("启动与托盘", AppIcon.Bolt, rightColumn: true);

        _autoStart = AddCheckRow(card, "开机自动启动", "写入 HKCU Run；便携模式写入启动文件夹。");
        _autoStart.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            // The row text promises a HKCU Run write, so apply it on toggle, not on save.
            _config.AutoStart = _autoStart.Checked;
            Infra.AutoStart.Set(_config.AutoStart);
            _shell.SaveConfig();
        };
        _minimizeToTray = AddCheckRow(card, "关闭主窗口时最小化到系统托盘",
            "关闭后应用继续在托盘常驻，双击托盘图标可恢复主窗口。");
        _minimizeToTray.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            // FormClosing reads this live; writing it only in SaveSettings made unchecking ineffective.
            _config.MinimizeToTray = _minimizeToTray.Checked;
            _shell.SaveConfig();
        };

        AddSubsection(card, "全局唤起快捷键");
        var hotkeyRow = new SettingsFieldRow("唤起快捷键", _hotkey);
        AddToCard(card, hotkeyRow);
        _metricActions.Add(() =>
        {
            _hotkey.ApplyTheme(_shell.Theme);
            _hotkey.Height = NightCommandChrome.RowHeight(Px(34),Px(10),_shell.Theme);
            _hotkey.Width = Math.Max(Px(190),
                Ui.MeasureWidth("Ctrl+Alt+Shift+PrintScreen", _shell.Theme.FontBody) + Px(40));
            hotkeyRow.ApplyMetrics(_scale, _shell.Theme);
            hotkeyRow.Margin = new Padding(0, 0, 0, Px(6));
        });

        _hotkey.InvalidInput += reason =>
            _shell.ShowToast("快捷键无效", reason, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
        _hotkey.HotkeyChanged += OnHotkeyChanged;

        var hotkeyButtons = AddButtonRow(card);
        AddActionButton(hotkeyButtons, "清除快捷键", () =>
        {
            if (_config.GlobalHotkey.Length == 0 && _hotkey.HotkeyText.Length == 0)
            {
                return;
            }

            _hotkey.HotkeyText = string.Empty;
            OnHotkeyChanged(string.Empty);
        });

        _hotkeyStatus = CreateDescriptionLabel("未启用：热键不会唤起 DiskAtlas。");
        AddToCard(card, _hotkeyStatus);
        _metricActions.Add(() => _hotkeyStatus.Margin = new Padding(0, 0, 0, Px(6)));
    }

    /// <summary>Registers the new hotkey first and writes config only on success; the old one is restored on failure.</summary>
    private void OnHotkeyChanged(string spec)
    {
        if (_loading)
        {
            return;
        }

        string? error = _shell.ApplyGlobalHotkey(spec);
        if (error is not null)
        {
            _shell.ShowToast("快捷键未生效", error, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
            _hotkey.SetValueSilently(_config.GlobalHotkey);
            UpdateHotkeyStatus();
            return;
        }

        _config.GlobalHotkey = spec;
        _shell.SaveConfig();
        UpdateHotkeyStatus();
        _shell.ShowToast(spec.Length == 0 ? "已清除全局快捷键" : "全局快捷键已生效",
            spec.Length == 0
                ? "不再通过热键唤起 DiskAtlas；随时可在这里重新设置。"
                : $"{spec}：在任何程序中按下即可唤起 DiskAtlas 命令面板。",
            null, null,
            spec.Length == 0 ? ToastWindow.ToastAccent.Primary : ToastWindow.ToastAccent.Success,
            spec.Length == 0 ? AppIcon.Info : AppIcon.Check);
    }

    private void UpdateHotkeyStatus()
    {
        if (_config.GlobalHotkey.Length == 0)
        {
            _hotkeyStatus.Text = "未启用：热键不会唤起 DiskAtlas；可点击左侧输入框后直接按组合键设置。";
        }
        else
        {
            string detail = _shell.IsGlobalHotkeyRegistered
                ? "已生效"
                : "配置已保存但注册失败（可能被其它程序占用），可换一个组合";
            _hotkeyStatus.Text = $"已设置：{_config.GlobalHotkey}（{detail}）";
        }

        _grid.PerformLayout();
    }


    private void BuildUtilityCards()
    {
        var ai = AddCard("AI 空间", AppIcon.AgentStorage, rightColumn: true);
        _aiSearchOtherFixedDrives = AddCheckRow(ai, "在其他本地固定磁盘识别应用",
            "仅在进入页面后的首次扫描或手动重新扫描时生效，不读取对话正文。");
        _aiSearchOtherFixedDrives.Name = "SettingsAiSearchOtherFixedDrives";
        _aiSearchOtherFixedDrives.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.AiSearchOtherFixedDrives = _aiSearchOtherFixedDrives.Checked;
            _shell.SaveConfig();
        };

        var background = AddCard("后台管理", AppIcon.Bolt, rightColumn: true);
        _backgroundAutoRefresh = AddCheckRow(background, "打开后台管理时自动刷新",
            "只在该页面显示时定期更新。关闭后仍可手动刷新，启动项不受影响。");
        _backgroundAutoRefresh.Name = "SettingsBackgroundAutoRefresh";
        _backgroundAutoRefresh.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.BackgroundAutoRefresh = _backgroundAutoRefresh.Checked;
            _shell.SaveConfig();
        };
    }

    private void BuildColumnsCard()
    {
        var card = AddCard("表格默认显示列", AppIcon.Filter, rightColumn: true);
        AddDescription(card, "勾选后立即生效；在结果表头右键可调整顺序（上移 / 下移 / 恢复默认），顺序会记住。");

        _columns.Columns = 3;
        foreach (var column in _config.Columns.OrderBy(c => c.Order))
        {
            _columns.Add(column.Title, column.Visible, column);
        }

        // Look the column up by Tag; the list order is decoupled from _config.Columns.
        _columns.ItemCheckedChanged += (_, index) =>
        {
            if (index < 0 || index >= _columns.Items.Count)
            {
                return;
            }

            if (_columns.Items[index].Tag is DiskAtlas.Infra.ColumnLayout column)
            {
                column.Visible = _columns.Items[index].Checked;
                _shell.SaveConfig();
            }
        };

        AddToCard(card, _columns);
        _metricActions.Add(() =>
        {
            _columns.ApplyTheme();
            _columns.Margin = new Padding(0, 0, 0, Px(6));
        });
    }


    private void BuildStorageCard()
    {
        var card = AddCard("存储与数据管理", AppIcon.Save, rightColumn: true);

        // Multi-line label so long paths wrap instead of being elided.
        _dataDir = new Label
        {
            AutoSize = false,
            UseMnemonic = false,
            Font = _shell.Theme.FontBody,
            ForeColor = _shell.Theme.TextPrimary,
            BackColor = _shell.Theme.Surface,
        };
        AddToCard(card, _dataDir);
        _primaryLabels.Add(_dataDir);
        _metricActions.Add(() => _dataDir.Margin = new Padding(0, 0, 0, Px(6)));

        _dataDirHint = CreateDescriptionLabel(string.Empty);
        AddToCard(card, _dataDirHint);
        _metricActions.Add(() => _dataDirHint.Margin = new Padding(0, 0, 0, Px(6)));

        var locationButtons = AddButtonRow(card);
        _changeDataDir = AddActionButton(locationButtons, "更改位置…", OnChangeDataDir);
        _restoreDataDir = AddActionButton(locationButtons, "恢复默认位置", OnRestoreDefaultDataDir);
        _cancelDataDirSwitch = AddActionButton(locationButtons, "取消待生效的更改", OnCancelDataDirSwitch);

        var buttons = AddButtonRow(card);
        AddActionButton(buttons, "打开数据目录", () =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", Paths.DataDir)
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        });
        AddActionButton(buttons, "导出配置…", () => OnExportConfig(this, EventArgs.Empty));
        AddActionButton(buttons, "导入配置…", () => OnImportConfig(this, EventArgs.Empty));

        _dashboardSummary = new SettingsDisclosureRow();
        _dashboardSummary.ToggleRequested += ToggleIndexDashboard;
        AddToCard(card, _dashboardSummary);
        _metricActions.Add(() =>
        {
            _dashboardSummary.ApplyMetrics(_scale, _shell.Theme);
            _dashboardSummary.Margin = new Padding(0, 0, 0, Px(6));
        });

        _dashboardBody = new VStack
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _shell.Theme.Surface,
            Visible = false,
        };
        AddToCard(card, _dashboardBody);
        _metricActions.Add(() =>
        {
            _dashboardBody.Gap = Px(6);
            _dashboardBody.Margin = new Padding(0);
        });

        _dashboardText = CreateDescriptionLabel("展开后在后台统计各卷的节点表 / 名字表 / 目录表构成（只读，约 0.3~1 秒）。");
        _dashboardText.AutoSize = false;
        _dashboardBody.Controls.Add(_dashboardText);
        _metricActions.Add(() => _dashboardText.Margin = new Padding(0, Px(2), 0, Px(6)));

        var dashboardButtons = new SettingsButtonRow();
        AddActionButton(dashboardButtons, "重新采样", () => _ = SampleIndexDashboard(force: true));
        AddActionButton(dashboardButtons, "导出仪表盘 Markdown…", ExportIndexDashboard);
        _dashboardBody.Controls.Add(dashboardButtons);
        _metricActions.Add(() =>
        {
            dashboardButtons.ApplyMetrics(_scale, _shell.Theme);
            dashboardButtons.Margin = new Padding(0);
        });

        UpdateDashboardSummary();
    }

    private void RefreshDataDirLabels()
    {
        _dataDir.Text = $"当前存储位置：{Paths.DataDir}";

        var lines = new List<string>
        {
            $"默认位置：{Paths.DefaultDataDir}",
            Paths.UsingCustomDir
                ? "当前使用自定义位置。"
                : Paths.Portable
                    ? "便携模式：默认位置为 exe 同级 data 文件夹。"
                    : "标准模式：默认位置为 %LOCALAPPDATA%\\DiskAtlas。",
        };

        if (!string.IsNullOrEmpty(Paths.FallbackReason))
        {
            lines.Add(Paths.FallbackReason!);
        }

        PendingDataDirSwitch? pending = PendingDataDirSwitch.Read(Paths.Store);
        if (pending is not null)
        {
            string how = pending.Mode == DataDirSwitchMode.FreshIndex ? "重新检索" : "迁移现有数据";
            string remove = pending.DeleteSource ? "，并删除旧目录" : string.Empty;
            lines.Add($"重启后将改为：{pending.Target}（{how}{remove}）");
        }

        string? error = PendingDataDirSwitch.ReadError(Paths.Store);
        if (!string.IsNullOrEmpty(error))
        {
            lines.Add($"上次更改未完成：{error}");
        }

        _dataDirHint.Text = string.Join(Environment.NewLine, lines);

        _restoreDataDir.Enabled = Paths.UsingCustomDir || pending is not null;
        _cancelDataDirSwitch.Visible = pending is not null;
        _cancelDataDirSwitch.Enabled = pending is not null;
        _grid.PerformLayout();
    }

    private void OnChangeDataDir()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择数据保存位置",
            ShowNewFolderButton = true,
            SelectedPath = Paths.DataDir,
        };

        if (dialog.ShowDialog(FindForm()) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }

        RequestDataDirSwitch(dialog.SelectedPath);
    }

    private void OnRestoreDefaultDataDir() => RequestDataDirSwitch(Paths.DefaultDataDir);

    private void OnCancelDataDirSwitch()
    {
        PendingDataDirSwitch.Clear(Paths.Store);
        RefreshDataDirLabels();
    }

    private void RequestDataDirSwitch(string target)
    {
        string source = Paths.DataDir;

        string? invalid = DataDirMigrator.Validate(source, target, out bool isNetwork);
        if (invalid is not null)
        {
            Ui.ShowError(FindForm(), invalid);
            return;
        }

        if (isNetwork && !Ask("网络位置",
                "选择的是网络路径：索引通常有几百 MB，每次启动都要从网络读取，会明显变慢。\n\n仍然继续吗？",
                "继续", "取消"))
        {
            return;
        }

        bool targetHasData = DataDirMigrator.HasExistingData(target);
        if (targetHasData && !Ask("覆盖已有数据",
                $"新位置已经有 DiskAtlas 数据：\n{target}\n\n继续会覆盖这些文件。",
                "覆盖", "取消"))
        {
            return;
        }

        long bytes = DataDirMigrator.MeasureBytes(source, DataDirSwitchMode.Migrate);
        int fileCount = DataDirMigrator.CollectFiles(source, DataDirSwitchMode.Migrate).Count;

        DataDirSwitchMode? mode;
        using (var modeDialog = new DataDirModeDialog(source, target, bytes, fileCount, targetHasData))
        {
            if (FindForm() is Form owner)
            {
                modeDialog.ShowDialog(owner);
            }
            else
            {
                modeDialog.ShowDialog();
            }

            mode = modeDialog.Choice;
        }

        if (mode is null)
        {
            return;
        }

        bool deleteSource = Ask("删除旧目录",
            $"迁移完成后是否删除旧目录？\n\n{source}\n占用约 {DiskAtlas.Core.Insights.InsightFormat.Bytes(bytes)}",
            "删除旧目录", "保留");

        PendingDataDirSwitch.Write(Paths.Store, target, mode.Value, deleteSource);
        RefreshDataDirLabels();

        if (!Ask("需要重启",
                "数据保存位置已更改，重启后生效。\n\n重启前 DiskAtlas 仍然使用当前位置。",
                "立即重启", "稍后"))
        {
            return;
        }

        if (!AppRestart.TryStartReplacement())
        {
            Ui.ShowError(FindForm(), "无法启动新进程，请手动重启 DiskAtlas。");
            return;
        }

        _shell.RaiseExit();
    }

    private bool Ask(string title, string message, string primary, string secondary)
    {
        using var dialog = new ModernModalDialog(title, message, DialogIcon.Warning, primary, secondary);
        DialogResult result = FindForm() is Form owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == DialogResult.OK;
    }

    private SettingsDisclosureRow _dashboardSummary = new();
    private VStack _dashboardBody = new();
    private Label _dashboardText = new();
    private DiskAtlas.Core.Insights.IndexMetrics? _dashboardData;
    private bool _dashboardBusy;

    private void UpdateDashboardSummary()
    {
        string text = _dashboardData is null
            ? "索引仪表盘：展开查看节点数、各表内存构成与进程内存（数据来自 mem-audit 同一口径）"
            : $"索引仪表盘：{_dashboardData.LiveNodes:N0} 个有效对象 · 估算 "
              + DiskAtlas.Core.Insights.InsightFormat.Bytes(_dashboardData.TotalBytes)
              + $" · 索引文件 {DiskAtlas.Core.Insights.InsightFormat.Bytes(_dashboardData.IndexFileBytes)}（v{_dashboardData.FormatVersion}）";
        _dashboardSummary.Text = text;
        _dashboardSummary.ApplyMetrics(_scale, _shell.Theme);
        _grid.PerformLayout();
    }

    private void ToggleIndexDashboard()
    {
        bool show = !_dashboardBody.Visible;
        _dashboardBody.Visible = show;
        _dashboardBody.Invalidate();
        _grid.PerformLayout();
        if (show && _dashboardData is null)
        {
            _ = SampleIndexDashboard(force: false);
        }
    }

    /// <summary>Samples the index composition off the UI thread; ~300-500ms for 6.5M nodes.</summary>
    private async Task SampleIndexDashboard(bool force)
    {
        if (_dashboardBusy || (_dashboardData is not null && !force))
        {
            return;
        }

        if (_service.Engine.VolumeCount == 0)
        {
            _dashboardText.Text = "索引还是空的：先重建索引，这里才会显示构成。";
            _dashboardText.Tag = _dashboardText.Text;
            return;
        }

        _dashboardBusy = true;
        _dashboardText.ForeColor = _shell.Theme.TextSecondary;
        _dashboardText.Text = "正在统计索引构成（后台只读遍历，界面可以继续用）…";
        _dashboardText.Tag = _dashboardText.Text;

        var engine = _service.Engine;
        try
        {
            var metrics = await Task.Run(() => DiskAtlas.Core.Insights.IndexMetricsCollector.Sample(engine)).ConfigureAwait(true);
            if (IsDisposed)
            {
                return;
            }

            _dashboardData = metrics;
            _dashboardText.Text = metrics.ToMarkdown().Replace("\r\n", "\n");
            _dashboardText.Tag = metrics.ToMarkdown();
            _dashboardText.AutoSize = false;
            _dashboardText.Height = Math.Max(Px(72), Ui.LineHeight(_shell.Theme.FontCaption, Px(4)) * 14);
            _dashboardText.ForeColor = _shell.Theme.TextSecondary;
            UpdateDashboardSummary();
            _dashboardBody.Invalidate();
            _grid.PerformLayout();
        }
        catch (Exception ex)
        {
            _dashboardText.Text = "统计失败：" + ex.Message;
            _dashboardText.Tag = "统计失败：" + ex.Message;
        }
        finally
        {
            _dashboardBusy = false;
        }
    }

    private void ExportIndexDashboard()
    {
        if (_dashboardData is null)
        {
            _bar.StatusText = "先展开「索引仪表盘」采样一次，再导出";
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = "Markdown 文件|*.md|所有文件|*.*",
            FileName = $"diskatlas-索引仪表盘-{DateTime.Now:yyyyMMdd-HHmmss}.md",
            InitialDirectory = Paths.DataDir,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            System.IO.File.WriteAllText(dialog.FileName, "# DiskAtlas 索引仪表盘\n\n" + _dashboardData.ToMarkdown(),
                System.Text.Encoding.UTF8);
            _shell.ShowToast("仪表盘已导出", dialog.FileName, "打开文件夹",
                () => FileOps.OpenLocation(dialog.FileName),
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, "导出失败：" + ex.Message);
        }
    }


    private void BuildRulesCard()
    {
        var card = AddCard("清理规则引擎（高级）", AppIcon.Broom, rightColumn: true);

        _rulesSummary = new SettingsDisclosureRow();
        _rulesSummary.ToggleRequested += ToggleRulesEditor;
        AddToCard(card, _rulesSummary);
        _metricActions.Add(() =>
        {
            _rulesSummary.ApplyMetrics(_scale, _shell.Theme);
            _rulesSummary.Margin = new Padding(0, 0, 0, Px(6));
        });

        // Collapsed by default: VStack skips invisible children, so the card shrinks.
        _rulesBody = new VStack
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _shell.Theme.Surface,
            Visible = false,
        };
        AddToCard(card, _rulesBody);
        _metricActions.Add(() =>
        {
            _rulesBody.Gap = Px(6);
            _rulesBody.Margin = new Padding(0);
        });

        _rulesEditor = new CodeEditorPanel();
        _rules = _rulesEditor.Editor;
        _rulesBody.Controls.Add(_rulesEditor);
        _metricActions.Add(() =>
        {
            _rulesEditor.ApplyMetrics(_scale, _shell.Theme);
            _rulesEditor.Margin = new Padding(0, 0, 0, Px(6));
        });

        _rulesStatus = CreateDescriptionLabel("规则来自本地 rules.json；保存后立即生效。");
        _rulesBody.Controls.Add(_rulesStatus);
        _metricActions.Add(() => _rulesStatus.Margin = new Padding(0, 0, 0, Px(6)));

        var ruleButtons = new SettingsButtonRow();
        AddActionButton(ruleButtons, "保存规则", () => OnSaveRules(this, EventArgs.Empty), isPrimary: true);
        AddActionButton(ruleButtons, "恢复默认规则", () =>
        {
            _rules.Text = DiskAtlas.Core.Rules.RuleEngine.Default().ToJson();
            _rulesStatus.Text = "已重置为默认规则集，点击“保存规则”即可生效。";
            UpdateRulesSummary();
            _grid.PerformLayout();
        });
        _rulesBody.Controls.Add(ruleButtons);
        _metricActions.Add(() =>
        {
            ruleButtons.ApplyMetrics(_scale, _shell.Theme);
            ruleButtons.Margin = new Padding(0);
        });

        _ruleHitSummary = CreateDescriptionLabel(string.Empty);
        _ruleHitSummary.AutoSize = false;
        _rulesBody.Controls.Add(_ruleHitSummary);
        _metricActions.Add(() => _ruleHitSummary.Margin = new Padding(0, Px(2), 0, Px(6)));
    }


    /// <summary>Destructive toggles. The only permanent delete needs a check plus a typed word.</summary>
    private void BuildCleanupCard()
    {
        var card = AddCard("清理与回收站（高级）", AppIcon.Trash, rightColumn: true);

        AddDescription(card,
            "用途清理的四个模式（项目占用 / 安装残留 / 空文件夹 / 回收站洞察）默认只读：扫描、列清单、给建议，"
            + "删除一律进回收站并记事务，可在运行日志撤销。只有下面这项例外。");

        _allowPurge = AddCheckRow(card, "允许永久删除回收站中超过门槛天数的项",
            "全应用唯一的不可撤销操作。关闭时回收站页只读；开启后仍需逐项预演清单 + 手输「永久删除」，"
            + "并会在数据目录 purge-manifests 留下清单。时间未知的回收站项永远不会被选中。");
        AddNumericRow(card, "永久删除的年龄门槛（天）：", out _purgeAge, 7, 3650, step: 1);

        var purgeButtons = AddButtonRow(card);
        AddActionButton(purgeButtons, "打开清理留痕目录", () =>
        {
            string dir = System.IO.Path.Combine(Paths.DataDir, "purge-manifests");
            try
            {
                if (!System.IO.Directory.Exists(dir))
                {
                    _bar.StatusText = "还没有清理留痕：执行过回收站永久删除后这里才会有文件";
                    return;
                }

                FileOps.Open(dir);
            }
            catch (Exception ex)
            {
                _bar.StatusText = "打开留痕目录失败：" + ex.Message;
            }
        });

        // Separate from the global ignore list; needs its own save because it applies immediately.
        AddSubsection(card, "敏感文件自查忽略目录（只影响自查报告，不影响检索与清理）");
        _privacyIgnored = new ThemedListBox { IntegralHeight = false, AutoSize = false };
        var privacyFrame = new SettingsListFrame(_privacyIgnored);
        AddToCard(card, privacyFrame);
        var privacyList = _privacyIgnored;
        _metricActions.Add(() =>
        {
            privacyList.ApplyTheme();
            FitListHeight(privacyList, 2, 5);
            privacyFrame.ApplyMetrics(_scale, _shell.Theme);
            privacyFrame.Margin = new Padding(0, 0, 0, Px(6));
        });

        var privacyButtons = AddButtonRow(card);
        AddActionButton(privacyButtons, "添加目录…", () =>
        {
            using var dialog = new FolderBrowserDialog { Description = "选择不再提示敏感自查的目录", ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            if (!_config.PrivacyIgnored.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase))
            {
                _config.PrivacyIgnored.Add(dialog.SelectedPath);
                privacyList.Items.Add(dialog.SelectedPath);
                FitListHeight(privacyList, 2, 5);
                _config.Save(Paths.ConfigFile);
                _bar.StatusText = "已加入敏感自查忽略目录并保存";
            }
        });
        AddActionButton(privacyButtons, "移除所选", () =>
        {
            string? selected = privacyList.SelectedItem?.ToString();
            if (selected is null)
            {
                _bar.StatusText = "先在列表里选中一个要恢复提示的目录";
                return;
            }

            privacyList.Items.Remove(selected);
            _config.PrivacyIgnored.RemoveAll(path => path.Equals(selected, StringComparison.OrdinalIgnoreCase));
            FitListHeight(privacyList, 2, 5);
            _config.Save(Paths.ConfigFile);
            _bar.StatusText = "已移除忽略：下次自查会重新报告该目录";
        });

        _allowPurge.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.AllowPermanentRecyclePurge = _allowPurge.Checked;
            _config.Save(Paths.ConfigFile);
            _shell.ShowToast(_allowPurge.Checked ? "已允许永久删除回收站老项" : "已关闭永久删除",
                _allowPurge.Checked
                    ? $"回收站页的「永久删除 {PurgeAgeDays()} 天前的项…」已解锁；执行前仍会列清单并要求输入确认词。"
                    : "回收站页回到只读状态：只做统计与分布，不提供任何永久删除入口。",
                null, null,
                _allowPurge.Checked ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                _allowPurge.Checked ? AppIcon.Warning : AppIcon.Check);
        };
        _purgeAge.ValueChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.RecyclePurgeAgeDays = (int)_purgeAge.Value;
            _config.Save(Paths.ConfigFile);
        };
    }

    /// <summary>Shares the clamp range with the cleanup page.</summary>
    private int PurgeAgeDays() => (int)Math.Clamp(_config.RecyclePurgeAgeDays, 1, 3650);

    /// <summary>Renders the engine's last scan statistics, or guidance when there is none.</summary>
    private void UpdateRuleHitSummary()
    {
        if (_ruleHitSummary is null || _ruleHitSummary.IsDisposed)
        {
            return;
        }

        var stats = _service.Rules?.LastScanStats;
        if (stats is null || stats.Rules.Count == 0)
        {
            _ruleHitSummary.Text = "上次扫描规则命中率：先运行一次「用途清理 → 扫描全盘」后显示各规则命中数/合计大小/评估数。";
            _ruleHitSummary.Tag = "规则命中率来自规则引擎最近一次用途清理扫描（只读统计，不额外扫描磁盘）。";
            _grid.PerformLayout();
            return;
        }

        var top = stats.Rules
            .Where(rule => rule.Hits > 0)
            .OrderByDescending(rule => rule.Bytes)
            .ThenByDescending(rule => rule.Hits)
            .Take(6)
            .ToList();
        long bytes = stats.Rules.Sum(rule => rule.Bytes);

        var lines = new List<string>
        {
            $"上次扫描 {stats.ScannedAt:MM-dd HH:mm} · 评估 {stats.EvaluatedTotal:N0} 次 · 命中 {stats.HitsTotal:N0} 项 · 合计 {Ui.FormatSize(bytes)}",
        };
        if (top.Count == 0)
        {
            lines.Add("本次扫描没有命中任何清理规则（规则集可能过于严格或索引范围为空）。");
        }
        else
        {
            foreach (var rule in top)
            {
                lines.Add($"· {rule.RuleName}：命中 {rule.Hits:N0} / 评估 {rule.Evaluated:N0} · {Ui.FormatSize(rule.Bytes)}" +
                          (rule.MetadataLimitReached ? "（元数据读取达上限，命中率可能偏低）" : string.Empty));
            }
        }

        if (!string.IsNullOrWhiteSpace(stats.MetadataNote))
        {
            lines.Add("说明：" + stats.MetadataNote);
        }

        _ruleHitSummary.Text = string.Join("\n", lines);
        _ruleHitSummary.Tag = string.Join("\n", lines) + "\n（统计来自最近一次用途清理扫描；点击「扫描全盘」更新）";
        _grid.PerformLayout();
    }


    private SettingsCard AddCard(string title, AppIcon icon, bool rightColumn)
    {
        var card = new SettingsCard
        {
            CardTitle = title,
            CardIcon = icon,
        };
        _grid.AddCard(card, rightColumn);
        return card;
    }

    private static void AddToCard(VStack card, Control control)
    {
        // VStack places children with SetBounds; docking would take the size back.
        control.Dock = DockStyle.None;
        card.Controls.Add(control);
    }

    private SettingsButtonRow AddButtonRow(SettingsCard card)
    {
        var row = new SettingsButtonRow();
        AddToCard(card, row);
        _metricActions.Add(() =>
        {
            row.ApplyMetrics(_scale, _shell.Theme);
            row.Margin = new Padding(0, 0, 0, Px(6));
        });
        return row;
    }

    private FluentButton AddActionButton(SettingsButtonRow row, string text, Action action, bool isPrimary = false)
    {
        var button = CreateButton(text, action, isPrimary);
        row.Add(button);
        return button;
    }

    private FluentButton AddBarButton(string text, Action action, bool isPrimary = false, Action<FluentButton>? assign = null)
    {
        var button = CreateButton(text, action, isPrimary);
        _bar.AddButton(button);
        assign?.Invoke(button);
        return button;
    }

    private FluentButton CreateButton(string text, Action action, bool isPrimary)
    {
        var button = new FluentButton
        {
            Text = text,
            Cursor = Cursors.Hand,
            Font = _shell.Theme.FontBody,
            Tone = isPrimary ? FluentButton.ButtonTone.Primary : FluentButton.ButtonTone.Neutral,
            Margin = new Padding(0),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private Label CreateDescriptionLabel(string text)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = false,
            UseMnemonic = false,
            Font = _shell.Theme.FontCaption,
            ForeColor = _shell.Theme.TextSecondary,
            BackColor = _shell.Theme.Surface,
        };
        _secondaryLabels.Add(label);
        return label;
    }

    private Label AddDescription(SettingsCard card, string text)
    {
        var label = CreateDescriptionLabel(text);
        AddToCard(card, label);
        _metricActions.Add(() => label.Margin = new Padding(0, 0, 0, Px(6)));
        return label;
    }

    /// <summary>Subsection title; the first one gets no top margin.</summary>
    private Label AddSubsection(SettingsCard card, string text)
    {
        bool first = card.Controls.Count == 0;
        var label = new Label
        {
            Text = text,
            AutoSize = false,
            UseMnemonic = false,
            Font = _shell.Theme.FontCaption,
            ForeColor = _shell.Theme.TextSecondary,
            BackColor = _shell.Theme.Surface,
        };
        AddToCard(card, label);
        _secondaryLabels.Add(label);
        _metricActions.Add(() => label.Margin = new Padding(0, first ? 0 : Px(2), 0, 0));
        return label;
    }

    /// <summary>Label plus numeric box; the width leaves room for the widest value with separators.</summary>
    private void AddNumericRow(SettingsCard card, string labelText, out ThemedNumericBox numeric,
        decimal min, decimal max, decimal? step = null)
    {
        var field = new ThemedNumericBox
        {
            Minimum = min,
            Maximum = max,
            ThousandsSeparator = true,
            Font = _shell.Theme.FontBody,
            TextAlign = HorizontalAlignment.Right,
            Margin = new Padding(0),
            AccessibleName = labelText.TrimEnd('：', ':'),
        };
        if (step is not null)
        {
            field.Increment = step.Value;
        }

        ThemedNumericBox control = field;
        FitNumeric(control);
        control.ValueChanged += (_, _) => FitNumeric(control);
        control.HandleCreated += (_, _) => FitNumeric(control);

        var row = new SettingsFieldRow(labelText, control);
        AddToCard(card, row);
        _metricActions.Add(() =>
        {
            control.Font = _shell.Theme.FontBody;
            control.Height = NightCommandChrome.RowHeight(Px(34),Px(10),_shell.Theme);
            control.ApplyTheme();
            FitNumeric(control);
            row.ApplyMetrics(_scale, _shell.Theme);
            row.Margin = new Padding(0, 0, 0, Px(6));
        });

        numeric = control;
    }

    private void FitNumeric(ThemedNumericBox numeric)
    {
        int current = Ui.MeasureWidth(numeric.Value.ToString("N0"), numeric.Font);
        int widest = Ui.MeasureWidth(numeric.Maximum.ToString("N0"), numeric.Font);
        // Use the control's own padding plus the stepper width instead of a fixed constant.
        int width = Math.Max(Px(110), Math.Max(current, widest) + numeric.TextChromeWidth);
        if (numeric.Width != width)
        {
            numeric.Width = width;
        }
    }

    private void AddComboRow(SettingsCard card, string labelText, out ComboBox combo, params string[] items)
    {
        var themed = new ThemedComboBox
        {
            AccessibleName=labelText,
            Font = _shell.Theme.FontBody,
            Margin = new Padding(0),
        };
        themed.Items.AddRange(items);
        themed.FitToContent();

        var row = new SettingsFieldRow(labelText, themed);
        AddToCard(card, row);
        _metricActions.Add(() =>
        {
            themed.Font = _shell.Theme.FontBody;
            themed.FitToContent();
            themed.SetCommandHeight(NightCommandChrome.RowHeight(Px(34),Px(10),_shell.Theme));
            row.ApplyMetrics(_scale, _shell.Theme);
            row.Margin = new Padding(0, 0, 0, Px(6));
        });

        combo = themed;
    }

    private ThemedCheckBox AddCheckRow(SettingsCard card, string label, string? description = null)
    {
        var theme = _shell.Theme;
        var row = new VStack
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = theme.Surface,
        };

        var check = new ThemedCheckBox
        {
            Text = label,
            AutoSize = false,
            BackColor = theme.Surface,
            Margin = new Padding(0),
        };
        row.Controls.Add(check);

        Label? descriptionLabel = null;
        if (description is not null)
        {
            descriptionLabel = new Label
            {
                Text = description,
                AutoSize = false,
                UseMnemonic = false,
                Font = theme.FontCaption,
                ForeColor = theme.TextSecondary,
                BackColor = theme.Surface,
                Margin = new Padding(0),
            };
            row.Controls.Add(descriptionLabel);
            _secondaryLabels.Add(descriptionLabel);
        }

        AddToCard(card, row);
        _metricActions.Add(() =>
        {
            row.Gap = Px(2);
            row.Margin = new Padding(0, 0, 0, Px(6));
            row.BackColor = _shell.Theme.Surface;
            check.BackColor = _shell.Theme.Surface;
            check.Font = _shell.Theme.FontBody;
            check.Height = Math.Max(Px(26), Ui.LineHeight(_shell.Theme.FontBody, Px(8)));
            check.FitToContent();
            if (descriptionLabel is not null)
            {
                descriptionLabel.BackColor = _shell.Theme.Surface;
                descriptionLabel.Font = _shell.Theme.FontCaption;
            }

            row.PerformLayout();
        });

        return check;
    }

    private void AddListSection(SettingsCard card, string title, out ThemedListBox list,
        List<string> boundList, int maxRows)
    {
        AddSubsection(card, title);

        list = new ThemedListBox
        {
            IntegralHeight = false,
            AutoSize = false,
        };
        var target = list;   // out parameters cannot be captured by a lambda
        var frame = new SettingsListFrame(target);
        AddToCard(card, frame);
        _metricActions.Add(() =>
        {
            target.ApplyTheme();
            FitListHeight(target, 2, maxRows);
            frame.ApplyMetrics(_scale, _shell.Theme);
            frame.Margin = new Padding(0, 0, 0, Px(6));
        });

        var buttons = AddButtonRow(card);
        AddActionButton(buttons, "添加目录…", () => AddPath(target, boundList, maxRows));
        AddActionButton(buttons, "移除所选", () => RemovePath(target, boundList, maxRows));
    }


    private void LoadState()
    {
        // Load-time suppression: programmatic assignment must not save config, toggle timers or themes.
        _loading = true;
        try
        {
            LoadStateCore();
        }
        finally
        {
            _loading = false;
        }
    }

    private void LoadStateCore()
    {
        _autoStart.Checked = _config.AutoStart;
        _minimizeToTray.Checked = _config.MinimizeToTray;
        _aiSearchOtherFixedDrives.Checked = _config.AiSearchOtherFixedDrives;
        _backgroundAutoRefresh.Checked = _config.BackgroundAutoRefresh;
        _hotkey.SetValueSilently(_config.GlobalHotkey);
        UpdateHotkeyStatus();
        _floatingEnabled.Checked = _config.FloatingWindowEnabled;
        _floatingTopMost.Checked = _config.FloatingWindowTopMost;
        _floatingBadge.Checked = _config.FloatingBadgeEnabled;
        _opacity.Value = ClampToControl(_opacity, _config.FloatingWindowOpacity);
        // Clamp stored values and remember to toast once the handle exists.
        _opacityClampedOnLoad = _config.FloatingWindowOpacity < (int)_opacity.Minimum ||
                                _config.FloatingWindowOpacity > (int)_opacity.Maximum;
        _theme.SelectedIndex = _config.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };
        _maxMft.Value = ClampToControl(_maxMft, _config.MaxMftRecords);
        _enableUsnSync.Checked = _config.EnableUsnSync;
        _syncInterval.Value = ClampToControl(_syncInterval, _config.SyncIntervalMs);
        _maxResults.Value = ClampToControl(_maxResults, NormalizeMaxResults(_config.MaxResults));
        _debounce.Value = ClampToControl(_debounce, _config.DebounceMs);
        _showHidden.Checked = _config.ShowHiddenFiles;
        _showSystem.Checked = _config.ShowSystemFiles;
        _chineseAssist.Checked = _config.ChineseSearchAssist;
        _allowPurge.Checked = _config.AllowPermanentRecyclePurge;
        _rowColoring.Checked = _config.RowColoring;
        _purgeAge.Value = ClampToControl(_purgeAge, _config.RecyclePurgeAgeDays);

        RefreshDataDirLabels();

        ReloadVolumes();

        Bind(_excluded, _config.ExcludedDirectories, 2, 6);
        Bind(_included, _config.IncludeDirectories, 2, 6);
        Bind(_ignored, _config.IgnorePaths, 2, 6);
        Bind(_privacyIgnored, _config.PrivacyIgnored, 2, 5);

        UpdateRuleHitSummary();

        try
        {
            _rules.Text = DiskAtlas.Core.Rules.RuleEngine.Default().ToJson();
        }
        catch (Exception ex)
        {
            _rules.Text = "{}";
            _rulesStatus.Text = "载入默认规则失败：" + ex.Message;
        }

        _maxResultsHint.Text = $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。";
        _maxResultsHintWarning = false;
        UpdateRulesSummary();
    }

    /// <summary>Refreshes the drives on entry; they may have been plugged or removed.</summary>
    public void ReloadVolumes()
    {
        var previous = _volumes.SelectedItems.OfType<VolumesBindingData>()
            .Select(v => v.Volume.Root)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool hadSelection = previous.Count > 0;

        _volumes.BeginUpdate();
        try
        {
            _volumes.Items.Clear();
            foreach (var volume in _service.VolumeStates())
            {
                string kind = volume.IsFixed ? "[固定盘]" : volume.IsRemovable ? "[移动盘]" : volume.IsNetwork ? "[网络盘]" : "[其他]";
                var entry = new VolumesBindingData(kind, volume);
                int index = _volumes.Items.Add(entry);
                bool selected = hadSelection
                    ? previous.Contains(volume.Root)
                    : _config.Volumes.Contains(volume.Root, StringComparer.OrdinalIgnoreCase);
                if (selected)
                {
                    _volumes.SetSelected(index, true);
                }
            }
        }
        finally
        {
            _volumes.EndUpdate();
        }

        UpdateRuleHitSummary();

        FitListHeight(_volumes, 2, 8);
        _volumesEmptyHint.Visible = _volumes.Items.Count == 0;
    }

    private static decimal ClampToControl(ThemedNumericBox control, int value) =>
        Math.Clamp((decimal)value, control.Minimum, control.Maximum);

    private static string AccessText(Core.VolumeInfo volume) => volume.Access switch
    {
        Core.VolumeAccess.Full => "USN/MFT 全量索引",
        Core.VolumeAccess.Limited => "受限索引",
        Core.VolumeAccess.Degraded => "目录扫描降级",
        Core.VolumeAccess.NoPermission => "无权限",
        Core.VolumeAccess.Unsupported => "文件系统不支持",
        _ => "未知状态",
    };

    private sealed class VolumesBindingData
    {
        public VolumesBindingData(string kind, Core.VolumeInfo volume)
        {
            Kind = kind;
            Volume = volume;
        }

        private string Kind { get; }

        public Core.VolumeInfo Volume { get; }

        public override string ToString() => $"{Kind} {Volume.Root} ({Volume.FileSystem}) — {AccessText(Volume)}";
    }

    private void Bind(ThemedListBox list, System.Collections.IEnumerable items, int minRows, int maxRows)
    {
        list.Items.Clear();
        foreach (var item in items)
        {
            list.Items.Add(item?.ToString() ?? string.Empty);
        }

        FitListHeight(list, minRows, maxRows);
    }

    /// <summary>Height follows the item count between min and max rows; empty keeps min rows.</summary>
    private void FitListHeight(ThemedListBox list, int minRows, int maxRows)
    {
        int rowHeight = Math.Max(1, list.ItemHeight);
        int rows = Math.Clamp(list.Items.Count, minRows, maxRows);
        int height = rows * rowHeight + Px(4);
        if (list.Height != height)
        {
            list.Height = height;
        }
    }

    private void AddPath(ThemedListBox list, List<string> target, int maxRows)
    {
        using var dialog = new FolderBrowserDialog { Description = "选择目录", ShowNewFolderButton = false };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        if (!target.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase))
        {
            target.Add(dialog.SelectedPath);
            list.Items.Add(dialog.SelectedPath);
            FitListHeight(list, 2, maxRows);
        }
    }

    private void RemovePath(ThemedListBox list, List<string> target, int maxRows)
    {
        var selected = list.SelectedItem?.ToString();
        if (selected is null) return;
        list.Items.Remove(selected);
        target.RemoveAll(p => p.Equals(selected, StringComparison.OrdinalIgnoreCase));
        FitListHeight(list, 2, maxRows);
    }


    public const int MinResults = AppConfig.MinMaxResults;
    public const int MaxResultsCeiling = AppConfig.MaxMaxResults;

    public static int NormalizeMaxResults(int value) => AppConfig.NormalizeMaxResults(value);

    /// <summary>The control's range is wider than the allowed steps, so write the normalized value back.</summary>
    private void CommitMaxResults()
    {
        int requested = (int)_maxResults.Value;
        int normalized = NormalizeMaxResults(requested);

        if (normalized != requested || _maxResults.Value != normalized)
        {
            _maxResults.Value = normalized;
            _maxResultsHintWarning = true;
            _maxResultsHint.Text = $"已按边界校正为 {normalized:N0}（允许范围 {MinResults:N0} ~ {MaxResultsCeiling:N0}）";
        }
        else
        {
            _maxResultsHintWarning = false;
            _maxResultsHint.Text = $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。";
        }

        _maxResultsHint.ForeColor = _maxResultsHintWarning ? _shell.Theme.Warning : _shell.Theme.TextSecondary;

        // Text changes do not resize the parent, so re-layout or a long hint stays clipped.
        _grid.PerformLayout();

        if (_config.MaxResults != normalized)
        {
            _config.MaxResults = normalized;
            _shell.SaveConfig();
            _shell.ApplyMaxResultsChanged();
        }
    }


    private void OnExportConfig(object? sender, EventArgs e)
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "DiskAtlas 配置文件|*.json|所有文件|*.*",
            FileName = "diskatlas-config.json",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            SaveSettings();
            _config.Export(dialog.FileName);
            _shell.ShowToast("配置已导出", dialog.FileName,
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, "导出配置失败：" + ex.Message);
        }
    }

    private void OnImportConfig(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "DiskAtlas 配置文件|*.json|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var imported = Infra.AppConfig.Import(dialog.FileName);
            _shell.ReplaceConfig(imported);
            LoadState();
            _grid.PerformLayout();
            _shell.ShowToast("配置已导入", "全部配置项已生效并保存。",
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, "导入配置失败：" + ex.Message);
        }
    }

    private void OnSaveAndRebuild(object? sender, EventArgs e)
    {
        try
        {
            SaveSettings();
            _config.Volumes.Clear();
            foreach (var item in _volumes.SelectedItems)
            {
                if (item is VolumesBindingData entry)
                {
                    _config.Volumes.Add(entry.Volume.Root);
                }
            }

            Infra.AutoStart.Set(_config.AutoStart);
            _shell.SaveConfig();
            _shell.ShowToast("设置已保存", "正在后台重建索引，期间检索仍可使用。",
                null, null, ToastWindow.ToastAccent.Primary, AppIcon.Refresh);
            _ = _service.RebuildAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, "保存失败：" + ex.Message);
        }
    }

    private void OnSaveRules(object? sender, EventArgs e)
    {
        try
        {
            var set = DiskAtlas.Core.Rules.RuleSet.FromJson(_rules.Text);
            _service.Rules = new DiskAtlas.Core.Rules.RuleEngine(set);
            _config.Save(Paths.ConfigFile);
            File.WriteAllText(Paths.RulesFile, set.ToJson());
            _rulesStatus.Text = $"已生效：包含 {set.Rules.Count} 条清理规则、{set.ProtectedPaths.Count} 个系统保护目录。";
            UpdateRulesSummary();
            _grid.PerformLayout();
            _service.Operations.Record("保存规则", _service.Rules.Rules.Rules.Count + " 条规则", "成功");
            _shell.ShowToast("规则已保存", "规则引擎配置已更新并持久化保存。",
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            _rulesStatus.Text = "规则解析失败：" + ex.Message;
            _grid.PerformLayout();
            Ui.ShowError(this, "规则 JSON 解析失败：" + ex.Message);
        }
    }

    private void ToggleRulesEditor()
    {
        bool expand = !_rulesBody.Visible;
        _rulesBody.Visible = expand;
        _rulesSummary.Expanded = expand;
        UpdateRulesSummary();
        _grid.PerformLayout();

        if (expand && IsHandleCreated)
        {
            // Scroll the editor into view after expanding.
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && _rulesBody.Visible)
                    {
                        _scroll.ScrollControlIntoView(_rulesEditor);
                    }
                }));
            }
            catch
            {
            }
        }
    }

    private void UpdateRulesSummary()
    {
        int count = _service.Rules?.Rules?.Rules?.Count ?? 0;
        bool expanded = _rulesBody.Visible;
        _rulesSummary.Expanded = expanded;
        _rulesSummary.Summary = $"规则引擎 · 已生效 {count} 条规则 · {(expanded ? "收起编辑器" : "展开编辑器")}";
        _rulesSummary.Invalidate();
    }

    /// <summary>Pushes the toggle to the engine and requeries the visible pages.</summary>
    private void OnVisibilityChanged()
    {
        if (_loading)
        {
            return;
        }

        _config.ShowHiddenFiles = _showHidden.Checked;
        _config.ShowSystemFiles = _showSystem.Checked;
        _shell.ApplyVisibilityChanged();
        _shell.SaveConfig();
    }

    public void SaveSettings()
    {
        _config.AutoStart = _autoStart.Checked;
        _config.MinimizeToTray = _minimizeToTray.Checked;
        _config.FloatingWindowEnabled = _floatingEnabled.Checked;
        _config.FloatingWindowTopMost = _floatingTopMost.Checked;
        _config.FloatingBadgeEnabled = _floatingBadge.Checked;
        _config.FloatingWindowOpacity = (int)_opacity.Value;
        _config.MaxMftRecords = (int)_maxMft.Value;
        _config.EnableUsnSync = _enableUsnSync.Checked;
        if (_config.EnableUsnSync) _service.StartSyncTimer();
        else _service.StopSyncTimer();
        _config.SyncIntervalMs = (int)_syncInterval.Value;
        _config.MaxResults = NormalizeMaxResults((int)_maxResults.Value);
        _config.DebounceMs = (int)_debounce.Value;
        _config.ShowHiddenFiles = _showHidden.Checked;
        _config.ShowSystemFiles = _showSystem.Checked;
        _config.ChineseSearchAssist = _chineseAssist.Checked;
    }


    public void ApplyTheme()
    {
        var theme = _shell.Theme;
        // The caption can change the preference while this page is open. Reflect only
        // the theme selector: never reload or discard the user's other pending edits.
        int which = _shell.Config.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };
        if (_theme.Items.Count >= 3 && _theme.SelectedIndex != which)
        {
            bool oldLoading = _loading; _loading = true;
            try { _theme.SelectedIndex = which; } finally { _loading = oldLoading; }
        }
        BackColor = theme.Background;
        Font = theme.FontBody;

        _header.BackColor = theme.Background;
        _header.FitToTheme();

        _scroll.BackColor = theme.Background;
        _grid.BackColor = theme.Background;
        _bar.BackColor = theme.Surface;

        foreach (var card in _grid.Cards)
        {
            card.BackColor = theme.Surface;
            ThemeCardSubtree(card, theme);
            card.Invalidate(true);
        }

        foreach (var label in _primaryLabels)
        {
            label.ForeColor = theme.TextPrimary;
            label.BackColor = theme.Surface;
        }

        foreach (var label in _secondaryLabels)
        {
            label.ForeColor = theme.TextSecondary;
            label.BackColor = theme.Surface;
        }

        _volumes.ApplyTheme();
        _excluded.ApplyTheme();
        _included.ApplyTheme();
        _ignored.ApplyTheme();
        _columns.ApplyTheme();
        _hotkey.ApplyTheme(theme);
        _rulesEditor.ApplyMetrics(_scale, theme);
        _volumesEmptyHint.ForeColor = theme.TextMuted;
        _maxResultsHint.ForeColor = _maxResultsHintWarning ? theme.Warning : theme.TextSecondary;

        // DeviceDpi reads 96 before the handle exists; re-measure on handle creation, DPI or theme change.
        if (!_metricsApplied || DeviceDpi != _lastDpi)
        {
            RunMetrics();
        }
        else
        {
            UpdatePhaseVisuals();
            Invalidate(true);
        }
    }

    private void ThemeCardSubtree(Control root, Theme theme)
    {
        foreach (Control child in root.Controls)
        {
            switch (child)
            {
                case SettingsCard card:
                    card.BackColor = theme.Surface;
                    ThemeCardSubtree(card, theme);
                    break;
                case VStack stack:
                    stack.BackColor = theme.Surface;
                    ThemeCardSubtree(stack, theme);
                    break;
                case SettingsFieldRow row:
                    row.BackColor = theme.Surface;
                    row.Caption.ForeColor = theme.TextPrimary;
                    row.Caption.BackColor = theme.Surface;
                    ThemeCardSubtree(row, theme);
                    break;
                case SettingsButtonRow row:
                    row.BackColor = theme.Surface;
                    break;
                case SettingsDisclosureRow row:
                    row.BackColor = theme.Surface;
                    row.Invalidate();
                    break;
                case CodeEditorPanel editor:
                    editor.BackColor = theme.SecondarySurface;
                    editor.Editor.BackColor = theme.SecondarySurface;
                    editor.Editor.ForeColor = theme.TextPrimary;
                    editor.Invalidate();
                    break;
                case ThemedListBox list:
                    list.ApplyTheme();
                    break;
                case ThemedNumericBox numeric:
                    numeric.ApplyTheme();
                    break;
                case SettingsListFrame frame:
                    frame.BackColor = theme.Surface;
                    frame.Invalidate();
                    ThemeCardSubtree(frame, theme);
                    break;
                case ColumnToggleList columns:
                    columns.ApplyTheme();
                    break;
                default:
                    ThemeCardSubtree(child, theme);
                    break;
            }
        }
    }

    /// <summary>Re-runs every DPI-dependent measure; idempotent. Handle, DPI and theme changes call it.</summary>
    private void RunMetrics()
    {
        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        _scale = SettingsScale.FromDpi(dpi);
        _lastDpi = dpi;
        _metricsApplied = true;
        var theme = _shell.Theme;

        Font = theme.FontBody;

        // Horizontal padding is a page-level alignment line; only vertical metrics scale with DPI.
        _header.Padding = new Padding(18, Px(12), 18, Px(6));
        _header.FitToTheme();

        _scroll.Padding = new Padding(16, Px(8), 16, Px(72));
        _scroll.BackColor = theme.Background;

        _grid.BackColor = theme.Background;
        // AutoScroll ignores Padding, so the bottom slack must come from the content height.
        _grid.BottomGap = Px(72);
        _grid.ApplyMetrics(_scale);

        foreach (var card in _grid.Cards)
        {
            card.ApplyMetrics(_scale);
        }

        foreach (var action in _metricActions)
        {
            action();
        }

        _bar.ApplyMetrics(_scale, theme);
        UpdateRulesSummary();
        UpdatePhaseVisuals();

        _grid.PerformLayout();
        _scroll.PerformLayout();
        Invalidate(true);
    }

    private int Px(int baseline) => SettingsScale.Px(_scale, baseline);

    private static bool IsBuildPhase(IndexPhase phase) =>
        phase is IndexPhase.Building or IndexPhase.Rebuilding or IndexPhase.DegradedScanning;

    private string ProgressText() =>
        _service.ProgressIndeterminate ? "扫描中…" : $"进度 {_service.Progress * 100.0:0.0}%";

    /// <summary>Drives the header capsule, the rebuild button and the footer text from the index stage.</summary>
    private void UpdatePhaseVisuals()
    {
        var theme = _shell.Theme;
        var phase = _service.Phase;
        bool running = IsBuildPhase(phase);
        long nodes = _service.Engine.TotalNodes;

        if (_service.Paused)
        {
            _header.Meta = $"● 索引已暂停 · {nodes:N0} 项";
            _header.MetaColor = theme.Warning;
        }
        else if (running)
        {
            _header.Meta = $"● {_service.Status} · {ProgressText()}";
            _header.MetaColor = theme.Primary;
        }
        else if (phase == IndexPhase.Syncing)
        {
            _header.Meta = $"● 正在同步 · {nodes:N0} 项";
            _header.MetaColor = theme.Primary;
        }
        else if (nodes > 0)
        {
            _header.Meta = $"● 索引就绪 · {nodes:N0} 项";
            _header.MetaColor = theme.Success;
        }
        else
        {
            string status = string.IsNullOrWhiteSpace(_service.Status) ? "准备索引" : _service.Status;
            _header.Meta = $"● {status}";
            _header.MetaColor = theme.TextMuted;
        }

        _reindex.Enabled = !running;
        _cancelReindex.Enabled = running;
        _reindex.Text = running ? "重建中…" : "重新索引";
        _reindex.Invalidate();

        // Disable save-and-rebuild while rebuilding; cancel stays enabled.
        if (_saveRebuildButton.Enabled == running)
        {
            _saveRebuildButton.Enabled = !running;
            _saveRebuildButton.Invalidate();
        }
        _reindexStatus.Text = running
            ? $"{_service.Status} · {ProgressText()}"
            : "重建会重新读取各卷 MFT / USN 并覆盖本地索引，期间检索仍可使用。";
        _reindexStatus.ForeColor = running ? theme.Primary : theme.TextSecondary;

        _bar.StatusColor = running ? theme.Primary : Color.Empty;
        _bar.StatusText = running
            ? $"正在重建索引 · {ProgressText()}"
            : "设置改动即时生效并自动保存";

        // Footer text length changes its wrapped height, so re-layout explicitly.
        _grid.PerformLayout();
    }
}
