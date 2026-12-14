using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DiskAtlas.UI;

/// <summary>Themed date field replacing DateTimePicker, which cannot follow the theme or scale at high DPI.</summary>
public sealed class CalendarField : Control
{
    private readonly AppShell _shell;
    private DateTime _value = DateTime.Today;
    private bool _hover;
    private bool IsCalendarOpen => _popup is { IsDisposed: false, Visible: true };

    private CalendarPopup? _popup;

    public CalendarField(AppShell shell)
    {
        _shell = shell;
        Height = Theme.ControlHeight;
        Width = 132;
        DoubleBuffered = true;
        BackColor = Theme.Current.Surface;
        TabStop = true;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        GotFocus+=(_,_)=>Invalidate();LostFocus+=(_,_)=>Invalidate();
    }

    public DateTime Value
    {
        get => _value;
        set
        {
            DateTime clamped = Clamp(value);
            if (_value == clamped)
            {
                return;
            }

            _value = clamped;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public DateTime MinDate { get; set; } = new(1980, 1, 1);

    public DateTime MaxDate { get; set; } = DateTime.Now.AddYears(5);

    public event EventHandler? ValueChanged;

    private DateTime Clamp(DateTime value)
    {
        DateTime day = value.Date;
        if (day < MinDate.Date) day = MinDate.Date;
        if (day > MaxDate.Date) day = MaxDate.Date;
        return day;
    }

    public void ApplyTheme()
    {
        Font = _shell.Theme.FontBody;
        MinimumSize = new Size(Ui.MeasureWidth("9999/99/99",Font)+LogicalToDeviceUnits(55),
            Math.Max(LogicalToDeviceUnits(29),Ui.MeasureHeight(Font)+LogicalToDeviceUnits(7)));
        BackColor = _shell.Theme.Surface;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        base.OnMouseEnter(e);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        base.OnMouseLeave(e);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button==MouseButtons.Left && ClientRectangle.Contains(e.Location)){Focus();OpenCalendar();}
    }

    /// <summary>Non-modal popup is a long-lived instance; showing a local one would dispose it on return and flash.</summary>
    public void OpenCalendar()
    {
        if(IsCalendarOpen || !Enabled || IsDisposed)return;
        if(_popup is null || _popup.IsDisposed){
            _popup=new CalendarPopup(this);
            _popup.DateSelected+=date=>Value=date;
            _popup.VisibleChanged+=(_,_)=>Invalidate();
        }
        _popup.Prepare(_value);
        _popup.ShowNear(this);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Enter or Keys.Space or Keys.Down ? true : base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space or Keys.Down)
        {
            e.Handled = true;
            OpenCalendar();
        }

        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        NightFieldChrome.Field(g,this,Focused||IsCalendarOpen,_hover,open:IsCalendarOpen,keyboardFocus:Focused&&ShowFocusCues);
        NightFieldChrome.Label(g,this,_value.ToString("yyyy/MM/dd"),false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _popup?.Dispose();
            _popup = null;
        }

        base.Dispose(disposing);
    }
}

/// <summary>Themed month popup; arrow keys move, PageUp/Down change month, Enter selects, Esc cancels.</summary>
public sealed class CalendarPopup : Form
{
    private readonly CalendarField _field;
    private DateTime _month;      // first day of the displayed month
    private DateTime _selected;   // selected date
    private DateTime _hoverDate;
    private bool _hasHover;

    // One coordinate system for painting and hit-testing, relative to the opening field.
    private int D(int n) => Math.Max(1,_field.LogicalToDeviceUnits(n));
    private int CellW { get; set; }
    private int CellH => NightCommandChrome.RowHeight(D(DialogStyle.ButtonHeight), D(10), Theme.Current);
    private int PadX => D(12);
    private int PadTop => D(10);
    private int HeaderH => CellH;
    private int TodayWidth { get; set; }
    private int _hotHeader;
    private int WeekH => D(26);
    private int FooterH => D(30);
    private static string HelpText => L10n.T("方向键选日 · PgUp 翻月 · Enter 确认 · Esc 关闭", "Arrow keys: day · PgUp: month · Enter: select · Esc: close");
    private Rectangle PrevRect => new(PadX, PadTop, HeaderH, HeaderH);
    private Rectangle NextRect => new(ClientSize.Width-PadX-HeaderH, PadTop, HeaderH, HeaderH);
    private Rectangle MonthRect => Rectangle.FromLTRB(PrevRect.Right+D(8), PadTop, TodayRect.Left-D(8), PadTop+HeaderH);
    private void FitCalendar()
    {
        var t=Theme.Current;
        using var g=_field.CreateGraphics();
        int Measure(string text,Font font)=>TextRenderer.MeasureText(g,text,font,Size.Empty,
            TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix).Width;
        TodayWidth = Math.Max(D(82), Measure(L10n.T("今天", "Today"), t.FontBody) + D(28));
        int head=Measure(L10n.T("9999 年 12 月", "September 9999"),t.FontBodyMedium)+2*HeaderH+TodayWidth+D(28);
        int foot=Measure(HelpText,t.FontMicro)+D(18);
        CellW=Math.Max(D(34),(Math.Max(head,foot)+6)/7);
        ClientSize=new Size(PadX*2+CellW*7,PadTop+HeaderH+WeekH+CellH*6+FooterH);
    }

    private static readonly string[] ChineseWeekdays = ["一", "二", "三", "四", "五", "六", "日"];
    private static readonly string[] EnglishWeekdays = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
    private static string[] Weekdays => L10n.IsEnglish ? EnglishWeekdays : ChineseWeekdays;

    public event Action<DateTime>? DateSelected;

    public CalendarPopup(CalendarField field)
    {
        _field = field;
        _selected = DateTime.Today;
        _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        PopupChrome.Attach(this, () => PopupChrome.Menu(Theme.Current));

        FitCalendar();
        KeyPreview = true;

        KeyDown += OnKeyDown;
        Deactivate += (_, _) => Hide();
    }

    protected override void WndProc(ref Message m){
        if(m.Msg==0x02e0){m.Result=0;return;} // coordinates and metrics are owned by the anchor
        base.WndProc(ref m);
    }
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);InstantPopup.Apply(Handle);}

    /// <summary>Syncs the value before each open, including returning to the current month.</summary>
    public void Prepare(DateTime value)
    {
        _selected = value.Date;
        _month = new DateTime(value.Year, value.Month, 1);
        _hoverDate = default;
        _hasHover = false;
        Invalidate();
    }

    /// <summary>Places the popup below the field, flipping above when out of room.</summary>
    public void ShowNear(Control anchor)
    {
        FitCalendar();
        var screen = Screen.FromControl(anchor).WorkingArea;
        var at = anchor.PointToScreen(new Point(0, anchor.Height + D(6)));
        if (at.Y + Height > screen.Bottom - D(6))
        {
            at = anchor.PointToScreen(new Point(0, -Height - D(6)));
        }

        Location = new Point(
            Math.Clamp(at.X, screen.Left + D(6), Math.Max(screen.Left + D(6), screen.Right - Width - D(6))),
            Math.Clamp(at.Y, screen.Top + D(6), Math.Max(screen.Top + D(6), screen.Bottom - Height - D(6))));

        if (anchor.FindForm() is Form owner) Show(owner); else Show();
        Activate();
        Focus();
        Invalidate();
    }

    private Rectangle GridRect => new(PadX, PadTop + HeaderH + WeekH, CellW * 7, CellH * 6);

    private Rectangle TodayRect
    {
        get
        {
            return new Rectangle(NextRect.Left-D(8)-TodayWidth, PadTop, TodayWidth, HeaderH);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Left: MoveSelection(-1); break;
            case Keys.Right: MoveSelection(1); break;
            case Keys.Up: MoveSelection(-7); break;
            case Keys.Down: MoveSelection(7); break;
            case Keys.PageUp: ShiftMonth(-1); break;
            case Keys.PageDown: ShiftMonth(1); break;
            case Keys.Enter:
                Commit(_selected);
                break;
            case Keys.Escape:
                Hide();
                _field.Focus();
                break;
            default:
                return;
        }

        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    private void MoveSelection(int days)
    {
        _selected = _selected.AddDays(days);
        if (_selected.Year != _month.Year || _selected.Month != _month.Month)
        {
            _month = new DateTime(_selected.Year, _selected.Month, 1);
        }

        Invalidate();
    }

    private void ShiftMonth(int delta)
    {
        _month = _month.AddMonths(delta);
        Invalidate();
    }

    private void Commit(DateTime date)
    {
        DateSelected?.Invoke(date);
        Hide();
        // Return focus to the field; otherwise type-ahead lands on the hidden popup.
        _field.Focus();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var cell = CellAt(e.Location);
        bool has = cell.HasValue;
        if (has != _hasHover)
        {
            _hasHover = has;
            Invalidate();
        }

        _hoverDate = cell ?? default;
        int hot = PrevRect.Contains(e.Location) ? 1 : NextRect.Contains(e.Location) ? 2 :
            TodayRect.Contains(e.Location) ? 3 : 0;
        if (hot != _hotHeader) { _hotHeader = hot; Invalidate(); }
        Cursor = has || hot != 0 ? Cursors.Hand : Cursors.Default;
        if (has)
        {
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hasHover || _hotHeader != 0)
        {
            _hotHeader = 0;
            _hasHover = false;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        var grid = GridRect;
        if (grid.Contains(e.Location))
        {
            var cell = CellAt(e.Location);
            if (cell.HasValue)
            {
                Commit(cell.Value);
            }

            return;
        }

        if (PrevRect.Contains(e.Location)) ShiftMonth(-1);
        else if (NextRect.Contains(e.Location)) ShiftMonth(1);
        else if (TodayRect.Contains(e.Location)) Commit(DateTime.Today);
    }

    /// <summary>Hit-tests a point to a date cell of the displayed month.</summary>
    private DateTime? CellAt(Point p)
    {
        var grid = GridRect;
        if (!grid.Contains(p))
        {
            return null;
        }

        int col = (p.X - grid.X) / CellW;
        int row = (p.Y - grid.Y) / CellH;
        int firstDow = ((int)_month.DayOfWeek + 6) % 7;      // Monday-first week
        int day = row * 7 + col - firstDow + 1;
        var date = _month.AddDays(day - 1);
        if (date.Year != _month.Year || date.Month != _month.Month)
        {
            return null;
        }

        return date.Date;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(NightFieldChrome.PopupFace(theme));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        TextRenderer.DrawText(g, _month.ToString(L10n.T("yyyy 年 M 月", "MMMM yyyy"), L10n.UiCulture), theme.FontBodyMedium,
            MonthRect, theme.TextPrimary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        Color Button(Rectangle r, int id) => NightCommandChrome.Face(g, this, Rectangle.Inflate(r, -1, -1),
            NightCommandRole.Utility, false, _hotHeader == id ? 1 : 0, false, false);
        DrawArrow(g, PrevRect, false, Button(PrevRect, 1));
        DrawArrow(g, NextRect, true, Button(NextRect, 2));
        TextRenderer.DrawText(g, L10n.T("今天", "Today"), theme.FontBody, TodayRect, Button(TodayRect, 3),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        for (int i = 0; i < 7; i++)
        {
            var cell = new Rectangle(PadX + i * CellW, PadTop + HeaderH, CellW, WeekH);
            TextRenderer.DrawText(g, Weekdays[i], theme.FontMicro, cell,
                i >= 5 ? Theme.Alpha(theme.TextMuted, 170) : theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        var grid = GridRect;
        int firstDow = ((int)_month.DayOfWeek + 6) % 7;
        int days = DateTime.DaysInMonth(_month.Year, _month.Month);
        var todayDate = DateTime.Today;

        for (int i = 0; i < 42; i++)
        {
            int day = i - firstDow + 1;
            if (day < 1 || day > days)
            {
                continue;
            }

            var date = new DateTime(_month.Year, _month.Month, day);
            var cell = new Rectangle(grid.X + (i % 7) * CellW, grid.Y + (i / 7) * CellH, CellW, CellH);
            var inner = Rectangle.Inflate(cell, -D(3), -D(2));

            bool selected = date == _selected;
            bool hovered = _hasHover && date == _hoverDate;

            if (selected)
            {
                using var brush = new SolidBrush(theme.PrimarySubtle);
                Theme.FillRoundedRectangle(g, brush, inner, D(Theme.RadiusControl));
                using var edge = new Pen(theme.Primary);
                Theme.DrawRoundedRectangle(g,edge,inner,D(Theme.RadiusControl));
            }
            else if (hovered)
            {
                using var brush = new SolidBrush(theme.SurfaceHover);
                Theme.FillRoundedRectangle(g, brush, inner, D(Theme.RadiusControl));
            }
            else if (date == todayDate)
            {
                using var pen = new Pen(Theme.Alpha(theme.Primary, 120), 1f);
                Theme.DrawRoundedRectangle(g, pen, inner, D(Theme.RadiusControl));
            }

            Color fore = selected || date == todayDate ? theme.Primary : theme.TextPrimary;
            TextRenderer.DrawText(g, day.ToString(), selected ? theme.FontBodyMedium : theme.FontBody, cell, fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        using (var sep = new Pen(theme.Border, 1f))
        {
            g.DrawLine(sep, PadX, ClientSize.Height - FooterH, ClientSize.Width - PadX, ClientSize.Height - FooterH);
        }

        TextRenderer.DrawText(g, HelpText,
            theme.FontMicro,
            new Rectangle(PadX, ClientSize.Height - FooterH + 2, ClientSize.Width - PadX * 2, FooterH - 4),
            theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void DrawArrow(Graphics g, Rectangle bounds, bool right, Color color)
    {
        int size = D(18);
        var state = g.Save();
        g.TranslateTransform(bounds.Left + bounds.Width / 2f, bounds.Top + bounds.Height / 2f);
        if (!right) g.RotateTransform(180);
        Icons.Draw(g, AppIcon.ChevronRight, new Rectangle(-size/2, -size/2, size, size),
            color, 1.7f * _field.DeviceDpi / 96f);
        g.Restore(state);
    }
}

/// <summary>Vertically centers text in a 32px control row; FlowLayoutPanel cannot align labels with buttons.</summary>
public sealed class InlineLabel : Control
{
    public InlineLabel(string text)
    {
        Text = text;
        DoubleBuffered = true;
        TabStop = false;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public Color TextColor { get; set; } = Color.Empty;

    public int RowHeight { get; set; } = 32;

    /// <summary>Prefers the measured text width; FlowLayoutPanel does not query custom controls otherwise.</summary>
    public void FitWidth()
    {
        Width = Ui.MeasureWidth(Text, Theme.Current.FontCaption) + 2;
        Height = RowHeight;
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitWidth();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Theme.Current;
        g.Clear(Parent?.BackColor ?? theme.Background);
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        TextRenderer.DrawText(g, Text, theme.FontCaption, ClientRectangle,
            TextColor.IsEmpty ? theme.TextSecondary : TextColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}