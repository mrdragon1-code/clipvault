using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

/// <summary>
/// A background thread with a Win32 message loop and one hidden top-level window
/// (top-level so it receives broadcasts such as TaskbarCreated, and can own tray menus).
/// </summary>
public sealed unsafe class MessageThread : IDisposable
{
    private const uint WM_INVOKE = WM_APP + 1;

    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly string _className;
    private readonly List<Func<uint, nint, nint, nint?>> _handlers = [];
    private WndProc? _proc; // kept alive: native code holds a pointer to it
    private Exception? _startError;
    private volatile bool _disposed;

    public nint Hwnd { get; private set; }

    /// <summary>Raised on the message thread when a handler throws; never contains content.</summary>
    public event Action<Exception>? Error;

    public MessageThread(string className, string name)
    {
        _className = className;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
        if (_startError != null) throw _startError;
    }

    public bool IsCurrent => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>Adds a message handler (runs on the message thread). Return a value to mark the message handled.</summary>
    public void AddHandler(Func<uint, nint, nint, nint?> handler) => Invoke(() => _handlers.Add(handler));

    public void RemoveHandler(Func<uint, nint, nint, nint?> handler) => Invoke(() => _handlers.Remove(handler));

    /// <summary>Runs <paramref name="action"/> on the message thread without waiting.</summary>
    /// <exception cref="ObjectDisposedException">The thread has been shut down; nothing would run the action.</exception>
    public void Post(Action action)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _queue.Enqueue(action);
        if (!PostMessageW(Hwnd, WM_INVOKE, 0, 0))
            throw new ObjectDisposedException(nameof(MessageThread));
    }

    /// <summary>Runs on the message thread and waits for completion.</summary>
    public void Invoke(Action action)
    {
        if (IsCurrent)
        {
            action();
            return;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception e) { tcs.SetException(e); }
        });
        tcs.Task.GetAwaiter().GetResult();
    }

    public T Invoke<T>(Func<T> f)
    {
        T result = default!;
        // Block body on purpose: an expression lambda would bind to this overload again and recurse.
        Invoke(() => { result = f(); });
        return result;
    }

    private void Run()
    {
        try
        {
            _proc = WndProcImpl;
            nint inst = GetModuleHandleW(null);
            fixed (char* cls = _className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                    hInstance = inst,
                    lpszClassName = cls,
                };
                if (RegisterClassExW(&wc) == 0)
                    throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastPInvokeError()})");
                const uint WS_POPUP = 0x80000000, WS_EX_TOOLWINDOW = 0x80;
                Hwnd = CreateWindowExW(WS_EX_TOOLWINDOW, cls, cls, WS_POPUP, 0, 0, 0, 0, 0, 0, inst, 0);
            }
            if (Hwnd == 0)
                throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastPInvokeError()})");
        }
        catch (Exception e)
        {
            _startError = e;
            UnregisterClassW(_className, GetModuleHandleW(null));
            _ready.Set();
            return;
        }
        _ready.Set();

        MSG msg;
        while (GetMessageW(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        // Lets a later MessageThread reuse the class name (e.g. switching the shortcut back to Win+V).
        UnregisterClassW(_className, GetModuleHandleW(null));
    }

    private nint WndProcImpl(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (msg == WM_INVOKE)
            {
                while (_queue.TryDequeue(out var a)) a();
                return 0;
            }
            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return 0;
            }
            foreach (var h in _handlers.ToArray())
            {
                if (h(msg, wParam, lParam) is nint r) return r;
            }
        }
        catch (Exception e)
        {
            Error?.Invoke(e);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        nint h = Hwnd;
        _queue.Enqueue(() => DestroyWindow(h));
        _disposed = true;
        PostMessageW(h, WM_INVOKE, 0, 0); // fails harmlessly if the window is already gone
        _thread.Join(TimeSpan.FromSeconds(2));
        Hwnd = 0;
        _ready.Dispose();
    }
}
