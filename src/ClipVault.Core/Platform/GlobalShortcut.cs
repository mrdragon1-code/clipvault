using System.Runtime.InteropServices;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

/// <summary>
/// Takes over Win+V with a low-level keyboard hook: Windows reserves that chord for its own history, so
/// RegisterHotKey cannot get it. Nothing is changed in the registry, so there is nothing to restore.
/// The hook lives on its own thread that does nothing else, because Windows drops hooks that answer slowly.
/// Limit: keys typed into elevated (administrator) windows are not seen.
/// Windows silently drops a low-level hook that once answered too slowly, without telling the owner, so the
/// hook is re-armed every few minutes (a new hook first, then the old one is released: no gap).
/// </summary>
public sealed unsafe class WinVHook : IDisposable
{
    /// <summary>Tags our own injected keys so the hook lets them through.</summary>
    private static readonly nuint Marker = 0xC11B_7A57;
    private const nuint RearmTimer = 0xC11D;
    private const uint RearmMs = 10 * 60 * 1000;

    private readonly MessageThread _thread = new("ClipVault.HookWindow", "ClipVault hook");
    private readonly HookProc _proc;
    private nint _hook;
    private bool _swallowedDown;

    /// <summary>Raised on the hook thread, after the key event was already answered.</summary>
    public event Action? Pressed;

    public WinVHook()
    {
        _proc = Callback;
        try
        {
            _thread.Invoke(() =>
            {
                _hook = Install();
                if (_hook == 0)
                    throw new InvalidOperationException($"SetWindowsHookEx failed ({Marshal.GetLastPInvokeError()})");
                SetTimer(_thread.Hwnd, RearmTimer, RearmMs, 0);
            });
            _thread.AddHandler(OnMessage);
        }
        catch
        {
            _thread.Dispose();
            throw;
        }
    }

    private nint Install() =>
        SetWindowsHookExW(WH_KEYBOARD_LL, Marshal.GetFunctionPointerForDelegate(_proc), GetModuleHandleW(null), 0);

    private nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg != WM_TIMER || wParam != (nint)RearmTimer) return null;
        nint fresh = Install();
        if (fresh != 0)
        {
            nint old = _hook;
            _hook = fresh;
            UnhookWindowsHookEx(old);
        }
        return 0;
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private nint Callback(int code, nint wParam, nint lParam)
    {
        try
        {
            if (code >= 0 && TryHandle(wParam, lParam)) return 1;
        }
        catch (Exception)
        {
            // Never let an exception escape into native code: it would take the process down.
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private bool TryHandle(nint wParam, nint lParam)
    {
        var k = (KBDLLHOOKSTRUCT*)lParam;
        if (k->vkCode == VK_V && k->dwExtraInfo != Marker)
        {
            uint msg = (uint)wParam;
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
            if (isDown && (Down(VK_LWIN) || Down(VK_RWIN)) && !Down(VK_CONTROL) && !Down(VK_MENU) && !Down(VK_SHIFT))
            {
                if (!_swallowedDown) // ignore auto-repeat
                {
                    _swallowedDown = true;
                    _thread.Post(OnChord);
                }
                return true;
            }
            if (isUp && _swallowedDown)
            {
                _swallowedDown = false;
                return true;
            }
        }
        return false;
    }

    private void OnChord()
    {
        // Windows opens Start when Win goes up with no other key in between; a harmless key keeps it shut.
        // Our process also becomes the last one to send input, which lets the popup take the foreground.
        INPUT* inputs = stackalloc INPUT[2];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = VK_UNASSIGNED, dwExtraInfo = Marker } };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = VK_UNASSIGNED, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = Marker } };
        SendInput(2, inputs, sizeof(INPUT));
        Pressed?.Invoke();
    }

    public void Dispose()
    {
        if (_hook != 0)
        {
            _thread.Invoke(() =>
            {
                KillTimer(_thread.Hwnd, RearmTimer);
                UnhookWindowsHookEx(_hook);
            });
            _hook = 0;
        }
        _thread.Dispose();
    }
}

/// <summary>Any other shortcut, through RegisterHotKey on the shell message thread.</summary>
public sealed class RegisteredHotkey : IDisposable
{
    private static int s_nextId = 0xC100;
    // Unique per instance: the new shortcut is registered before the old one is released.
    private readonly int _id = Interlocked.Increment(ref s_nextId);
    private readonly MessageThread _thread;
    private readonly Func<uint, nint, nint, nint?> _handler;
    private bool _active;

    public event Action? Pressed;

    /// <exception cref="InvalidOperationException">Another app already owns this shortcut.</exception>
    public RegisteredHotkey(MessageThread thread, Hotkey key)
    {
        _thread = thread;
        _handler = (msg, w, _) =>
        {
            if (msg != WM_HOTKEY || w != _id || !_active) return null;
            Pressed?.Invoke();
            return 0;
        };
        _active = _thread.Invoke(() => RegisterHotKey(_thread.Hwnd, _id, key.Modifiers | MOD_NOREPEAT, key.Vk));
        if (!_active) throw new InvalidOperationException("Shortcut already in use");
        _thread.AddHandler(_handler);
    }

    public void Dispose()
    {
        if (!_active) return;
        _active = false;
        _thread.Invoke(() => UnregisterHotKey(_thread.Hwnd, _id));
        _thread.RemoveHandler(_handler);
    }
}
