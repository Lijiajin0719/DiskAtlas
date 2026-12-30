using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

// Shared visual geometry only: keyboard selection, Edit HWND, UIA and IME stay native.
internal static class NightFieldChrome
{
 internal static int D(Control c,int n)=>Math.Max(1,c.LogicalToDeviceUnits(n));
 internal static Color PopupFace(Theme t)=>Theme.Blend(t.Surface,t.PrimarySubtle,t.IsDark?.18:.16);
 // Structural outline only; keyboard focus and selection have independent cues.
 internal static Color PopupEdge(Theme t)=>Theme.Blend(PopupFace(t),t.BorderStrong,t.IsDark?.53:.49);
 internal static void DrawPopupEdge(Graphics g,Theme t,Rectangle r,int radius){
    if(r.Width<3||r.Height<3)return;var saved=g.Save();
    g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.None;
    using var pen=new Pen(PopupEdge(t),1f);
    using var path=Theme.CreateRoundedPath(r,radius);g.DrawPath(pen,path);g.Restore(saved);
 }
 internal static void Field(Graphics g,Control c,bool focus,bool hover,bool? descending=null,bool open=false,bool keyboardFocus=false)
 {
    var t=Theme.Current; int d(int n)=>D(c,n); int w=c.ClientSize.Width,h=c.ClientSize.Height;if(w<6||h<6)return;
    var state=g.Save();g.Clear(c.Parent?.BackColor??t.Background);g.SmoothingMode=SmoothingMode.AntiAlias;
    int cy=h/2,chev=w-d(16),rail=chev-d(14),arrow=rail-d(13);
    Color fill=!c.Enabled?t.SecondarySurface:open?PopupFace(t):hover?t.SurfaceHover:t.Surface, ink=!c.Enabled?t.TextMuted:t.TextSecondary;
    using(var path=Theme.CreateRoundedPath(new Rectangle(1,1,w-3,h-3),Math.Min(h/2,d(8))))
    using(var brush=new SolidBrush(fill))
    using(var pen=new Pen(PopupEdge(t),1f))
    {g.FillPath(brush,path);g.DrawPath(pen,path);}
    using(var rule=new Pen(t.Border))g.DrawLine(rule,rail,cy-d(7),rail,cy+d(7));
    using var line=new Pen(open&&c.Enabled?t.Primary:ink,Math.Max(1.4f,c.DeviceDpi/96f*1.45f))
       {StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
    int sign=open?-1:1;g.DrawLines(line,new[]{new Point(chev-d(4),cy-sign*d(2)),new Point(chev,cy+sign*d(2)),new Point(chev+d(4),cy-sign*d(2))});
    if(c.Enabled&&focus&&keyboardFocus){
        using var cue=new Pen(t.Primary,Math.Max(1.5f,c.DeviceDpi/96f*1.5f)){StartCap=LineCap.Round,EndCap=LineCap.Round};
        int cueY=Math.Min(h-4,cy+d(7));g.DrawLine(cue,chev-d(5),cueY,chev+d(5),cueY);
    }
    if(descending.HasValue){
      int s=descending.Value?1:-1, tip=cy+s*d(4);
      g.DrawLine(line,arrow,cy-s*d(4),arrow,tip);
      g.DrawLines(line,new[]{new Point(arrow-d(3),tip-s*d(3)),new Point(arrow,tip),new Point(arrow+d(3),tip-s*d(3))});
    }
    g.Restore(state);
 }
 internal static void Label(Graphics g,Control c,string text,bool direction){
    int left=D(c,12),end=D(c,direction?62:41);
    TextRenderer.DrawText(g,text,c.Font,new Rectangle(left,0,Math.Max(1,c.Width-left-end),c.Height),
       c.Enabled?Theme.Current.TextPrimary:Theme.Current.TextMuted,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine|TextFormatFlags.NoPadding);
 }
 internal static Color EditorFill(Control c,Theme t,bool quiet=false)=>t.SecondarySurface;
 internal static Color EditorInk(Control c,Theme t)=>c.Enabled?t.TextPrimary:t.TextMuted;
 internal static Rectangle Editor(Graphics g,Control c,Theme t,double focused,bool quiet=false)
 {
    var saved=g.Save();g.Clear(c.Parent?.BackColor??t.Background);g.SmoothingMode=SmoothingMode.AntiAlias;
    int inset=Math.Max(1,D(c,1));var box=new Rectangle(inset,inset,Math.Max(1,c.ClientSize.Width-inset*2-1),Math.Max(1,c.ClientSize.Height-inset*2-1));
    if(box.Width<3||box.Height<3){g.Restore(saved);return box;}
    double a=c.Enabled?Math.Clamp(focused,0,1):0;
    using var path=Theme.CreateRoundedPath(box,Math.Min(box.Height/2,D(c,Theme.RadiusControl)));
    using var b=new SolidBrush(EditorFill(c,t,quiet)); using var edge=new Pen(Theme.Blend(t.BorderStrong,t.Primary,a),1f);
    g.FillPath(b,path);g.DrawPath(edge,path);g.Restore(saved);return box;
 }

 internal static void Option(Graphics g,Rectangle b,int dpi,bool selected,bool current,bool enabled,string label,Font font)
 {
    var t=Theme.Current;int d(int n)=>Math.Max(1,(int)Math.Round(n*dpi/96d)); if(b.Width<4||b.Height<4)return;
    var state=g.Save();g.SmoothingMode=SmoothingMode.AntiAlias;
    using(var bg=new SolidBrush(PopupFace(t)))g.FillRectangle(bg,b);
    // Label aligns to the closed field; the trailing track is reserved for the selection mark.
    var inset=Rectangle.Inflate(b,-d(4),-d(2));
    if((selected||current)&&inset.Width>2&&inset.Height>2){
       using var face=new SolidBrush(selected?t.PrimarySubtle:Theme.Blend(t.Surface,t.PrimarySubtle,.5));
       Theme.FillRoundedRectangle(g,face,inset,d(Theme.RadiusControl));
    }
    var ink=!enabled?t.TextMuted:selected||current?t.Primary:t.TextPrimary;
    TextRenderer.DrawText(g,label,font,new Rectangle(b.X+d(12),b.Y,Math.Max(1,b.Width-d(44)),b.Height),ink,TextFormatFlags.Left|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
    if(current){int x=b.Right-d(19),y=b.Top+b.Height/2;
       using var disc=new SolidBrush(t.PrimarySolid);g.FillEllipse(disc,x-d(6),y-d(6),d(13),d(13));
       using var pen=new Pen(Color.White,Math.Max(1.3f,dpi/96f*1.4f)){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
       g.DrawLines(pen,new[]{new Point(x-d(3),y),new Point(x-d(1),y+d(2)),new Point(x+d(3),y-d(2))});
    }
    g.Restore(state);
 }
}

// Suppress the DWM non-client shadow and transitions on the popup HWNDs, before first show only.
internal static class InstantPopup
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]private static extern bool RedrawWindow(nint h,nint update,nint region,uint flags);
    internal static void PaintNow(Control c)=>RedrawWindow(c.Handle,0,0,0x0001|0x0080|0x0100|0x0400);
    internal static void Apply(nint h){
        if(h==0)return;
        int disabled=1; // DWMNCRP_DISABLED / TRANSITIONS_FORCEDISABLED / DONOTROUND
        try{foreach(int attr in new[]{2,3,33})Native.Win32.DwmSetWindowAttribute(h,attr,ref disabled,4);}
        catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
    }
}

internal sealed class NightSelectionPopup : Form,IMessageFilter
{
    private readonly ThemedComboBox _field;
    private sealed class ChoiceList : LiveListBox {
        internal ThemedComboBox? Field;
        private int _hot = -1;
        internal void SetHot(int index)
        {
            if (index == _hot) return;
            _hot = index;
            Invalidate();
        }
        internal ChoiceList(){
            BorderStyle=BorderStyle.None;IntegralHeight=false;DrawMode=DrawMode.OwnerDrawFixed;TabStop=false;
            SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint,true);
        }
        protected override void OnPaint(PaintEventArgs e){
            e.Graphics.Clear(NightFieldChrome.PopupFace(Theme.Current));
            if(Field==null||Items.Count==0)return;
            for(int i=Math.Max(0,TopIndex);i<Items.Count;i++){
                var r=GetItemRectangle(i);if(r.Top>=ClientSize.Height)break;if(r.Bottom<=0)continue;
                NightFieldChrome.Option(e.Graphics,r,Field.DeviceDpi,i==(_hot<0?SelectedIndex:_hot),i==Field.SelectedIndex,
                    Enabled,GetItemText(Items[i])??"",Field.Font);
            }
        }
        protected override void OnSelectedIndexChanged(EventArgs e){base.OnSelectedIndexChanged(e);Invalidate();}
        protected override void WndProc(ref Message m){
            if(m.Msg==0x21){m.Result=(nint)3;return;}
            if(m.Msg is 0x201 or 0x203 or 0x202){
                var xy=new Point((short)(m.LParam.ToInt64()&65535),(short)((m.LParam.ToInt64()>>16)&65535));
                int row=IndexFromPoint(xy);
                if(m.Msg==0x202){Capture=false;if(row>=0)Field?.FinishSelection(row);}
                else{Capture=true;if(row>=0)SelectedIndex=row;}
                m.Result=0;return;
            }
            if (m.Msg is 0x0115 or 0x020A) SetHot(-1);
            base.WndProc(ref m);
        }
    }
    private readonly ChoiceList _list = new() { OwnWheel = true };
    private bool _filter;
    private Form? _ownerWindow;
    private string _prefix="";private long _lastTyped;
    internal int Highlight=>_list.SelectedIndex;
    internal AccessibleObject ListAccessibility=>_list.AccessibilityObject;
    internal NightSelectionPopup(ThemedComboBox field){
        _field=field;FormBorderStyle=FormBorderStyle.None;StartPosition=FormStartPosition.Manual;ShowInTaskbar=false;AutoScaleMode=AutoScaleMode.None;
        MaximizeBox=MinimizeBox=false;DoubleBuffered=true;AccessibleRole=AccessibleRole.List;AccessibleName=L10n.T("下拉选项", "Drop-down options");
        _list.Dock=DockStyle.Fill;Controls.Add(_list);
        _list.Field=field;
        _list.MouseMove += (_,e) => _list.SetHot(_list.IndexFromPoint(e.Location));
        _list.MouseLeave += (_,_) => _list.SetHot(-1);
        _list.KeyDown+=(_,e)=>{if(Navigate(e.KeyData)){e.Handled=true;e.SuppressKeyPress=true;}};
        _list.KeyPress+=(_,e)=>{if(!char.IsControl(e.KeyChar)){TypeAhead(e.KeyChar);e.Handled=true;}};
        PopupChrome.Attach(this,()=>PopupChrome.Menu(Theme.Current));
    }
    protected override bool ShowWithoutActivation=>true;
    protected override CreateParams CreateParams{get{var cp=base.CreateParams;cp.ExStyle|=0x08000000|0x80;return cp;}}
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);InstantPopup.Apply(Handle);}
    protected override void OnPaint(PaintEventArgs e){
        var t=Theme.Current;e.Graphics.Clear(NightFieldChrome.PopupFace(t));e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
    }
    protected override void WndProc(ref Message m){
        if(m.Msg==0x21){m.Result=(nint)3;return;} // MA_NOACTIVATE: keep the field's keyboard focus.
        // The popup keeps the field's fixed physical grid; Windows' suggested first-show scale would shrink it.
        if(m.Msg==0x02e0){m.Result=0;return;}
        base.WndProc(ref m);
    }
    private int D(int n)=>Math.Max(1,_field.LogicalToDeviceUnits(n));
    internal void Open(){
        var t=Theme.Current;_list.BeginUpdate();try{
            _list.Items.Clear();
            _list.Items.AddRange(_field.Items.Cast<object>().Select(item => (object)(_field.GetItemText(item) ?? "")).ToArray());
            if (_field.DropDownAction != null) _list.Items.Add(_field.DropDownActionText);
            _list.SetHot(-1);
            _list.BackColor=BackColor=NightFieldChrome.PopupFace(t);_list.ForeColor=t.TextPrimary;
            AccessibleName=(_field.AccessibleName??L10n.T("选项", "Options"))+L10n.T("下拉列表", " drop-down list");_list.AccessibleName=AccessibleName;
            _list.Font=_field.Font;
            _list.ItemHeight=Math.Max(_field.ItemHeight,NightCommandChrome.RowHeight(D(DialogStyle.ButtonHeight),D(10),t));
            _list.SelectedIndex=_field.SelectedIndex;
        }finally{_list.EndUpdate();}
        Padding=new Padding(D(4));int rows=Math.Clamp(_list.Items.Count,1,Math.Max(1,_field.MaxDropDownItems));
        var work=Screen.FromControl(_field).WorkingArea;var r=_field.RectangleToScreen(_field.ClientRectangle);
        int w=Math.Min(Math.Max(_field.Width,_field.DropDownWidth),work.Width);
        int gap=D(6),avail=Math.Max(work.Bottom-r.Bottom,r.Top-work.Top)-gap;
        int h=Math.Min(rows*_list.ItemHeight+Padding.Vertical,Math.Min(work.Height,Math.Max(_list.ItemHeight+Padding.Vertical,avail)));
        int x=Math.Clamp(r.Left,work.Left,work.Right-w);
        int y=r.Bottom+gap+h<=work.Bottom?r.Bottom+gap:Math.Max(work.Top,r.Top-gap-h);
        var target=new Rectangle(x,y,w,h);Location=target.Location;_=Handle;Bounds=target;_prefix="";_lastTyped=0;
        _ownerWindow=_field.FindForm();
        if(_ownerWindow!=null){_ownerWindow.Move+=OwnerMoved;_ownerWindow.Resize+=OwnerMoved;_ownerWindow.Deactivate+=OwnerMoved;}
        if(!_filter){Application.AddMessageFilter(this);_filter=true;}
        if(_ownerWindow!=null)Show(_ownerWindow);else Show();
        // Force an immediate first paint so the popup never flashes unpainted.
        InstantPopup.PaintNow(this);
    }
    private void OwnerMoved(object? sender,EventArgs e)=>_field.FinishSelection(-1);
    internal void Dismiss(){
        if(_filter){Application.RemoveMessageFilter(this);_filter=false;}
        if(_ownerWindow!=null){_ownerWindow.Move-=OwnerMoved;_ownerWindow.Resize-=OwnerMoved;_ownerWindow.Deactivate-=OwnerMoved;_ownerWindow=null;}
        if(Visible)Hide();
    }
    public bool PreFilterMessage(ref Message m){
        if(!Visible)return false;
        if(m.Msg is 0x201 or 0x204 or 0x207 or 0xa1 or 0xa4){
            var target=Control.FromChildHandle(m.HWnd);
            if(target!=_field&&target!=this&&(target==null||(!Contains(target)&&!_field.Contains(target))))_field.FinishSelection(-1);
        }
        return false;
    }
    internal bool ScrollWheel(int delta)
    {
        if (!Visible) return false;
        _list.SetHot(-1);
        return _list.HandleWheel(delta);
    }

    internal bool Navigate(Keys key){
        switch(key){
            case Keys.Escape:case Keys.F4:case Keys.Alt|Keys.Up:_field.FinishSelection(-1);return true;
            case Keys.Enter:case Keys.Space:_field.FinishSelection(Highlight);return true;
            case Keys.Tab:case Keys.Shift|Keys.Tab:_field.FinishSelection(-1);return false;
        }
        int n = _list.Items.Count;
        if (n == 0) return false;
        int top = _list.TopIndex, bottom = Math.Min(n-1, top+_list.VisibleRows-1);
        bool visibleSelection = Highlight >= top && Highlight <= bottom;
        int next = key switch
        {
            Keys.Down => visibleSelection ? Highlight+1 : top,
            Keys.Up => visibleSelection ? Highlight-1 : bottom,
            Keys.Home => 0, Keys.End => n-1,
            Keys.PageDown => (visibleSelection ? Highlight : top) + Math.Max(1,_list.VisibleRows-1),
            Keys.PageUp => (visibleSelection ? Highlight : bottom) - Math.Max(1,_list.VisibleRows-1),
            _ => int.MinValue
        };
        if (next == int.MinValue) return false;
        HighlightItem(Math.Clamp(next,0,n-1));
        return true;
    }
    internal void TypeAhead(char value){
        long now=Environment.TickCount64;_prefix=now-_lastTyped<750?_prefix+value:value.ToString();_lastTyped=now;
        int Find(string text, int start) => _field.ExtensionChoices
            ? Math.Max(_list.FindString(text,start), _list.FindString("."+text,start))
            : _list.FindString(text,start);
        int n=Find(_prefix,-1);if(n<0){_prefix=value.ToString();n=Find(_prefix,Highlight);}
        if(n>=0)HighlightItem(n);
    }
    private void HighlightItem(int index)
    {
        _list.SetHot(-1);
        _list.SelectedIndex = index;
        int top = _list.TopIndex;
        if (index < top) _list.ScrollTo(index);
        else if (index >= top+_list.VisibleRows) _list.ScrollTo(index-_list.VisibleRows+1);
    }
    protected override void Dispose(bool disposing){if(disposing)Dismiss();base.Dispose(disposing);}
}
