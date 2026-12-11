using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Deckless.Hotkeys;

/// <summary>Modifier flags with the values Windows' RegisterHotKey expects.</summary>
[Flags]
[SuppressMessage("Naming", "CA1714:Flags enums should have plural names", Justification = "Matches the Win32 name.")]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 0x1,
    Control = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

/// <summary>A global hotkey: modifier flags plus a Windows virtual-key code.</summary>
public readonly record struct Hotkey(HotkeyModifiers Modifiers, int VirtualKey, string KeyName)
{
    private static readonly Dictionary<string, int> NamedKeys = BuildNamedKeys();

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(KeyName);
        return string.Join('+', parts);
    }

    /// <summary>
    /// Parses text such as "Ctrl+Alt+1" or "F13". A key with no modifier is allowed only for F13 to F24
    /// and Pause, because those keys are not used for typing.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out Hotkey? hotkey, [NotNullWhen(false)] out string? error)
    {
        hotkey = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "the hotkey is empty";
            return false;
        }

        string[] parts = text.Split('+', StringSplitOptions.TrimEntries);
        HotkeyModifiers modifiers = HotkeyModifiers.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            HotkeyModifiers flag = parts[i].ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => HotkeyModifiers.Control,
                "ALT" => HotkeyModifiers.Alt,
                "SHIFT" => HotkeyModifiers.Shift,
                "WIN" or "WINDOWS" or "SUPER" => HotkeyModifiers.Win,
                _ => HotkeyModifiers.None,
            };
            if (flag == HotkeyModifiers.None)
            {
                error = $"\"{parts[i]}\" is not a modifier (use Ctrl, Alt, Shift or Win)";
                return false;
            }

            if (modifiers.HasFlag(flag))
            {
                error = $"\"{parts[i]}\" appears twice";
                return false;
            }

            modifiers |= flag;
        }

        string keyText = parts[^1];
        if (!TryParseKey(keyText, out int vk, out string? keyName))
        {
            error = keyText.Length == 0 ? "the key after the last + is missing" : $"\"{keyText}\" is not a key Deckless knows";
            return false;
        }

        bool bareAllowed = (vk >= 0x7C && vk <= 0x87) || vk == 0x13;
        if (modifiers == HotkeyModifiers.None && !bareAllowed)
        {
            error = $"\"{keyName}\" needs at least one modifier (only F13 to F24 and Pause may be used alone)";
            return false;
        }

        hotkey = new Hotkey(modifiers, vk, keyName);
        error = null;
        return true;
    }

    public static Hotkey Parse(string text) =>
        TryParse(text, out Hotkey? hotkey, out string? error) ? hotkey.Value : throw new FormatException(error);

    private static bool TryParseKey(string text, out int vk, [NotNullWhen(true)] out string? name)
    {
        vk = 0;
        name = null;
        if (text.Length == 1)
        {
            char c = char.ToUpperInvariant(text[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                name = c.ToString();
                return true;
            }
        }

        string upper = text.ToUpperInvariant();
        if (upper.Length >= 2 && upper[0] == 'F' && int.TryParse(upper.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int f) && f is >= 1 and <= 24)
        {
            vk = 0x70 + f - 1;
            name = "F" + f.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (upper.StartsWith("NUMPAD", StringComparison.Ordinal) && upper.Length == 7 && char.IsAsciiDigit(upper[6]))
        {
            vk = 0x60 + (upper[6] - '0');
            name = "NumPad" + upper[6];
            return true;
        }

        foreach ((string key, int code) in NamedKeys)
        {
            if (string.Equals(key, text, StringComparison.OrdinalIgnoreCase))
            {
                vk = code;
                name = key;
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, int> BuildNamedKeys() => new(StringComparer.Ordinal)
    {
        ["Space"] = 0x20,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["End"] = 0x23,
        ["Home"] = 0x24,
        ["Left"] = 0x25,
        ["Up"] = 0x26,
        ["Right"] = 0x27,
        ["Down"] = 0x28,
        ["Insert"] = 0x2D,
        ["Delete"] = 0x2E,
        ["Pause"] = 0x13,
        ["ScrollLock"] = 0x91,
    };
}
