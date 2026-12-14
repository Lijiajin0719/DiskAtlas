using System.Drawing.Drawing2D;
namespace DiskAtlas.UI;

// Paint-only chrome; buttons keep native keyboard and click behavior.
internal enum NightCommandRole { Ordinary, Filter, Utility, Primary, Ghost }
internal static class NightCommandChrome
{
    internal static int RowHeight(int scaled34,int scaled10, Theme theme) => Math.Max(scaled34,theme.FontBody.Height+scaled10);
    internal static Color Face(Graphics g, Control c, Rectangle r, NightCommandRole role,
        bool active, double hover, bool down, bool focus)
    {
        var t=Theme.Current;
        bool filter=role==NightCommandRole.Filter, solid=role==NightCommandRole.Primary && c.Enabled;
        int d(int n)=>Math.Max(1,c.LogicalToDeviceUnits(n));
        if(r.Width<3||r.Height<3)return t.TextMuted;
        int radius=filter?Math.Min(r.Width,r.Height)/2:Math.Min(r.Height/2,d(Theme.RadiusControl));
        var saved=g.Save();g.SmoothingMode=SmoothingMode.AntiAlias;
        var bg=c.Parent?.BackColor??t.Background;
        bool filled=solid||(filter&&active&&c.Enabled);
        Color fill,edge,text;
        if(role==NightCommandRole.Ghost)
        {
            fill=!c.Enabled?bg:Theme.Blend(bg,t.SurfaceHover,down?1:hover);
            edge=Theme.Blend(t.BorderStrong,t.Primary,Math.Max(hover,down?1d:0d));
            text=!c.Enabled?t.TextMuted:Theme.Blend(t.TextSecondary,t.TextPrimary,hover);
        }
        else if(filled)
        {
            fill=down?t.PrimarySolidPressed:Theme.Blend(t.PrimarySolid,t.PrimarySolidHover,hover);
            edge=fill;text=Color.White;
        }
        else
        {
            fill=!c.Enabled?t.SecondarySurface:active?t.PrimarySubtle:filter?bg:t.Surface;
            fill=Theme.Blend(fill,active?t.PrimarySubtleStrong:t.SurfaceHover,down?.94:hover*.78);
            edge=active?Theme.Blend(t.BorderStrong,t.Primary,.52):filter?t.Border:t.BorderStrong;
            text=!c.Enabled?t.TextMuted:active?t.Primary:filter?t.TextSecondary:t.TextPrimary;
        }
        using var path=Theme.CreateRoundedPath(r,radius);
        using(var brush=new SolidBrush(fill))g.FillPath(brush,path);
        if(!filled||focus)using(var pen=new Pen(focus?t.Primary:edge,focus?d(2):1))g.DrawPath(pen,path);
        if(filled&&focus){var inner=Rectangle.Inflate(r,-d(3),-d(3));if(inner.Width>4&&inner.Height>4)ControlPaint.DrawFocusRectangle(g,inner,text,fill);}
        g.Restore(saved);return text;
    }
    internal static void PaintButton(Graphics g, FluentButton c, bool down, bool focus, double hover)
    {
        var t=Theme.Current; g.Clear(c.CornerBackdrop??c.Parent?.BackColor??t.Background);
        var r=new Rectangle(1,1,c.Width-3,c.Height-3);
        Color ink=Face(g,c,r,c.CommandRole,c.Toggled,hover,down&&c.Enabled,focus);
        if(down&&c.Enabled)r.Offset(0,1);
        var font=c.CommandRole==NightCommandRole.Primary || c.Toggled?t.FontBodyMedium:t.FontBody;
        TextRenderer.DrawText(g,c.Text,font,r,ink,TextFormatFlags.NoPadding|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
    }
}
