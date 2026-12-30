using System.Drawing.Drawing2D;
using DiskAtlas.Infra;
namespace DiskAtlas.UI;

internal sealed class PreviewTools:Control
{
    private enum ActionKind { Image,Text,Switch,Minus,Plus,Center }
    private readonly Tool image=new(ActionKind.Image),text=new(ActionKind.Text),single=new(ActionKind.Switch),
        minus=new(ActionKind.Minus),plus=new(ActionKind.Plus),center=new(ActionKind.Center);
    private readonly ToolTip tips=new();
    private int D(int n)=>Math.Max(1,(int)Math.Round(n*DeviceDpi/96d));
    internal event Action<bool>? SelectMode;
    internal event Action<int>? Magnify;
    private bool original;
    public PreviewTools(){
        DoubleBuffered=true;ResizeRedraw=true;Visible=false;TabStop=false;
        Controls.AddRange([image,text,single,minus,plus,center]);
        image.Text=L10n.T("原图","Original");text.Text=L10n.T("文本","Text");
        image.Click+=(_,_)=>SelectMode?.Invoke(true);
        text.Click+=(_,_)=>SelectMode?.Invoke(false);
        single.Click+=(_,_)=>SelectMode?.Invoke(!original);
        minus.Click+=(_,_)=>Magnify?.Invoke(-1);plus.Click+=(_,_)=>Magnify?.Invoke(1);center.Click+=(_,_)=>Magnify?.Invoke(0);
        Hint(minus,L10n.T("缩小","Zoom out"));Hint(plus,L10n.T("放大","Zoom in"));Hint(center,L10n.T("重新定位","Refocus"));
        void Hint(Tool b,string label){b.AccessibleName=label;tips.SetToolTip(b,label);}
    }
    protected override void Dispose(bool disposing){if(disposing)tips.Dispose();base.Dispose(disposing);}
    private int modes,toolStart;
    private string pageLabel="";
    internal void Arrange(int right,int middle,int available,bool showOriginal,bool separate,string label){
        var t=Theme.Current;
        original=showOriginal;
        Font=t.FontCaption;BackColor=t.Surface;
        int h=D(28),p=D(2),gap=D(8);
        int segment=Math.Max(D(62),Math.Max(TextRenderer.MeasureText(image.Text,Font).Width,TextRenderer.MeasureText(text.Text,Font).Width)+D(32));
        int pair=segment*2+2*p;
        bool tools=separate?available>=D(178):available>=pair+gap+3*h;
        int room=available-(tools?gap+3*h:0);
        bool split=room>=pair;
        int compact=Math.Max(D(82),TextRenderer.MeasureText(L10n.T("看原图","Original"),Font).Width+D(32));
        modes=split?pair:Math.Max(1,Math.Min(room,compact));
        int width=separate?available:modes+(tools?gap+3*h:0);
        toolStart=tools?width-3*h:width;
        pageLabel=separate?label:"";
        SetBounds(right-width,middle-h/2,width,h);
        image.Visible=text.Visible=split;single.Visible=!split;
        image.Selected=original;text.Selected=!original;
        image.AccessibleDescription=original?L10n.T("当前模式","Selected"):"";
        text.AccessibleDescription=original?"":L10n.T("当前模式","Selected");
        image.SetBounds(p,p,segment,h-2*p);text.SetBounds(p+segment,p,segment,h-2*p);
        single.Text=original?L10n.T("看文本","Text"):L10n.T("看原图","Original");
        single.Destination=original?ActionKind.Text:ActionKind.Image;
        single.AccessibleName=original?L10n.T("切换到文本","Show text"):L10n.T("切换到原图","Show original");
        tips.SetToolTip(single,single.AccessibleName);
        single.SetBounds(p,p,Math.Max(1,modes-p*2),h-p*2);
        int x=toolStart;
        foreach(var b in new[]{minus,plus,center}){
            b.Visible=tools&&original;b.SetBounds(x,0,h,h);x+=h;
        }
        Invalidate(true);
    }
    protected override void OnPaint(PaintEventArgs e){
        var t=Theme.Current;var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
        var rect=new Rectangle(0,0,modes-1,Height-1);
        using var fill=new SolidBrush(t.SecondarySurface);using var line=new Pen(t.Border);
        Theme.FillRoundedRectangle(g,fill,rect,D(8));Theme.DrawRoundedRectangle(g,line,rect,D(8));
        if(minus.Visible)g.DrawLine(line,toolStart-D(4),D(6),toolStart-D(4),Height-D(6));
        int end=minus.Visible?toolStart-D(8):Width;
        if(pageLabel.Length>0&&end-modes>=TextRenderer.MeasureText(pageLabel,Font).Width+D(6))
            TextRenderer.DrawText(g,pageLabel,Font,new Rectangle(modes+D(4),0,end-modes-D(4),Height),
                t.TextSecondary,TextFormatFlags.Right|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
    }
    private sealed class Tool:Button
    {
        private readonly ActionKind kind;
        internal bool Selected;
        internal ActionKind Destination;
        private bool hot;
        internal Tool(ActionKind type){
            kind=type;FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;Cursor=Cursors.Hand;
            DoubleBuffered=true;TabStop=true;
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hot=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hot=false;Invalidate();}
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;var t=Theme.Current;float scale=DeviceDpi/96f;
            bool mode=kind is ActionKind.Image or ActionKind.Text or ActionKind.Switch;
            g.Clear(mode?t.SecondarySurface:t.Surface);g.SmoothingMode=SmoothingMode.AntiAlias;
            Color ink=Selected||hot||kind==ActionKind.Switch?t.Primary:t.TextSecondary;
            var inner=new Rectangle(0,0,Width-1,Height-1);
            if(Selected||hot||kind==ActionKind.Switch){
                using var fill=new SolidBrush(hot?t.PrimarySubtleStrong:t.PrimarySubtle);
                Theme.FillRoundedRectangle(g,fill,inner,(int)(6*scale));
            }
            if(Focused&&ShowFocusCues){using var edge=new Pen(t.BorderFocus);Theme.DrawRoundedRectangle(g,edge,inner,(int)(6*scale));}
            int icon=(int)(14*scale),gap=(int)(4*scale);
            var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine;
            int label=mode?TextRenderer.MeasureText(g,Text,Font,Size.Empty,flags).Width:0;
            int pad=(Width-icon-gap-label)/2;
            bool iconOnly=mode&&pad<1;
            if(mode&&!iconOnly)TextRenderer.DrawText(g,Text,Font,new Rectangle(pad+icon+gap,0,label+1,Height),ink,flags);
            float left=mode&&!iconOnly?pad:(Width-icon)/2f;
            g.TranslateTransform(left,(Height-icon)/2f);g.ScaleTransform(icon/14f,icon/14f);
            using var pen=new Pen(ink,1.35f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
            switch(kind==ActionKind.Switch?Destination:kind){
                case ActionKind.Image:
                    g.DrawRectangle(pen,1,2,12,10);g.DrawEllipse(pen,3.4f,4,1.6f,1.6f);
                    g.DrawLines(pen,new PointF[]{new(2,11),new(5,8),new(7,10),new(10,6),new(13,9)});break;
                case ActionKind.Text:
                    g.DrawLine(pen,2,3,12,3);g.DrawLine(pen,2,7,12,7);g.DrawLine(pen,2,11,9,11);break;
                case ActionKind.Center:
                    g.DrawEllipse(pen,2,2,10,10);g.DrawEllipse(pen,6,6,2,2);
                    g.DrawLine(pen,7,0,7,3);g.DrawLine(pen,7,11,7,14);g.DrawLine(pen,0,7,3,7);g.DrawLine(pen,11,7,14,7);break;
                default:g.DrawLine(pen,2,7,12,7);if(kind==ActionKind.Plus)g.DrawLine(pen,7,2,7,12);break;
            }
        }
    }
}
