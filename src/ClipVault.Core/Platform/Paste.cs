using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

/// <summary>Puts content on the clipboard and pastes it into the window that was active before the popup.</summary>
public sealed class PasteService(MessageThread shell)
{
    /// <summary>Remembers the window to paste into; call right before showing the popup.</summary>
    public static nint CaptureTarget()
    {
        nint fg = GetForegroundWindow();
        const uint GA_ROOT = 2;
        return fg == 0 ? 0 : GetAncestor(fg, GA_ROOT);
    }

    public bool SetClipboard(ClipContent content) =>
        shell.Invoke(() => ClipboardIo.Write(shell.Hwnd, content));

    public bool SetClipboardImage(byte[] png, byte[] dib) =>
        shell.Invoke(() => ClipboardIo.WriteImage(shell.Hwnd, png, dib));

    /// <summary>Focuses <paramref name="target"/> and sends Ctrl+V. Returns false if the window is gone or refused focus.</summary>
    public static async Task<bool> PasteIntoAsync(nint target, CancellationToken ct = default)
    {
        if (target == 0 || !IsWindow(target)) return false;
        Focus(target);
        for (int i = 0; i < 30 && GetForegroundWindow() != target; i++)
            await Task.Delay(10, ct);
        if (GetForegroundWindow() != target) return false;
        // Shift+Enter: wait for the user to let go, so nothing has to be released (and left released) for them.
        for (int i = 0; i < 40 && ModifiersHeld(); i++)
            await Task.Delay(15, ct);
        SendCtrlV();
        return true;
    }

    /// <summary>
    /// Brings a window to the foreground. Windows refuses SetForegroundWindow to background processes, so
    /// when that fails we briefly share input state with the current foreground thread and retry.
    /// </summary>
    public static unsafe void Focus(nint target)
    {
        if (GetForegroundWindow() == target) return;
        // Windows lets any process take the foreground while Alt is down (documented for SetForegroundWindow).
        // Alt goes down before the switch and up after it, so the key-up lands in our window: the app below
        // never sees a lone Alt press and opens no menu.
        // Only needed when another process owns the foreground; when we own it (pasting back into the
        // previous app) the switch is allowed anyway and the Alt key-up would reach that app.
        GetWindowThreadProcessId(GetForegroundWindow(), out uint fgPid);
        bool useAlt = fgPid != GetCurrentProcessId() && (GetAsyncKeyState(VK_MENU) & 0x8000) == 0;
        if (useAlt) SendKey(VK_MENU, up: false);
        bool ok = SetForegroundWindow(target);
        if (useAlt) SendKey(VK_MENU, up: true);
        if (ok && GetForegroundWindow() == target) return;
        uint me = GetCurrentThreadId();
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        if (fg != 0 && fg != me && AttachThreadInput(me, fg, true))
        {
            try
            {
                BringWindowToTop(target);
                SetForegroundWindow(target);
            }
            finally
            {
                AttachThreadInput(me, fg, false);
            }
        }
    }

    private static readonly ushort[] Modifiers = [VK_LSHIFT, VK_RSHIFT, VK_LMENU, VK_RMENU, VK_LWIN, VK_RWIN];

    private static bool ModifiersHeld() => Modifiers.Any(vk => (GetAsyncKeyState(vk) & 0x8000) != 0);

    private static unsafe void SendCtrlV()
    {
        // Still held after the wait (rare): release them, or Ctrl+V would become another shortcut.
        var list = new List<INPUT>(10);
        foreach (ushort vk in Modifiers)
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                list.Add(Key(vk, up: true));
        list.Add(Key(VK_CONTROL, up: false));
        list.Add(Key(VK_V, up: false));
        list.Add(Key(VK_V, up: true));
        list.Add(Key(VK_CONTROL, up: true));
        INPUT[] arr = [.. list];
        fixed (INPUT* p = arr)
            SendInput((uint)arr.Length, p, sizeof(INPUT));
    }

    private static unsafe void SendKey(ushort vk, bool up)
    {
        INPUT i = Key(vk, up);
        SendInput(1, &i, sizeof(INPUT));
    }

    private static INPUT Key(ushort vk, bool up)
    {
        bool extended = vk is VK_RMENU or VK_LWIN or VK_RWIN;
        uint flags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
        return new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } };
    }
}
