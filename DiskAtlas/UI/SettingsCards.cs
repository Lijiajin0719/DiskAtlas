using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DiskAtlas.UI;

/// <summary>DPI scale: design sizes are written at 96 DPI and multiplied by S.</summary>
public static class SettingsScale
{
    public const float BaselineDpi = 96f;

    /// <summary>DeviceDpi reads 96 before the handle exists, so it cannot fix final layout.</summary>
    public static float FromDpi(int dpi) => Math.Clamp((dpi > 0 ? dpi : 96) / BaselineDpi, 0.5f, 4f);

    public static int Px(float scale, int baseline) => (int)Math.Round(baseline * scale);
}

/// <summary>Responsive card grid. Percent columns in an AutoSize table measure at width 0, so
/// heights are measured and cards placed with SetBounds instead.</summary>
public sealed class SettingsCardGrid : Panel
{
    public const int BreakpointBaseline = 1100;

    public const int ColumnGapBaseline = 16;

    /// <summary>Card gap, the same step as the field row spacing.</summary>
    public const int CardGapBaseline = 12;
    private readonly List<SettingsCard> _cards = new();
    private readonly List<bool> _rightColumn = new();
    private bool _layingOut;
    private bool _twoColumn;
    private int _leftColumnWidth;
    private int _rightColumnWidth;
    private int _columnGap = ColumnGapBaseline;
    private int _cardGap = CardGapBaseline;
    private int _breakpoint = BreakpointBaseline;

    public SettingsCardGrid()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.ContainerControl, true);
        BackColor = Theme.Current.Background;
        AutoScroll = false;
    }

    /// <summary>Two-column state from the last layout; asserted by tests.</summary>
    public bool IsTwoColumn => _twoColumn;

    public int LeftColumnWidth => _leftColumnWidth;

    public int RightColumnWidth => _rightColumnWidth;

    public int ColumnGapPx => _columnGap;

    public int CardGapPx => _cardGap;

    public int BreakpointPx => _breakpoint;

    /// <summary>Bottom slack in physical pixels. AutoScroll ignores host Padding, so this is
    /// added to the grid height to make the space scrollable.</summary>
    public int BottomGap { get; set; }

    public IReadOnlyList<SettingsCard> Cards => _cards;

    public int ContentHeight => Height;

    public void AddCard(SettingsCard card, bool rightColumn)
    {
        card.Dock = DockStyle.None;
        _cards.Add(card);
        _rightColumn.Add(rightColumn);
        Controls.Add(card);

        // Content height changes must re-run layout, or later cards overlap.
        card.SizeChanged += (_, _) =>
        {
            if (!_layingOut)
            {
                PerformLayout();
            }
        };
    }

    /// <summary>Updates spacing and breakpoint after DPI or theme changes; OnLayout does the placing.</summary>
    public void ApplyMetrics(float scale)
    {
        _columnGap = ColumnGapBaseline;
        _cardGap = CardGapBaseline;
        _breakpoint = SettingsScale.Px(scale, BreakpointBaseline);
        PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut || _cards.Count == 0 || Width <= 0)
        {
            return;
        }

        _layingOut = true;
        try
        {
            LayoutCards();
        }
        finally
        {
            _layingOut = false;
        }
    }

    private void LayoutCards()
    {
        int width = Math.Max(1, ClientSize.Width);
        bool two = width >= _breakpoint;
        int gapX = _columnGap;
        int gapY = _cardGap;

        int leftWidth = width;
        int rightWidth = 0;
        if (two)
        {
            int available = Math.Max(2, width - gapX);
            leftWidth = (int)Math.Round(available * 0.58);
            rightWidth = Math.Max(1, available - leftWidth);
        }

        // Keep the scroll offset across a breakpoint switch; restore it after layout.
        var scroller = FindScrollableAncestor();
        int keepScrollY = scroller is not null ? -scroller.AutoScrollPosition.Y : 0;
        bool modeChanged = two != _twoColumn || leftWidth != _leftColumnWidth || rightWidth != _rightColumnWidth;

        int sumLeft = 0;
        int sumRight = 0;
        int leftCount = 0;
        int rightCount = 0;

        // Column width depends on card height and vice versa; up to three measure/place passes.
        bool changed = true;
        for (int pass = 0; pass < 3 && changed; pass++)
        {
            changed = false;
            int leftY = 0;
            int rightY = 0;
            sumLeft = 0;
            sumRight = 0;
            leftCount = 0;
            rightCount = 0;

            for (int i = 0; i < _cards.Count; i++)
            {
                var card = _cards[i];
                bool right = two && _rightColumn[i];
                int cardWidth = right ? rightWidth : leftWidth;
                int x = right ? leftWidth + gapX : 0;
                int y = right ? rightY : leftY;

                int cardHeight = Math.Max(1, card.GetPreferredSize(new Size(cardWidth, int.MaxValue)).Height);
                var bounds = new Rectangle(x, y, cardWidth, cardHeight);
                if (card.Bounds != bounds)
                {
                    card.SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                    changed = true;
                }

                if (right)
                {
                    rightY += cardHeight + gapY;
                    sumRight += cardHeight;
                    rightCount++;
                }
                else
                {
                    leftY += cardHeight + gapY;
                    sumLeft += cardHeight;
                    leftCount++;
                }
            }
        }

        int totalHeight = 1;
        if (leftCount > 0)
        {
            totalHeight = Math.Max(totalHeight, sumLeft + gapY * (leftCount - 1));
        }

        if (rightCount > 0)
        {
            totalHeight = Math.Max(totalHeight, sumRight + gapY * (rightCount - 1));
        }

        totalHeight += Math.Max(0, BottomGap);

        _twoColumn = two;
        _leftColumnWidth = leftWidth;
        _rightColumnWidth = rightWidth;

        if (Height != totalHeight)
        {
            Height = totalHeight;
        }

        if (modeChanged && scroller is not null && scroller.IsHandleCreated)
        {
            try
            {
                // DisplayRectangle needs one recompute after a content height change for the right scroll range.
                scroller.PerformLayout();
                int maxY = Math.Max(0, scroller.DisplayRectangle.Height - scroller.ClientSize.Height);
                scroller.AutoScrollPosition = new Point(0, Math.Clamp(keepScrollY, 0, maxY));
            }
            catch
            {
            }
        }
    }

    private ScrollableControl? FindScrollableAncestor()
    {
        for (var parent = Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ScrollableControl { AutoScroll: true } scrollable)
            {
                return scrollable;
            }
        }

        return null;
    }
}

/// <summary>Card surface with a hairline border; content starts below the header row.</summary>
public sealed class SettingsCard : VStack
{
    public const int TitleRowBaseline = 40;

    /// <summary>Horizontal padding in physical pixels; aligns with the content start of other pages.</summary>
    public const int PaddingXBaseline = 16;

    public const int ContentTopBaseline = 12;

    public const int PaddingBottomBaseline = 18;

    public const int ContentGapBaseline = 6;

    private float _scale = 1f;
    private string _cardTitle = string.Empty;
    private AppIcon _cardIcon = AppIcon.None;
    private int _titleRow = TitleRowBaseline;
    private int _iconSize = 16;
    private int _radius = Theme.RadiusCard;
    private int _padX = PaddingXBaseline;

    public SettingsCard()
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Current.Surface;
        Dock = DockStyle.None;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
    }

    public string CardTitle
    {
        get => _cardTitle;
        set
        {
            _cardTitle = value ?? string.Empty;
            Invalidate();
        }
    }

    public AppIcon CardIcon
    {
        get => _cardIcon;
        set
        {
            _cardIcon = value;
            Invalidate();
        }
    }

    public int TitleRowHeight => _titleRow;

    public void ApplyMetrics(float scale)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _titleRow = Px(TitleRowBaseline);
        _iconSize = Px(16);
        _padX = PaddingXBaseline;
        _radius = Px(Theme.RadiusCard);
        Gap = Px(ContentGapBaseline);
        Padding = new Padding(_padX, _titleRow + Px(ContentTopBaseline), _padX, Px(PaddingBottomBaseline));
        BackColor = Theme.Current.Surface;
        UpdateRegion();
        PerformLayout();
        Invalidate();
    }

    private int Px(int baseline) => SettingsScale.Px(_scale, baseline);

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        UpdateRegion();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRegion();
    }

    private void UpdateRegion()
    {
        if (!IsHandleCreated || Width <= 0 || Height <= 0)
        {
            return;
        }

        try
        {
            using var path = Theme.CreateRoundedPath(new Rectangle(0, 0, Width, Height), _radius);
            var previous = Region;
            Region = new Region(path);
            previous?.Dispose();
        }
        catch
        {
            // Falls back to square borders when the Region fails.
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;

        // Clear the background before painting the title; the reverse order erases it.
        g.Clear(BackColor);

        if (_cardTitle.Length > 0)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            int iconTop = (_titleRow - _iconSize) / 2;
            Icons.Draw(g, _cardIcon, new Rectangle(_padX, iconTop, _iconSize, _iconSize),
                theme.Primary, 1.7f * Math.Max(1f, _scale));

            int titleLeft = _padX + SettingsScale.Px(_scale, 20);
            int titleWidth = Math.Max(10, Width - titleLeft - _padX);
            TextRenderer.DrawText(g, _cardTitle, theme.FontBodyMedium,
                new Rectangle(titleLeft, 0, titleWidth, _titleRow), theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            using var separator = new Pen(theme.Border);
            g.DrawLine(separator, _padX, _titleRow, Math.Max(_padX, Width - _padX), _titleRow);
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var pen = new Pen(theme.Border, 1f);
        Theme.DrawRoundedRectangle(g, pen,
            new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1)), _radius);
        base.OnPaint(e);
    }
}

/// <summary>Label and control in one row; stacks vertically when the card is narrow.</summary>
public sealed class SettingsFieldRow : Control
{
    private readonly Label _label;
    private readonly Control _field;
    private float _scale = 1f;
    private int _gap = 8;
    private int _stackGap = 4;
    private int _comboWidth;
    private int _captionWidth;

    public SettingsFieldRow(string labelText, Control field)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Surface;

        _label = new Label
        {
            Text = labelText,
            AutoSize = false,
            UseMnemonic = false,
            Font = Theme.Current.FontBody,
            ForeColor = Theme.Current.TextPrimary,
            BackColor = Theme.Current.Surface,
        };
        _field = field;
        Controls.Add(_label);
        Controls.Add(_field);
    }

    public Label Caption => _label;

    public Control Field => _field;

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _gap = SettingsScale.Px(_scale, 8);
        _stackGap = SettingsScale.Px(_scale, 4);
        BackColor = theme.Surface;
        _label.Font = theme.FontBody;
        _label.ForeColor = theme.TextPrimary;
        _label.BackColor = theme.Surface;
        if (_field is ThemedComboBox && Parent is { } card)
        {
            _comboWidth = _captionWidth = 0;
            foreach (var row in card.Controls.OfType<SettingsFieldRow>())
            {
                if (row.Field is not ThemedComboBox combo) continue;
                _comboWidth = Math.Max(_comboWidth, combo.MeasureContentWidth());
                _captionWidth = Math.Max(_captionWidth, MeasureLabelWidth(row.Caption.Text, theme.FontBody));
            }
        }
        PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int width = Math.Max(1, ClientSize.Width);
        int fieldWidth = Math.Max(1, Math.Min(_comboWidth > 0 ? _comboWidth : _field.Width, width));
        int fieldHeight = Math.Max(1, _field.Height);

        // Measure the label with the Label's own padding; 2-3px short and WordBreak wraps the text.
        int labelWidth = Math.Min(width, Math.Max(_captionWidth, MeasureLabelWidth(_label.Text, _label.Font)));
        int labelHeight = Math.Max(Ui.MeasureHeight(_label.Font),
            TextMetrics.WrappedHeight(_label.Text, _label.Font, Math.Max(1, labelWidth)));

        if (labelWidth + _gap + fieldWidth <= width)
        {
            int height = Math.Max(labelHeight, fieldHeight);
            _label.SetBounds(0, (height - labelHeight) / 2, labelWidth, labelHeight);
            _field.SetBounds(labelWidth + _gap, (height - fieldHeight) / 2, fieldWidth, fieldHeight);
            SetRowHeight(height);
        }
        else
        {
            int wrapped = Math.Max(Ui.MeasureHeight(_label.Font),
                TextMetrics.WrappedHeight(_label.Text, _label.Font, width));
            _label.SetBounds(0, 0, width, wrapped);
            _field.SetBounds(0, wrapped + _stackGap, fieldWidth, fieldHeight);
            SetRowHeight(wrapped + _stackGap + fieldHeight);
        }
    }

    private static int MeasureLabelWidth(string text, Font font) =>
        TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width + 12;

    private void SetRowHeight(int height)
    {
        if (Height != height)
        {
            Height = height;
        }
    }
}

public sealed class SettingsButtonRow : Control
{
    private readonly List<FluentButton> _buttons = new();
    private float _scale = 1f;
    private int _gap = 8;
    private int _rowGap = 6;

    public SettingsButtonRow()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Surface;
    }

    public IReadOnlyList<FluentButton> Buttons => _buttons;

    public void Add(FluentButton button)
    {
        _buttons.Add(button);
        Controls.Add(button);
    }

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _gap = SettingsScale.Px(_scale, 8);
        _rowGap = SettingsScale.Px(_scale, 6);
        BackColor = theme.Surface;
        int height = NightCommandChrome.RowHeight(SettingsScale.Px(_scale,34),SettingsScale.Px(_scale,10),theme);
        foreach (var button in _buttons)
        {
            if (button.Height != height)
            {
                button.Height = height;
            }
        }

        PerformLayout();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        int width = Math.Max(1, ClientSize.Width);
        int x = 0;
        int y = 0;
        int rowHeight = 0;
        foreach (var button in _buttons)
        {
            if (!button.Visible)
            {
                continue;
            }

            int buttonWidth = Math.Max(1, button.MeasureContentWidth());
            if (x > 0 && x + buttonWidth > width)
            {
                x = 0;
                y += rowHeight + _rowGap;
                rowHeight = 0;
            }

            button.SetBounds(x, y, buttonWidth, Math.Max(1, button.Height));
            x += buttonWidth + _gap;
            rowHeight = Math.Max(rowHeight, Math.Max(1, button.Height));
        }

        int total = _buttons.Count == 0 ? 1 : Math.Max(1, y + rowHeight);
        if (Height != total)
        {
            Height = total;
        }
    }
}

/// <summary>Painted clickable summary row; its width always equals the card's inner width.</summary>
public sealed class SettingsDisclosureRow : Control
{
    private float _scale = 1f;
    private bool _hover;
    private bool _expanded;

    public SettingsDisclosureRow()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Surface;
        Cursor = Cursors.Hand;
        TabStop = true;
        Height = 32;
    }

    public event Action? ToggleRequested;

    public string Summary { get; set; } = string.Empty;

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
            {
                return;
            }

            _expanded = value;
            Invalidate();
        }
    }

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        BackColor = theme.Surface;
        int height = NightCommandChrome.RowHeight(SettingsScale.Px(_scale,34),SettingsScale.Px(_scale,10),theme);
        if (Height != height)
        {
            Height = height;
        }

        Invalidate();
    }

    private int Px(int baseline) => SettingsScale.Px(_scale, baseline);

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left)
        {
            ToggleRequested?.Invoke();
        }
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Space or Keys.Enter ? true : base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            e.Handled = true;
            ToggleRequested?.Invoke();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rect = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        if (_hover)
        {
            using var brush = new SolidBrush(theme.SurfaceHover);
            Theme.FillRoundedRectangle(g, brush, rect, Px(8));
        }

        int arrowSize = Px(16);
        int rightPad = Px(6);
        int arrowLeft = Math.Max(Px(4), Width - rightPad - arrowSize);
        var arrow = new Rectangle(arrowLeft, (Height - arrowSize) / 2, arrowSize, arrowSize);
        Icons.Draw(g, _expanded ? AppIcon.ChevronDown : AppIcon.ChevronRight, arrow,
            _hover ? theme.TextPrimary : theme.TextSecondary, 1.7f * Math.Max(1f, _scale));

        int textLeft = Px(6);
        var textRect = new Rectangle(textLeft, 0, Math.Max(10, arrowLeft - textLeft - Px(8)), Height);
        TextRenderer.DrawText(g, Summary, theme.FontBody, textRect,
            _hover ? theme.TextPrimary : theme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (Focused)
        {
            using var pen = new Pen(Theme.Alpha(theme.BorderFocus, 160), 1.4f) { Alignment = PenAlignment.Inset };
            Theme.DrawRoundedRectangle(g, pen, rect, Px(8));
        }
    }
}

/// <summary>Paints the frame around a borderless TextBox; the stock 3D border clashes with cards.</summary>
public sealed class CodeEditorPanel : Panel
{
    private readonly TextBox _textBox = new();
    private float _scale = 1f;
    private int _radius = 8;

    public CodeEditorPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.SecondarySurface;

        _textBox.AccessibleName = L10n.T("规则编辑器", "Rule editor");
        _textBox.GotFocus += (_,_) => Invalidate(); _textBox.LostFocus += (_,_) => Invalidate();
        _textBox.Multiline = true;
        _textBox.WordWrap = false;
        _textBox.ScrollBars = ScrollBars.Both;
        _textBox.BorderStyle = BorderStyle.None;
        _textBox.HideSelection = false;
        _textBox.Font = Theme.Current.FontCode;
        _textBox.BackColor = Theme.Current.SecondarySurface;
        _textBox.ForeColor = Theme.Current.TextPrimary;
        _textBox.Dock = DockStyle.Fill;
        Controls.Add(_textBox);
    }

    public TextBox Editor => _textBox;

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _radius = SettingsScale.Px(_scale, 8);
        int pad = SettingsScale.Px(_scale, 10);
        Padding = new Padding(pad);
        BackColor = theme.SecondarySurface;
        _textBox.Font = theme.FontCode;
        _textBox.BackColor = theme.SecondarySurface;
        _textBox.ForeColor = theme.TextPrimary;

        int line = Ui.MeasureHeight(theme.FontCode);
        int min = Math.Max(SettingsScale.Px(_scale, 220), 8 * line + pad * 2);
        int max = Math.Max(min, SettingsScale.Px(_scale, 360));
        int height = Math.Clamp(SettingsScale.Px(_scale, 220), min, max);
        if (Height != height)
        {
            Height = height;
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        NightFieldChrome.Editor(e.Graphics,this,theme,ContainsFocus?1:0,quiet:true);
        base.OnPaint(e);
    }
}

/// <summary>Action bar: buttons are measured and placed from the right, the status text takes the
/// remainder, so the two never overlap.</summary>
public sealed class SettingsActionBar : Panel
{
    private readonly List<FluentButton> _buttons = new();
    private float _scale = 1f;
    private int _padX = 30;
    private int _padY = 12;
    private int _gap = 8;
    private int _rowGap = 6;
    private bool _layingOut;
    private Rectangle _statusRect = Rectangle.Empty;
    private Color _statusColor = Color.Empty;

    public SettingsActionBar()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Current.Surface;
    }

    public string StatusText { get; set; } = L10n.T("设置改动自动保存", "Settings saved automatically");

    public Color StatusColor
    {
        get => _statusColor;
        set
        {
            _statusColor = value;
            Invalidate();
        }
    }

    public void AddButton(FluentButton button)
    {
        _buttons.Add(button);
        Controls.Add(button);
    }

    public IReadOnlyList<FluentButton> Buttons => _buttons;

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _padX = SettingsScale.Px(_scale, 30);
        _padY = SettingsScale.Px(_scale, 12);
        _gap = SettingsScale.Px(_scale, 8);
        _rowGap = SettingsScale.Px(_scale, 6);
        Padding = new Padding(_padX, 0, _padX, 0);
        BackColor = theme.Surface;

        int buttonHeight = NightCommandChrome.RowHeight(SettingsScale.Px(_scale,34),SettingsScale.Px(_scale,10),theme);
        foreach (var button in _buttons)
        {
            if (button.Height != buttonHeight)
            {
                button.Height = buttonHeight;
            }
        }

        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut)
        {
            return;
        }

        _layingOut = true;
        try
        {
            LayoutBar();
        }
        finally
        {
            _layingOut = false;
        }
    }

    private void LayoutBar()
    {
        int width = Math.Max(1, ClientSize.Width - Padding.Horizontal);
        int buttonHeight = 0;
        foreach (var button in _buttons)
        {
            buttonHeight = Math.Max(buttonHeight, Math.Max(1, button.Height));
        }

        // Before the width is known reserve one row: wrapping at Width≈0 triples the height and
        // Dock never re-places the bar once the real width arrives.
        bool widthKnown = width >= SettingsScale.Px(_scale, 160);
        bool singleRowFallback = !widthKnown;

        var rows = new List<List<(FluentButton Button, int Width)>>();
        var current = new List<(FluentButton Button, int Width)>();
        int currentWidth = 0;

        for (int i = _buttons.Count - 1; i >= 0; i--)
        {
            var button = _buttons[i];
            int buttonWidth = Math.Max(1, button.MeasureContentWidth());
            int needed = currentWidth == 0 ? buttonWidth : currentWidth + _gap + buttonWidth;
            if (!singleRowFallback && current.Count > 0 && needed > width)
            {
                rows.Add(current);
                current = new List<(FluentButton, int)>();
                currentWidth = 0;
            }

            current.Insert(0, (button, buttonWidth));
            currentWidth += (current.Count > 1 ? _gap : 0) + buttonWidth;
        }

        if (current.Count > 0)
        {
            rows.Add(current);
        }

        int requiredHeight = Math.Max(SettingsScale.Px(_scale, 56), _padY * 2 + buttonHeight);
        if (!singleRowFallback && rows.Count > 1)
        {
            requiredHeight = Math.Max(requiredHeight,
                _padY * 2 + rows.Count * buttonHeight + (rows.Count - 1) * _rowGap);
        }

        bool heightChanged = Height != requiredHeight;
        if (heightChanged)
        {
            Height = requiredHeight;
        }

        int y = _padY;
        int leftMost = Width - Padding.Right;
        foreach (var row in rows)
        {
            int rowWidth = 0;
            foreach (var (_, buttonWidth) in row)
            {
                rowWidth += buttonWidth + _gap;
            }

            rowWidth = Math.Max(0, rowWidth - _gap);
            int x = Width - Padding.Right - rowWidth;
            leftMost = Math.Min(leftMost, x);
            int buttonY = y + Math.Max(0, (buttonHeight - row[0].Button.Height) / 2);
            foreach (var (button, buttonWidth) in row)
            {
                button.SetBounds(x, buttonY, buttonWidth, Math.Max(1, button.Height));
                x += buttonWidth + _gap;
            }

            y += buttonHeight + _rowGap;
        }

        int statusLeft = Padding.Left;
        int statusRight = leftMost - _gap;
        if (statusRight - statusLeft < SettingsScale.Px(_scale, 90))
        {
            statusRight = statusLeft;
        }

        _statusRect = new Rectangle(statusLeft, 0, Math.Max(0, statusRight - statusLeft), Height);

        // A height computed inside OnLayout does not trigger a new dock pass; ask the parent to re-dock.
        if (heightChanged && Parent is { IsDisposed: false } parent && parent.IsHandleCreated)
        {
            parent.PerformLayout();
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (var pen = new Pen(theme.Border, 1f))
        {
            g.DrawLine(pen, 0, 0, Width, 0);
        }

        if (_statusRect.Width > 0 && StatusText.Length > 0)
        {
            var color = StatusColor.IsEmpty ? theme.TextSecondary : StatusColor;
            TextRenderer.DrawText(g, StatusText, theme.FontCaption,
                new Rectangle(_statusRect.X, 0, _statusRect.Width, Height), color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        base.OnPaint(e);
    }
}

/// <summary>Painted frame for a ThemedListBox: ListBox never raises Paint, so its own border never shows.</summary>
public sealed class SettingsListFrame : Panel
{
    private readonly ThemedListBox _list;
    private float _scale = 1f;
    private int _radius = 8;
    private int _border = 1;
    private int _inset = 4;

    public SettingsListFrame(ThemedListBox list)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _list = list;
        _list.Dock = DockStyle.None;
        Controls.Add(_list);
        BackColor = Theme.Current.Surface;
    }

    public ThemedListBox List => _list;

    public void ApplyMetrics(float scale, Theme theme)
    {
        _scale = Math.Clamp(scale, 0.5f, 4f);
        _radius = SettingsScale.Px(_scale, 8);
        _border = Math.Max(1, SettingsScale.Px(_scale, 1));
        _inset = SettingsScale.Px(_scale, 4);
        BackColor = theme.Surface;
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (Width <= 0)
        {
            return;
        }

        int inset = _border + _inset;
        int listWidth = Math.Max(1, Width - inset * 2);
        _list.SetBounds(inset, _border, listWidth, Math.Max(1, _list.Height));

        int height = Math.Max(1, _list.Height + _border * 2 + SettingsScale.Px(_scale, 2));
        if (Height != height)
        {
            Height = height;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = Theme.Current;
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var pen = new Pen(theme.Border, 1f);
        Theme.DrawRoundedRectangle(g, pen,
            new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1)), _radius);
        base.OnPaint(e);
    }
}
