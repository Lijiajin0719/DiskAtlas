using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DiskAtlas.Core;

namespace DiskAtlas.UI;

/// <summary>Text measurement cache; one 1x1 bitmap Graphics is reused for every measure.</summary>
internal static class TextMetrics
{
    private sealed record Key(string Text, string Face, float Size, FontStyle Style, int Dpi, bool NoPadding);

    private sealed record WrapKey(string Text, string Face, float Size, FontStyle Style, int Dpi, int Width);

    private static readonly Dictionary<Key, Size> Cache = new();
    private static readonly Dictionary<WrapKey, int> WrapCache = new();
    private static readonly object Gate = new();
    private static Bitmap? _canvas;
    private static Graphics? _graphics;

    /// <summary>Measure DPI. Graphics defaults to the bitmap DPI (96) while TextRenderer renders at
    /// the monitor DPI, so every measured width would come out a third too small at 150%.</summary>
    private static int _dpi = 96;

    public static void SetDpi(int dpi)
    {
        int target = Math.Clamp(dpi <= 0 ? 96 : dpi, 72, 384);
        lock (Gate)
        {
            if (_dpi == target)
            {
                return;
            }

            _dpi = target;
            _graphics?.Dispose();
            _graphics = null;
            Cache.Clear();
            WrapCache.Clear();
        }
    }

    private static Graphics MeasureGraphics()
    {
        if (_graphics is not null)
        {
            return _graphics;
        }

        // Graphics.DpiX is read-only; the bitmap has to be created at the target DPI first.
        _canvas?.Dispose();
        _canvas = new Bitmap(1, 1);
        try
        {
            _canvas.SetResolution(_dpi, _dpi);
        }
        catch
        {
        }

        _graphics = Graphics.FromImage(_canvas);
        return _graphics;
    }

    public static Size Measure(string text, Font font, bool noPadding)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Size.Empty;
        }

        lock (Gate)
        {
            var key = new Key(text, font.Name, font.Size, font.Style, (int)DpiOf(font), noPadding);
            if (Cache.TryGetValue(key, out var hit))
            {
                return hit;
            }

            var flags = (noPadding ? TextFormatFlags.NoPadding : TextFormatFlags.Default)
                        | TextFormatFlags.SingleLine;
            var size = TextRenderer.MeasureText(MeasureGraphics(), text, font,
                new Size(int.MaxValue, int.MaxValue), flags);

            if (Cache.Count > 8000)
            {
                Cache.Clear();
            }

            Cache[key] = size;
            return size;
        }
    }

    private static float DpiOf(Font font) => _dpi;

    public static int Width(string text, Font font, bool noPadding = true) => Measure(text, font, noPadding).Width;

    public static int Height(string text, Font font) => Measure(text, font, noPadding: false).Height;

    /// <summary>Wrapped height at a given width, for multi-line labels.</summary>
    public static int WrappedHeight(string text, Font font, int availableWidth)
    {
        if (string.IsNullOrEmpty(text) || availableWidth <= 0)
        {
            return 0;
        }

        lock (Gate)
        {
            var key = new WrapKey(text, font.Name, font.Size, font.Style, (int)DpiOf(font), availableWidth);
            if (WrapCache.TryGetValue(key, out var hit))
            {
                return hit;
            }

            int height = TextRenderer.MeasureText(text, font, new Size(availableWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;

            if (WrapCache.Count > 8000)
            {
                WrapCache.Clear();
            }

            WrapCache[key] = height;
            return height;
        }
    }

    public static void Invalidate()
    {
        lock (Gate)
        {
            Cache.Clear();
            WrapCache.Clear();
        }
    }
}

/// <summary>Double-buffered grid with a painted header, an empty state and row hover.</summary>
public sealed class BufferedGrid : DataGridView
{
    internal bool KeepSearchIdentityReadable { get; set; }

    internal event Action? UserColumnWidthCommitted;
    private sealed record ColSize(DataGridViewColumn Col,int Width,float Weight,DataGridViewAutoSizeColumnMode Mode,bool Fill);
    private DataGridViewColumn? _dragColumn;
    private ColSize[]? _dragSizes;
    private bool _dragStarted;
    private int _dragX,_dragWidth;
    private DataGridViewColumn? DividerAt(Point pt)
    {
        if(!AllowUserToResizeColumns||!ColumnHeadersVisible||pt.Y<0||pt.Y>=ColumnHeadersHeight)return null;
        int hot=Math.Max(3,LogicalToDeviceUnits(4));
        foreach(DataGridViewColumn col in Columns){
            if(!col.Visible||col.Resizable==DataGridViewTriState.False)continue;
            var rect=GetColumnDisplayRectangle(col.Index,false);
            if(rect.Width>0 && Math.Abs(rect.Right-pt.X)<=hot && rect.Right>0 && rect.Right<=ClientSize.Width)return col;
        }
        return null;
    }
    private void BeginLiveWidth(DataGridViewColumn col,int x){
        _dragColumn=col;_dragX=x;_dragWidth=col.Width;_dragStarted=false;
        _dragSizes=Columns.Cast<DataGridViewColumn>().Where(c=>c.Visible).OrderBy(c=>c.DisplayIndex)
          .Select(c=>new ColSize(c,c.Width,c.FillWeight,c.AutoSizeMode,c.InheritedAutoSizeMode==DataGridViewAutoSizeColumnMode.Fill)).ToArray();
        Capture=true;Cursor=Cursors.VSplit;
    }
    private void TrackLiveWidth(int x){
        if(_dragColumn is not {} col||_dragSizes==null||col.DataGridView!=this)return;
        int target=Math.Clamp(_dragWidth+x-_dragX,col.MinimumWidth,65536);
        if(!_dragStarted){
            if(target==_dragWidth)return;
            _dragStarted=true;
            // Freeze the displayed prefix, not collection indices: hidden/reordered
            // columns to the left must not move the very divider being dragged.
            foreach(var a in _dragSizes.Where(a=>a.Col.DisplayIndex<=col.DisplayIndex)){
                a.Col.AutoSizeMode=DataGridViewAutoSizeColumnMode.None;a.Col.Width=a.Width;
            }
        }
        if(col.Width!=target)col.Width=target;
    }
    private void EndLiveWidth(bool cancel){
        var col=_dragColumn;var sizes=_dragSizes;var changed=_dragStarted;
        _dragColumn=null;_dragSizes=null;_dragStarted=false;
        if(Capture)Capture=false;
        Cursor=Cursors.Default;
        if(!changed||col==null||sizes==null||IsDisposed||Disposing||col.DataGridView!=this)return;
        if(cancel){
            foreach(var a in sizes.Where(a=>a.Col.DataGridView==this)){
                a.Col.FillWeight=a.Weight;a.Col.AutoSizeMode=a.Mode;
                if(!a.Fill)a.Col.Width=a.Width;
            }
            return;
        }
        var flexible=sizes.Where(a=>a.Col!=col && a.Fill && a.Col.DataGridView==this).ToArray();
        int[] measured=flexible.Select(a=>a.Col.Width).ToArray();float total=Math.Max(1,measured.Sum());
        for(int i=0;i<flexible.Length;i++){flexible[i].Col.FillWeight=Math.Max(.1f,1000f*measured[i]/total);}
        foreach(var a in flexible)a.Col.AutoSizeMode=a.Mode;
        UserColumnWidthCommitted?.Invoke();
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys keyData){
        if(_dragColumn!=null&&keyData==Keys.Escape){EndLiveWidth(true);return true;}
        return base.ProcessCmdKey(ref msg,keyData);
    }
    protected override void WndProc(ref Message m){
        // Native DataGridView uses an XOR guide until release. Own only the divider
        // gesture; sorting, header double-click, row selection and file drag remain native.
        if(m.Msg is 0x201 or 0x200 or 0x202){
            int packed=unchecked((int)m.LParam);var pt=new Point((short)packed,(short)(packed>>16));
            if(m.Msg==0x201&&DividerAt(pt) is {} col){BeginLiveWidth(col,pt.X);m.Result=0;return;}
            if(_dragColumn!=null){
                if(m.Msg==0x200){TrackLiveWidth(pt.X);m.Result=0;return;}
                if(m.Msg==0x202){TrackLiveWidth(pt.X);EndLiveWidth(false);m.Result=0;return;}
            }
        }
        if(m.Msg is 0x215 or 0x1F && _dragColumn!=null)EndLiveWidth(true);
        base.WndProc(ref m);
    }
    private int _hoverRow = -1;
    private int _lastWidth = -1;
    private int _lastHeight = -1;

    /// <summary>Width at the transition start; invalidating from here covers the whole path.</summary>
    private int _transitionAnchorWidth = -1;

    public BufferedGrid()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        CellPainting += OnHeaderCellPainting;
        CellMouseEnter += (_, e) => SetHoverRow(e.RowIndex);
        CellMouseLeave += (_, e) =>
        {
            if (e.RowIndex == _hoverRow)
            {
                SetHoverRow(-1);
            }
        };
        MouseLeave += (_, _) => SetHoverRow(-1);
    }

    internal bool JoinedHeader { get; init; }
    internal bool ClipRoundedCorners { get; init; } = true;
    internal bool CompactEmpty { get; init; }

    private void ClipCorners()
    {
        if (!ClipRoundedCorners || !IsHandleCreated || ClientSize.Width < 2 || ClientSize.Height < 2) return;

        // Clip the HWND, not just the cells: both scrollbars are native children.
        int radius = LogicalToDeviceUnits(Theme.RadiusCard);
        using var path = Theme.CreateRoundedPath(ClientRectangle, radius);
        var clip = new Region(path);
        if (JoinedHeader) clip.Union(new Rectangle(0, 0, Width, Math.Min(radius, Height)));
        Region = clip;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ClipCorners();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ClipCorners();
    }

    /// <summary>Repaints only the band swept since the transition started: narrow per-frame bands left
    /// trails, a full Invalidate janks. ResetTransitionAnchor finishes with a full repaint.</summary>
    protected override void OnResize(EventArgs e)
    {
        int previousWidth = _lastWidth;
        int previousHeight = _lastHeight;
        _lastWidth = Width;
        _lastHeight = Height;
        ClipCorners();

        if (!Ui.InColumnTransition)
        {
            _transitionAnchorWidth = -1;
            base.OnResize(e);
            return;
        }

        if (previousWidth <= 0 || previousHeight != Height || Width == previousWidth)
        {
            base.OnResize(e);
            return;
        }

        if (_transitionAnchorWidth <= 0)
        {
            _transitionAnchorWidth = previousWidth;
        }

        // Preserve pending cell and scrollbar paints. Validating the entire client
        // here discarded unrelated invalidations when new search results arrived.
        base.OnResize(e);
        int left = Math.Min(_transitionAnchorWidth, Width);
        int right = Math.Max(_transitionAnchorWidth, Width);
        if (right > left)
        {
            Invalidate(new Rectangle(left, 0, right - left, Height));
        }
    }

    /// <summary>Resets the swept band; called by SetColumnLayoutFrozen at both ends of a transition.</summary>
    internal void ResetTransitionAnchor() => _transitionAnchorWidth = -1;

    public int HoverRow => _hoverRow;

    public string EmptyTitle { get; set; } = string.Empty;

    public string EmptySubtitle { get; set; } = string.Empty;

    public AppIcon EmptyIcon { get; set; } = AppIcon.Search;

    private void SetHoverRow(int rowIndex)
    {
        if (rowIndex == _hoverRow)
        {
            return;
        }

        int previous = _hoverRow;
        _hoverRow = rowIndex >= 0 && rowIndex < RowCount ? rowIndex : -1;

        if (previous >= 0 && previous < RowCount)
        {
            InvalidateRow(previous);
        }

        if (_hoverRow >= 0)
        {
            InvalidateRow(_hoverRow);
        }
    }

    /// <summary>Paints headers only (RowIndex -1); body cells are drawn by the pages.</summary>
    private void OnHeaderCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex != -1 || e.ColumnIndex < 0 || e.ColumnIndex >= Columns.Count)
        {
            return;
        }

        var theme = Theme.Current;
        var column = Columns[e.ColumnIndex];
        var g = e.Graphics!;

        using (var brush = new SolidBrush(theme.HeaderSurface))
        {
            g.FillRectangle(brush, e.CellBounds);
        }

        using (var line = new Pen(theme.Border, 1f))
        {
            g.DrawLine(line, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
        }

        bool sorted = column.HeaderCell.SortGlyphDirection != SortOrder.None;
        bool rightAlign = column.DefaultCellStyle.Alignment is DataGridViewContentAlignment.MiddleRight
            or DataGridViewContentAlignment.TopRight or DataGridViewContentAlignment.BottomRight;
        var textRect = new Rectangle(e.CellBounds.X + 10, e.CellBounds.Y,
            Math.Max(10, e.CellBounds.Width - (sorted ? 28 : 20)), e.CellBounds.Height);

        TextRenderer.DrawText(g, column.HeaderText, theme.FontBodyMedium, textRect,
            sorted ? theme.Primary : theme.TextSecondary,
            (rightAlign ? TextFormatFlags.Right : TextFormatFlags.Left) |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (sorted && e.CellBounds.Width > 46)
        {
            int cx = e.CellBounds.Right - 16;
            int cy = e.CellBounds.Y + e.CellBounds.Height / 2;
            using var pen = new Pen(theme.Primary, 1.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            if (column.HeaderCell.SortGlyphDirection == SortOrder.Descending)
            {
                g.DrawLine(pen, cx - 4, cy - 2, cx, cy + 2);
                g.DrawLine(pen, cx, cy + 2, cx + 4, cy - 2);
            }
            else
            {
                g.DrawLine(pen, cx - 4, cy + 2, cx, cy - 2);
                g.DrawLine(pen, cx, cy - 2, cx + 4, cy + 2);
            }
        }

        e.Handled = true;
    }

    private void PaintScrollCorner(Graphics g, bool highContrast)
    {
        if (highContrast || !Theme.Current.IsDark) return;
        using var fill = new SolidBrush(Theme.Current.SecondarySurface);
        g.FillRectangle(fill, VerticalScrollBar.Left, HorizontalScrollBar.Top,
            VerticalScrollBar.Width, HorizontalScrollBar.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (HorizontalScrollBar.Visible && VerticalScrollBar.Visible)
            PaintScrollCorner(e.Graphics, SystemInformation.HighContrast);
        if (RowCount > 0 || string.IsNullOrEmpty(EmptyTitle) || IsDisposed)
        {
            return;
        }

        var g = e.Graphics;
        var theme = Theme.Current;
        int top = ColumnHeadersVisible ? ColumnHeadersHeight : 0;
        var body = new Rectangle(0, top, ClientSize.Width, Math.Max(1, ClientSize.Height - top));
        if (body.Height < 80)
        {
            return;
        }

        using (var brush = new SolidBrush(theme.Surface))
        {
            g.FillRectangle(brush, body);
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        if (CompactEmpty && body.Height < 156)
        {
            const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            int line = theme.FontBodyMedium.Height + 3;
            int mid = body.Top + body.Height / 2;
            TextRenderer.DrawText(g, EmptyTitle, theme.FontBodyMedium,
                new Rectangle(8, mid-line, body.Width-16, line), theme.TextSecondary, flags);
            TextRenderer.DrawText(g, EmptySubtitle, theme.FontCaption,
                new Rectangle(8, mid+1, body.Width-16, line), theme.TextMuted, flags);
            return;
        }
        int center = body.Top + body.Height / 2 - 46;
        var ring = new Rectangle(ClientSize.Width / 2 - 30, center - 30, 60, 60);
        using (var brush = new SolidBrush(theme.SecondarySurface))
        {
            g.FillEllipse(brush, ring);
        }

        using (var pen = new Pen(theme.Border, 1f))
        {
            g.DrawEllipse(pen, ring);
        }

        Icons.Draw(g, EmptyIcon, new Rectangle(ring.X + 17, ring.Y + 17, 26, 26), theme.TextMuted, 1.6f);

        TextRenderer.DrawText(g, EmptyTitle, theme.FontBodyMedium,
            new Rectangle(20, ring.Bottom + 16, ClientSize.Width - 40, 22), theme.TextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (!string.IsNullOrEmpty(EmptySubtitle))
        {
            int width = Math.Min(420, ClientSize.Width - 60);
            int height = TextMetrics.WrappedHeight(EmptySubtitle, theme.FontCaption, width);
            TextRenderer.DrawText(g, EmptySubtitle, theme.FontCaption,
                new Rectangle((ClientSize.Width - width) / 2, ring.Bottom + 40, width, Math.Min(44, height) + 2),
                theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak |
                TextFormatFlags.NoPrefix);
        }
    }
}

public static class Ui
{
    /// <summary>Max rows handed to one grid. Instanced rows are what grows the heap, so the table
    /// shows a prefix while totals, export and select-all still use the full set.</summary>
    public const int MaxDisplayRows = 20_000;

    // A custom message pump may not install a WinForms synchronization context.
    internal static Task OnOwnerThreadAsync(Control owner, int owningThread, Action action)
    {
        if (owner.IsDisposed || owner.Disposing) return Task.CompletedTask;
        if (Environment.CurrentManagedThreadId == owningThread)
        {
            action();
            return Task.CompletedTask;
        }
        if (!owner.IsHandleCreated) return Task.CompletedTask;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            owner.BeginInvoke((Action)(() =>
            {
                try { if (!owner.IsDisposed && !owner.Disposing) action(); finished.TrySetResult(); }
                catch (Exception ex) { finished.TrySetException(ex); }
            }));
        }
        catch (InvalidOperationException) { finished.TrySetResult(); }
        return finished.Task;
    }

    // Icon(Stream) keeps reading the stream, so this field must stay alive or the icon blanks after GC.
    private static MemoryStream? _iconStream;
    private static Icon? _appIcon;

    /// <summary>Embedded Assets/app.ico, else the icon from the exe, else a runtime drawing.</summary>
    public static Icon AppIcon()
    {
        if (_appIcon is not null)
        {
            return _appIcon;
        }

        try
        {
            using var stream = typeof(Ui).Assembly.GetManifestResourceStream("DiskAtlas.Assets.app.ico");
            if (stream is not null)
            {
                _iconStream = new MemoryStream();
                stream.CopyTo(_iconStream);
                _iconStream.Position = 0;
                _appIcon = new Icon(_iconStream);
                return _appIcon;
            }
        }
        catch
        {
        }

        try
        {
            var extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null)
            {
                _appIcon = extracted;
                return _appIcon;
            }
        }
        catch
        {
        }

        return _appIcon = AppLogo.Create();
    }

    /// <summary>Shows the short text and keeps the full text in Tag for UseFollowTip.</summary>
    public static void SetSummary(Label label, string shortText, string? fullText = null)
    {
        if(label is PageStatusLabel summary){summary.SetContext(shortText,fullText);return;}
        label.AutoEllipsis = true;
        label.Text = shortText;
        label.Tag = string.IsNullOrEmpty(fullText) || string.Equals(fullText, shortText, StringComparison.Ordinal)
            ? shortText
            : fullText;
    }

    public static FollowToolTip UseFollowTip(Control owner, Func<string?> textProvider) =>
        new(owner, textProvider);

    /// <summary>Attaches the follow-the-cursor tooltip holding the full text.</summary>
    public sealed class FollowToolTip : IDisposable
    {
        private readonly Control _owner;
        private readonly Func<string?> _text;
        private readonly ThemedToolTip _tip = new()
        {
            AutoPopDelay = 20000,
            InitialDelay = 300,
            ReshowDelay = 100,
        };

        private Point _lastPoint = new(-100, -100);
        private string? _shown;
        private long _lastTick;

        internal FollowToolTip(Control owner, Func<string?> text)
        {
            _owner = owner;
            _text = text;
            owner.MouseMove += OnMouseMove;
            owner.MouseLeave += OnLeave;
            owner.MouseDown += OnLeave;
            owner.Disposed += OnDisposed;
        }

        private void OnMouseMove(object? sender, MouseEventArgs e)
        {
            int threshold = _owner.LogicalToDeviceUnits(6);
            if (_shown is not null && Math.Abs(e.X - _lastPoint.X) < threshold && Math.Abs(e.Y - _lastPoint.Y) < threshold)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (now - _lastTick < 40)
            {
                return;
            }

            _lastTick = now;
            _lastPoint = e.Location;

            string? text = _text();
            if (string.IsNullOrWhiteSpace(text))
            {
                Hide();
                return;
            }

            bool truncated = TextRenderer.MeasureText(_owner.Text, _owner.Font).Width >
                             Math.Max(_owner.LogicalToDeviceUnits(24), _owner.ClientSize.Width - _owner.LogicalToDeviceUnits(12));
            if (!truncated && string.Equals(text, _owner.Text, StringComparison.Ordinal))
            {
                Hide();
                return;
            }

            _shown = text;
            _tip.ShowNear(WrapForTip(text!), _owner, e.Location, 20000);
        }

        /// <summary>Allow long unbroken paths to wrap, favoring punctuation and keeping surrogate pairs intact.</summary>
        private static string WrapForTip(string text, int lineWidth = 46)
        {
            if (text.Length <= lineWidth)
            {
                return text;
            }

            var sb = new System.Text.StringBuilder(text.Length + text.Length / lineWidth + 8);
            int column = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    sb.Append(c);
                    column = 0;
                    continue;
                }

                if (c == '\r')
                {
                    continue;
                }

                sb.Append(c);
                column++;

                bool softBreak = column >= lineWidth * 3 / 4 &&
                                 (c == '；' || c == '，' || c == '。' || c == '、' || c == '）' || c == '|');
                if (!char.IsHighSurrogate(c) && (column >= lineWidth || softBreak))
                {
                    sb.Append('\n');
                    column = 0;
                }
            }

            return sb.ToString();
        }

        private void Hide()
        {
            _shown = null;
            _tip.Hide(_owner);
        }

        private void OnLeave(object? sender, EventArgs e) => Hide();
        private void OnDisposed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            _owner.MouseMove -= OnMouseMove;
            _owner.MouseLeave -= OnLeave;
            _owner.MouseDown -= OnLeave;
            _owner.Disposed -= OnDisposed;
            _tip.Dispose();
        }
    }

    /// <summary>RowCount shrink removes rows one by one (28k rows: 2.8s) while reset to 0 is fast, so
    /// reset first. Unchanged counts never touch the control.</summary>
    public static void SetRowCount(DataGridView grid, int target)
    {
        if (target < 0)
        {
            target = 0;
        }

        if (grid.RowCount == target)
        {
            return;
        }

        if (target < grid.RowCount)
        {
            grid.RowCount = 0;
        }

        grid.RowCount = target;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return $"{bytes:N0} B";

        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        int unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit < 0 ? $"{value:N1} {units[0]}" : $"{value:N2} {units[unit]}";
    }

    public static string FormatShortSize(long bytes) => FormatSize(bytes);

    public static string FormatFileTime(long fileTime)
    {
        if (fileTime <= 0) return "—";
        try
        {
            return DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch
        {
            return "—";
        }
    }

    /// <summary>Minute precision; seconds make every row elide at 150% DPI.</summary>
    public static string FormatFileTimeShort(long fileTime)
    {
        if (fileTime <= 0) return "—";
        try
        {
            return DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return "—";
        }
    }

    public static string AttributesOf(FileNode node)
    {
        var flags = node.Flags;
        var parts = new List<string>(8);
        if (node.IsDirectory) parts.Add(L10n.T("目录", "Directory"));
        if ((flags & NodeFlags.IsSymlink) != 0) parts.Add(L10n.T("联接/符号链接", "Junction / symbolic link"));
        if ((flags & NodeFlags.IsSystem) != 0) parts.Add(L10n.T("系统", "System"));
        if ((flags & NodeFlags.IsHidden) != 0) parts.Add(L10n.T("隐藏", "Hidden"));
        if ((flags & NodeFlags.IsCompressed) != 0) parts.Add(L10n.T("压缩", "Compressed"));

        // Offline and cloud recall are distinct flags; sparse entries are not reported as offline.
        if ((flags & NodeFlags.IsOffline) != 0) parts.Add(L10n.T("离线（内容不在本机）", "Offline"));
        if (node.IsCloudPlaceholder) parts.Add(L10n.T("云占位（仅联机保留）", "Cloud placeholder"));
        if (node.IsSparse) parts.Add(L10n.T("稀疏", "Sparse"));
        if (node.IsEncrypted) parts.Add(L10n.T("加密（EFS）", "Encrypted (EFS)"));
        if (node.IsNotContentIndexed) parts.Add(L10n.T("不索引内容", "Content indexing disabled"));

        if (!node.SizeIsKnown && !node.IsDirectory) parts.Add(L10n.T("大小待补充", "Size unknown"));

        return parts.Count == 0 ? L10n.T("普通文件", "Regular file") : string.Join(L10n.T("、", ", "), parts);
    }

    public static void StyleGrid(DataGridView grid, Theme theme, params DataGridViewColumn[] columns)
    {
        int D(int n) => Math.Max(1, (int)Math.Round(n * grid.DeviceDpi / 96d));
        int P(int n) => Math.Max(1, (int)Math.Round(n * (grid.DeviceDpi > 0 ? grid.DeviceDpi / Theme.BaseDpi : 1d)));
        grid.BackgroundColor = theme.Surface;
        grid.BackColor = theme.Surface;
        grid.ForeColor = theme.TextPrimary;
        grid.Font = theme.FontBody;
        grid.BorderStyle = BorderStyle.None;
        grid.GridColor = theme.Hairline;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.RowHeadersVisible = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToOrderColumns = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.MultiSelect = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        // EditProgrammatically blocks the editor forever; a checkbox column would not respond.
        grid.EditMode = DataGridViewEditMode.EditOnEnter;
        grid.ShowCellToolTips = false;

        var cellPadding = new Padding(D(16), 0, D(16), 0);
        int rowHeight = Math.Max(D(Theme.RowHeightDefault), MeasureHeight(theme.FontBody) + D(15));

        grid.DefaultCellStyle.BackColor = theme.Surface;
        grid.DefaultCellStyle.ForeColor = theme.TextPrimary;
        grid.DefaultCellStyle.SelectionBackColor = theme.PrimarySubtle;
        grid.DefaultCellStyle.SelectionForeColor = theme.TextPrimary;
        grid.DefaultCellStyle.Font = theme.FontBody;
        grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        grid.DefaultCellStyle.Padding = cellPadding;
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.False;

        grid.AlternatingRowsDefaultCellStyle.BackColor = theme.Surface;
        grid.AlternatingRowsDefaultCellStyle.ForeColor = theme.TextPrimary;
        grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = theme.PrimarySubtle;
        grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = theme.TextPrimary;
        grid.AlternatingRowsDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        grid.AlternatingRowsDefaultCellStyle.Padding = cellPadding;
        grid.AlternatingRowsDefaultCellStyle.Font = theme.FontBody;

        grid.ColumnHeadersDefaultCellStyle.BackColor = theme.HeaderSurface;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = theme.TextSecondary;
        grid.ColumnHeadersDefaultCellStyle.Font = theme.FontBodyMedium;
        grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(D(16), 0, D(16), 0);
        grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = theme.HeaderSurface;
        grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = theme.TextSecondary;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;

        grid.EnableHeadersVisualStyles = false;
        grid.RowTemplate.Height = rowHeight;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight = Math.Max(D(Theme.HeaderHeight), MeasureHeight(theme.FontBodyMedium) + D(15));
        grid.ScrollBars = ScrollBars.Both;
        // AdvancedCellBorderStyle All=Single draws a black frame around the grid; keep row lines only.
        grid.AdvancedCellBorderStyle.Left = grid.AdvancedCellBorderStyle.Right =
            grid.AdvancedCellBorderStyle.Top = grid.AdvancedCellBorderStyle.Bottom =
                DataGridViewAdvancedCellBorderStyle.None;

        foreach (DataGridViewColumn column in grid.Columns)
        {
            column.SortMode = DataGridViewColumnSortMode.Programmatic;
            column.HeaderCell.Style.BackColor = theme.HeaderSurface;
            column.HeaderCell.Style.ForeColor = theme.TextSecondary;
            column.HeaderCell.Style.Font = theme.FontBodyMedium;
            column.HeaderCell.Style.Padding = new Padding(P(10), 0, P(10), 0);
            column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
            bool isCheck = column is DataGridViewCheckBoxColumn;
            column.DefaultCellStyle.Padding = isCheck ? Padding.Empty : cellPadding;
            column.DefaultCellStyle.Alignment = isCheck ? DataGridViewContentAlignment.MiddleCenter : DataGridViewContentAlignment.MiddleLeft;
            if (isCheck)
            {
                column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
                column.HeaderCell.Style.Padding = Padding.Empty;
            }
        }

        FitColumns(grid, theme);
    }

    /// <summary>Restores editing after StyleGrid set the grid read-only.</summary>
    public static void EnableEditing(DataGridView grid, params DataGridViewColumn[] editable)
    {
        grid.ReadOnly = false;
        grid.EditMode = DataGridViewEditMode.EditOnEnter;
        foreach (var column in editable)
        {
            column.ReadOnly = false;
        }
    }

    /// <summary>Raises each column minimum to fit its header and lifts the fill weight to match.</summary>
    public static void FitColumns(DataGridView grid, Theme theme)
    {
        // Padding was tuned at the process DPI and must scale, or secondary monitors get a scrollbar.
        double k = grid.DeviceDpi > 0 ? grid.DeviceDpi / Theme.BaseDpi : 1d;
        int P(int n) => Math.Max(1, (int)Math.Round(n * k));
        int horizontalPadding = P(20);
        int count = grid.Columns.Count;
        if (count == 0)
        {
            return;
        }

        var weights = new double[count];
        double total = 0;

        // Fill distributes from the current width; reset to the design width first for a stable result.
        bool hasDesign = false;
        foreach (DataGridViewColumn column in grid.Columns)
        {
            if (column.AutoSizeMode != DataGridViewAutoSizeColumnMode.None && column.Tag is int w && w > 0)
            {
                hasDesign = true;
                break;
            }
        }
        if (hasDesign)
        {
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            foreach (DataGridViewColumn column in grid.Columns)
            {
                if (column.AutoSizeMode == DataGridViewAutoSizeColumnMode.None) continue;
                if (column.Tag is not int design || design <= 0) continue;
                column.MinimumWidth = 60;
                column.FillWeight = design;
                try
                {
                    column.Width = design;
                }
                catch
                {
                    // Keep the current width on a minimum conflict; never break column building.
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            var column = grid.Columns[i];
            int headerWidth = MeasureWidth(column.HeaderText ?? string.Empty,
                column.HeaderCell.Style.Font ?? theme.FontBodyMedium) + horizontalPadding;

            int minimum = Math.Max(column is DataGridViewCheckBoxColumn ? P(48) : P(52), headerWidth + P(12));

            // Search keeps names readable with both sidebars open: keep the design minimums and
            // allow horizontal scroll instead of squeezing names to one character.
            if (grid is BufferedGrid { KeepSearchIdentityReadable: true })
            {
                int logical = column.Name switch { "name" => 158, "path" => 108, _ => 0 };
                int scaled = (int)Math.Round(logical * grid.DeviceDpi / 96d);
                minimum = Math.Max(minimum, scaled);
            }
            // Time and size columns size from content, not headers, or every row elides at 144 DPI.
            if (column.Name is "modified" or "created" or "time")
            {
                int sample = TextMetrics.Measure("2026-10-19 23:59", theme.FontBody, noPadding: false).Width + P(26);
                minimum = Math.Max(minimum, sample);
            }
            else if (column.Name is "size" or "savings" or "count")
            {
                int sample = TextMetrics.Measure("999.99 MB", theme.FontBody, noPadding: false).Width + P(26);
                minimum = Math.Max(minimum, sample);
            }
            else if (column.Name == "type")
            {
                int sample = TextMetrics.Measure(L10n.T("文本文档", "Text document"), theme.FontBody, noPadding: false).Width + P(26);
                minimum = Math.Max(minimum, sample);
            }
            else if (column.Name is "ext" or "drive")
            {
                int sample = TextMetrics.Measure("jpeg", theme.FontBody, noPadding: false).Width + P(26);
                minimum = Math.Max(minimum, sample);
            }

            column.MinimumWidth = minimum;

            double design = (column.Tag is int w && w > 0 ? w : 120) * k;
            double weight = Math.Max(design, minimum);
            weights[i] = weight;
            total += weight;
        }

        if (total <= 0)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            var column = grid.Columns[i];
            column.FillWeight = (float)Math.Max(1.0, weights[i] * 100.0 / total);
            // No per-column AutoSizeMode.Fill: it makes the header divider undraggable, while grid-level
            // Fill with weights behaves the same and keeps widths the user has dragged.
            if (column.AutoSizeMode != DataGridViewAutoSizeColumnMode.None)
            {
                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.NotSet;
            }
        }

        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
    }


    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DataGridView, object>
        FrozenColumnModes = new();

    private static int _transitionDepth;

    /// <summary>True during a geometry transition. Column width events are ignored then, so
    /// temporary widths never reach the config.</summary>
    public static bool InColumnTransition => _transitionDepth > 0;

    /// <summary>Fallback reset: a transition must never stay true, or column resizing stops working.</summary>
    public static void ResetColumnTransitions()
    {
        var grids = new List<DataGridView>();
        foreach (var pair in FrozenColumnModes)
        {
            grids.Add(pair.Key);
        }

        if (_transitionDepth == 0 && grids.Count == 0)
        {
            return;
        }

        FrozenColumnModes.Clear();
        _transitionDepth = 0;

        foreach (var grid in grids)
        {
            try
            {
                if (grid.IsDisposed)
                {
                    continue;
                }

                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                FitColumns(grid, Theme.Current);
            }
            catch
            {
            }
        }
    }

    /// <summary>Pins column widths to None during a transition: Fill re-distributes on every frame and
    /// leaves trails. Widths are restored once at the end.</summary>
    public static void SetColumnLayoutFrozen(Control root, bool frozen)
    {
        foreach (var grid in GridDescendants(root))
        {
            if (frozen)
            {
                if (grid is BufferedGrid bufferedStart)
                {
                    bufferedStart.ResetTransitionAnchor();
                }

                if (grid.AutoSizeColumnsMode != DataGridViewAutoSizeColumnsMode.Fill ||
                    FrozenColumnModes.TryGetValue(grid, out _))
                {
                    continue;
                }

                FrozenColumnModes.Add(grid, DataGridViewAutoSizeColumnsMode.Fill);
                _transitionDepth++;
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            }
            else if (FrozenColumnModes.TryGetValue(grid, out var remembered))
            {
                FrozenColumnModes.Remove(grid);
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                // Restoring Fill raises ColumnWidthChanged per column; decrement the counter only after.
                FitColumns(grid, Theme.Current);
                if (grid is BufferedGrid bufferedEnd)
                {
                    bufferedEnd.ResetTransitionAnchor();
                }
                grid.Invalidate();
                if (_transitionDepth > 0)
                {
                    _transitionDepth--;
                }
            }
        }

        if (!frozen)
        {
            // CardPanel skipped its region rebuild during the transition; apply it now.
            foreach (var card in CardDescendants(root))
            {
                card.RefreshRegion();
            }

            root.Invalidate(true);
        }
    }

    private static IEnumerable<CardPanel> CardDescendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is CardPanel card)
            {
                yield return card;
            }

            foreach (var deeper in CardDescendants(child))
            {
                yield return deeper;
            }
        }
    }

    private static IEnumerable<DataGridView> GridDescendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is DataGridView grid)
            {
                yield return grid;
            }

            foreach (var deeper in GridDescendants(child))
            {
                yield return deeper;
            }
        }
    }

    public static void MakeDialogResizable(Form form, int edgeSlack = 40)
    {
        NativeScrollbars.AttachTree(form);
        form.FormBorderStyle = FormBorderStyle.Sizable;
    }

    public static int MeasureWidth(Graphics g, string text, Font font) => TextMetrics.Width(text, font);
    public static int MeasureWidth(string text, Font font) => TextMetrics.Width(text, font);

    public static int MeasureHeight(Font font) => Math.Max(TextMetrics.Height("Ag", font), font.Height);

    /// <summary>Suspends layout on the whole subtree to avoid repeated re-layout.</summary>
    public static void SuspendLayoutRecursive(Control root)
    {
        root.SuspendLayout();
        foreach (Control child in root.Controls)
        {
            SuspendLayoutRecursive(child);
        }
    }

    public static void ResumeLayoutRecursive(Control root, bool performLayout = true)
    {
        foreach (Control child in root.Controls)
        {
            ResumeLayoutRecursive(child, performLayout);
        }

        root.ResumeLayout(performLayout);
    }

    /// <summary>Adds a loading strip that floats over the target's first rows. It never docks, so showing it
    /// moves nothing.</summary>
    public static SearchProgressBand AttachProgressBand(Control host, Control target)
    {
        var band = new SearchProgressBand { OverlayTarget = target };
        host.Controls.Add(band);
        host.Controls.SetChildIndex(band, 0);
        host.Resize += (_, _) => band.Align();
        return band;
    }

    /// <summary>Runs work on a background thread behind the loading strip, finishing on the UI thread.</summary>
    public static void RunBackground(Control owner, SearchProgressBand band, object token, string status,
        Func<string> work, Action<string>? uiDone = null)
    {
        band.Begin(token, status);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string message;
            try
            {
                message = work();
            }
            catch (Exception ex)
            {
                message = L10n.T("失败：", "Failed: ") + ex.Message;
            }

            void Back()
            {
                band.End(token);
                uiDone?.Invoke(message);
            }

            try
            {
                if (owner.IsDisposed)
                {
                    return;
                }

                if (owner.InvokeRequired) owner.BeginInvoke(Back);
                else Back();
            }
            catch
            {
            }
        });
    }

    public static int LineHeight(Font font, int verticalPadding = 10) =>
        MeasureHeight(font) + verticalPadding;

    public static int RowHeight { get; set; } = Theme.RowHeightDefault;

    /// <summary>Accepts directory drops; a dropped file contributes its parent directory.</summary>
    public static void AcceptDirectoryDrop(Control target, Action<string> apply)
    {
        void Hook(Control control)
        {
            try
            {
                control.AllowDrop = true;
            }
            catch (Exception)
            {
                // OLE drag-drop needs an STA thread with a message loop; unit tests skip it.
                return;
            }

            control.DragEnter += (_, e) =>
            {
                e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            };
            control.DragDrop += (_, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
                {
                    return;
                }

                string path = paths[0];
                string? directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(directory))
                {
                    return;
                }

                e.Effect = DragDropEffects.Copy;
                apply(directory);
            };

            foreach (Control child in control.Controls)
            {
                Hook(child);
            }
        }

        Hook(target);
    }

    public static void ShowError(IWin32Window? owner, string message) =>
        ShowAlert(owner, L10n.T("操作未完成", "Operation failed"), message, DialogIcon.Error);

    public static void ShowInfo(IWin32Window? owner, string message) =>
        ShowAlert(owner, L10n.T("提示", "Notice"), message, DialogIcon.Info);

    private static void ShowAlert(IWin32Window? owner, string title, string message, DialogIcon icon)
    {
        using var dialog = new ModernModalDialog(title, message, icon, L10n.T("知道了", "OK"), null);
        PresentAlert(dialog, owner);
    }

    private static DialogResult PresentAlert(ModernModalDialog dialog, IWin32Window? owner)
    {
        if (owner is Control control)
        {
            owner = control.FindForm();
            if (owner is Form { IsDisposed: true } or Form { Disposing: true }) owner = null;
        }

        if (owner is not null) return dialog.ShowDialog(owner);
        dialog.StartPosition = FormStartPosition.CenterScreen;
        return dialog.ShowDialog();
    }

    public static DialogResult Confirm(IWin32Window? owner, string title, string message,
        MessageBoxButtons buttons = MessageBoxButtons.YesNo)
    {
        using var dialog = new ModernModalDialog(title, message, DialogIcon.Warning, AlertChoices(buttons));
        return PresentAlert(dialog, owner);
    }

    internal static (string Label, DialogResult Result)[] AlertChoices(MessageBoxButtons buttons) => buttons switch
    {
        MessageBoxButtons.OK => [(L10n.T("知道了", "OK"), DialogResult.OK)],
        MessageBoxButtons.OKCancel => [(L10n.T("确认", "Confirm"), DialogResult.OK), (L10n.T("取消", "Cancel"), DialogResult.Cancel)],
        MessageBoxButtons.YesNo => [(L10n.T("确认", "Confirm"), DialogResult.Yes), (L10n.T("取消", "Cancel"), DialogResult.No)],
        MessageBoxButtons.YesNoCancel => [(L10n.T("是", "Yes"), DialogResult.Yes), (L10n.T("否", "No"), DialogResult.No), (L10n.T("取消", "Cancel"), DialogResult.Cancel)],
        MessageBoxButtons.RetryCancel => [(L10n.T("重试", "Retry"), DialogResult.Retry), (L10n.T("取消", "Cancel"), DialogResult.Cancel)],
        MessageBoxButtons.AbortRetryIgnore => [(L10n.T("中止", "Abort"), DialogResult.Abort), (L10n.T("重试", "Retry"), DialogResult.Retry), (L10n.T("忽略", "Ignore"), DialogResult.Ignore)],
        MessageBoxButtons.CancelTryContinue => [(L10n.T("取消", "Cancel"), DialogResult.Cancel), (L10n.T("重试", "Retry"), DialogResult.TryAgain), (L10n.T("继续", "Continue"), DialogResult.Continue)],
        _ => throw new ArgumentOutOfRangeException(nameof(buttons)),
    };
}

public enum DialogIcon
{
    Info,
    Warning,
    Error,
}

public sealed class ModernModalDialog : DeskDialog
{
    private readonly string _message;
    private readonly DialogIcon _icon;
    private readonly List<FluentButton> _actions = new();
    private int _messageHeight;
    private int _bodyScroll;

    private readonly List<(string Text, int Height, bool GapBefore)> _paragraphs = new();
    private const int ParagraphGap = DialogStyle.Gap;
    private const int Inner = 16;
    private const int IconSize = 30;
    private const int DialogWidth = 620;

    private int _dpi = 96;

    private bool _relayouting;
    private bool _relayoutAgain;

    private const int WM_DPICHANGED = 0x02E0;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (m.Msg == WM_DPICHANGED)
        {
            // WinForms rescales the form to the suggested rect before raising the event; lay out again.
            Relayout();
            PostRelayout();
        }
    }

    /// <summary>Re-lays out after the current message: some rescaling lands only then.</summary>
    private void PostRelayout()
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(Relayout));
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        PostRelayout();
    }

    private int Px(int n) => Math.Max(1, (int)Math.Round(n * _dpi / 96d));

    private int PadX => SheetBounds.Left + Px(Inner);
    private int TextLeft => PadX + Px(IconSize) + Px(12);
    private int BodyTop => SheetBounds.Top + Px(Inner);
    internal int TextAreaWidth => ClientSize.Width - TextLeft - PadX;
    internal IReadOnlyList<(string Text, int Height, bool GapBefore)> Lines => _paragraphs;
    internal int BodyViewport => Math.Max(1, SheetBounds.Bottom - Px(Inner) - BodyTop);
    internal int MaxBodyScroll => Math.Max(0, _messageHeight - BodyViewport);

    /// <summary>Layout follows the monitor the window lands on; DeviceDpi is the primary screen pre-handle.</summary>
    private int MeasureDpi()
    {
        if (IsHandleCreated)
        {
            uint dpi = Native.Win32.GetDpiForWindow(Handle);
            if (dpi > 0)
            {
                return (int)dpi;
            }
        }

        return DeviceDpi > 0 ? DeviceDpi : 96;
    }

    public ModernModalDialog(string title, string message, DialogIcon icon, string primaryBtnText, string? secondaryBtnText)
        : this(title, message, icon, string.IsNullOrEmpty(secondaryBtnText)
            ? [(primaryBtnText, DialogResult.OK)]
            : [(primaryBtnText, DialogResult.OK), (secondaryBtnText, DialogResult.Cancel)])
    {
    }

    internal ModernModalDialog(string title, string message, DialogIcon icon,
        IReadOnlyList<(string Label, DialogResult Result)> actions)
    {
        _message = message;
        _icon = icon;

        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        MaximizeBox = false;
        MinimizeBox = false;
        Text = title;
        AccessibleName = title;
        AccessibleDescription = message;

        var theme = Theme.Current;
        BackColor = theme.Surface;
        ForeColor = theme.TextPrimary;
        Font = theme.FontBody;
        InstallSheet();

        for (int i = 0; i < actions.Count; i++)
        {
            var (label, result) = actions[i];
            var action = new FluentButton
            {
                Text = label,
                AutoFit = false,
                TabStop = true,
                TabIndex = actions.Count - i - 1,
                Tone = i != 0 || result == DialogResult.Cancel ? FluentButton.ButtonTone.Neutral
                    : icon == DialogIcon.Warning && result is DialogResult.OK or DialogResult.Yes
                        ? FluentButton.ButtonTone.DangerSolid : FluentButton.ButtonTone.Primary,
                DialogResult = result,
            };
            DialogStyle.Command(action);
            action.CornerBackdrop = theme.Background;
            _actions.Add(action);
            Controls.Add(action);
        }

        AcceptButton = _actions[0];
        ActiveControl = _actions[0];
        CancelButton = _actions.Find(b => b.DialogResult == DialogResult.Cancel)
            ?? _actions.Find(b => b.DialogResult == DialogResult.No)
            ?? (_actions.Count == 1 ? _actions[0] : null);
        Relayout();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape && CancelButton is null)
        {
            DialogResult = DialogResult.Cancel;
            return true;
        }
        if (MaxBodyScroll != 0)
        {
            int? next = keyData switch
            {
                Keys.PageUp => _bodyScroll - BodyViewport,
                Keys.PageDown => _bodyScroll + BodyViewport,
                Keys.Home => 0,
                Keys.End => MaxBodyScroll,
                _ => null,
            };
            if (next is int position)
            {
                ScrollBody(position);
                return true;
            }
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (MaxBodyScroll == 0) return;
        int lines = SystemInformation.MouseWheelScrollLines;
        int step = lines < 0 ? BodyViewport : Px(18) * lines;
        ScrollBody(_bodyScroll - e.Delta * step / SystemInformation.MouseWheelScrollDelta);
    }

    private void ScrollBody(int position)
    {
        int target = Math.Clamp(position, 0, MaxBodyScroll);
        if (target == _bodyScroll) return;
        _bodyScroll = target;
        Invalidate(new Rectangle(0, BodyTop, ClientSize.Width, BodyViewport));
    }

    /// <summary>Layout must be reentrant: setting ClientSize raises WM_DPICHANGED (three in a row at
    /// 96↔144), which would re-enter with the old wrap width.</summary>
    private void Relayout()
    {
        if (_relayouting)
        {
            _relayoutAgain = true;
            return;
        }

        _relayouting = true;
        try
        {
            for (int pass = 0; pass < 4; pass++)
            {
                _relayoutAgain = false;
                RelayoutCore();
                if (!_relayoutAgain)
                {
                    break;
                }
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    /// <summary>Wraps and sizes at the current monitor DPI; rerun after handle creation and monitor changes.</summary>
    private void RelayoutCore()
    {
        var theme = Theme.Current;
        _dpi = MeasureDpi();
        var work = (IsHandleCreated ? Screen.FromHandle(Handle) : Screen.FromRectangle(Bounds)).WorkingArea;
        int width = Math.Min(Px(DialogWidth), work.Width);
        var sheet = new DialogStyle.Sheet(_dpi, width, 0, true);
        int textWidth = Math.Max(1, sheet.Span - Px(IconSize) - Px(12));

        // Only a created handle yields a Graphics with the real DPI; construction falls back to the screen DC.
        using Graphics? g = IsHandleCreated ? CreateGraphics() : null;

        // Per-paragraph heights keep a bad wrap estimate from pushing the last paragraph under the buttons.
        int lineHeight = (int)Math.Round(LineHeightOf(theme.FontBody, g) * 1.3);
        int textHeight = 0;
        _paragraphs.Clear();

        foreach (string paragraph in _message.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string text = paragraph.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            List<string> lines = WrapLines(text, theme.FontBody, textWidth, g);
            for (int i = 0; i < lines.Count; i++)
            {
                _paragraphs.Add((lines[i], lineHeight, GapBefore: i == 0 && _paragraphs.Count > 0));
            }
        }

        foreach (var (_, lineHeightPx, gapBefore) in _paragraphs)
        {
            textHeight += lineHeightPx + (gapBefore ? Px(ParagraphGap) : 0);
        }

        _messageHeight = Math.Max(lineHeight, textHeight);

        int footer = sheet.Row + 2 * sheet.FooterGap;
        int preferred = sheet.Top + Math.Max(Px(IconSize), _messageHeight) + Px(Inner) + footer;
        int height = Math.Min(preferred, work.Height - Px(12));
        var size = new Size(width, height);
        if (IsHandleCreated) Size = size;
        else ClientSize = size;

        foreach (var action in _actions) DialogStyle.Command(action);
        sheet.Buttons(height - footer, true, _actions.ToArray());
        SetSheetBounds(sheet.Card(height));
        _bodyScroll = Math.Clamp(_bodyScroll, 0, MaxBodyScroll);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Relayout();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Relayout();
        Invalidate();
    }

    internal static List<string> WrapLines(string text, Font font, int width, Graphics? g = null)
    {
        var lines = new List<string>();
        string current = string.Empty;

        foreach (string token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string piece in SplitToken(token, font, width, g))
            {
                if (current.Length > 0 && MeasureWidth(current + " " + piece, font, g) > width)
                {
                    lines.Add(current);
                    current = piece;
                }
                else
                {
                    current = current.Length == 0 ? piece : current + " " + piece;
                }
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    // A token without a break opportunity (a long path) overflows the text rectangle and
    // DrawText clips its tail, so cut it by characters first.
    private static IEnumerable<string> SplitToken(string token, Font font, int width, Graphics? g)
    {
        if (MeasureWidth(token, font, g) <= width)
        {
            yield return token;
            yield break;
        }

        int start = 0;
        while (start < token.Length)
        {
            int length = FitLength(token, start, font, width, g);
            if (length > 1 && start + length < token.Length && char.IsHighSurrogate(token[start + length - 1]))
            {
                length--;
            }

            yield return token.Substring(start, length);
            start += length;
        }
    }

    private static int FitLength(string text, int start, Font font, int width, Graphics? g)
    {
        int low = 1;
        int high = text.Length - start;
        int best = 1;

        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (MeasureWidth(text.Substring(start, mid), font, g) <= width)
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return best;
    }

    // Measure at the paint DPI; the screen DC may belong to a different monitor.
    private static int MeasureWidth(string text, Font font, Graphics? g) =>
        g is null
            ? TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Width
            : TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Width;

    // Ui.MeasureHeight uses the global TextMetrics DPI, which overstates line height on another monitor.
    private static int LineHeightOf(Font font, Graphics? g) =>
        g is null
            ? Ui.MeasureHeight(font)
            : Math.Max(font.Height,
                TextRenderer.MeasureText(g, "Ag", font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix).Height);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        base.OnPaint(e);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var accent = _icon switch
        {
            DialogIcon.Warning => theme.Warning,
            DialogIcon.Error => theme.Danger,
            _ => theme.Primary,
        };

        var iconTile = new Rectangle(PadX, BodyTop, Px(IconSize), Px(IconSize));
        DialogStyle.Badge(g, iconTile, _icon == DialogIcon.Info ? AppIcon.Info : AppIcon.Warning,
            accent, Theme.Blend(theme.Surface, accent, .12));

        int textWidth = TextAreaWidth;
        int textY = BodyTop - _bodyScroll + Math.Max(0, (BodyViewport - _messageHeight) / 2);
        var state = g.Save();
        g.SetClip(new Rectangle(TextLeft, BodyTop, textWidth, BodyViewport), CombineMode.Intersect);
        foreach (var (line, height, gapBefore) in _paragraphs)
        {
            if (gapBefore)
            {
                textY += Px(ParagraphGap);
            }

            if (textY >= BodyTop + BodyViewport) break;
            if (textY + height <= BodyTop)
            {
                textY += height;
                continue;
            }

            TextRenderer.DrawText(g, line, theme.FontBody,
                new Rectangle(TextLeft, textY, textWidth, height),
                theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);

            textY += height;
        }
        g.Restore(state);

        if (MaxBodyScroll == 0) return;
        int railWidth = Px(3);
        int x = SheetBounds.Right - Px(Inner / 2) - railWidth / 2;
        int thumbHeight = Math.Min(BodyViewport, Math.Max(Px(18), (int)((long)BodyViewport * BodyViewport / _messageHeight)));
        int y = BodyTop + (int)((long)_bodyScroll * (BodyViewport - thumbHeight) / MaxBodyScroll);
        using var rail = new SolidBrush(theme.Border);
        using var thumb = new SolidBrush(theme.TextMuted);
        g.FillRectangle(rail, x, BodyTop, railWidth, BodyViewport);
        g.FillRectangle(thumb, x, y, railWidth, thumbHeight);
    }
}
