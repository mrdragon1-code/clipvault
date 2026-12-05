using System.Threading.Channels;
using ClipVault.Core.Localization;
using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;

namespace ClipVault.Tests;

/// <summary>Holds every piece of background work until the test lets it run, to control what lands when.</summary>
public sealed class HeldWorker : IWorker
{
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>();

    public int Waiting => _queue.Reader.Count;

    public Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        _queue.Writer.TryWrite(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    /// <summary>Waits for the next piece of work and lets it finish.</summary>
    public async Task ReleaseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        (await _queue.Reader.ReadAsync(timeout.Token))();
    }
}

/// <summary>Runs the work at once on the calling thread.</summary>
public sealed class NowWorker : IWorker
{
    public Task<T> Run<T>(Func<T> work) => Task.FromResult(work());
}

public sealed class PopupViewModelTests : IDisposable
{
    private static readonly byte[] Key = Enumerable.Repeat((byte)6, 32).ToArray();
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly Vault _vault;
    private bool _paused;

    public PopupViewModelTests() => _vault = Vault.Open(_dir.File("v.db"), Key, _clock);

    public void Dispose()
    {
        _vault.Dispose();
        _dir.Dispose();
    }

    private PopupViewModel Model(IWorker? worker = null) => new(_vault, worker ?? new NowWorker(), _clock, () => _paused);

    /// <summary>Stores texts one minute apart; the last one is the newest.</summary>
    private void Seed(params string[] texts)
    {
        foreach (string t in texts)
        {
            _vault.IngestText(t, "notepad.exe");
            _clock.Now = _clock.Now.AddMinutes(1);
        }
    }

    private static string[] Titles(PopupViewModel vm) => [.. vm.Items.Select(i => i.Title)];

    [Fact]
    public async Task Opening_lists_the_history_with_the_newest_selected()
    {
        Seed("alfa", "beta", "gamma");
        var vm = Model();
        await vm.OpenAsync();
        Assert.Equal(["gamma", "beta", "alfa"], Titles(vm));
        Assert.Same(vm.Items[0], vm.Selected);
        Assert.True(vm.Items[0].IsSelected);
        Assert.False(vm.IsEmpty);
        Assert.Equal(Strings.ItemCount("3"), vm.Status);
        Assert.Equal(["↵", "⇧↵"], vm.Hints.Select(h => h.Keys));
    }

    [Fact]
    public async Task Only_one_search_runs_at_a_time_and_an_outdated_result_is_never_shown()
    {
        Seed("alfa", "beta", "gamma");
        var worker = new HeldWorker();
        var vm = Model(worker);
        var open = vm.OpenAsync();
        await worker.ReleaseAsync();
        await open;
        var added = new List<string>();
        vm.Items.CollectionChanged += (_, e) => added.AddRange(e.NewItems?.Cast<ItemViewModel>().Select(i => i.Title) ?? []);

        vm.SearchText = "alfa";
        vm.SearchText = "beta";
        Assert.Equal(1, worker.Waiting);
        var accept = vm.AcceptAsync();
        await worker.ReleaseAsync();
        await worker.ReleaseAsync();
        await accept;

        Assert.Equal(["beta"], added);
        Assert.Equal(0, worker.Waiting);
    }

    [Fact]
    public async Task Enter_waits_for_the_search_still_running_and_counts_once()
    {
        Seed("alfa", "beta", "gamma");
        var worker = new HeldWorker();
        var vm = Model(worker);
        var open = vm.OpenAsync();
        await worker.ReleaseAsync();
        await open;

        vm.SearchText = "alfa";
        var first = vm.AcceptAsync();
        var second = vm.AcceptAsync();
        Assert.False(first.IsCompleted);
        Assert.Null(await second);
        await worker.ReleaseAsync();
        Assert.Equal("alfa", (await first)!.Title);
    }

    [Fact]
    public async Task A_result_arriving_after_closing_is_dropped()
    {
        Seed("alfa");
        var worker = new HeldWorker();
        var vm = Model(worker);
        var open = vm.OpenAsync();
        var accept = vm.AcceptAsync();
        vm.Close();
        await worker.ReleaseAsync();
        await open;
        Assert.Empty(vm.Items);
        Assert.Null(await accept);
    }

    [Fact]
    public async Task Reopening_starts_from_a_clean_search_on_the_first_tab()
    {
        Seed("alfa", "beta");
        var vm = Model();
        await vm.OpenAsync();
        vm.SearchText = "alfa";
        vm.Tab = Tab.Notes;
        vm.Close();
        vm.SearchText = "scritto da chiusa";
        Assert.Empty(vm.Items);
        await vm.OpenAsync();
        Assert.Equal("", vm.SearchText);
        Assert.Equal(Tab.All, vm.Tab);
        Assert.Equal(2, vm.Items.Count);
    }

    [Fact]
    public async Task More_rows_arrive_when_the_selection_reaches_the_end()
    {
        Seed([.. Enumerable.Range(0, 120).Select(n => $"voce {n}")]);
        var vm = Model();
        await vm.OpenAsync();
        Assert.Equal(50, vm.Items.Count);
        vm.Move(49);
        Assert.Equal(100, vm.Items.Count);
        Assert.Same(vm.Items[49], vm.Selected);
        await vm.LoadMoreAsync();
        await vm.LoadMoreAsync();
        Assert.Equal(120, vm.Items.Count);
        vm.Move(-500);
        Assert.Same(vm.Items[0], vm.Selected);
        Assert.Single(vm.Items, i => i.IsSelected);
    }

    [Fact]
    public async Task Deleting_the_selected_row_selects_its_neighbour()
    {
        Seed("alfa", "beta", "gamma");
        var vm = Model();
        await vm.OpenAsync();
        vm.Move(1);
        await vm.DeleteAsync(vm.Selected!);
        Assert.Equal(["gamma", "alfa"], Titles(vm));
        Assert.Equal("alfa", vm.Selected!.Title);
        Assert.Equal(Strings.ItemCount("2"), vm.Status);
        await vm.DeleteAsync(vm.Items[0]); // another row: the selection stays
        Assert.Equal("alfa", vm.Selected!.Title);
        await vm.DeleteAsync(vm.Items[0]);
        Assert.True(vm.IsEmpty);
        Assert.Null(vm.Selected);
        Assert.Empty(vm.Hints);
    }

    [Fact]
    public async Task Pinning_moves_the_row_up_and_keeps_it_selected()
    {
        Seed("alfa", "beta");
        var vm = Model();
        await vm.OpenAsync();
        vm.Move(1);
        await vm.TogglePinAsync(vm.Selected!);
        Assert.Equal(["alfa", "beta"], Titles(vm));
        Assert.Equal("alfa", vm.Selected!.Title);
        Assert.True(vm.Selected.IsPinned);
        Assert.Equal(Strings.Unpin, vm.Selected.PinLabel);
    }

    [Fact]
    public async Task A_deadline_chosen_for_a_row_is_shown_and_never_means_pinned()
    {
        Seed("alfa");
        var vm = Model();
        await vm.OpenAsync();
        Assert.DoesNotContain(Strings.Expires(""), vm.Items[0].Meta);

        await vm.SetExpiryAsync(vm.Items[0], ExpiryChoice.Week);
        Assert.Contains(Strings.Expires(Strings.DurationDays("7")), vm.Items[0].Meta);
        await vm.SetExpiryAsync(vm.Items[0], ExpiryChoice.Day);
        Assert.Contains(Strings.Expires(Strings.DurationHours("24")), vm.Items[0].Meta);
        await vm.SetExpiryAsync(vm.Items[0], ExpiryChoice.Hour);
        Assert.Contains(Strings.Expires(Strings.DurationMinutes("60")), vm.Items[0].Meta);

        await vm.SetExpiryAsync(vm.Items[0], ExpiryChoice.Never);
        Assert.True(vm.Items[0].IsPinned);
        Assert.DoesNotContain(Strings.Expires(""), vm.Items[0].Meta);
        await vm.SetExpiryAsync(vm.Items[0], ExpiryChoice.Default);
        Assert.False(vm.Items[0].IsPinned);
    }

    [Fact]
    public async Task A_category_deadline_is_announced_only_in_its_last_three_days()
    {
        Seed("alfa"); // text: 30 days by default
        var vm = Model();
        _clock.Now = _clock.Now.AddDays(26);
        await vm.OpenAsync();
        Assert.DoesNotContain(Strings.Expires(""), vm.Items[0].Meta);
        _clock.Now = _clock.Now.AddDays(2);
        await vm.OpenAsync();
        Assert.Contains(Strings.Expires(Strings.DurationDays("2")), vm.Items[0].Meta);
        _clock.Now = _clock.Now.AddDays(3);
        await vm.OpenAsync();
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task Saving_a_note_shows_it_in_the_notes_tab_and_only_once()
    {
        var worker = new HeldWorker();
        var vm = Model(worker);
        var open = vm.OpenAsync();
        await worker.ReleaseAsync();
        await open;

        await vm.EditNoteAsync(null);
        Assert.True(vm.IsEditing);
        Assert.False(vm.ShowList);
        Assert.Equal(["Ctrl+↵", "Esc"], vm.Hints.Select(h => h.Keys));
        vm.NoteTitle = "Spesa";
        vm.NoteBody = "pane";
        var save = vm.SaveNoteAsync();
        var again = vm.SaveNoteAsync();
        await worker.ReleaseAsync(); // the note is written
        await worker.ReleaseAsync(); // the notes tab is listed
        await save;
        await again;
        Assert.False(vm.IsEditing);
        Assert.Equal(Tab.Notes, vm.Tab);
        Assert.Equal(["Spesa"], Titles(vm));
        Assert.Equal(0, worker.Waiting);
        Assert.Equal(1UL, _vault.Query("", Tab.Notes, 0, 10).Total);
    }

    [Fact]
    public async Task Editing_a_note_loads_it_and_an_empty_new_note_is_not_stored()
    {
        _vault.UpsertNote(null, "Spesa", "pane");
        var vm = Model();
        await vm.OpenAsync();
        await vm.EditNoteAsync(vm.Items[0]);
        Assert.Equal(("Spesa", "pane"), (vm.NoteTitle, vm.NoteBody));
        vm.NoteBody = "pane e latte";
        await vm.SaveNoteAsync();
        Assert.Equal("pane e latte", _vault.GetContent(vm.Items[0].Id).Content);

        await vm.EditNoteAsync(null);
        Assert.Equal(("", ""), (vm.NoteTitle, vm.NoteBody));
        await vm.SaveNoteAsync();
        Assert.False(vm.IsEditing);
        Assert.Equal(1UL, _vault.Query("", Tab.All, 0, 10).Total);
    }

    [Fact]
    public async Task A_note_removed_while_it_was_open_is_saved_again()
    {
        _vault.UpsertNote(null, "Spesa", "pane");
        var vm = Model();
        await vm.OpenAsync();
        await vm.EditNoteAsync(vm.Items[0]);
        _vault.Delete(vm.Items[0].Id); // its deadline passed with the editor still open
        vm.NoteBody = "pane e latte";
        await vm.SaveNoteAsync();
        Assert.False(vm.IsEditing);
        Assert.Equal("pane e latte", _vault.GetContent(Assert.Single(vm.Items).Id).Content);
    }

    [Fact]
    public async Task An_empty_list_says_why_and_what_to_do()
    {
        var vm = Model();
        await vm.OpenAsync();
        Assert.True(vm.IsEmpty);
        Assert.Equal((Strings.EmptyTitle, Strings.EmptyHint, false), (vm.EmptyTitle, vm.EmptyHint, vm.OfferNewNote));
        Assert.Equal("", vm.Status);

        _paused = true;
        await vm.OpenAsync();
        Assert.Equal(Strings.EmptyPausedHint, vm.EmptyHint);
        Assert.Equal(Strings.CapturePaused, vm.Status);

        vm.Tab = Tab.Notes;
        Assert.Equal(Strings.EmptyNotesTitle, vm.EmptyTitle);
        Assert.True(vm.OfferNewNote);

        vm.SearchText = "zzz";
        Assert.Equal(Strings.EmptySearchTitle("zzz"), vm.EmptyTitle);
        Assert.False(vm.OfferNewNote);
    }

    [Fact]
    public async Task A_new_copy_appears_while_open_but_not_while_a_note_is_being_written()
    {
        var vm = Model();
        await vm.OpenAsync();
        Seed("alfa");
        await vm.OnCapturedAsync();
        Assert.Equal(["alfa"], Titles(vm));
        await vm.EditNoteAsync(null);
        Seed("beta");
        await vm.OnCapturedAsync();
        Assert.Equal(["alfa"], Titles(vm));
        vm.CancelNote();
        await vm.OnCapturedAsync();
        Assert.Equal(["beta", "alfa"], Titles(vm));
    }
}

public class ItemViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static ItemSummary Row(ItemKind kind = ItemKind.Text, string preview = "ciao", string? title = null, uint files = 0) =>
        new(1, kind, 0, Now.AddMinutes(-5).ToUnixTimeMilliseconds(), false, "Code.exe", title, preview, false, 320, 180, 4, files, null, false);

    [Fact]
    public void Names_the_row_and_says_where_and_when_it_came_from()
    {
        var clock = new ManualClock(Now);
        var item = new ItemViewModel(Row(), clock);
        Assert.Equal("ciao", item.Title);
        Assert.Equal($"{Strings.KindText} · Code · {Strings.TimeMinutesAgo("5")}", item.Meta);
        Assert.Equal(Strings.ImageSize("320", "180"), new ItemViewModel(Row(ItemKind.Image, ""), clock).Title);
        Assert.StartsWith(Strings.KindFiles("3"), new ItemViewModel(Row(ItemKind.File, "a", files: 3), clock).Meta);
        var note = new ItemViewModel(Row(ItemKind.Note, "pane", "Spesa"), clock);
        Assert.Equal("Spesa", note.Title);
        Assert.StartsWith("pane · ", note.Meta);
    }

    [Theory]
    [InlineData(0, "now")]
    [InlineData(-59, "minutes")]
    [InlineData(-60 * 3, "09:00")]
    [InlineData(-60 * 13, "yesterday")]
    [InlineData(-60 * 24 * 40, "date")]
    public void Times_grow_less_precise_with_age(int minutes, string form)
    {
        var then = Now.AddMinutes(minutes);
        string expected = form switch
        {
            "now" => Strings.TimeNow,
            "minutes" => Strings.TimeMinutesAgo("59"),
            "yesterday" => Strings.TimeYesterday(then.ToString("t", AppLanguage.Format)),
            "date" => then.ToString(AppLanguage.Format.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), AppLanguage.Format),
            _ => then.ToString("t", AppLanguage.Format),
        };
        Assert.Equal(expected, ItemViewModel.RelativeTime(then, Now));
    }
}
