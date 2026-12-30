using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace DiskAtlas.UI;

/// <summary>Read-only, wrapped document viewport. Its cost is proportional to visible rows,
/// not the size of the loaded document or the count of off-screen matches.</summary>
internal sealed class FullTextPreviewView : Control, IWheelScrollTarget
{
    private const TextFormatFlags Ink = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.ExpandTabs;
    private readonly VScrollBar _bar = new() { Dock = DockStyle.Right, TabStop = false };
    private int[] _starts = [0];
    private readonly Dictionary<(int Start,int Width),int> _wraps = new();
    private (int Start,int Length)[] _matches = [];
    private (int Start,int End)[] _highlightRuns = [];
    private (int Start,int Length)? _active;
    private string _document = "";
    private int _top, _anchor, _caret, _wheel;
    private bool _syncBar, _selecting;
    private readonly record struct VisualLine(int Start,int End,int Next,int Number);
    private int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));
    private int RowHeight => Math.Max(D(18), Font.Height+D(4));
    private int Gutter => Math.Max(D(26),TextMetrics.Width(_starts.Length.ToString(CultureInfo.CurrentCulture),Theme.Current.FontCaption)+D(12));
    private int DocumentWidth => Math.Max(1, ClientSize.Width-_bar.Width-Gutter-D(6));

    internal FullTextPreviewView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        AccessibleName = L10n.T("文档正文", "Document contents");
        AccessibleRole = AccessibleRole.Text;
        TabStop = true;
        Cursor = Cursors.IBeam;
        _bar.AccessibleName = L10n.T("滚动文档", "Scroll document");
        _bar.ValueChanged += (_,_) => { if (!_syncBar) { _top = _bar.Value; Invalidate(); } };
        _bar.Scroll += (_,e) =>
        {
            if (e.Type is ScrollEventType.SmallIncrement or ScrollEventType.SmallDecrement or
                ScrollEventType.LargeIncrement or ScrollEventType.LargeDecrement)
            {
                int direction = e.Type is ScrollEventType.SmallIncrement or ScrollEventType.LargeIncrement ? 1 : -1;
                MoveRows(direction*(e.Type is ScrollEventType.SmallIncrement or ScrollEventType.SmallDecrement
                    ? 1 : Math.Max(1,Height/RowHeight-1)));
                e.NewValue = _bar.Value;
            }
        };
        Controls.Add(_bar);
        var menu = ThemedMenus.Apply(new ContextMenuStrip());
        var copy = new TintedMenuItem(L10n.T("复制", "Copy")) { Glyph = AppIcon.Copy, ShortcutKeyDisplayString = "Ctrl+C" };
        var all = new ToolStripMenuItem(L10n.T("全选", "Select all")) { ShortcutKeyDisplayString = "Ctrl+A" };
        copy.Click += (_,_) => CopySelection();
        all.Click += (_,_) => SelectAllText();
        menu.Opening += (_,_) => { copy.Enabled = _anchor != _caret; all.Enabled = TextLength != 0; };
        ContextMenuStrip = menu;
        Disposed += (_,_) => menu.Dispose();
    }

    [Browsable(false)]
    public int TextLength => Text.Length;
    internal string SelectedText => Text[Math.Min(_anchor,_caret)..Math.Max(_anchor,_caret)];

    public override string Text
    {
        get => _document;
        set
        {
            value ??= "";
            if (_document == value) return;
            var starts = new List<int> { 0 };
            for (int i=0; i<value.Length; i++) if (value[i]=='\n') starts.Add(i+1);
            _document = value;
            _starts = starts.ToArray();
            _anchor = _caret = _top = _wheel = 0;
            _wraps.Clear();
            _matches = [];
            _highlightRuns = [];
            _active = null;
            RefreshScroll();
            Invalidate();
            OnTextChanged(EventArgs.Empty);
        }
    }

    internal void Clear() => Text = "";
    internal void SetMatches(List<(int Start,int Length)> matches, int active)
    {
        _matches = matches.ToArray();
        var bounds = new List<(int Start,int End)>(_matches.Length);
        foreach (var m in _matches)
        {
            int start = m.Start, end = start+m.Length;
            if (bounds.Count > 0 && start <= bounds[^1].End)
                bounds[^1] = (bounds[^1].Start,Math.Max(bounds[^1].End,end));
            else bounds.Add((start,end));
        }
        _highlightRuns = bounds.ToArray();
        _active = (uint)active < (uint)_matches.Length ? _matches[active] : null;
        Invalidate();
    }

    internal void Reveal(int index)
    {
        if ((uint)index >= (uint)_matches.Length) return;
        var match = _matches[index];
        _active = match;
        using var g = CreateGraphics();
        var shown = VisibleLines(g, Text, _starts);
        if (shown.Count < 2 || match.Start < _top || match.Start >= shown[^1].Start)
        {
            int start = _starts[LogicalLine(match.Start)];
            // Long single-line formats must not force a scan from byte zero.
            if (match.Start-start>DocumentWidth*2 || match.Start>=Wrap(g,start,DocumentWidth).End) start=match.Start;
            SetTop(start);
        }
        Invalidate();
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new PreviewAccessibility(this);
    private sealed class PreviewAccessibility(FullTextPreviewView owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.Text;
        public override AccessibleStates State => base.State | AccessibleStates.ReadOnly;
        public override string? Value { get => owner.Text; set { } }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RefreshScroll();
    }
    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        _wraps?.Clear();
        Invalidate();
    }
    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        _wraps.Clear();
        RefreshScroll();
        Invalidate();
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    private void RefreshScroll()
    {
        if (_bar is null) return;
        _syncBar = true;
        try
        {
            _bar.Width = Math.Max(D(13),SystemInformation.VerticalScrollBarWidth);
            _bar.LargeChange = Math.Min(Math.Max(1,TextLength),Math.Max(1,Height/RowHeight)*Math.Max(1,DocumentWidth/Math.Max(1,D(7))));
            _bar.Maximum = Math.Max(0,TextLength + _bar.LargeChange-2);
            _bar.Value = Math.Clamp(_top,0,Math.Max(0,TextLength-1));
            _bar.Enabled = TextLength != 0;
        }
        finally { _syncBar = false; }
    }

    private void SetTop(int start)
    {
        if (TextLength==0) return;
        _top = Math.Clamp(start,0,TextLength-1);
        if (_top>0 && char.IsLowSurrogate(Text[_top]) && char.IsHighSurrogate(Text[_top-1])) _top--;
        _syncBar = true;
        try { _bar.Value = Math.Clamp(_top,0,_bar.Maximum); }
        finally { _syncBar = false; }
        Invalidate();
    }

    private int LogicalLine(int index) => LogicalLine(index, _starts);
    private static int LogicalLine(int index, int[] starts)
    {
        int n = Array.BinarySearch(starts, index);
        return Math.Max(0,n<0 ? ~n-1 : n);
    }

    private int EndOf(int line) => EndOf(line, Text.Length, _starts);
    private static int EndOf(int line, int length, int[] starts) =>
        line+1 < starts.Length ? starts[line+1]-1 : length;

    private int Measure(Graphics g,int start,int end) => Measure(g, start, end, Text);
    private int Measure(Graphics g,int start,int end,string text)
    {
        if (start>=end) return 0;
        return TextRenderer.MeasureText(g,text[start..end],Font,Size.Empty,Ink).Width;
    }

    private VisualLine Wrap(Graphics g,int start,int width) => Wrap(g, start, width, Text, _starts);
    private VisualLine Wrap(Graphics g,int start,int width,string text,int[] starts)
    {
        int line = LogicalLine(start, starts), end = EndOf(line, text.Length, starts);
        if (start>=end) return new VisualLine(start,start,Math.Min(text.Length,start+1),line);
        bool current = ReferenceEquals(text, Text);
        int stop;
        if (!current || !_wraps.TryGetValue((start,width),out stop))
        {
            int lo = start+1, hi = Math.Min(end,start+Math.Max(16,width*2));
            int picked = start+1;
            while (lo<=hi)
            {
                int mid=lo+(hi-lo)/2;
                if (Measure(g,start,mid,text)<=width) { picked=mid; lo=mid+1; }
                else hi=mid-1;
            }
            stop=picked;
            // Prefer nearby word boundaries without breaking long tokens or CJK wrapping.
            if (stop<end && !char.IsWhiteSpace(text[stop]))
            {
                int min = start+Math.Max(1,(stop-start)*3/4);
                for (int i=stop-1; i>=min; i--)
                    if (char.IsWhiteSpace(text[i])) { stop=i+1; break; }
            }
            if (stop<end && char.IsLowSurrogate(text[stop]) && char.IsHighSurrogate(text[stop-1]))
                stop = stop-1>start ? stop-1 : stop+1;
            if (current && ReferenceEquals(text, Text))
            {
                if (_wraps.Count>=4096) _wraps.Clear();
                _wraps[(start,width)] = stop;
            }
        }
        int next = stop == end && line+1<starts.Length ? starts[line+1] : stop;
        return new VisualLine(start,stop,next,line);
    }

    private List<VisualLine> VisibleLines(Graphics g,string text,int[] starts)
    {
        int rows = Height / RowHeight + 1;
        var shown = new List<VisualLine>(Math.Min(100,rows));
        if (text.Length==0) return shown;
        int i=Math.Min(_top,text.Length-1), width=DocumentWidth;
        for (int n=0; n<rows && i<text.Length; n++)
        {
            var line = Wrap(g,i,width,text,starts);
            shown.Add(line);
            if (line.Next<=i) break;
            i=line.Next;
        }
        return shown;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var t=Theme.Current;
        var g=e.Graphics;
        var doc = new Rectangle(0,0,Math.Max(0,Width-_bar.Width),Height);
        using(var background=new SolidBrush(BackColor)) g.FillRectangle(background,doc);
        string text = Text;
        int[] starts = _starts;
        var highlights = _highlightRuns;
        var activeMatch = _active;
        var shown = VisibleLines(g, text, starts);
        int y=0, prev=-1, gutter=Gutter;
        int anchor=Math.Min(_anchor,_caret), caret=Math.Max(_anchor,_caret);
        bool contrast=SystemInformation.HighContrast;
        Color ordinary=contrast ? SystemColors.WindowText : ForeColor;
        Color marker=contrast ? SystemColors.Highlight : t.HighlightBack;
        Color active=contrast ? SystemColors.Highlight : t.PrimarySolid;
        Color selected=contrast ? SystemColors.Highlight : t.PrimarySubtle;
        Color invert=contrast ? SystemColors.HighlightText : Color.White;
        using var markBrush=new SolidBrush(marker);
        using var activeBrush=new SolidBrush(active);
        using var selectionBrush=new SolidBrush(selected);
        var state=g.Save();
        g.SetClip(doc,CombineMode.Intersect);
        foreach (var line in shown)
        {
            if (line.Number!=prev && line.Start==starts[line.Number])
            {
                TextRenderer.DrawText(g,(line.Number+1).ToString(CultureInfo.CurrentCulture),t.FontCaption,
                    new Rectangle(0,y,gutter-D(5),RowHeight),contrast ? SystemColors.WindowText : t.TextMuted,
                    Ink|TextFormatFlags.Right|TextFormatFlags.VerticalCenter);
            }
            prev=line.Number;
            if (line.End>line.Start)
            {
                var rect=new Rectangle(gutter,y,DocumentWidth,RowHeight);
                void PaintRange(int a,int b,Brush fill,Color? ink)
                {
                    a=Math.Max(a,line.Start); b=Math.Min(b,line.End);
                    if (a>=b) return;
                    int x=gutter+Measure(g,line.Start,a,text), w=Measure(g,line.Start,b,text)-x+gutter;
                    if(w<=0)return;
                    var r=new Rectangle(x,y,w,RowHeight);
                    g.FillRectangle(fill,r);
                    if(ink.HasValue)
                    {
                        var clip=g.Save();
                        g.SetClip(r,CombineMode.Intersect);
                        TextRenderer.DrawText(g,text[line.Start..line.End],Font,rect,ink.Value,Ink|TextFormatFlags.VerticalCenter);
                        g.Restore(clip);
                    }
                }
                int low=0, high=highlights.Length;
                while(low<high)
                {
                    int j=low+(high-low)/2;
                    if(highlights[j].End<=line.Start)low=j+1;else high=j;
                }
                for(int j=low; j<highlights.Length && highlights[j].Start<line.End; j++)
                    PaintRange(highlights[j].Start,highlights[j].End,markBrush,null);
                TextRenderer.DrawText(g,text[line.Start..line.End],Font,rect,ordinary,Ink|TextFormatFlags.VerticalCenter);
                if(contrast)
                    for(int j=low;j<highlights.Length && highlights[j].Start<line.End;j++)
                        PaintRange(highlights[j].Start,highlights[j].End,markBrush,invert);
                if(activeMatch is { } m) PaintRange(m.Start,m.Start+m.Length,activeBrush,invert);
                PaintRange(anchor,caret,selectionBrush,contrast?invert:ordinary);
            }
            y+=RowHeight;
        }
        g.Restore(state);
        if(Focused && ShowFocusCues && doc.Height>8 && doc.Width>8)
        {
            using var pen=new Pen(contrast?SystemColors.WindowText:t.BorderFocus);
            g.DrawRectangle(pen,Rectangle.Inflate(doc,-1,-1));
        }
    }

    private int PreviousRow(Graphics g,int start)
    {
        if (start<=0) return 0;
        int line=LogicalLine(start);
        if (start==_starts[line]) line--;
        int width=DocumentWidth;
        int at=Math.Max(_starts[line],start-Math.Max(40,width*2));
        while (at<start)
        {
            var v=Wrap(g,at,width);
            if(v.Next>=start || v.Next<=at) break;
            at=v.Next;
        }
        return at;
    }
    private void MoveRows(int count)
    {
        if (TextLength==0) return;
        using var g=CreateGraphics();
        int at=_top;
        for(int i=0;i<Math.Abs(count);i++)
            at=count<0 ? PreviousRow(g,at) : Math.Min(TextLength-1,Wrap(g,at,DocumentWidth).Next);
        SetTop(at);
    }
    public bool HandleWheel(int delta)
    {
        if (TextLength == 0 || delta == 0) return false;
        int rows = SystemInformation.MouseWheelScrollLines;
        if (rows == 0) return false;
        _wheel += delta;
        int steps = _wheel / 120;
        _wheel %= 120;
        if (steps != 0) MoveRows(-steps * (rows < 0 ? Math.Max(1, Height/RowHeight - 1) : rows));
        return true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (!HandleWheel(e.Delta)) { base.OnMouseWheel(e); return; }
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
    }

    private int Hit(Point location)
    {
        if(TextLength==0) return 0;
        using var g=CreateGraphics();
        string text = Text;
        var shown = VisibleLines(g,text,_starts);
        if(shown.Count==0)return 0;
        var line=shown[Math.Clamp(location.Y/RowHeight,0,shown.Count-1)];
        int x=location.X-Gutter;
        int lo=line.Start, hi=line.End;
        while(lo<hi)
        {
            int mid=lo+(hi-lo+1)/2;
            if(Measure(g,line.Start,mid,text)>x)hi=mid-1;else lo=mid;
        }
        return lo;
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left)return;
        Focus();
        int hit=Hit(e.Location);
        if((ModifierKeys&Keys.Shift)==0)_anchor=hit;
        _caret=hit;
        _selecting=Capture=true;
        Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(!_selecting || !Capture)return;
        if(e.Y<0 || e.Y>=Height)MoveRows(e.Y<0?-1:1);
        _caret=Hit(e.Location);
        Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button==MouseButtons.Left && _selecting)
        {
            _caret=Hit(e.Location);
            _selecting=Capture=false;
            Invalidate();
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if(!Capture)_selecting=false;
    }

    private void CopySelection()
    {
        var value=SelectedText;
        if(value.Length==0)return;
        try { Clipboard.SetText(value); } catch (System.Runtime.InteropServices.ExternalException) { }
    }
    private void SelectAllText() { _anchor=0; _caret=TextLength; Invalidate(); }
    protected override bool IsInputKey(Keys keyData) =>
        (keyData&Keys.KeyCode) is Keys.Home or Keys.End or Keys.Left or Keys.Right or Keys.Up or Keys.Down
            or Keys.PageUp or Keys.PageDown || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if(e.Control && e.KeyCode==Keys.C)CopySelection();
        else if(e.Control && e.KeyCode==Keys.A)SelectAllText();
        else if(e.KeyCode is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown)
            MoveRows(e.KeyCode switch { Keys.Up=>-1,Keys.Down=>1,Keys.PageUp=>-Math.Max(1,Height/RowHeight-1),_=>Math.Max(1,Height/RowHeight-1) });
        else if(e.KeyCode is Keys.Home or Keys.End or Keys.Left or Keys.Right)
        {
            int next=e.KeyCode switch
            {
                Keys.Home=>e.Control?0:_starts[LogicalLine(_caret)],
                Keys.End=>e.Control?TextLength:EndOf(LogicalLine(_caret)),
                Keys.Left=>Math.Max(0,_caret-1),
                _=>Math.Min(TextLength,_caret+1)
            };
            if(!e.Shift)_anchor=next;
            _caret=next;
            using var g=CreateGraphics();
            var shown = VisibleLines(g,Text,_starts);
            if(shown.Count==0 || next<_top || next>=shown[^1].Next)SetTop(next);
            Invalidate();
        }
        else { base.OnKeyDown(e); return; }
        e.SuppressKeyPress=true;
    }
}
