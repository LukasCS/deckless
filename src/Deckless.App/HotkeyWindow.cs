using System.ComponentModel;
using System.Runtime.InteropServices;
using Deckless.Config;

namespace Deckless.App;

/// <summary>
/// A hidden message-only window that owns the global hotkeys. Windows posts WM_HOTKEY to it
/// whichever app has focus, so the keys work while a game is in front.
/// </summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private readonly Dictionary<int, HotkeyBinding> _registered = new();

    public HotkeyWindow()
    {
        // HWND_MESSAGE (-3) as the parent makes a message-only window.
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
    }

    public event Action<HotkeyBinding>? Pressed;

    /// <summary>Registers each binding. Returns one message per hotkey that another program already owns.</summary>
    public IReadOnlyList<string> Register(IEnumerable<HotkeyBinding> bindings)
    {
        UnregisterAll();
        var failures = new List<string>();
        foreach (HotkeyBinding binding in bindings)
        {
            uint modifiers = (uint)binding.Hotkey.Modifiers | NativeMethods.MOD_NOREPEAT;
            if (NativeMethods.RegisterHotKey(Handle, binding.Id + 1, modifiers, (uint)binding.Hotkey.VirtualKey))
            {
                _registered[binding.Id + 1] = binding;
            }
            else
            {
                string reason = new Win32Exception(Marshal.GetLastPInvokeError()).Message;
                failures.Add($"{binding.Hotkey}: {reason}");
            }
        }

        return failures;
    }

    public int RegisteredCount => _registered.Count;

    public void UnregisterAll()
    {
        foreach (int id in _registered.Keys)
        {
            NativeMethods.UnregisterHotKey(Handle, id);
        }

        _registered.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY && _registered.TryGetValue(m.WParam.ToInt32(), out HotkeyBinding? binding))
        {
            Pressed?.Invoke(binding);
            return;
        }

        base.WndProc(ref m);
    }
}
