using System.Collections.ObjectModel;
using ClipVault.Core.Localization;
using ClipVault.Core.Vault;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipVault.Core.ViewModels;

/// <summary>A key or chord drawn as a keycap, with what it does.</summary>
public sealed record KeyHint(string Keys, string Label);

public enum ExpiryChoice
{
    Hour,
    Day,
    Week,
    Never,
    Default,
}

/// <summary>
/// State and actions of the popup. Used from the UI thread only; the database is reached through the worker.
/// </summary>
public sealed partial class PopupViewModel : ObservableObject
{
    private const int PageSize = 50;

    private readonly Vault.Vault _vault;
    private readonly IWorker _worker;
    private readonly TimeProvider _clock;
    private readonly Func<bool> _paused;
    private readonly Func<ItemSummary, TimeProvider, ItemViewModel> _row;
    private Task _listing = Task.CompletedTask;
    /// <summary>Grows with every change that makes a result already asked for out of date.</summary>
    private int _version;
    private bool _open;
    private bool _loadingMore;
    private bool _accepting;
    private bool _saving;
    private long? _noteId;
    private string _listedSearch = "";
    private Tab _listedTab;

    public PopupViewModel(Vault.Vault vault, IWorker worker, TimeProvider clock, Func<bool> paused,
        Func<ItemSummary, TimeProvider, ItemViewModel>? row = null)
    {
        _vault = vault;
        _worker = worker;
        _clock = clock;
        _paused = paused;
        _row = row ?? ((s, c) => new ItemViewModel(s, c));
        SearchText = "";
        NoteTitle = "";
        NoteBody = "";
        Status = "";
        EmptyTitle = "";
        EmptyHint = "";
        Hints = [];
    }

    public ObservableCollection<ItemViewModel> Items { get; } = [];

    /// <summary>All matches, including the ones not loaded yet.</summary>
    public ulong Total { get; private set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial Tab Tab { get; set; }

    [ObservableProperty]
    public partial ItemViewModel? Selected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    public partial bool IsEditing { get; set; }

    public bool ShowList => !IsEditing;

    [ObservableProperty]
    public partial string NoteTitle { get; set; }

    [ObservableProperty]
    public partial string NoteBody { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string EmptyTitle { get; set; }

    [ObservableProperty]
    public partial string EmptyHint { get; set; }

    [ObservableProperty]
    public partial bool OfferNewNote { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<KeyHint> Hints { get; set; }

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();

    partial void OnTabChanged(Tab value) => _ = RefreshAsync();

    partial void OnSelectedChanged(ItemViewModel? oldValue, ItemViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsSelected = false;
        if (newValue != null) newValue.IsSelected = true;
    }

    // ---------- open and close ----------

    /// <summary>A fresh popup: no search, first tab. Completes when the first page is listed.</summary>
    public Task OpenAsync()
    {
        _open = false; // the resets below must not list one by one
        IsEditing = false;
        SearchText = "";
        Tab = Tab.All;
        _open = true;
        return RefreshAsync();
    }

    /// <summary>Drops the rows, and with them their previews, while hidden.</summary>
    public void Close()
    {
        _open = false;
        _version++;
        Selected = null;
        Items.Clear();
        Total = 0;
    }

    public Task OnCapturedAsync() => IsEditing ? Task.CompletedTask : RefreshAsync();

    // ---------- listing ----------

    /// <summary>
    /// Lists the current search and tab. Only one listing runs at a time: asking again while it does makes it
    /// drop what it is fetching and start over. Completes when the list shows the latest request.
    /// </summary>
    public Task RefreshAsync()
    {
        if (!_open) return Task.CompletedTask;
        _version++;
        if (_listing.IsCompleted) _listing = ListAsync();
        return _listing;
    }

    private async Task ListAsync()
    {
        int asked;
        do
        {
            asked = _version;
            var (search, tab) = (SearchText, Tab);
            var page = await QueryAsync(search, tab, 0);
            if (asked == _version) Show(page, search, tab);
        }
        while (_open && asked != _version);
    }

    private void Show(ItemPage page, string search, Tab tab)
    {
        long? keep = Selected?.Id;
        (_listedSearch, _listedTab) = (search, tab);
        Selected = null;
        Items.Clear();
        foreach (var s in page.Items) Items.Add(_row(s, _clock));
        Total = page.Total;
        Selected = Items.FirstOrDefault(i => i.Id == keep) ?? Items.FirstOrDefault();
        Describe();
    }

    public async Task LoadMoreAsync()
    {
        if (!_open || _loadingMore || !_listing.IsCompleted || (ulong)Items.Count >= Total) return;
        _loadingMore = true;
        try
        {
            int asked = _version;
            var page = await QueryAsync(_listedSearch, _listedTab, Items.Count);
            if (asked != _version) return;
            foreach (var s in page.Items) Items.Add(_row(s, _clock));
            Total = page.Total;
            Describe();
        }
        finally
        {
            _loadingMore = false;
        }
    }

    private async Task<ItemPage> QueryAsync(string search, Tab tab, int offset)
    {
        try
        {
            return await _worker.Run(() => _vault.Query(search, tab, offset, PageSize));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"query-failed:{e.Code}");
            return new ItemPage([], 0);
        }
    }

    /// <summary>The texts around the list: empty state, count and key hints.</summary>
    private void Describe()
    {
        IsEmpty = !IsEditing && Items.Count == 0;
        bool searching = _listedSearch.Length > 0, notes = _listedTab == Tab.Notes;
        EmptyTitle = searching ? Strings.EmptySearchTitle(_listedSearch) : notes ? Strings.EmptyNotesTitle : Strings.EmptyTitle;
        EmptyHint = searching ? Strings.EmptySearchHint
            : notes ? Strings.EmptyNotesHint
            : _paused() ? Strings.EmptyPausedHint : Strings.EmptyHint;
        OfferNewNote = notes && !searching;
        Status = IsEditing ? ""
            : _paused() ? Strings.CapturePaused
            : Total == 0 ? "" : Strings.ItemCount(Total.ToString("N0", AppLanguage.Format));
        Hints = IsEditing ? [new("Ctrl+↵", Strings.HintSave), new("Esc", Strings.HintCancel)]
            : Items.Count == 0 ? []
            : [new("↵", Strings.HintPaste), new("⇧↵", Strings.HintPlain)];
    }

    // ---------- selection ----------

    /// <summary>Moves the selection, fetching the next rows when it reaches the last one loaded.</summary>
    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        int at = Selected == null ? -1 : Items.IndexOf(Selected);
        int to = Math.Clamp(at + delta, 0, Items.Count - 1);
        Selected = Items[to];
        if (to == Items.Count - 1) _ = LoadMoreAsync();
    }

    /// <summary>
    /// The row Enter acts on, once a search still running has landed. Null if the popup closed meanwhile or an
    /// earlier Enter is already waiting.
    /// </summary>
    public async Task<ItemViewModel?> AcceptAsync()
    {
        if (_accepting) return null;
        _accepting = true;
        try
        {
            await _listing;
            return _open ? Selected : null;
        }
        finally
        {
            _accepting = false;
        }
    }

    // ---------- changes ----------

    public async Task TogglePinAsync(ItemViewModel item)
    {
        bool pin = !item.IsPinned;
        if (await ChangeAsync("pin-failed", () => _vault.SetPinned(item.Id, pin))) await RefreshAsync();
    }

    public async Task SetExpiryAsync(ItemViewModel item, ExpiryChoice choice)
    {
        bool done = await ChangeAsync("expiry-failed", () =>
        {
            switch (choice)
            {
                case ExpiryChoice.Hour: _vault.ExpireAfter(item.Id, TimeSpan.FromHours(1)); break;
                case ExpiryChoice.Day: _vault.ExpireAfter(item.Id, TimeSpan.FromDays(1)); break;
                case ExpiryChoice.Week: _vault.ExpireAfter(item.Id, TimeSpan.FromDays(7)); break;
                case ExpiryChoice.Never: _vault.KeepForever(item.Id); break;
                default: _vault.UseDefaultExpiry(item.Id); break;
            }
        });
        if (done) await RefreshAsync();
    }

    /// <summary>Removes the row in place, so the list does not jump back to the top.</summary>
    public async Task DeleteAsync(ItemViewModel item)
    {
        if (!await ChangeAsync("delete-failed", () => _vault.Delete(item.Id))) return;
        _version++; // a listing fetched before the delete would bring the row back
        int at = Items.IndexOf(item);
        if (at < 0) return;
        bool wasSelected = Selected == item;
        if (wasSelected) Selected = null;
        Items.RemoveAt(at);
        Total = Total > 0 ? Total - 1 : 0;
        if (wasSelected && Items.Count > 0) Selected = Items[Math.Min(at, Items.Count - 1)];
        Describe();
    }

    private async Task<bool> ChangeAsync(string failure, Action change)
    {
        try
        {
            return await _worker.Run(() =>
            {
                change();
                return true;
            });
        }
        catch (VaultException e)
        {
            DiagLog.Write($"{failure}:{e.Code}");
            return false;
        }
    }

    // ---------- notes ----------

    /// <summary>Opens the editor on a note, or empty for a new one.</summary>
    public async Task EditNoteAsync(ItemViewModel? note)
    {
        string body = "";
        // A note that cannot be read is not opened: saving the empty editor would overwrite it.
        if (note != null && !await ChangeAsync("note-read-failed", () => body = _vault.GetContent(note.Id).Content)) return;
        _noteId = note?.Id;
        NoteTitle = note?.Summary.Title ?? "";
        NoteBody = body;
        IsEditing = true;
        Describe();
    }

    public async Task SaveNoteAsync()
    {
        if (!IsEditing || _saving) return;
        if (string.IsNullOrWhiteSpace(NoteTitle) && string.IsNullOrWhiteSpace(NoteBody))
        {
            CancelNote();
            return;
        }
        var (id, title, body) = (_noteId, NoteTitle, NoteBody);
        _saving = true;
        try
        {
            if (!await ChangeAsync("note-save-failed", () => StoreNote(id, title, body))) return;
        }
        finally
        {
            _saving = false;
        }
        IsEditing = false;
        if (Tab == Tab.Notes) await RefreshAsync();
        else
        {
            Tab = Tab.Notes; // lists the tab
            await _listing;
        }
    }

    // The note may have been purged while it was open; what was typed is then stored as a new one.
    private void StoreNote(long? id, string title, string body)
    {
        try { _vault.UpsertNote(id, title, body); }
        catch (VaultException e) when (e.IsNotFound) { _vault.UpsertNote(null, title, body); }
    }

    public void CancelNote()
    {
        IsEditing = false;
        Describe();
    }
}
