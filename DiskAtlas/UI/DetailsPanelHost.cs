using DiskAtlas.Core.Search;

namespace DiskAtlas.UI;

/// <summary>Hosts a page's details panel in a SplitContainer; collapsed by default, toggled from the card header.</summary>
public sealed class DetailsPanelHost
{
    private readonly AppShell _shell;
    private readonly Control _host;
    private readonly Func<string?> _selectedPath;
    private readonly DetailPreviewPanel _panel;
    private readonly DetailsSplitter _splitter;
    private readonly Panel _dock;
    private readonly LiveSplit _split;
    private readonly Animator _revealAnim = new();
    internal event Action<bool, bool>? ToggleStateChanged;
    private int? _liveWidth;
    private bool _applyingWidth;
    private Panel? _nightActions;
    private bool _available;
    private bool _visible;

    /// <summary>Saved in logical pixels; converted to device pixels at layout time.</summary>
    private double _targetLogical;

    private int L(int logical) => Math.Max(1, _host.LogicalToDeviceUnits(logical));

    private int TargetWidth => (int)Math.Round(_targetLogical * Math.Max(96, _host.DeviceDpi) / 96d);

    public DetailsPanelHost(AppShell shell, Control host, Func<string?> selectedPath, bool available = true)
    {
        _shell = shell;
        _host = host;
        _selectedPath = selectedPath;
        _available = available;
        _targetLogical = Math.Clamp(shell.Config.PreviewPanelWidth, 180, 640);

        _splitter = new DetailsSplitter { Name = "DetailsResizeGrip", AccessibleName = L10n.T("拖动改变详细信息宽度，双击恢复默认宽度", "Drag to resize Details. Double-click to reset the width."), Dock = DockStyle.Left };
        _panel = new DetailPreviewPanel(shell)
        {
            Dock = DockStyle.Fill,
            MinimumSize = Size.Empty,
            Visible = false,
        };
        _panel.TagChipClicked += name => shell.ShowSearch(string.Empty, $"tag:\"{name}\"");

        // The details column is a card on the page background, not a continuation of the grid:
        // a gutter and a rounded bordered surface keep the two apart even without a grid scrollbar.
        _dock = new CardPanel
        {
            Dock = DockStyle.Fill,
            BackColor = shell.Theme.Surface,
            Radius = 10,
            ShowBorder = true,
            Padding = new Padding(1),
        };
        _dock.Controls.Add(_panel);

        _split = new LiveSplit
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.Panel2,
            IsSplitterFixed = true,
            SplitterWidth = 1,
            Panel1MinSize = 0,
            Panel2MinSize = 0,
        };
        _split.Panel1.BackColor = shell.Theme.Background;
        _split.Panel2.BackColor = shell.Theme.Background;
        _split.Panel2.Padding = Padding.Empty;

        foreach (Control child in host.Controls.Cast<Control>().ToList())
        {
            host.Controls.Remove(child);
            _split.Panel1.Controls.Add(child);
        }
        _split.Panel2.Controls.Add(_dock);
        // Dock the grip outside the card. Its full height is independent of the footer.
        _split.Panel2.Controls.Add(_splitter);
        _split.BackColor = shell.Theme.Background;
        host.Controls.Add(_split);

        _splitter.GetWidth = () => PanelWidth;
        _splitter.KeyboardWidthRequested += width => { if (_visible) CommitWidth(width); };
        _splitter.ResetRequested += () => CommitWidth(L(320));
        _splitter.WidthChanged += width =>
        {
            if (!_visible || _split.Width <= 1) return;
            int proposal = ClampToHost(width);
            if (proposal == PanelWidth) return;
            _liveWidth = proposal;
            ApplyLiveWidth();
        };
        _splitter.DragCancelled += () => _liveWidth = null;
        _splitter.DragStateChanged += dragging =>
        {
            _split.SetComposited(dragging);
            if (dragging)
            {
                if (_visible && _revealAnim.IsRunning)
                {
                    _revealAnim.Stop();
                    _panel.SetReveal(1);
                    Ui.SetColumnLayoutFrozen(_split, false);
                }
                return;
            }

            if (_liveWidth is not int width)
            {
                if (_visible) ApplyWidth();
                return;
            }
            _liveWidth = null;
            if (_visible) CommitWidth(width);
        };

        _split.Resize += (_, _) => ApplyWidth();
        _split.HandleCreated += (_, _) => ApplyWidth();
        ApplyWidth();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool RedrawWindow(nint hwnd, nint update, nint region, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DirtyRect { public int Left,Top,Right,Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool RedrawWindow(nint hwnd, ref DirtyRect update, nint region, uint flags);

    private void ApplyLiveWidth()
    {
        if (!_split.IsHandleCreated || !_split.Visible) { ApplyWidth(); return; }
        const int WM_SETREDRAW = 0xB;
        const uint RDW_INVALIDATE = 1, RDW_NOERASE = 0x20, RDW_ALLCHILDREN = 0x80;
        const uint RDW_UPDATENOW = 0x100, RDW_FRAME = 0x400;
        var handle = _split.Handle;
        var grid = _split.Panel1.Controls.OfType<DataGridView>().FirstOrDefault();
        var bar = grid?.Controls.OfType<HScrollBar>().FirstOrDefault();
        int oldOffset = grid?.HorizontalScrollingOffset ?? -1;
        int width = bar?.Visible == true ? bar.Width : 0;
        SendMessageW(handle, WM_SETREDRAW, 0, 0);
        try { ApplyWidth(); }
        finally
        {
            SendMessageW(handle, WM_SETREDRAW, 1, 0);
            const uint flush = RDW_INVALIDATE | RDW_NOERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW;
            if (width > 0 && bar!.Visible && grid!.HorizontalScrollingOffset == oldOffset)
            {
                var area = new DirtyRect { Left = Math.Max(0, Math.Min(width, bar.Width)-2), Right = _split.Width, Bottom = _split.Height };
                bar.Invalidate();
                RedrawWindow(handle, ref area, 0, flush);
            }
            else RedrawWindow(handle, 0, 0, flush);
        }
    }

    private sealed class LiveSplit : SplitContainer
    {
        private bool _composited;

        internal void SetComposited(bool value)
        {
            if (_composited == value) return;
            _composited = value;
            if (IsHandleCreated) UpdateStyles();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_COMPOSITED = 0x02000000;
                var cp = base.CreateParams;
                if (_composited) cp.ExStyle |= WS_EX_COMPOSITED;
                return cp;
            }
        }
    }

    private int PanelWidth =>
        _visible ? Math.Max(0, _split.Panel2.Width - _splitter.Width) : 0;

    /// <summary>Exposed for pages and probes.</summary>
    public DetailPreviewPanel Panel => _panel;

    public bool IsVisible => _visible;

    public bool IsAvailable => _available;

    /// <summary>Result availability; turning it off closes an open panel.</summary>
    public void SetAvailable(bool value)
    {
        if (_available == value)
        {
            return;
        }

        _available = value;
        if (!value && _visible)
        {
            Close();
        }

        ToggleStateChanged?.Invoke(_available, _visible);
    }

    internal void UseHeaderToggle(Action<bool, bool> stateChanged)
    {
        ToggleStateChanged += stateChanged;
        stateChanged(_available, _visible);
    }

    internal void TrackRows(DataGridView grid, Func<bool>? hasRows = null)
    {
        void Synchronize() => SetAvailable(hasRows?.Invoke() ?? grid.RowCount > 0);
        grid.RowsAdded += (_, _) => Synchronize();
        grid.RowsRemoved += (_, _) => Synchronize();
        Synchronize();
    }

    /// <summary>Refreshes the preview; a missing path shows the empty state.</summary>
    public void Refresh()
    {
        string? path = _selectedPath();
        if (string.IsNullOrEmpty(path))
        {
            _panel.SetTags(null);
            _panel.ShowHit(null);
            return;
        }

        _panel.ShowHit(SearchHitFactory.FromPath(path));
        _panel.SetTags(TagBridge.ForPath(path));
    }

    /// <summary>Search page only: user-initiated local actions, never mutate files.</summary>
    internal void SetSearchActions(Action findRelated, Action collect, Action coverage)
    {
        if (_nightActions is not null) return;
        int D(int n) => Math.Max(1, _host.LogicalToDeviceUnits(n));
        var actions = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = D(34) + D(28),
            Name = "DetailShortcutArea",
            BackColor = _shell.Theme.Surface,
            AccessibleName = L10n.T("文件预览操作", "File preview actions"),
        };
        var buttons = new List<FluentButton>();
        void Add(string text, Action handler)
        {
            var control = new FluentButton
            {
                Text = text,
                TabStop = true,
                AccessibleName = text,
                AutoFit = false,
                CommandRole = NightCommandRole.Ghost,
                MinimumSize = Size.Empty,
                Font = _shell.Theme.FontBody,
            };
            control.Click += (_, _) => handler();
            actions.Controls.Add(control);
            buttons.Add(control);
        }

        Add(L10n.T("找同一批", "Find related"), findRelated);
        Add(L10n.T("收集路径", "Save path"), collect);
        Add(L10n.T("搜索范围", "Search scope"), coverage);

        void Layout()
        {
            int pad = D(14), gap = D(6), height = D(34);
            int inner = Math.Max(1, _dock.ClientSize.Width - _dock.Padding.Horizontal - pad * 2);
            int minWidth = D(62);
            if (L10n.IsEnglish)
                foreach (var button in buttons)
                    minWidth = Math.Max(minWidth, Ui.MeasureWidth(button.Text, _shell.Theme.FontBody) + D(14));
            int columns = Math.Clamp((inner + gap) / (minWidth + gap), 1, buttons.Count);
            int rows = (buttons.Count + columns - 1) / columns;
            int each = Math.Max(1, (inner - gap * (columns - 1)) / columns);
            actions.Height = D(28) + height * rows + gap * (rows - 1);
            for (int i = 0; i < buttons.Count; i++)
            {
                int col = i % columns;
                int width = col == 0 && i == buttons.Count - 1 ? inner : each;
                buttons[i].SetBounds(pad + col * (each + gap), pad + i / columns * (height + gap), width, height);
            }
        }

        // Reserve the footer height before the fill panel gets its bounds.
        _dock.Layout += (_, _) => Layout();
        actions.DpiChangedAfterParent += (_, _) => Layout();
        _nightActions = actions;
        _dock.Controls.Add(actions);
        _dock.Controls.SetChildIndex(_panel, 0); // Fill is laid out after the docked footer.
        Layout();
    }

    public void ApplyTheme()
    {
        _panel.ApplyTheme();
        _splitter.ApplyTheme();
        _dock.BackColor = _shell.Theme.Surface;
        if (_nightActions is not null)
        {
            _nightActions.BackColor = _shell.Theme.Surface;
            foreach (var button in _nightActions.Controls.OfType<FluentButton>())
            {
                button.Font = _shell.Theme.FontBody;
                button.Invalidate();
            }
        }
        _split.BackColor = _shell.Theme.Background;
        _split.Panel1.BackColor = _shell.Theme.Background;
        _split.Panel2.BackColor = _shell.Theme.Background;
        _split.Panel2.Padding = Padding.Empty;
        _dock.Invalidate();
    }

    public void Toggle()
    {
        if (!_available) return;
        if (_visible) Close(); else Open();
    }

    public void Open()
    {
        if (!_available || _visible) return;
        _visible = true;
        _panel.Visible = true;
        ToggleStateChanged?.Invoke(_available, true);
        Ui.SetColumnLayoutFrozen(_split, true);
        _revealAnim.Play(0, 1, 120,
            t => { _panel.SetReveal(t); ApplyRevealWidth(t); },
            () => { _panel.SetReveal(1); ApplyWidth(); Ui.SetColumnLayoutFrozen(_split, false); });
    }

    public void Close()
    {
        if (!_visible) return;
        if (_splitter.Capture) _splitter.Capture = false;
        _visible = false;
        ToggleStateChanged?.Invoke(_available, false);
        Ui.SetColumnLayoutFrozen(_split, true);
        _revealAnim.Play(1, 0, 120,
            t => { _panel.SetReveal(t); ApplyRevealWidth(t); },
            () =>
            {
                _panel.Visible = false;
                _panel.SetReveal(1);
                ApplyWidth();
                Ui.SetColumnLayoutFrozen(_split, false);
            });
    }

    private int ClampToHost(int width)
    {
        // Keep the heading and toggle visible even when a saved width no longer fits the window.
        int budget = Math.Max(0, _split.Width - _splitter.Width - _split.SplitterWidth -
            Math.Min(_host.LogicalToDeviceUnits(225), _split.Width / 2));
        return Math.Clamp(width, 0, Math.Min(L(640), budget));
    }

    private void CommitWidth(int width)
    {
        // Retain fractional logical pixels in memory so release and Escape cannot snap
        // the grip by a device pixel at 150% DPI. The settings format stays integral.
        _targetLogical = Math.Clamp(width * 96d / Math.Max(96, _host.DeviceDpi), 180, 640);
        if (PanelWidth != width) ApplyWidth();
        int saved = (int)Math.Round(_targetLogical);
        if (_shell.Config.PreviewPanelWidth == saved) return;
        _shell.Config.PreviewPanelWidth = saved;
        _shell.SaveConfig();
    }

    private void ApplyWidth()
    {
        if (_applyingWidth || _revealAnim.IsRunning || _split.Width <= 1) return;
        _applyingWidth = true;
        try
        {
            if (_split.Panel2Collapsed == _visible) _split.Panel2Collapsed = !_visible;
            if (!_visible) return;
            int width = ClampToHost(_liveWidth ?? TargetWidth);
            int distance = Math.Clamp(_split.Width - width - _splitter.Width - _split.SplitterWidth,
                0, Math.Max(0, _split.Width - _split.SplitterWidth));
            if (distance != _split.SplitterDistance) _split.SplitterDistance = distance;
        }
        catch (InvalidOperationException) when (!_split.IsHandleCreated || _split.Width <= 1)
        {
            // Deferred until native split creation or a nonzero resize.
        }
        finally { _applyingWidth = false; }
    }

    /// <summary>Width factor for the reveal tween; 0 collapses to the host's right edge.</summary>
    private void ApplyRevealWidth(double t)
    {
        if (_applyingWidth || _split.Width <= 1) return;
        _applyingWidth = true;
        try
        {
            if (_split.Panel2Collapsed) _split.Panel2Collapsed = false;
            int width = (int)Math.Round(ClampToHost(TargetWidth) * Math.Clamp(t, 0d, 1d));
            int distance = Math.Clamp(_split.Width - width - _splitter.Width - _split.SplitterWidth,
                0, Math.Max(0, _split.Width - _splitter.Width));
            if (distance != _split.SplitterDistance) _split.SplitterDistance = distance;
        }
        catch (InvalidOperationException) when (!_split.IsHandleCreated || _split.Width <= 1)
        {
            // Deferred until native split creation or a nonzero resize.
        }
        finally { _applyingWidth = false; }
    }

}

/// <summary>One accessible button per route. Cleanup rebinds this same button to the active
/// mode's inspector without altering its selection or the other inspector's state.</summary>
internal sealed class DetailsHeaderCommand
{
    private readonly DetailPaneButton _button;
    private DetailsPanelHost? _active;
    internal DetailsHeaderCommand(Control page, string controlName)
    {
        _button = new DetailPaneButton { Name=controlName, TabIndex=0, TabStop=true };
        void Install(NightPageCards card){card.SetInspector(_button);page.ControlAdded-=Added;}
        void Added(object? sender,ControlEventArgs e){if(e.Control is NightPageCards card)Install(card);}
        if(page.Controls.OfType<NightPageCards>().FirstOrDefault() is {} card)Install(card);
        else page.ControlAdded+=Added;
        _button.Click += (_,_) => _active?.Toggle();
        page.Disposed += (_,_) => { if (_active is not null) _active.ToggleStateChanged -= Sync; };
    }
    internal void Bind(DetailsPanelHost? active)
    {
        if (!ReferenceEquals(_active, active))
        {
            if (_active is not null) _active.ToggleStateChanged -= Sync;
            _active = active;
            if (_active is not null) _active.ToggleStateChanged += Sync;
        }
        Sync(_active?.IsAvailable ?? false, _active?.IsVisible ?? false);
    }
    private void Sync(bool enabled,bool open) => _button.SetPaneState(enabled,open);
    internal bool TryShortcut(Keys keyData) => _button.TryShortcut(keyData);
}
