using System.Windows.Forms;
using DiskAtlas.Native;

namespace DiskAtlas.Infra;

/// <summary>Parses <c>Ctrl+Alt+Q</c>-style text to (modifiers, vk); requires a modifier and rejects Win combinations.</summary>
public static class HotkeySpec
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    /// <summary>Default WM_HOTKEY id; any process-unique value works.</summary>
    public const int DefaultHotkeyId = 0x4F51;

    /// <summary>All modifier bits; the Win bit is rejected by the parser.</summary>
    public const uint AllModifiers = ModAlt | ModControl | ModShift | ModWin;

    private static readonly Dictionary<string, Keys> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["space"] = Keys.Space,
        ["tab"] = Keys.Tab,
        ["enter"] = Keys.Return,
        ["return"] = Keys.Return,
        ["esc"] = Keys.Escape,
        ["escape"] = Keys.Escape,
        ["backspace"] = Keys.Back,
        ["back"] = Keys.Back,
        ["del"] = Keys.Delete,
        ["delete"] = Keys.Delete,
        ["insert"] = Keys.Insert,
        ["ins"] = Keys.Insert,
        ["home"] = Keys.Home,
        ["end"] = Keys.End,
        ["pageup"] = Keys.PageUp,
        ["pgup"] = Keys.PageUp,
        ["pagedown"] = Keys.PageDown,
        ["pgdn"] = Keys.PageDown,
        ["up"] = Keys.Up,
        ["down"] = Keys.Down,
        ["left"] = Keys.Left,
        ["right"] = Keys.Right,
        ["printscreen"] = Keys.PrintScreen,
        ["prtsc"] = Keys.PrintScreen,
        ["pause"] = Keys.Pause,
        ["break"] = Keys.Pause,
        ["-"] = Keys.OemMinus,
        ["minus"] = Keys.OemMinus,
        ["="] = Keys.Oemplus,
        ["plus"] = Keys.Oemplus,
        [","] = Keys.Oemcomma,
        ["."] = Keys.OemPeriod,
        ["/"] = Keys.OemQuestion,
        [";"] = Keys.OemSemicolon,
        ["'"] = Keys.OemQuotes,
        ["["] = Keys.OemOpenBrackets,
        ["]"] = Keys.OemCloseBrackets,
        ["\\"] = Keys.OemPipe,
        ["`"] = Keys.Oemtilde,
    };

    private static readonly Dictionary<int, string> DisplayNames = BuildDisplayNames();

    private static Dictionary<int, string> BuildDisplayNames()
    {
        var map = new Dictionary<int, string>();
        foreach (var (name, key) in NamedKeys)
        {
            // Keep one canonical display name per key; first alias wins.
            int code = (int)key;
            if (!map.ContainsKey(code))
            {
                map[code] = name switch
                {
                    "space" => "Space",
                    "tab" => "Tab",
                    "enter" => "Enter",
                    "esc" => "Esc",
                    "backspace" => "Backspace",
                    "del" => "Delete",
                    "insert" => "Insert",
                    "home" => "Home",
                    "end" => "End",
                    "pageup" => "PageUp",
                    "pagedown" => "PageDown",
                    "up" => "Up",
                    "down" => "Down",
                    "left" => "Left",
                    "right" => "Right",
                    "printscreen" => "PrintScreen",
                    "pause" => "Pause",
                    _ => name,
                };
            }
        }

        for (int f = 1; f <= 24; f++)
        {
            map[(int)(Keys.F1 + (f - 1))] = "F" + f;
        }

        return map;
    }

    /// <summary>Parses hotkey text; on failure <paramref name="error"/> is user-facing text.</summary>
    public static bool TryParse(string? spec, out uint modifiers, out uint vk, out string error)
    {
        modifiers = 0;
        vk = 0;
        error = string.Empty;

        string text = (spec ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = L10n.T("快捷键为空（留空表示不启用全局热键）", "No shortcut entered. Leave this blank to turn off the global shortcut.");
            return false;
        }

        string[] parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            error = L10n.T("全局快捷键必须包含至少一个修饰键（Ctrl / Alt / Shift），例如 Ctrl+Alt+Q",
                "Include Ctrl, Alt, or Shift in a global shortcut, for example Ctrl+Alt+Q.");
            return false;
        }

        bool sawWin = false;
        Keys mainKey = Keys.None;
        bool hasMainKey = false;

        foreach (string part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModControl;
                    continue;
                case "alt":
                    modifiers |= ModAlt;
                    continue;
                case "shift":
                    modifiers |= ModShift;
                    continue;
                case "win":
                case "windows":
                case "meta":
                case "cmd":
                case "super":
                    sawWin = true;
                    continue;
            }

            if (hasMainKey)
            {
                error = L10n.IsEnglish
                    ? $"Only one main key is allowed. Remove “{part}” or use a combination such as Ctrl+Alt+Q."
                    : $"只能有一个主键（收到了 “{part}”），例如 Ctrl+Alt+Q";
                return false;
            }

            if (!TryParseKey(part, out mainKey))
            {
                error = L10n.IsEnglish
                    ? $"Unknown key “{part}”. Try A–Z, 0–9, F1–F24, Space, Tab, Enter, Esc, or an arrow key."
                    : $"无法识别的按键 “{part}”（支持 A-Z、0-9、F1-F24、Space、Tab、Enter、Esc、方向键等）";
                return false;
            }

            hasMainKey = true;
        }

        if (sawWin)
        {
            error = L10n.T("不支持 Win 键组合（会与系统快捷键冲突），请改用 Ctrl / Alt / Shift",
                "Windows key combinations can conflict with system shortcuts. Use Ctrl, Alt, or Shift instead.");
            return false;
        }

        if (!hasMainKey || mainKey == Keys.None)
        {
            error = L10n.T("缺少主键：还需要一个普通按键，例如 Ctrl+Alt+Q", "Add a key after the modifiers, for example Ctrl+Alt+Q.");
            return false;
        }

        if (modifiers == 0)
        {
            error = L10n.T("全局快捷键必须包含至少一个修饰键（Ctrl / Alt / Shift），例如 Ctrl+Alt+Q",
                "Include Ctrl, Alt, or Shift in a global shortcut, for example Ctrl+Alt+Q.");
            return false;
        }

        vk = (uint)mainKey;
        return true;
    }

    public static bool TryParse(string? spec, out uint modifiers, out uint vk) =>
        TryParse(spec, out modifiers, out vk, out _);

    private static bool TryParseKey(string part, out Keys key)
    {
        key = Keys.None;
        if (part.Length == 0)
        {
            return false;
        }

        if (part.Length == 1)
        {
            char c = char.ToUpperInvariant(part[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                key = (Keys)c;
                return true;
            }
        }

        if (part.Length is >= 2 and <= 3 &&
            (part[0] == 'F' || part[0] == 'f') &&
            int.TryParse(part.AsSpan(1), out int functionNumber) &&
            functionNumber is >= 1 and <= 24)
        {
            key = Keys.F1 + (functionNumber - 1);
            return true;
        }

        if (NamedKeys.TryGetValue(part, out key))
        {
            return true;
        }

        return false;
    }

    /// <summary>Formats modifiers and a key as text in fixed order: Ctrl+Alt+Shift+Win+Key.</summary>
    public static string ToDisplay(uint modifiers, uint vk)
    {
        var parts = new List<string>(5);
        if ((modifiers & ModControl) != 0)
        {
            parts.Add("Ctrl");
        }
        if ((modifiers & ModAlt) != 0)
        {
            parts.Add("Alt");
        }
        if ((modifiers & ModShift) != 0)
        {
            parts.Add("Shift");
        }
        if ((modifiers & ModWin) != 0)
        {
            parts.Add("Win");
        }

        int code = (int)vk;
        if (DisplayNames.TryGetValue(code, out string? name))
        {
            parts.Add(name);
        }
        else if (code is >= (int)Keys.A and <= (int)Keys.Z)
        {
            parts.Add(((char)code).ToString());
        }
        else if (code is >= (int)Keys.D0 and <= (int)Keys.D9)
        {
            parts.Add(((char)code).ToString());
        }
        else
        {
            parts.Add($"0x{vk:X2}");
        }

        return string.Join("+", parts);
    }

    /// <summary>Parses and registers the hotkey; on failure <paramref name="error"/> is user-facing text.</summary>
    public static bool TryRegister(IntPtr windowHandle, int id, string? spec, out string error)
    {
        if (windowHandle == IntPtr.Zero)
        {
            error = L10n.T("窗口句柄无效，无法注册全局热键", "Could not register the global shortcut: invalid window handle.");
            return false;
        }

        if (!TryParse(spec, out uint modifiers, out uint vk, out error))
        {
            return false;
        }

        // MOD_NOREPEAT: holding the keys fires once (Win7+).
        if (!Win32.RegisterHotKey(windowHandle, id, modifiers | ModNoRepeat, vk))
        {
            uint code = Win32.LastError;
            string shortcut = ToDisplay(modifiers, vk);
            error = code == Win32.ERROR_HOTKEY_ALREADY_REGISTERED
                ? (L10n.IsEnglish ? $"{shortcut} is already in use. Choose another shortcut." : $"快捷键 {shortcut} 已被其它程序占用，请换一个组合")
                : (L10n.IsEnglish ? $"Could not register {shortcut}: {Win32.Message(code)}" : $"注册快捷键 {shortcut} 失败：{Win32.Message(code)}");
            return false;
        }

        return true;
    }

    /// <summary>Unregisters the hotkey; failures are ignored.</summary>
    public static void Unregister(IntPtr windowHandle, int id)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            Win32.UnregisterHotKey(windowHandle, id);
        }
        catch
        {
        }
    }
}
