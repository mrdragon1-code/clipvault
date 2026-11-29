using System.Threading.Channels;
using ClipVault.Core.Vault;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

/// <summary>
/// Listens with AddClipboardFormatListener on a message thread, reads the clipboard quickly and hands the
/// copy to a single background worker that stores it through the vault (image encoding can take a while).
/// </summary>
public sealed class ClipboardMonitor : IDisposable
{
    private const nuint DebounceTimer = 0xC11B;
    private const uint DebounceMs = 60;
    private const nuint RetryTimer = 0xC11C;
    /// <summary>Waits between attempts while another app keeps the clipboard open (about 4.5 s in total).</summary>
    private static readonly uint[] RetryMs = [300, 600, 1200, 2400];

    private readonly MessageThread _thread;
    private readonly Vault.Vault _vault;
    private readonly Channel<ClipRead> _queue = Channel.CreateBounded<ClipRead>(
        // Small on purpose: each entry may hold a large image. Copies faster than storage are rare.
        new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Task _worker;
    private uint _lastSeq;
    private int _retries;
    private volatile bool _paused;

    /// <summary>Raised on the worker thread after an item was stored or bumped.</summary>
    public event Action<IngestResult>? Captured;
    /// <summary>Raised for skipped captures (locked, excluded, filtered...). Carries no content.</summary>
    public event Action<string>? Diagnostic;

    public ClipboardMonitor(MessageThread thread, Vault.Vault vault)
    {
        _thread = thread;
        _vault = vault;
        _worker = Task.Run(WorkAsync);
        _thread.AddHandler(OnMessage);
        _thread.Invoke(() =>
        {
            _lastSeq = GetClipboardSequenceNumber();
            if (!AddClipboardFormatListener(_thread.Hwnd))
                throw new InvalidOperationException("AddClipboardFormatListener failed");
        });
    }

    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    private nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            // Apps often write several formats in a row; wait for them to finish.
            SetTimer(_thread.Hwnd, DebounceTimer, DebounceMs, 0);
            return 0;
        }
        if (msg == WM_TIMER && (wParam == (nint)DebounceTimer || wParam == (nint)RetryTimer))
        {
            KillTimer(_thread.Hwnd, (nuint)wParam);
            Capture(isRetry: wParam == (nint)RetryTimer);
            return 0;
        }
        return null;
    }

    private void Capture(bool isRetry)
    {
        if (_paused) return;
        uint seq = GetClipboardSequenceNumber();
        if (seq == _lastSeq && !isRetry) return;

        ClipRead read = ClipboardIo.Read(_thread.Hwnd);
        if (read.Outcome == ReadOutcome.Locked)
        {
            // Retry with growing pauses, then give up on this change.
            if (_retries < RetryMs.Length)
            {
                SetTimer(_thread.Hwnd, RetryTimer, RetryMs[_retries++], 0);
            }
            else
            {
                _retries = 0;
                _lastSeq = seq;
                Diagnostic?.Invoke("clipboard-locked");
            }
            return;
        }
        _retries = 0;
        KillTimer(_thread.Hwnd, RetryTimer);
        _lastSeq = seq;
        if (read.Outcome == ReadOutcome.Ok)
            _queue.Writer.TryWrite(read);
        else if (read.Outcome is ReadOutcome.Excluded or ReadOutcome.TooLarge)
            Diagnostic?.Invoke(read.Outcome == ReadOutcome.Excluded ? "skipped-excluded-format" : "skipped-too-large");
    }

    private async Task WorkAsync()
    {
        await foreach (var r in _queue.Reader.ReadAllAsync())
        {
            try
            {
                IngestResult res = r.Content switch
                {
                    TextClip t => _vault.IngestText(t.Text, r.SourceApp),
                    FilesClip f => _vault.IngestFiles(f.Paths, r.SourceApp),
                    ImageClip i => _vault.IngestImage(i.Data, i.Format, r.SourceApp),
                    _ => default,
                };
                if (res.Status is IngestStatus.Stored or IngestStatus.Duplicate)
                    Captured?.Invoke(res);
                else
                    Diagnostic?.Invoke("skipped-" + res.Status.ToString().ToLowerInvariant());
            }
            catch (VaultException e)
            {
                Diagnostic?.Invoke($"store-failed:{e.Code}");
            }
            catch (Exception e)
            {
                // Keep capturing whatever happens to one item.
                Diagnostic?.Invoke("store-error-" + e.GetType().Name);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _thread.Invoke(() => RemoveClipboardFormatListener(_thread.Hwnd));
            _thread.RemoveHandler(OnMessage);
        }
        catch (ObjectDisposedException) { }
        _queue.Writer.TryComplete();
        _worker.Wait(TimeSpan.FromSeconds(3));
    }
}
