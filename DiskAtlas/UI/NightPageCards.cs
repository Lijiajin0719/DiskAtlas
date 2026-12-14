namespace DiskAtlas.UI;

/// <summary>Groups a page's command rows into cards with the same gutters as SearchPage.</summary>
internal sealed class NightPageCards : Panel
{
    private readonly CardPanel _card;
    private readonly List<Control> _rows = new();
    private readonly List<(Control Host,int Top,int Bottom)> _bodies = new();
    private bool _busy;
    private NightPageCards(Control page, Control[] rows, bool smoothCorners = false)
    {
        _card = new CardPanel { Name = "PageCommandCard", SmoothCorners = smoothCorners };
        Name="PageCommandBand"; Dock=DockStyle.Top; TabStop=false; DoubleBuffered=true;
        Controls.Add(_card);
        foreach(var row in rows) AddRow(row);
        page.Controls.Add(this); SendToBack();
        VisibleChanged+=(_,_)=>Arrange(); SizeChanged+=(_,_)=>Arrange();

        ApplyColors(); Arrange();
    }
    internal static NightPageCards Install(Control page, params Control[] rows)=>new(page,rows);
    internal static NightPageCards InstallSmooth(Control page, params Control[] rows) => new(page, rows, true);
    private DetailPaneButton? _inspector;
    internal void SetInspector(DetailPaneButton button){
        _inspector=button;_card.Controls.Add(button);button.BringToFront();Arrange();
    }
    internal void AddRow(Control row)
    {
        _rows.Add(row);row.Dock=DockStyle.Top;_card.Controls.Add(row);row.BringToFront();
        row.Layout+=(_,_)=>{if(!_busy)PlaceInspector();};row.SizeChanged+=(_,_)=>Arrange();row.VisibleChanged+=(_,_)=>Arrange();
        row.ControlAdded+=(_,_)=>{if(IsHandleCreated) ApplyColors();};
        Arrange();
    }
    internal NightPageCards Body(Control host,int top=0,int bottom=12)
    {
        _bodies.Add((host,top,bottom));Arrange();return this;
    }
    internal static void RefreshOn(Control page)
    {
        if(page.Controls["PageCommandBand"] is NightPageCards band)
        {band.ApplyColors();band.Arrange();}
    }
    internal void ApplyColors()
    {
        var t=Theme.Current;BackColor=t.Background;
        var fill=t.Surface;
        _card.BackColor=fill;
        void Tint(Control c)
        {
            if(c is PageHeader or Label || c.GetType()==typeof(Panel) || c is FlowLayoutPanel or TableLayoutPanel)
            { c.BackColor=fill;foreach(Control child in c.Controls)Tint(child); }
        }
        foreach(Control row in _rows)Tint(row);
        _card.Invalidate(true);
    }
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);Arrange();}
    protected override void OnDpiChangedAfterParent(EventArgs e){base.OnDpiChangedAfterParent(e);Arrange();}
    // One physical rhythm across buttons, native combo HWNDs and editors; normalizing actual
    // bounds also covers controls created after a theme or monitor change.
    private static void NormalizeTools(Control node)
    {
        if(node is PageHeader or MetricCard)return;
        if(node is FlowLayoutPanel flow){
            int D(int n)=>Math.Max(1,flow.LogicalToDeviceUnits(n));
            int h=NightCommandChrome.RowHeight(D(34),D(10),Theme.Current);
            foreach(Control c in flow.Controls){
                if(c is not (FluentButton or ThemedComboBox or ThemedTextBox or ThemedNumericBox or CalendarField or InlineLabel or ThemedCheckBox or Label))continue;
                // Measure label text before AutoSize; the measured width is otherwise the current wrapped width.
                if(c is Label l)
                {
                    if(l.AutoSize)l.AutoSize=false;
                    int text=TextMetrics.Width(l.Text ?? string.Empty,l.Font,noPadding:false);
                    int target=Math.Max(D(2),text+D(2));
                    if(l.Width!=target)l.Width=target;
                    if(l.Height!=h)l.Height=h;
                    if(l.TextAlign is ContentAlignment.TopLeft or ContentAlignment.MiddleLeft)l.TextAlign=ContentAlignment.MiddleLeft;
                }
                if(c is InlineLabel il)il.RowHeight=h;
                if(c is ThemedComboBox cb) cb.SetCommandHeight(h);
                else if(c.Height!=h)c.Height=h;
                var m=c.Margin;var margin=new Padding(m.Left,0,m.Right,D(4));
                if(m!=margin)c.Margin=margin;
            }
        }
        if(node is FlowLayoutPanel or TableLayoutPanel || node.GetType()==typeof(Panel))
          foreach(Control child in node.Controls)if(child.HasChildren)NormalizeTools(child);
    }
    // Anchor to the physical control row, not the card's bottom padding; flow rows may wrap.
    private void PlaceInspector()
    {
        var row=_rows.LastOrDefault(x=>x.Visible);
        if(_inspector is not {} cmd||row==null||!row.IsHandleCreated||_card.ClientSize.Height<2)return;
        Rectangle anchor=Rectangle.Empty;
        void Visit(Control c,int x,int y){
            if(!c.Visible)return;
            x+=c.Left;y+=c.Top;
            if(c is FlowLayoutPanel or TableLayoutPanel||c.GetType()==typeof(Panel)){
                foreach(Control child in c.Controls)Visit(child,x,y);
            }else if(c.Width>0&&c.Height>0&&c is not Label){
                var item=new Rectangle(x,y,c.Width,c.Height);
                if(item.Bottom>anchor.Bottom || (item.Bottom==anchor.Bottom&&item.Right>anchor.Right))anchor=item;
            }
        }
        Visit(row,0,0);
        int side=cmd.CommandSide,d=Math.Max(1,LogicalToDeviceUnits(13));
        int center=anchor.IsEmpty?row.Top+row.Height/2:anchor.Top+anchor.Height/2;
        var target=new Rectangle(Math.Max(0,_card.ClientSize.Width-d-side),Math.Clamp(center-side/2,1,Math.Max(1,_card.ClientSize.Height-side-1)),side,side);
        if(cmd.Bounds!=target)cmd.Bounds=target;
        if(_card.Controls.GetChildIndex(cmd)!=0)cmd.BringToFront();
    }
    private void Arrange()
    {
        if(_busy || IsDisposed || _card is null || Width<2)return;
        _busy=true;
        try{
            int D(int n)=>n==0?0:Math.Max(1,LogicalToDeviceUnits(n));
            int edge=D(Width<D(580)?9:12),top=D(12),gap=D(10),w=Math.Max(1,Width-edge*2);
            int radius = _card.SmoothCorners ? Theme.RadiusCard : D(Theme.RadiusCard);
            if (_card.Radius != radius) _card.Radius = radius;
            var line = _card.SmoothCorners ? new Padding(D(10), D(3), D(10), D(3)) : new Padding(1);
            if (_card.Padding != line) _card.Padding = line;
            if(_card.Left!=edge||_card.Top!=top||_card.Width!=w)_card.SetBounds(edge,top,w,Math.Max(1,_card.Height));
            foreach(var (host,t,b) in _bodies) {
                var pad=new Padding(edge,D(t),edge,D(b));
                if(!host.IsDisposed&&host.Padding!=pad)host.Padding=pad;
            }
            var last=_rows.LastOrDefault(r=>r.Visible);
            foreach(var row in _rows){
                NormalizeTools(row);
                var old=row.Padding;
                int inset = _card.SmoothCorners ? D(4) : D(14);
                var pad=new Padding(inset,old.Top,inset+(row==last&&_inspector!=null?_inspector.CommandSide+D(10):0),old.Bottom);
                if(row.Padding!=pad)row.Padding=pad;
            }
            _card.PerformLayout();
            int inn=line.Vertical+_rows.Where(row=>row.Visible).Sum(row=>row.Height);
            if(_card.Height!=inn)_card.Height=inn;
            PlaceInspector();
            int h=top+inn+gap;if(Height!=h)Height=h;
        }finally{_busy=false;}
    }
}
