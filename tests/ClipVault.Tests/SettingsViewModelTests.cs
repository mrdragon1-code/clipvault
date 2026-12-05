using ClipVault.Core;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;

namespace ClipVault.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private static readonly byte[] Key = Enumerable.Repeat((byte)7, 32).ToArray();
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly Vault _vault;

    public SettingsViewModelTests() => _vault = Vault.Open(_dir.File("v.db"), Key, _clock);

    public void Dispose()
    {
        _vault.Dispose();
        _dir.Dispose();
    }

    private SettingsStore Store(IWorker? worker = null) => new(_vault, worker ?? new NowWorker());

    [Fact]
    public async Task Edits_are_saved_one_at_a_time_and_none_undoes_another()
    {
        var worker = new HeldWorker();
        var store = Store(worker);
        var seen = new List<(string Before, string After)>();
        store.Changed += (before, after) => seen.Add((before.Theme, after.Theme));

        var theme = store.UpdateAsync(s => s.Theme = "dark");
        var pause = store.UpdateAsync(s => s.Paused = true); // the tray, while the page is saving
        Assert.Equal(1, worker.Waiting);
        await worker.ReleaseAsync();
        await theme;
        await worker.ReleaseAsync();
        await pause;

        var stored = _vault.GetSettings();
        Assert.Equal(("dark", true), (stored.Theme, stored.Paused));
        Assert.Equal(("dark", true), (store.Current.Theme, store.Current.Paused));
        Assert.Equal([("system", "dark"), ("dark", "dark")], seen);
    }

    [Fact]
    public void A_page_shows_changes_made_elsewhere()
    {
        var store = Store();
        using var page = new CaptureViewModel(store);
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _ = store.UpdateAsync(s => s.Paused = true);
        Assert.True(page.Paused);
        Assert.Contains("", changed);
    }

    [Fact]
    public void Capture_switches_are_saved()
    {
        using var page = new CaptureViewModel(Store());
        page.CaptureImages = false;
        page.MaxImageMb = 5;
        page.MaxImageMb = double.NaN; // an emptied box
        var s = _vault.GetSettings();
        Assert.False(s.Capture.Images);
        Assert.True(s.Capture.Text);
        Assert.Equal(5UL << 20, s.MaxImageBytes);
        Assert.Equal(5, page.MaxImageMb);
    }

    [Fact]
    public void Choosing_a_language_saves_it_and_asks_for_a_restart()
    {
        int restarts = 0;
        using var page = new GeneralViewModel(Store(), () => null, () => restarts++);
        Assert.Equal(("", Strings.FollowWindows), (page.LanguageChoices[0].Tag, page.LanguageChoices[0].Name));
        Assert.Contains(page.LanguageChoices, c => c is { Tag: "it", Name: "Italiano" });
        string[] names = [.. page.LanguageChoices.Skip(1).Select(c => c.Name)];
        Assert.Equal(Languages.Shipped.Count, names.Length);
        Assert.Equal(names.Order(StringComparer.InvariantCultureIgnoreCase), names);
        // The list and screen readers show an entry as its text.
        Assert.Equal(page.LanguageChoices[0].Name, page.LanguageChoices[0].ToString());
        Assert.Equal(0, page.LanguageIndex);
        page.LanguageIndex = 0;
        page.LanguageIndex = -1;
        Assert.Equal(0, restarts);
        page.LanguageIndex = page.LanguageChoices.ToList().FindIndex(c => c.Tag == "it");
        Assert.Equal("it", _vault.GetSettings().Language);
        Assert.Equal(1, restarts);
    }

    [Fact]
    public async Task A_typed_shortcut_is_checked_before_it_is_saved()
    {
        ShortcutIssue? issue = null;
        using var page = new GeneralViewModel(Store(), () => issue, () => { });
        await page.SetShortcutAsync("Shift+K");
        Assert.Equal(Strings.ShortcutNeedsModifier, page.ShortcutError);
        Assert.Equal("Win+V", page.Shortcut);
        await page.SetShortcutAsync("ctrl+alt+k");
        Assert.Equal("Ctrl+Alt+K", page.Shortcut);
        Assert.False(page.HasShortcutError);
        Assert.True(Hotkey.TryParse("Ctrl+Alt+K", out var key));
        issue = new ShortcutIssue(ShortcutProblem.Taken, key);
        Assert.Equal(issue.Text, page.ShortcutError);
    }

    [Fact]
    public async Task App_names_are_tidied_before_they_are_excluded()
    {
        using var page = new PrivacyViewModel(Store(), Vault.SensitiveApps());
        page.NewApp = "  \"C:\\Programmi\\Blocco Note\\Notepad.EXE\" ";
        await page.AddAppAsync();
        page.NewApp = "paint";
        await page.AddAppAsync();
        page.NewApp = "notepad.exe";
        await page.AddAppAsync();
        Assert.Equal(["notepad.exe", "paint.exe"], page.ExcludedApps);
        Assert.Equal("", page.NewApp);

        page.NewApp = "  ";
        await page.AddAppAsync();
        Assert.Equal(Strings.AppNameInvalid, page.NewAppError);
        page.NewApp = "a<b";
        await page.AddAppAsync();
        Assert.True(page.HasNewAppError);

        await page.RemoveAppAsync("notepad.exe");
        Assert.Equal(["paint.exe"], page.ExcludedApps);
        Assert.Equal(["paint.exe"], _vault.GetSettings().ExcludedApps);
    }

    [Fact]
    public void The_sensitive_list_can_be_seen_and_switched_off_by_part()
    {
        using var page = new PrivacyViewModel(Store(), Vault.SensitiveApps());
        Assert.Contains("keepass.exe", page.PasswordManagerApps);
        Assert.Contains("winauth.exe", page.AuthenticatorApps);
        Assert.Contains("trezor suite.exe", page.WalletApps);
        page.Wallets = false;
        page.SensitiveEnabled = false;
        var s = _vault.GetSettings().Sensitive;
        Assert.Equal((false, true, true, false), (s.Enabled, s.PasswordManagers, s.Authenticators, s.Wallets));
    }

    /// <summary>One text last used <paramref name="daysAgo"/> days ago.</summary>
    private void Aged(string text, int daysAgo)
    {
        var now = _clock.Now;
        _clock.Now = now.AddDays(-daysAgo);
        _vault.IngestText(text, null);
        _clock.Now = now;
    }

    [Fact]
    public async Task A_stricter_rule_says_how_many_items_go_and_waits_for_a_yes()
    {
        Aged("vecchia", 10);
        Aged("recente", 1);
        var asked = new List<ulong>();
        bool answer = false;
        using var page = new ExpiryViewModel(Store(), _vault, new NowWorker(), n =>
        {
            asked.Add(n);
            return Task.FromResult(answer);
        });
        var text = page.Rows[0];
        Assert.Equal(3, text.Choice); // 30 days
        var changed = new List<string?>();
        text.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await page.ChangeAsync(r => r.TextDays = 7);
        Assert.Equal([1UL], asked);
        Assert.Equal(30u, _vault.GetSettings().Retention.TextDays);
        Assert.Equal(2UL, _vault.GetStats().Items);
        Assert.Contains("", changed); // the page puts the old value back

        answer = true;
        text.Choice = 2; // 7 days
        Assert.Equal(7u, _vault.GetSettings().Retention.TextDays);
        Assert.Equal(1UL, _vault.GetStats().Items);

        text.Choice = 0; // never: deletes nothing, so nothing is asked
        Assert.Equal(0u, _vault.GetSettings().Retention.TextDays);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public void A_number_of_days_outside_the_quick_choices_is_custom()
    {
        _ = Store().UpdateAsync(s => s.Retention.LinkDays = 45);
        using var page = new ExpiryViewModel(Store(), _vault, new NowWorker(), _ => Task.FromResult(true));
        var links = page.Rows[1];
        Assert.Equal((6, true, 45.0), (links.Choice, links.IsCustom, links.CustomDays));
        var images = page.Rows[2];
        Assert.Equal((2, false), (images.Choice, images.IsCustom)); // 7 days
        images.Choice = 6;
        Assert.True(images.IsCustom);
        Assert.Equal(7u, _vault.GetSettings().Retention.ImageDays); // nothing saved until a number is typed
        images.CustomDays = double.NaN;
        images.CustomDays = 12;
        Assert.Equal(12u, _vault.GetSettings().Retention.ImageDays);
        images.CustomDays = 30;
        Assert.True(images.IsCustom); // stays a number box while typing
    }

    [Fact]
    public async Task Space_in_use_is_compared_with_the_limits()
    {
        _vault.IngestText("alfa", null);
        _vault.IngestText("beta", null);
        _vault.UpsertNote(null, "nota", "n");
        using var page = new ExpiryViewModel(Store(), _vault, new NowWorker(), _ => Task.FromResult(true));
        await page.ChangeAsync(r => r.MaxItems = 8);
        Assert.Equal(Strings.UsedOf("2", "8"), page.ItemsUsed);
        Assert.Equal(25, page.ItemsPercent);
        Assert.Equal(8, page.MaxItems);
        page.MaxItems = 0;
        Assert.Equal(Strings.UsedUnlimited("2"), page.ItemsUsed);
        Assert.Equal(0, page.ItemsPercent);
        page.MaxMb = 100;
        Assert.Equal(100UL << 20, _vault.GetSettings().Retention.MaxBytes);
        Assert.Equal(Strings.UsedOf(Strings.Megabytes("0"), Strings.Megabytes("100")), page.SpaceUsed);
    }

    [Fact]
    public async Task The_data_page_counts_and_clears()
    {
        long kept = _vault.IngestText("fissata", null).Id;
        _vault.SetPinned(kept, true);
        _vault.IngestText("altra", null);
        var page = new DataViewModel(_vault, new NowWorker(), @"C:\dati", () => { });
        await page.RefreshAsync();
        Assert.Equal(Strings.DataSummary("2", Strings.Megabytes("0")), page.Summary);
        await page.ClearAsync(keepProtected: true);
        Assert.Equal(Strings.DataSummary("1", Strings.Megabytes("0")), page.Summary);
        await page.ClearAsync(keepProtected: false);
        Assert.Equal(0UL, _vault.GetStats().Items);
    }

    [Fact]
    public void Erasing_everything_leaves_a_request_and_restarts()
    {
        using var dir = new TempDir();
        int restarts = 0;
        Assert.True(new DataViewModel(_vault, new NowWorker(), dir.Path, () => restarts++).ResetAll());
        Assert.Equal(1, restarts);
        Assert.True(DataReset.RunIfPending(dir.Path, () => { }));
    }
}
