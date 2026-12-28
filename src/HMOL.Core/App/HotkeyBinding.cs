using HMOL.Core.Localization;

namespace HMOL.Core.App;

/// <summary>
/// 全局快捷键的绑定：修饰键（Win32 RegisterHotKey 的 fsModifiers 值）+ 虚拟键码 + 规范化显示文本。
/// 支持字母 A-Z、数字 0-9 与 F1-F24，至少需要一个修饰键（Ctrl / Alt / Shift / Win）。
/// </summary>
public sealed record HotkeyBinding(uint Modifiers, uint VirtualKey, string Display)
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    /// <summary>解析 <c>Ctrl+Alt+H</c> 这类文本。</summary>
    public static bool TryParse(string? text, out HotkeyBinding? binding, out string error)
    {
        binding = null;
        error = string.Empty;

        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = Loc.T("请先按下快捷键组合。");
            return false;
        }

        var parts = value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = Loc.T("请先按下快捷键组合。");
            return false;
        }

        uint modifiers = 0;
        string? keyToken = null;

        foreach (var part in parts)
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
                    modifiers |= ModWin;
                    continue;
            }

            if (keyToken is not null)
            {
                error = Loc.F("无法识别的按键：{0}", part);
                return false;
            }

            keyToken = part.ToUpperInvariant();
        }

        if (modifiers == 0)
        {
            error = Loc.T("快捷键需要至少包含 Ctrl / Alt / Shift / Win 中的一个修饰键。");
            return false;
        }

        if (keyToken is null)
        {
            error = Loc.T("快捷键需要指定一个主按键（字母、数字或 F1-F24）。");
            return false;
        }

        var vk = VirtualKeyOf(keyToken);
        if (vk == 0)
        {
            error = Loc.F("无法识别的按键：{0}", keyToken);
            return false;
        }

        binding = new HotkeyBinding(modifiers, vk, Format(modifiers, keyToken));
        return true;
    }

    /// <summary>从修饰键与虚拟键码生成绑定（用于设置页录制快捷键）。</summary>
    public static bool TryCreate(uint modifiers, uint virtualKey, out HotkeyBinding? binding, out string error)
    {
        binding = null;
        error = string.Empty;

        if (modifiers == 0)
        {
            error = Loc.T("快捷键需要至少包含 Ctrl / Alt / Shift / Win 中的一个修饰键。");
            return false;
        }

        var token = KeyTokenOf(virtualKey);
        if (token.Length == 0)
        {
            error = Loc.T("快捷键需要指定一个主按键（字母、数字或 F1-F24）。");
            return false;
        }

        binding = new HotkeyBinding(modifiers, virtualKey, Format(modifiers, token));
        return true;
    }

    /// <summary>虚拟键码 → 显示用的按键名；不支持的键返回空串。</summary>
    public static string KeyTokenOf(uint virtualKey)
    {
        if (virtualKey is >= 0x41 and <= 0x5A) return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x30 and <= 0x39) return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x70 and <= 0x87) return "F" + (virtualKey - 0x70 + 1);
        return string.Empty;
    }

    /// <summary>按键名 → 虚拟键码；不认识返回 0。</summary>
    public static uint VirtualKeyOf(string? token)
    {
        var value = (token ?? string.Empty).Trim().ToUpperInvariant();
        if (value.Length == 1)
        {
            var ch = value[0];
            if (ch is >= 'A' and <= 'Z') return ch;
            if (ch is >= '0' and <= '9') return ch;
            return 0;
        }

        if (value.Length is >= 2 and <= 3 && value[0] == 'F' && int.TryParse(value[1..], out var number) &&
            number is >= 1 and <= 24)
            return (uint)(0x70 + number - 1);

        return 0;
    }

    private static string Format(uint modifiers, string keyToken)
    {
        var parts = new List<string>(5);

        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");

        parts.Add(keyToken);
        return string.Join("+", parts);
    }
}
