using ClipVault.Core.Localization;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

public enum TrayCommand
{
    Open = 1,
    Settings = 2,
    TogglePause = 3,
    Exit = 4,
}

/// <summary>Notification area icon with a small menu. Lives on the shell message thread.</summary>
public sealed unsafe class TrayIcon : IDisposable
{
    private const uint CallbackMsg = WM_APP + 2;
    private const uint IconId = 1;
    private const uint NIN_SELECT = 0x400;
    private const uint NIN_KEYSELECT = 0x401;

    private readonly MessageThread _thread;
    private readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly Func<uint, nint, nint, nint?> _handler;
    private readonly string _iconPath;
    private nint _icon;
    private string _tip;
    private bool _added;

    public Func<bool> IsPaused { get; set; } = () => false;
    public event Action<TrayCommand>? Command;

    public TrayIcon(MessageThread thread, string iconPath, string tip)
    {
        _thread = thread;
        _tip = tip;
        _iconPath = iconPath;
        _handler = OnMessage;
        _thread.AddHandler(_handler);
        _thread.Invoke(() => Add());
    }

    public void SetTip(string tip)
    {
        _tip = tip;
        _thread.Post(() => Notify(NIM_MODIFY));
    }

    /// <summary>The notification area draws the small icon of the screen its taskbar is on.</summary>
    internal static int IconSize(uint dpi) => GetSystemMetricsForDpi(SM_CXSMICON, dpi);

    private void LoadIcon()
    {
        nint taskbar = FindWindowExW(0, 0, "Shell_TrayWnd", null);
        int size = IconSize(taskbar != 0 ? GetDpiForWindow(taskbar) : 96);
        if (_icon != 0) DestroyIcon(_icon);
        _icon = LoadImageW(0, _iconPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
    }

    private void Add()
    {
        // Loaded here: Windows also announces a new taskbar when the main screen changes scale.
        LoadIcon();
        _added = Notify(NIM_ADD) || Notify(NIM_MODIFY);
        if (_added)
        {
            var d = Data();
            d.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIconW(NIM_SETVERSION, &d);
        }
    }

    private NOTIFYICONDATAW Data()
    {
        var d = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _thread.Hwnd,
            uID = IconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
            uCallbackMessage = CallbackMsg,
            hIcon = _icon,
        };
        var tip = _tip.AsSpan(0, Math.Min(_tip.Length, 127));
        tip.CopyTo(new Span<char>(d.szTip, 128));
        return d;
    }

    private bool Notify(uint op)
    {
        var d = Data();
        return Shell_NotifyIconW(op, &d);
    }

    private nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreated)
        {
            Add(); // Explorer restarted
            return 0;
        }
        if (msg != CallbackMsg) return null;
        uint ev = (uint)LowWord(lParam) & 0xFFFF;
        // With NOTIFYICON_VERSION_4 a click arrives as NIN_SELECT (WM_LBUTTONUP too); react once only.
        if (ev is NIN_SELECT or NIN_KEYSELECT)
            Command?.Invoke(TrayCommand.Open);
        else if (ev == WM_CONTEXTMENU)
            ShowMenu();
        return 0;
    }

    private void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        try
        {
            AppendMenuW(menu, MF_STRING, (nuint)TrayCommand.Open, Strings.TrayOpen);
            AppendMenuW(menu, MF_STRING, (nuint)TrayCommand.Settings, Strings.Settings);
            AppendMenuW(menu, MF_STRING | (IsPaused() ? MF_CHECKED : 0), (nuint)TrayCommand.TogglePause, Strings.TrayPause);
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, (nuint)TrayCommand.Exit, Strings.TrayExit);
            GetCursorPos(out POINT pt);
            // Required so the menu closes when the user clicks elsewhere.
            SetForegroundWindow(_thread.Hwnd);
            int cmd = TrackPopupMenuEx(menu, MenuFlags(AppLanguage.IsRightToLeft), pt.X, pt.Y, _thread.Hwnd, 0);
            if (cmd != 0) Command?.Invoke((TrayCommand)cmd);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    internal static uint MenuFlags(bool rightToLeft) =>
        TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY | (rightToLeft ? TPM_LAYOUTRTL : 0);

    public void Dispose()
    {
        _thread.RemoveHandler(_handler);
        if (_added) _thread.Invoke(() => Notify(NIM_DELETE));
        _added = false;
        if (_icon != 0) DestroyIcon(_icon);
    }
}
