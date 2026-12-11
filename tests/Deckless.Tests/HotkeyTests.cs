using Deckless.Hotkeys;
using Xunit;

namespace Deckless.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+1", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x31, "Ctrl+Alt+1")]
    [InlineData("alt + ctrl + a", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x41, "Ctrl+Alt+A")]
    [InlineData("Shift+Win+F12", HotkeyModifiers.Shift | HotkeyModifiers.Win, 0x7B, "Shift+Win+F12")]
    [InlineData("F13", HotkeyModifiers.None, 0x7C, "F13")]
    [InlineData("f24", HotkeyModifiers.None, 0x87, "F24")]
    [InlineData("Pause", HotkeyModifiers.None, 0x13, "Pause")]
    [InlineData("Ctrl+numpad7", HotkeyModifiers.Control, 0x67, "Ctrl+NumPad7")]
    [InlineData("Control+pageup", HotkeyModifiers.Control, 0x21, "Ctrl+PageUp")]
    [InlineData("Ctrl+Alt+Left", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x25, "Ctrl+Alt+Left")]
    public void Parses_valid_hotkeys(string text, HotkeyModifiers modifiers, int vk, string canonical)
    {
        Hotkey hotkey = Hotkey.Parse(text);
        Assert.Equal(modifiers, hotkey.Modifiers);
        Assert.Equal(vk, hotkey.VirtualKey);
        Assert.Equal(canonical, hotkey.ToString());
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("A", "needs at least one modifier")]
    [InlineData("F12", "needs at least one modifier")]
    [InlineData("Ctrl+", "missing")]
    [InlineData("Ctrl+Ctrl+A", "appears twice")]
    [InlineData("Hyper+A", "not a modifier")]
    [InlineData("Ctrl+F25", "not a key")]
    [InlineData("Ctrl+Enter", "not a key")]
    public void Rejects_bad_hotkeys(string text, string expected)
    {
        Assert.False(Hotkey.TryParse(text, out _, out string? error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_keys_written_differently_are_equal()
    {
        Assert.Equal(Hotkey.Parse("Ctrl+Alt+1"), Hotkey.Parse("alt+control+1"));
    }
}
