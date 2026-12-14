using DiskAtlas.Infra;

namespace DiskAtlas.UI;

/// <summary>Hotkey capture box: press a combo to set it; Esc/Delete/Backspace clears; Win combos are rejected.</summary>
public sealed class HotkeyCaptureBox : Control
{
    private Theme _theme = Theme.Current;
    private string _value = string.Empty;
    private string _pendingModifiers = string.Empty;
    private bool _focused;

    public event Action<string>? HotkeyChanged;

    public event Action<string>? InvalidInput;

    public HotkeyCaptureBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.IBeam;
        Font = _theme.FontBody;
        BackColor = _theme.Surface;
        SetStyle(ControlStyles.UserPaint, true);
    }

    /// <summary>Current hotkey text; empty means disabled.</summary>
    public string HotkeyText
    {
        get => _value;
        set
        {
            string text = value ?? string.Empty;
            if (_value == text)
            {
                return;
            }

            _value = text;
            Invalidate();
        }
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        Font = theme.FontBody;
        BackColor = theme.Surface;
        Invalidate();
    }

    /// <summary>Sets the text without raising HotkeyChanged (used when loading state).</summary>
    public void SetValueSilently(string value)
    {
        _value = value ?? string.Empty;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Focused)
        {
            Focus();
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        _focused = true;
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        _focused = false;
        _pendingModifiers = string.Empty;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData)
    {
        // Navigation keys such as arrows and F-keys must reach the capture box as plain keys.
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        Keys modifiers = Control.ModifierKeys;
        bool hasCtrl = (modifiers & Keys.Control) != 0;
        bool hasAlt = (modifiers & Keys.Alt) != 0;
        bool hasShift = (modifiers & Keys.Shift) != 0;

        // Bare Win keys are rejected: reserved by the system.
        if (e.KeyCode is Keys.LWin or Keys.RWin)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _pendingModifiers = "Win+…";
            InvalidInput?.Invoke(L10n.T("不支持 Win 键组合（会与系统快捷键冲突），请改用 Ctrl / Alt / Shift", "Windows key combinations are reserved. Use Ctrl, Alt, or Shift instead."));
            Invalidate();
            return;
        }

        // Modifier-only presses update the preview without committing.
        if (e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LControlKey or Keys.RControlKey
            or Keys.LShiftKey or Keys.RShiftKey or Keys.LMenu or Keys.RMenu)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _pendingModifiers = DescribeModifiers(hasCtrl, hasAlt, hasShift) + "…";
            Invalidate();
            return;
        }

        // Esc, Delete or Backspace with no modifiers clears the hotkey.
        if (!hasCtrl && !hasAlt && !hasShift &&
            e.KeyCode is Keys.Escape or Keys.Delete or Keys.Back)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _pendingModifiers = string.Empty;
            if (_value.Length > 0)
            {
                _value = string.Empty;
                Invalidate();
                HotkeyChanged?.Invoke(string.Empty);
            }
            else
            {
                Invalidate();
            }

            return;
        }

        e.SuppressKeyPress = true;
        e.Handled = true;
        _pendingModifiers = string.Empty;

        uint mods = 0;
        if (hasCtrl) mods |= HotkeySpec.ModControl;
        if (hasAlt) mods |= HotkeySpec.ModAlt;
        if (hasShift) mods |= HotkeySpec.ModShift;

        string display = HotkeySpec.ToDisplay(mods, (uint)e.KeyValue);

        // The vk used for RegisterHotKey and the display text must agree; re-parse with the engine.
        if (!HotkeySpec.TryParse(display, out _, out _, out string error))
        {
            InvalidInput?.Invoke(error);
            Invalidate();
            return;
        }

        if (_value == display)
        {
            Invalidate();
            return;
        }

        _value = display;
        Invalidate();
        HotkeyChanged?.Invoke(display);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_pendingModifiers.Length > 0 &&
            e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LControlKey or Keys.RControlKey
                or Keys.LShiftKey or Keys.RShiftKey or Keys.LMenu or Keys.RMenu)
        {
            Keys modifiers = Control.ModifierKeys;
            _pendingModifiers = DescribeModifiers(
                (modifiers & Keys.Control) != 0, (modifiers & Keys.Alt) != 0, (modifiers & Keys.Shift) != 0) + "…";
            if (_pendingModifiers == "…")
            {
                _pendingModifiers = string.Empty;
            }

            Invalidate();
        }
    }

    private static string DescribeModifiers(bool ctrl, bool alt, bool shift)
    {
        var parts = new List<string>(3);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        return string.Join("+", parts);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var theme = _theme;
        var g = e.Graphics;
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int radius = Math.Max(6, (int)Math.Round(8 * s));

        g.Clear(Parent?.BackColor ?? theme.Surface);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var box = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        using (var back = new SolidBrush(theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, back, box, radius);
        }

        if (_focused)
        {
            // Double outline matching FluentTextBox.
            using var glow = new Pen(Theme.Alpha(theme.Primary, 56), Math.Max(2f, 3f * s));
            Theme.DrawRoundedRectangle(g, glow, Rectangle.Inflate(box, 1, 1), radius);
        }

        using (var border = new Pen(_focused ? theme.Primary : theme.BorderStrong, _focused ? 1.6f : 1f))
        {
            Theme.DrawRoundedRectangle(g, border, box, radius);
        }

        string text = _value.Length > 0 ? _value : (_focused ? L10n.T("请按组合键…", "Press a shortcut…") : L10n.T("点击后按组合键设置", "Click to set a shortcut"));
        if (_pendingModifiers.Length > 0 && _focused)
        {
            text = _pendingModifiers;
        }

        bool placeholder = _value.Length == 0;
        Color color = placeholder ? (_focused ? theme.TextSecondary : theme.TextMuted) : theme.TextPrimary;
        int pad = (int)Math.Round(10 * s);
        TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Math.Max(1, Width - pad * 2), Height), color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
