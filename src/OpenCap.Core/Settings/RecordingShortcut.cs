namespace OpenCap.Core.Settings;

[Flags]
public enum ShortcutModifiers { None = 0, Control = 1, Alt = 2, Shift = 4, Meta = 8 }

/// <summary>The old shortcut format: modifiers and one letter, digit or F1–F24.</summary>
public readonly record struct RecordingShortcut(ShortcutModifiers Modifiers, string Key)
{
    public static RecordingShortcut Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128) throw new ArgumentException("快捷键不能为空或过长。");
        ShortcutModifiers modifiers = ShortcutModifiers.None;
        string? key = null;
        foreach (string part in text.Split('+'))
        {
            string token = part.Trim().ToUpperInvariant();
            ShortcutModifiers modifier = token switch
            {
                "CTRL" or "CONTROL" => ShortcutModifiers.Control,
                "ALT" or "OPTION" => ShortcutModifiers.Alt,
                "SHIFT" => ShortcutModifiers.Shift,
                "CMD" or "COMMAND" or "WIN" or "SUPER" or "META" => ShortcutModifiers.Meta,
                _ => ShortcutModifiers.None
            };
            if (modifier != ShortcutModifiers.None)
            {
                if ((modifiers & modifier) != 0) throw new ArgumentException("快捷键包含重复修饰键。");
                modifiers |= modifier;
            }
            else if (key is null && (token.Length == 1 && char.IsAsciiLetterOrDigit(token[0])
                || token.StartsWith('F') && int.TryParse(token.AsSpan(1), out int number) && number is >= 1 and <= 24))
                key = token.Length > 1 ? "F" + int.Parse(token.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture) : token;
            else throw new ArgumentException("快捷键只能包含一个字母、数字或 F1–F24。");
        }
        if (modifiers == ShortcutModifiers.None || key is null) throw new ArgumentException("快捷键需要至少一个修饰键和一个主键。");
        return new RecordingShortcut(modifiers, key);
    }
}
