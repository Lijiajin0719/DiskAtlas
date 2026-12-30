using DiskAtlas.Core;
using DiskAtlas.Core.Content;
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
    private ComboBox _language = new();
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
    private CheckBox _contentIndexEnabled = new();
    private CheckBox _contentAutoSync = new();
    private CheckBox _contentOcr = new();
    private FluentButton _contentTypePicker = null!;
    private Label _contentIndexStatus = null!;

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
        _service.Content.StatusChanged += OnContentStatus;
        Disposed += (_, _) =>
        {
            _service.PhaseChanged -= OnIndexPhaseChanged;
            _service.Content.StatusChanged -= OnContentStatus;
        };
    }

    private void OnContentStatus(string text)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke((Action)(() =>
            {
                if (!IsDisposed)
                {
                    _contentIndexStatus.Text = text;
                }
            }));
        }
        catch (InvalidOperationException)
        {
        }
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
                        _shell.ShowToast(L10n.T("不透明度已调整", "Opacity adjusted"),
                            (L10n.IsEnglish ?
                                $"{saved}% is outside the 50–100% range. Opacity is now {effective}%." :
                                $"保存值 {saved}% 超出允许范围，已按 {effective}% 生效（允许 50–100%）。"));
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
            Ui.ShowInfo(this, L10n.T("索引任务已在进行中，请等待完成或点“取消重建”。",
                "Indexing is in progress. Wait for it to finish or select Cancel rebuild."));
            return;
        }

        SaveSettings();
        _shell.SaveConfig();
        _shell.Rebuild();
        _service.Operations.Record(L10n.T("重新索引", "Rebuild index"),
            L10n.T($"{_service.Engine.VolumeCount} 个卷", $"Volumes: {_service.Engine.VolumeCount}"), L10n.T("已启动", "Started"));
    }


    private void BuildLayout()
    {
        SuspendLayout();

        _header.Dock = DockStyle.Top;
        _header.Title = L10n.T("索引与设置", "Settings");
        _header.Subtitle = L10n.T("设置索引范围、检索行为、界面语言、悬浮窗与清理规则",
            "Indexing, search, language, appearance and cleanup");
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

        AddBarButton(L10n.T("暂停 / 恢复索引", "Pause / resume"), () =>
        {
            _service.Paused = !_service.Paused;
            _shell.RefreshTray();
            _shell.ShowToast(_service.Paused ? L10n.T("索引已暂停", "Indexing paused") : L10n.T("索引已恢复", "Indexing resumed"),
                _service.Paused ? L10n.T("后台索引与增量同步已停止，可随时恢复。",
                    "Background indexing and updates are paused. Resume at any time.") : L10n.T("后台索引与增量同步继续运行。", "Background indexing and updates have resumed."),
                null, null,
                _service.Paused ? ToastWindow.ToastAccent.Warning : ToastWindow.ToastAccent.Success,
                _service.Paused ? AppIcon.Info : AppIcon.Check);
        });
        AddBarButton(L10n.T("立即保存索引", "Save index"), async () =>
        {
            if (!await _service.SaveIndexFromUiAsync()) return;
            _shell.ShowToast(L10n.T("索引已立即保存", "Index saved"), L10n.T("已写入本地磁盘，下次启动直接加载。", "DiskAtlas will load the saved index on startup."),
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        });
        AddBarButton(L10n.T("保存并重建索引", "Save and rebuild"), () => OnSaveAndRebuild(this, EventArgs.Empty), isPrimary: true,
            assign: button => _saveRebuildButton = button);

        ResumeLayout(false);
    }


    private void BuildIndexCard()
    {
        var card = AddCard(L10n.T("索引范围", "Index scope"), AppIcon.Disk, rightColumn: false);

        AddDescription(card,
            L10n.T("勾选参与索引的卷；固定磁盘优先使用 MFT / USN 全量索引，非 NTFS 卷自动降级为目录扫描。",
                "Select drives to index. DiskAtlas uses MFT/USN on fixed NTFS drives and scans folders on other file systems."));

        _volumes.SelectionMode = SelectionMode.MultiExtended;
        _volumes.AccessibleName = L10n.T("参与索引的卷", "Drives selected for indexing");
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
        _volumesEmptyHint = CreateDescriptionLabel(L10n.T("未发现可索引的卷：请确认磁盘已连接，或应用是否具备读取权限。",
            "No drives available. Check the connection and read permissions."));
        _volumesEmptyHint.Visible = false;
        AddToCard(card, _volumesEmptyHint);
        _metricActions.Add(() => _volumesEmptyHint.Margin = new Padding(0, 0, 0, Px(6)));

        var volumeButtons = AddButtonRow(card);
        AddActionButton(volumeButtons, L10n.T("全选固定磁盘", "Select fixed drives"), () =>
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
        AddActionButton(volumeButtons, L10n.T("清空选择", "Clear selection"), () => _volumes.ClearSelected());

        AddNumericRow(card, L10n.T("MFT 最大索引记录数（条）：", "MFT record limit:"), out _maxMft, 10_000, 8_000_000);

        _enableUsnSync = AddCheckRow(card, L10n.T("启用后台自动增量同步", "Sync changes in the background"),
            L10n.T("实时追踪文件变动；关闭后零后台开销。",
                "Track file changes as they happen. Turn this off to stop background updates."));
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

        AddNumericRow(card, L10n.T("增量同步轮询间隔（毫秒）：", "Sync interval (ms):"), out _syncInterval, 500, 60_000);

        var reindexRow = AddButtonRow(card);
        _reindex = AddActionButton(reindexRow, L10n.T("重新索引", "Rebuild index"), StartReindex, isPrimary: true);
        _cancelReindex = AddActionButton(reindexRow, L10n.T("取消重建", "Cancel rebuild"), () => _shell.CancelRunningBuild());
        _cancelReindex.Enabled = false;

        _reindexStatus = CreateDescriptionLabel(L10n.T("重建会重新读取各卷 MFT / USN 并覆盖本地索引，期间检索仍可使用。",
            "Rebuilding replaces the saved index. You can still search while it runs."));
        AddToCard(card, _reindexStatus);
        _metricActions.Add(() => _reindexStatus.Margin = new Padding(0, 0, 0, 0));
    }


    private void BuildPathFilterCard()
    {
        var card = AddCard(L10n.T("目录排除与过滤", "Folder filters"), AppIcon.Filter, rightColumn: false);

        AddListSection(card, L10n.T("排除目录（不建立索引，不出现在结果中）", "Exclude from indexing and search"), out _excluded,
            _config.ExcludedDirectories, maxRows: 6);
        AddListSection(card, L10n.T("手动索引目录（针对非 NTFS / U 盘 / 网络驱动器）", "Index manually (USB, network or non-NTFS)"), out _included,
            _config.IncludeDirectories, maxRows: 6);
        AddListSection(card, L10n.T("全局忽略列表（检索与清理建议均跳过）", "Ignore in search and cleanup suggestions"), out _ignored,
            _config.IgnorePaths, maxRows: 6);
    }


    private void BuildSearchCard()
    {
        var card = AddCard(L10n.T("检索控制与结果", "Search results"), AppIcon.Search, rightColumn: false);

        AddNumericRow(card, L10n.T("最大检索结果数：", "Result limit:"), out _maxResults, MinResults, MaxResultsCeiling, 10_000m);

        _maxResultsHint = CreateDescriptionLabel(
            (L10n.IsEnglish ?
                $"Enter {MinResults:N0}–{MaxResultsCeiling:N0}. Changes apply immediately." :
                $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。"));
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

        AddNumericRow(card, L10n.T("实时输入防抖（毫秒）：", "Typing delay (ms):"), out _debounce, 0, 2000);

        _showHidden = AddCheckRow(card, L10n.T("显示隐藏文件 / 隐藏目录", "Show hidden files and folders"));
        _showSystem = AddCheckRow(card, L10n.T("显示系统文件 / 系统保护对象", "Show system and protected files"));
        _showHidden.CheckedChanged += (_, _) => OnVisibilityChanged();
        _showSystem.CheckedChanged += (_, _) => OnVisibilityChanged();

        _chineseAssist = AddCheckRow(card, L10n.T("中文增强检索（拼音首字母 / 简繁互通 / 英文词形）", "Match pinyin initials and word variants"),
            L10n.T("默认开启：拼音首字母、简繁写法、英文词形会补充命中；关闭后只做字面匹配。检索页状态行会提示补充结果条数。",
                "Also match simplified and traditional Chinese and English word forms. The search status shows extra matches. Turn off for literal matches only."));
        var tagsRow = AddButtonRow(card);
        AddActionButton(tagsRow, L10n.T("管理标签…", "Manage tags…"), () =>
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

        _rowColoring = AddCheckRow(card, L10n.T("结果行条件着色", "Color rows by rule"),
            L10n.T("按自定义条件给结果行染浅色底（条件复用检索语法：size:/ext:/path:/tag: 等）。",
                "Highlight rows using search filters such as size:, ext:, path: or tag:. ")
            + L10n.T("只在可见行渲染时判定，不影响排序与结果集；默认关闭。",
                "Only visible rows are checked. Sorting and results stay the same. Off by default."));
        var colorRuleButtons = AddButtonRow(card);
        AddActionButton(colorRuleButtons, L10n.T("着色规则…", "Color rules…"), () =>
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

        _contentIndexEnabled = AddCheckRow(card, L10n.T("启用全文搜索文字索引", "Enable full-text content index"),
            L10n.T("“全文搜索”页使用独立的内容索引（复用文件索引的名称/路径，只额外保存正文与词条）；关闭后该页不读取也不建立文字索引。",
                "The Full-text search page uses a content index (names and paths come from the file index; only text and terms are stored). Turn off to disable it."));
        _contentAutoSync = AddCheckRow(card, L10n.T("自动同步文字索引", "Sync text index automatically"),
            L10n.T("进入全文搜索时按文件索引的变更增量同步文字索引。", "Incrementally sync the text index when opening Full-text search."));
        _contentOcr = AddCheckRow(card, L10n.T("OCR 识别图片和扫描 PDF", "OCR images and scanned PDFs"),
            L10n.T("在本机识别图片、扫描 PDF 和部分 Office 文档内的嵌入图片。请在文件类型中勾选要识别的格式。",
                "Recognize images, scanned PDFs and supported embedded images in Office files locally. Select the formats to recognize in File types."));
        var typeButtons = AddButtonRow(card);
        _contentTypePicker = AddActionButton(typeButtons, "", OpenContentTypePicker);
        _contentTypePicker.Name = "SettingsFullTextFileTypes";
        _contentTypePicker.AccessibleDescription = L10n.T("打开全文搜索文件类型选择窗口。", "Open the full-text file type selector.");
        RefreshContentTypeSummary();
        var contentButtons = AddButtonRow(card);
        _contentIndexStatus = CreateDescriptionLabel(L10n.T("文字索引：按需建立。", "Text index: built on demand."));
        AddToCard(card, _contentIndexStatus);
        _metricActions.Add(() => _contentIndexStatus.Margin = new Padding(0, 0, 0, Px(6)));
        _contentIndexStatus.Text = L10n.T($"当前：{_service.Content.IndexedDocs} 个文档 · {_service.Content.IndexedBytes / 1024.0 / 1024.0:0.0} MB",
            $"Current: {_service.Content.IndexedDocs} docs · {_service.Content.IndexedBytes / 1024.0 / 1024.0:0.0} MB");
        AddActionButton(contentButtons, L10n.T("重建文字索引", "Rebuild text index"), () =>
        {
            var job = _service.BeginRebuild(RebuildKind.Text);
            if (job == null)
            {
                _contentIndexStatus.Text = L10n.T("已有索引任务正在运行。", "An index job is already running.");
                return;
            }
            _contentIndexStatus.Text = L10n.T("正在重建文字索引…", "Rebuilding text index…");
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await job.Completion;
                    if (IsDisposed) return;
                    BeginInvoke((Action)(() =>
                    {
                        if (!IsDisposed) _contentIndexStatus.Text = result.Detail;
                    }));
                }
                catch (Exception ex)
                {
                    if (!IsDisposed)
                        try { BeginInvoke((Action)(() => { if (!IsDisposed) _contentIndexStatus.Text = L10n.T("重建失败：", "Rebuild failed: ") + ex.Message; })); } catch { }
                }
            });
        });
        _contentIndexEnabled.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.ContentIndexEnabled = _contentIndexEnabled.Checked;
            _config.Save(Paths.ConfigFile);
        };
        _contentAutoSync.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.ContentIndexAutoSync = _contentAutoSync.Checked;
            _config.Save(Paths.ConfigFile);
        };
        _contentOcr.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.ContentOcrEnabled = _contentOcr.Checked;
            _service.Content.OcrEnabled = _contentOcr.Checked;
            _config.Save(Paths.ConfigFile);
            _shell.Main?.RefreshFullTextTypeChoices();
        };
    }

    private void RefreshContentTypeSummary()
    {
        var mode = _config.ContentIndexTypeMode;
        int count = ContentTypePickerDialog.ConfiguredExtensions(mode, _config.ContentIndexCustomExtensions).Count();
        string label = mode switch
        {
            ContentIndexTypeMode.All => L10n.T("全部", "All"),
            ContentIndexTypeMode.Custom => L10n.T("自定义", "Custom"),
            _ => L10n.T("默认", "Default"),
        };
        _contentTypePicker.Text = L10n.T($"全文搜索文件类型…\u3000{label} · {count:N0} 种", $"Full-text file types…  {label} · {count:N0}");
        _contentTypePicker.AccessibleName = _contentTypePicker.Text;
        _contentTypePicker.Parent?.PerformLayout();
    }

    private void OpenContentTypePicker()
    {
        using var dialog = new ContentTypePickerDialog(_shell);
        if (dialog.ShowDialog(FindForm()) == DialogResult.OK && dialog.Choice is { } choice)
            ApplyContentTypeSelection(choice.Mode, choice.Extensions);
    }

    private void ApplyContentTypeSelection(ContentIndexTypeMode mode, string[] extensions)
    {
        if (_service.ApplyContentTypeScope(mode, extensions))
        {
            _shell.SaveConfig();
            RefreshContentTypeSummary();
            _shell.Main?.RefreshFullTextTypeChoices();
        }
    }


    private void BuildAppearanceCard()
    {
        var card = AddCard(L10n.T("外观与悬浮窗", "Appearance & floating window"), AppIcon.Target, rightColumn: true);

        AddComboRow(card, L10n.T("界面语言：", "Language:"), out _language,
            L10n.T("简体中文", "Simplified Chinese"), "English");
        _language.Name = "SettingsUiLanguage";
        _language.SelectedIndexChanged += OnLanguageChanged;
        AddDescription(card, L10n.T("更改语言后需重启 DiskAtlas。", "Language changes take effect after a restart."));

        AddComboRow(card, L10n.T("界面主题：", "Theme:"), out _theme,
            L10n.T("跟随系统", "System"), L10n.T("Dark 深色", "Dark"), L10n.T("Light 浅色", "Light"));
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

        _floatingEnabled = AddCheckRow(card, L10n.T("启用桌面悬浮球", "Show the Quick search button"), L10n.T("与侧栏开关同步；关闭球后仍可以从侧栏打开快捷检索面板。",
            "You can also open Quick search from the sidebar, even when the button is hidden."));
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
        _floatingTopMost = AddCheckRow(card, L10n.T("悬浮窗置顶显示", "Keep on top"), L10n.T("Always on Top：悬浮球始终位于其它窗口之上。", "Keep the floating button above other windows."));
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
        _floatingBadge = AddCheckRow(card, L10n.T("显示悬浮球新增角标", "Show the new file count"), L10n.T("关闭后悬浮球不再显示右上角的新增计数；计数仍会累计，随时打开可查看。",
            "Hiding the badge does not reset the count. Turn it back on to see the latest total."));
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
        AddNumericRow(card, L10n.T("悬浮球不透明度（%）：", "Opacity (%):"), out _opacity, 50, 100);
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

        AddDescription(card, L10n.T("悬浮窗快捷键 Ctrl+Shift+B；不透明度越低越不干扰视线。",
            "Press Ctrl+Shift+B to show or hide the floating button."));
    }


    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_loading || _language.SelectedIndex < 0) return;
        string previous = _config.UiLanguage;
        string next = _language.SelectedIndex == 1 ? "en-US" : "zh-CN";
        if (previous == next) return;

        try
        {
            _config.UiLanguage = next;
            _config.Save(Paths.ConfigFile);
        }
        catch (Exception ex)
        {
            _config.UiLanguage = previous;
            _language.SelectedIndex = previous == "en-US" ? 1 : 0;
            Ui.ShowError(this, L10n.T("无法保存界面语言：", "Could not save the language setting: ") + ex.Message);
            return;
        }

        OfferLanguageRestart();
    }

    private void OfferLanguageRestart()
    {
        if ((_config.UiLanguage == "en-US") == L10n.IsEnglish) return;

        if (_service.IsBusy)
        {
            Ui.ShowInfo(this, L10n.T("已保存语言设置。请在索引完成后重启 DiskAtlas，切换到英文界面。",
                "Language saved. Restart DiskAtlas after indexing finishes to switch to Simplified Chinese."));
            return;
        }

        if (Ask(L10n.T("切换界面语言", "Change language"),
                L10n.T("重启 DiskAtlas 后将使用英文界面。如有未保存的更改，请先选择“稍后”。",
                    "Restart DiskAtlas to switch to Simplified Chinese. If you have unsaved changes, choose Later."),
                L10n.T("立即重启", "Restart now"), L10n.T("稍后", "Later"), DialogIcon.Info))
        {
            Restart();
        }
    }

    private void BuildStartupCard()
    {
        var card = AddCard(L10n.T("启动与托盘", "Startup & system tray"), AppIcon.Bolt, rightColumn: true);

        _autoStart = AddCheckRow(card, L10n.T("开机自动启动", "Start at sign-in"), L10n.T("写入 HKCU Run；便携模式写入启动文件夹。",
            "Uses the current user’s Run key or, in portable mode, the Startup folder."));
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
        _minimizeToTray = AddCheckRow(card, L10n.T("关闭主窗口时最小化到系统托盘", "Minimize to tray on close"),
            L10n.T("关闭后应用继续在托盘常驻，双击托盘图标可恢复主窗口。",
                "DiskAtlas keeps running. Double-click its tray icon to reopen the window."));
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

        AddSubsection(card, L10n.T("全局唤起快捷键", "Global shortcut"));
        var hotkeyRow = new SettingsFieldRow(L10n.T("唤起快捷键", "Shortcut:"), _hotkey);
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
            _shell.ShowToast(L10n.T("快捷键无效", "Invalid shortcut"), reason, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
        _hotkey.HotkeyChanged += OnHotkeyChanged;

        var hotkeyButtons = AddButtonRow(card);
        AddActionButton(hotkeyButtons, L10n.T("清除快捷键", "Clear shortcut"), () =>
        {
            if (_config.GlobalHotkey.Length == 0 && _hotkey.HotkeyText.Length == 0)
            {
                return;
            }

            _hotkey.HotkeyText = string.Empty;
            OnHotkeyChanged(string.Empty);
        });

        _hotkeyStatus = CreateDescriptionLabel(L10n.T("未启用：热键不会唤起 DiskAtlas。", "No global shortcut set."));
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
            _shell.ShowToast(L10n.T("快捷键未生效", "Shortcut unavailable"), error, null, null,
                ToastWindow.ToastAccent.Warning, AppIcon.Warning);
            _hotkey.SetValueSilently(_config.GlobalHotkey);
            UpdateHotkeyStatus();
            return;
        }

        _config.GlobalHotkey = spec;
        _shell.SaveConfig();
        UpdateHotkeyStatus();
        _shell.ShowToast(spec.Length == 0 ? L10n.T("已清除全局快捷键", "Global shortcut cleared") : L10n.T("全局快捷键已生效", "Global shortcut enabled"),
            spec.Length == 0
                ? L10n.T("不再通过热键唤起 DiskAtlas；随时可在这里重新设置。", "You can set a new shortcut here at any time.")
                : L10n.T($"{spec}：在任何程序中按下即可唤起 DiskAtlas 命令面板。",
                    $"Press {spec} in any app to open the DiskAtlas command palette."),
            null, null,
            spec.Length == 0 ? ToastWindow.ToastAccent.Primary : ToastWindow.ToastAccent.Success,
            spec.Length == 0 ? AppIcon.Info : AppIcon.Check);
    }

    private void UpdateHotkeyStatus()
    {
        if (_config.GlobalHotkey.Length == 0)
        {
            _hotkeyStatus.Text = L10n.T("未启用：热键不会唤起 DiskAtlas；可点击左侧输入框后直接按组合键设置。",
                "No shortcut set. Select the field and press a key combination.");
        }
        else
        {
            string detail = _shell.IsGlobalHotkeyRegistered
                ? L10n.T("已生效", "active")
                : L10n.T("配置已保存但注册失败（可能被其它程序占用），可换一个组合",
                    "saved, but another app may be using it. Try a different combination");
            _hotkeyStatus.Text = L10n.T($"已设置：{_config.GlobalHotkey}（{detail}）",
                $"Shortcut: {_config.GlobalHotkey} ({detail})");
        }

        _grid.PerformLayout();
    }


    private void BuildUtilityCards()
    {
        var ai = AddCard(L10n.T("AI 空间", "AI Space"), AppIcon.AgentStorage, rightColumn: true);
        _aiSearchOtherFixedDrives = AddCheckRow(ai, L10n.T("在其他本地固定磁盘识别应用", "Find AI agents on other fixed drives"),
            L10n.T("仅在进入页面后的首次扫描或手动重新扫描时生效，不读取对话正文。",
                "Applies on the first scan and on manual rescans. Conversations are not read during discovery."));
        _aiSearchOtherFixedDrives.Name = "SettingsAiSearchOtherFixedDrives";
        _aiSearchOtherFixedDrives.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _config.AiSearchOtherFixedDrives = _aiSearchOtherFixedDrives.Checked;
            _shell.SaveConfig();
        };

        var background = AddCard(L10n.T("后台管理", "Background Manager"), AppIcon.Bolt, rightColumn: true);
        _backgroundAutoRefresh = AddCheckRow(background, L10n.T("打开后台管理时自动刷新", "Refresh automatically"),
            L10n.T("只在该页面显示时定期更新。关闭后仍可手动刷新，启动项不受影响。",
                "Turn this off to refresh manually. Startup items are not affected."));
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
        var card = AddCard(L10n.T("表格默认显示列", "Result columns"), AppIcon.Filter, rightColumn: true);
        AddDescription(card, L10n.T("勾选后立即生效；在结果表头右键可调整顺序（上移 / 下移 / 恢复默认），顺序会记住。",
            "Show or hide columns instantly. Right-click a results header to reorder or reset columns. DiskAtlas remembers the order."));

        _columns.SizeChanged += (_, _) => FitColumnChoices();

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


    private void FitColumnChoices()
    {
        int titleWidth = _columns.Items.Select(item => Ui.MeasureWidth(item.Text, _shell.Theme.FontBody))
            .DefaultIfEmpty().Max();
        int cellWidth = Math.Max(120, titleWidth + 58);
        _columns.Columns = Math.Clamp((_columns.Width - 8) / cellWidth, 1, 3);
    }

    private void BuildStorageCard()
    {
        var card = AddCard(L10n.T("存储与数据管理", "Storage & data"), AppIcon.Save, rightColumn: true);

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
        _changeDataDir = AddActionButton(locationButtons, L10n.T("更改位置…", "Change folder…"), OnChangeDataDir);
        _restoreDataDir = AddActionButton(locationButtons, L10n.T("恢复默认位置", "Use default"), OnRestoreDefaultDataDir);
        _cancelDataDirSwitch = AddActionButton(locationButtons, L10n.T("取消待生效的更改", "Cancel change"), OnCancelDataDirSwitch);

        var buttons = AddButtonRow(card);
        AddActionButton(buttons, L10n.T("打开数据目录", "Open data folder"), () =>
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
        AddActionButton(buttons, L10n.T("导出配置…", "Export settings…"), () => OnExportConfig(this, EventArgs.Empty));
        AddActionButton(buttons, L10n.T("导入配置…", "Import settings…"), () => OnImportConfig(this, EventArgs.Empty));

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

        _dashboardText = CreateDescriptionLabel(L10n.T("展开后在后台统计各卷的节点表 / 名字表 / 目录表构成（只读，约 0.3~1 秒）。",
            "Expand to measure the index tables for each drive. This is read-only and usually takes about a second."));
        _dashboardText.AutoSize = false;
        _dashboardBody.Controls.Add(_dashboardText);
        _metricActions.Add(() => _dashboardText.Margin = new Padding(0, Px(2), 0, Px(6)));

        var dashboardButtons = new SettingsButtonRow();
        AddActionButton(dashboardButtons, L10n.T("重新采样", "Resample"), () => _ = SampleIndexDashboard(force: true));
        AddActionButton(dashboardButtons, L10n.T("导出仪表盘 Markdown…", "Export Markdown…"), ExportIndexDashboard);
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
        _dataDir.Text = L10n.T($"当前存储位置：{Paths.DataDir}", $"Data folder: {Paths.DataDir}");

        var lines = new List<string>
        {
            L10n.T($"默认位置：{Paths.DefaultDataDir}", $"Default: {Paths.DefaultDataDir}"),
            Paths.UsingCustomDir
                ? L10n.T("当前使用自定义位置。", "Using a custom folder.")
                : Paths.Portable
                    ? L10n.T("便携模式：默认位置为 exe 同级 data 文件夹。",
                        "Portable mode uses the data folder next to the executable.")
                    : L10n.T("标准模式：默认位置为 %LOCALAPPDATA%\\DiskAtlas。",
                        "Standard mode uses %LOCALAPPDATA%\\DiskAtlas."),
        };

        if (!string.IsNullOrEmpty(Paths.FallbackReason))
        {
            lines.Add(Paths.FallbackReason!);
        }

        PendingDataDirSwitch? pending = PendingDataDirSwitch.Read(Paths.Store);
        if (pending is not null)
        {
            string how = pending.Mode == DataDirSwitchMode.FreshIndex ? L10n.T("重新检索", "Rebuild index") : L10n.T("迁移现有数据", "Move data");
            string remove = pending.DeleteSource ? L10n.T("，并删除旧目录", ", then delete the old folder") : string.Empty;
            lines.Add(L10n.T($"重启后将改为：{pending.Target}（{how}{remove}）",
                $"After restart: {pending.Target} ({how}{remove})"));
        }

        string? error = PendingDataDirSwitch.ReadError(Paths.Store);
        if (!string.IsNullOrEmpty(error))
        {
            lines.Add(L10n.T($"上次更改未完成：{error}", $"Last change failed: {error}"));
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
            Description = L10n.T("选择数据保存位置", "Choose a data folder"),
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

        if (isNetwork && !Ask(L10n.T("网络位置", "Network folder"),
                L10n.T("选择的是网络路径：索引通常有几百 MB，每次启动都要从网络读取，会明显变慢。\n\n仍然继续吗？",
                    "The index can be several hundred MB. Reading it over the network on every launch may slow startup.\n\nContinue anyway?"),
                L10n.T("继续", "Continue"), L10n.T("取消", "Cancel")))
        {
            return;
        }

        bool targetHasData = DataDirMigrator.HasExistingData(target);
        if (targetHasData && !Ask(L10n.T("覆盖已有数据", "Overwrite existing data"),
                (L10n.IsEnglish ?
                    $"The new folder contains DiskAtlas data:\n{target}\n\nContinuing will overwrite these files." :
                    $"新位置已经有 DiskAtlas 数据：\n{target}\n\n继续会覆盖这些文件。"),
                L10n.T("覆盖", "Overwrite"), L10n.T("取消", "Cancel")))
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

        bool deleteSource = Ask(L10n.T("删除旧目录", "Delete old folder"),
            (L10n.IsEnglish ?
                $"Delete the old folder after migration?\n\n{source}\nAbout {DiskAtlas.Core.Insights.InsightFormat.Bytes(bytes)}" :
                $"迁移完成后是否删除旧目录？\n\n{source}\n占用约 {DiskAtlas.Core.Insights.InsightFormat.Bytes(bytes)}"),
            L10n.T("删除旧目录", "Delete old folder"), L10n.T("保留", "Keep"));

        PendingDataDirSwitch.Write(Paths.Store, target, mode.Value, deleteSource);
        RefreshDataDirLabels();

        if (!Ask(L10n.T("需要重启", "Restart required"),
                L10n.T("数据保存位置已更改，重启后生效。\n\n重启前 DiskAtlas 仍然使用当前位置。",
                    "The new data folder takes effect after you restart DiskAtlas.\n\nUntil then, DiskAtlas will keep using the current folder."),
                L10n.T("立即重启", "Restart now"), L10n.T("稍后", "Later")))
        {
            return;
        }

        Restart();
    }

    private void Restart()
    {
        if (_service.ExitWork.HasActive)
        {
            Ui.ShowInfo(FindForm(), L10n.T("请等待当前索引或搜索任务结束后再重启。", "Wait for the current indexing or search task before restarting."));
            return;
        }
        if (!AppRestart.TryStartReplacement())
        {
            Ui.ShowError(FindForm(), L10n.T("无法启动新进程，请手动重启 DiskAtlas。",
                "DiskAtlas could not restart automatically. Please restart it manually."));
            return;
        }

        _shell.RaiseExit();
    }

    private bool Ask(string title, string message, string primary, string secondary, DialogIcon icon = DialogIcon.Warning)
    {
        using var dialog = new ModernModalDialog(title, message, icon, primary, secondary);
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
            ? L10n.T("索引仪表盘：展开查看节点数、各表内存构成与进程内存（数据来自 mem-audit 同一口径）",
                "Index dashboard · Memory and disk usage")
            : L10n.T($"索引仪表盘：{_dashboardData.LiveNodes:N0} 个有效对象 · 估算 ",
                $"Index dashboard · {_dashboardData.LiveNodes:N0} items · ~")
              + DiskAtlas.Core.Insights.InsightFormat.Bytes(_dashboardData.TotalBytes)
              + (L10n.IsEnglish ?
                  $" · File: {DiskAtlas.Core.Insights.InsightFormat.Bytes(_dashboardData.IndexFileBytes)} (v{_dashboardData.FormatVersion})" :
                  $" · 索引文件 {DiskAtlas.Core.Insights.InsightFormat.Bytes(_dashboardData.IndexFileBytes)}（v{_dashboardData.FormatVersion}）");
        _dashboardSummary.Summary = _dashboardData is null
            ? L10n.T("索引仪表盘 · 内存与磁盘占用", "Index dashboard · Memory and disk usage")
            : L10n.T($"索引仪表盘 · {_dashboardData.LiveNodes:N0} 项", $"Index dashboard · {_dashboardData.LiveNodes:N0} items");
        _dashboardSummary.AccessibleName = text;
        _dashboardSummary.ApplyMetrics(_scale, _shell.Theme);
        _grid.PerformLayout();
    }

    private void ToggleIndexDashboard()
    {
        bool show = !_dashboardBody.Visible;
        _dashboardBody.Visible = show;
        _dashboardSummary.Expanded = show;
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
            _dashboardText.Text = L10n.T("索引还是空的：先重建索引，这里才会显示构成。", "The index is empty. Rebuild it to see the breakdown.");
            _dashboardText.Tag = _dashboardText.Text;
            return;
        }

        _dashboardBusy = true;
        _dashboardText.ForeColor = _shell.Theme.TextSecondary;
        _dashboardText.Text = L10n.T("正在统计索引构成（后台只读遍历，界面可以继续用）…", "Measuring the index in the background…");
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
            _dashboardText.Text = L10n.T("统计失败：", "Could not measure the index: ") + ex.Message;
            _dashboardText.Tag = L10n.T("统计失败：", "Could not measure the index: ") + ex.Message;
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
            _bar.StatusText = L10n.T("先展开「索引仪表盘」采样一次，再导出", "Open the index dashboard before exporting.");
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = L10n.T("Markdown 文件|*.md|所有文件|*.*", "Markdown files|*.md|All files|*.*"),
            FileName = (L10n.IsEnglish ?
                $"diskatlas-index-dashboard-{DateTime.Now:yyyyMMdd-HHmmss}.md" :
                $"diskatlas-索引仪表盘-{DateTime.Now:yyyyMMdd-HHmmss}.md"),
            InitialDirectory = Paths.DataDir,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            System.IO.File.WriteAllText(dialog.FileName, L10n.T("# DiskAtlas 索引仪表盘\n\n", "# DiskAtlas index dashboard\n\n") + _dashboardData.ToMarkdown(),
                System.Text.Encoding.UTF8);
            _shell.ShowToast(L10n.T("仪表盘已导出", "Dashboard exported"), dialog.FileName, L10n.T("打开文件夹", "Open folder"),
                () => FileOps.OpenLocation(dialog.FileName),
                ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导出失败：", "Export failed: ") + ex.Message);
        }
    }


    private void BuildRulesCard()
    {
        var card = AddCard(L10n.T("清理规则引擎（高级）", "Cleanup rules (advanced)"), AppIcon.Broom, rightColumn: true);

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

        _rulesStatus = CreateDescriptionLabel(L10n.T("规则来自本地 rules.json；保存后立即生效。",
            "Rules are stored locally in rules.json. Changes take effect when saved."));
        _rulesBody.Controls.Add(_rulesStatus);
        _metricActions.Add(() => _rulesStatus.Margin = new Padding(0, 0, 0, Px(6)));

        var ruleButtons = new SettingsButtonRow();
        AddActionButton(ruleButtons, L10n.T("保存规则", "Save rules"), () => OnSaveRules(this, EventArgs.Empty), isPrimary: true);
        AddActionButton(ruleButtons, L10n.T("恢复默认规则", "Restore defaults"), () =>
        {
            _rules.Text = DiskAtlas.Core.Rules.RuleEngine.Default().ToJson();
            _rulesStatus.Text = L10n.T("已重置为默认规则集，点击“保存规则”即可生效。",
                "Default rules loaded. Select Save rules to apply them.");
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
        var card = AddCard(L10n.T("清理与回收站（高级）", "Cleanup & Recycle Bin (advanced)"), AppIcon.Trash, rightColumn: true);

        AddDescription(card,
            L10n.T("用途清理的四个模式（项目占用 / 安装残留 / 空文件夹 / 回收站洞察）默认只读：扫描、列清单、给建议，",
                "Project usage, app leftovers, empty folders and Recycle Bin scans are read-only by default. ")
            + L10n.T("删除一律进回收站并记事务，可在运行日志撤销。只有下面这项例外。",
                "Deleted items go to the Recycle Bin and can be restored from the activity log, with one exception below."));

        _allowPurge = AddCheckRow(card, L10n.T("允许永久删除回收站中超过门槛天数的项", "Allow permanent deletion of old items"),
            L10n.T("全应用唯一的不可撤销操作。关闭时回收站页只读；开启后仍需逐项预演清单 + 手输「永久删除」，",
                "Permanent deletion cannot be undone. When enabled, review the list and type PURGE to confirm. ")
            + L10n.T("并会在数据目录 purge-manifests 留下清单。时间未知的回收站项永远不会被选中。",
                "DiskAtlas keeps a record in purge-manifests in the data folder. Items without a deletion date are never selected."));
        AddNumericRow(card, L10n.T("永久删除的年龄门槛（天）：", "Minimum age (days):"), out _purgeAge, 7, 3650, step: 1);

        var purgeButtons = AddButtonRow(card);
        AddActionButton(purgeButtons, L10n.T("打开清理留痕目录", "Open deletion records"), () =>
        {
            string dir = System.IO.Path.Combine(Paths.DataDir, "purge-manifests");
            try
            {
                if (!System.IO.Directory.Exists(dir))
                {
                    _bar.StatusText = L10n.T("还没有清理留痕：执行过回收站永久删除后这里才会有文件",
                        "No records yet. Permanent deletions create a record here.");
                    return;
                }

                FileOps.Open(dir);
            }
            catch (Exception ex)
            {
                _bar.StatusText = L10n.T("打开留痕目录失败：", "Could not open records: ") + ex.Message;
            }
        });

        // Separate from the global ignore list; needs its own save because it applies immediately.
        AddSubsection(card, L10n.T("敏感文件自查忽略目录（只影响自查报告，不影响检索与清理）", "Folders excluded from privacy checks only"));
        _privacyIgnored = new ThemedListBox { IntegralHeight = false, AutoSize = false,
            AccessibleName = L10n.T("敏感自查忽略目录", "Folders excluded from privacy checks") };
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
        AddActionButton(privacyButtons, L10n.T("添加目录…", "Add folder…"), () =>
        {
            using var dialog = new FolderBrowserDialog { Description = L10n.T("选择不再提示敏感自查的目录", "Choose a folder to exclude from privacy checks"), ShowNewFolderButton = false };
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
                _bar.StatusText = L10n.T("已加入敏感自查忽略目录并保存", "Folder excluded from privacy checks.");
            }
        });
        AddActionButton(privacyButtons, L10n.T("移除所选", "Remove selected"), () =>
        {
            string? selected = privacyList.SelectedItem?.ToString();
            if (selected is null)
            {
                _bar.StatusText = L10n.T("先在列表里选中一个要恢复提示的目录", "Select a folder to include again.");
                return;
            }

            privacyList.Items.Remove(selected);
            _config.PrivacyIgnored.RemoveAll(path => path.Equals(selected, StringComparison.OrdinalIgnoreCase));
            FitListHeight(privacyList, 2, 5);
            _config.Save(Paths.ConfigFile);
            _bar.StatusText = L10n.T("已移除忽略：下次自查会重新报告该目录", "This folder will be included in the next check.");
        });

        _allowPurge.CheckedChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            _config.AllowPermanentRecyclePurge = _allowPurge.Checked;
            _config.Save(Paths.ConfigFile);
            _shell.ShowToast(_allowPurge.Checked ? L10n.T("已允许永久删除回收站老项", "Permanent deletion enabled") : L10n.T("已关闭永久删除", "Permanent deletion disabled"),
                _allowPurge.Checked
                    ? (L10n.IsEnglish ?
                        $"You can now permanently delete items older than {PurgeAgeDays()} days. You must still review the list and confirm." :
                        $"回收站页的「永久删除 {PurgeAgeDays()} 天前的项…」已解锁；执行前仍会列清单并要求输入确认词。")
                    : L10n.T("回收站页回到只读状态：只做统计与分布，不提供任何永久删除入口。",
                        "The Recycle Bin is read-only again. You can still view its contents and statistics."),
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
            _ruleHitSummary.Text = L10n.T("上次扫描规则命中率：先运行一次「用途清理 → 扫描全盘」后显示各规则命中数/合计大小/评估数。",
                "Run a full cleanup scan to see matches, sizes and items checked for each rule.");
            _ruleHitSummary.Tag = L10n.T("规则命中率来自规则引擎最近一次用途清理扫描（只读统计，不额外扫描磁盘）。",
                "These counts come from the last cleanup scan. No additional scan is needed.");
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
            (L10n.IsEnglish ?
                $"Last scan {stats.ScannedAt:MM-dd HH:mm} · Checked: {stats.EvaluatedTotal:N0} · Matches: {stats.HitsTotal:N0} · {Ui.FormatSize(bytes)}" :
                $"上次扫描 {stats.ScannedAt:MM-dd HH:mm} · 评估 {stats.EvaluatedTotal:N0} 次 · 命中 {stats.HitsTotal:N0} 项 · 合计 {Ui.FormatSize(bytes)}"),
        };
        if (top.Count == 0)
        {
            lines.Add(L10n.T("本次扫描没有命中任何清理规则（规则集可能过于严格或索引范围为空）。",
                "No rules matched. Check the filters or the index scope."));
        }
        else
        {
            foreach (var rule in top)
            {
                lines.Add((L10n.IsEnglish ?
                    $"· {rule.RuleName}: {rule.Hits:N0} of {rule.Evaluated:N0} matched · {Ui.FormatSize(rule.Bytes)}" :
                    $"· {rule.RuleName}：命中 {rule.Hits:N0} / 评估 {rule.Evaluated:N0} · {Ui.FormatSize(rule.Bytes)}") +
                          (rule.MetadataLimitReached ? L10n.T("（元数据读取达上限，命中率可能偏低）", " (metadata limit reached; some matches may be missing)") : string.Empty));
            }
        }

        if (!string.IsNullOrWhiteSpace(stats.MetadataNote))
        {
            lines.Add(L10n.T("说明：", "Note: ") + stats.MetadataNote);
        }

        _ruleHitSummary.Text = string.Join("\n", lines);
        _ruleHitSummary.Tag = string.Join("\n", lines) + L10n.T("\n（统计来自最近一次用途清理扫描；点击「扫描全盘」更新）",
            "\nRun another full cleanup scan to refresh these counts.");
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
            AccessibleName = title,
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
        AddActionButton(buttons, L10n.T("添加目录…", "Add folder…"), () => AddPath(target, boundList, maxRows));
        AddActionButton(buttons, L10n.T("移除所选", "Remove selected"), () => RemovePath(target, boundList, maxRows));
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
        _language.SelectedIndex = _config.UiLanguage == "en-US" ? 1 : 0;
        _theme.SelectedIndex = _config.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };
        _maxMft.Value = ClampToControl(_maxMft, _config.MaxMftRecords);
        _enableUsnSync.Checked = _config.EnableUsnSync;
        _syncInterval.Value = ClampToControl(_syncInterval, _config.SyncIntervalMs);
        _maxResults.Value = ClampToControl(_maxResults, NormalizeMaxResults(_config.MaxResults));
        _debounce.Value = ClampToControl(_debounce, _config.DebounceMs);
        _showHidden.Checked = _config.ShowHiddenFiles;
        _showSystem.Checked = _config.ShowSystemFiles;
        _chineseAssist.Checked = _config.ChineseSearchAssist;
        _contentIndexEnabled.Checked = _config.ContentIndexEnabled;
        _contentAutoSync.Checked = _config.ContentIndexAutoSync;
        _contentOcr.Checked = _config.ContentOcrEnabled;
        RefreshContentTypeSummary();
        _allowPurge.Checked = _config.AllowPermanentRecyclePurge;
        _rowColoring.Checked = _config.RowColoring;
        _purgeAge.Value = ClampToControl(_purgeAge, _config.RecyclePurgeAgeDays);

        _columns.Clear();
        foreach (var column in _config.Columns.OrderBy(c => c.Order))
        {
            _columns.Add(column.DisplayTitle, column.Visible, column);
        }
        FitColumnChoices();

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
            _rulesStatus.Text = L10n.T("载入默认规则失败：", "Could not load default rules: ") + ex.Message;
        }

        _maxResultsHint.Text = (L10n.IsEnglish ?
            $"Enter {MinResults:N0}–{MaxResultsCeiling:N0}. Changes apply immediately." :
            $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。");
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
                string kind = volume.IsFixed ? L10n.T("[固定盘]", "[Fixed]") :
                    volume.IsRemovable ? L10n.T("[移动盘]", "[Removable]") :
                    volume.IsNetwork ? L10n.T("[网络盘]", "[Network]") : L10n.T("[其他]", "[Other]");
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
        Core.VolumeAccess.Full => L10n.T("USN/MFT 全量索引", "Full USN/MFT index"),
        Core.VolumeAccess.Limited => L10n.T("受限索引", "Limited index"),
        Core.VolumeAccess.Degraded => L10n.T("目录扫描降级", "Folder scan"),
        Core.VolumeAccess.NoPermission => L10n.T("无权限", "Access denied"),
        Core.VolumeAccess.Unsupported when !volume.IsNtfs && !volume.IsNetwork && !string.IsNullOrEmpty(volume.FileSystem)
            => L10n.T("不支持 MFT/USN；可手动添加目录扫描", "No MFT/USN; folder scan available"),
        Core.VolumeAccess.Unknown when !volume.IsNtfs && !volume.IsNetwork && !string.IsNullOrEmpty(volume.FileSystem)
            => L10n.T("可手动添加目录扫描", "Folder scan available"),
        Core.VolumeAccess.Unsupported => L10n.T("索引不可用", "Indexing unavailable"),
        _ => L10n.T("未知状态", "Unknown"),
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
        using var dialog = new FolderBrowserDialog { Description = L10n.T("选择目录", "Choose a folder"), ShowNewFolderButton = false };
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
            _maxResultsHint.Text = (L10n.IsEnglish ?
                $"Adjusted to {normalized:N0}. Allowed range: {MinResults:N0}–{MaxResultsCeiling:N0}." :
                $"已按边界校正为 {normalized:N0}（允许范围 {MinResults:N0} ~ {MaxResultsCeiling:N0}）");
        }
        else
        {
            _maxResultsHintWarning = false;
            _maxResultsHint.Text = (L10n.IsEnglish ?
                $"Enter {MinResults:N0}–{MaxResultsCeiling:N0}. Changes apply immediately." :
                $"可输入 {MinResults:N0} ~ {MaxResultsCeiling:N0}；修改后立即生效，无需重启。");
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
            Filter = L10n.T("DiskAtlas 配置文件|*.json|所有文件|*.*", "DiskAtlas settings|*.json|All files|*.*"),
            FileName = "diskatlas-config.json",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            SaveSettings();
            _config.Export(dialog.FileName);
            _shell.ShowToast(L10n.T("配置已导出", "Settings exported"), dialog.FileName,
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导出配置失败：", "Could not export settings: ") + ex.Message);
        }
    }

    private void OnImportConfig(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = L10n.T("DiskAtlas 配置文件|*.json|所有文件|*.*", "DiskAtlas settings|*.json|All files|*.*"),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var imported = Infra.AppConfig.Import(dialog.FileName);
            string previousLanguage = _config.UiLanguage;
            _shell.ReplaceConfig(imported);
            LoadState();
            _grid.PerformLayout();
            if (previousLanguage != _config.UiLanguage && (_config.UiLanguage == "en-US") != L10n.IsEnglish)
            {
                OfferLanguageRestart();
                return;
            }
            _shell.ShowToast(L10n.T("配置已导入", "Settings imported"), L10n.T("设置已保存。", "Settings saved."),
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("导入配置失败：", "Could not import settings: ") + ex.Message);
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
            _shell.ShowToast(L10n.T("设置已保存", "Settings saved"), L10n.T("正在后台重建索引，期间检索仍可使用。",
                "Rebuilding the index in the background. You can still search."),
                null, null, ToastWindow.ToastAccent.Primary, AppIcon.Refresh);
            _shell.Rebuild(showProgress: false);
        }
        catch (Exception ex)
        {
            Ui.ShowError(this, L10n.T("保存失败：", "Could not save settings: ") + ex.Message);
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
            _rulesStatus.Text = (L10n.IsEnglish ?
                $"Active rules: {set.Rules.Count}. Protected folders: {set.ProtectedPaths.Count}." :
                $"已生效：包含 {set.Rules.Count} 条清理规则、{set.ProtectedPaths.Count} 个系统保护目录。");
            UpdateRulesSummary();
            _grid.PerformLayout();
            _service.Operations.Record(L10n.T("保存规则", "Save rules"), _service.Rules.Rules.Rules.Count + L10n.T(" 条规则", " rules"), L10n.T("成功", "Success"));
            _shell.ShowToast(L10n.T("规则已保存", "Rules saved"), L10n.T("规则引擎配置已更新并持久化保存。", "Your updated cleanup rules are now active."),
                null, null, ToastWindow.ToastAccent.Success, AppIcon.Check);
        }
        catch (Exception ex)
        {
            _rulesStatus.Text = L10n.T("规则解析失败：", "Could not parse rules: ") + ex.Message;
            _grid.PerformLayout();
            Ui.ShowError(this, L10n.T("规则 JSON 解析失败：", "Invalid rules JSON: ") + ex.Message);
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
        _rulesSummary.Summary = L10n.IsEnglish
            ? $"Active rules: {count} · {(expanded ? "Hide editor" : "Show editor")}"
            : $"规则引擎 · 已生效 {count} 条规则 · {(expanded ? "收起编辑器" : "展开编辑器")}";
        _rulesSummary.AccessibleName = _rulesSummary.Summary;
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
        _config.ContentIndexEnabled = _contentIndexEnabled.Checked;
        _config.ContentIndexAutoSync = _contentAutoSync.Checked;
        _config.ContentOcrEnabled = _contentOcr.Checked;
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
        _service.ProgressIndeterminate ? L10n.T("扫描中…", "Scanning…") : L10n.T($"进度 {_service.Progress * 100.0:0.0}%", $"{_service.Progress * 100.0:0.0}%");

    /// <summary>Drives the header capsule, the rebuild button and the footer text from the index stage.</summary>
    private void UpdatePhaseVisuals()
    {
        var theme = _shell.Theme;
        var phase = _service.Phase;
        bool running = IsBuildPhase(phase);
        long nodes = _service.Engine.TotalNodes;
        string activity = IndexActivityFormat.Describe(phase, _service.Activity);
        string progress = activity.Length == 0 ? ProgressText() : ProgressText() + " · " + activity;

        if (_service.Paused)
        {
            _header.Meta = L10n.T($"● 索引已暂停 · {nodes:N0} 项", $"● Paused · {nodes:N0} items");
            _header.MetaColor = theme.Warning;
        }
        else if (running)
        {
            _header.Meta = $"● {_service.Status} · {progress}";
            _header.MetaColor = theme.Primary;
        }
        else if (phase == IndexPhase.Syncing)
        {
            _header.Meta = activity.Length == 0
                ? L10n.T($"● 正在同步 · {nodes:N0} 项", $"● Syncing · {nodes:N0} items")
                : $"● {_service.Status} · {activity}";
            _header.MetaColor = theme.Primary;
        }
        else if (nodes > 0)
        {
            _header.Meta = L10n.T($"● 索引就绪 · {nodes:N0} 项", $"● Ready · {nodes:N0} items");
            _header.MetaColor = theme.Success;
        }
        else
        {
            string status = string.IsNullOrWhiteSpace(_service.Status) ? L10n.T("准备索引", "Preparing index") : _service.Status;
            _header.Meta = $"● {status}";
            _header.MetaColor = theme.TextMuted;
        }

        _reindex.Enabled = !running;
        _cancelReindex.Enabled = running;
        _reindex.Text = running ? L10n.T("重建中…", "Rebuilding…") : L10n.T("重新索引", "Rebuild index");
        _reindex.Invalidate();

        // Disable save-and-rebuild while rebuilding; cancel stays enabled.
        if (_saveRebuildButton.Enabled == running)
        {
            _saveRebuildButton.Enabled = !running;
            _saveRebuildButton.Invalidate();
        }
        _reindexStatus.Text = running
            ? $"{_service.Status} · {progress}"
            : L10n.T("重建会重新读取各卷 MFT / USN 并覆盖本地索引，期间检索仍可使用。",
                "Rebuilding replaces the saved index. You can still search while it runs.");
        _reindexStatus.ForeColor = running ? theme.Primary : theme.TextSecondary;

        _bar.StatusColor = running ? theme.Primary : Color.Empty;
        _bar.StatusText = running
            ? L10n.T($"正在重建索引 · {progress}", $"Rebuilding index · {progress}")
            : L10n.T("设置改动自动保存", "Settings saved automatically");

        // Footer text length changes its wrapped height, so re-layout explicitly.
        _grid.PerformLayout();
    }
}
