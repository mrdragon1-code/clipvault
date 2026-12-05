using System.Security.Cryptography;
using ClipVault.Core;
using ClipVault.Core.Platform;
using ClipVault.Core.Security;
using ClipVault.Core.Vault;
using ClipVault.Core.ViewModels;
using Microsoft.Win32;

namespace ClipVault.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("clipvault-test-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

public class AppProfileTests
{
    /// <summary>The installer and an installed 1.1.0 find the running app by these exact names.</summary>
    [Fact]
    public void Real_profile_keeps_the_installed_names()
    {
        var real = AppProfile.Real;
        Assert.Equal(@"Local\ClipVault.Instance", real.InstanceMutex);
        Assert.Equal("ClipVault.Shell", real.ShellWindowClass);
        Assert.Equal(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipVault"), real.DataDir);
        Assert.True(real.ChangesWindows);
    }

    [Fact]
    public void Sandbox_shares_nothing_with_the_installed_app()
    {
        var (real, box) = (AppProfile.Real, AppProfile.Sandbox);
        Assert.NotEqual(real.InstanceMutex, box.InstanceMutex);
        Assert.NotEqual(real.ShellWindowClass, box.ShellWindowClass);
        Assert.NotEqual(real.DataDir, box.DataDir);
        Assert.False(box.DataDir.StartsWith(real.DataDir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.False(box.ChangesWindows);
    }
}

public class KeyStoreTests
{
    [Fact]
    public void Protect_roundtrip_and_blob_is_not_plain()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        byte[] blob = KeyStore.Protect(secret);
        Assert.True(blob.AsSpan().IndexOf(secret) < 0);
        Assert.Equal(secret, KeyStore.Unprotect(blob));
    }

    [Fact]
    public void LoadOrCreate_is_stable_and_rejects_tampering()
    {
        using var dir = new TempDir();
        string path = dir.File("key.bin");
        byte[] a = KeyStore.LoadOrCreate(path);
        byte[] b = KeyStore.LoadOrCreate(path);
        Assert.Equal(32, a.Length);
        Assert.Equal(a, b);
        byte[] raw = File.ReadAllBytes(path);
        raw[^1] ^= 0xFF;
        File.WriteAllBytes(path, raw);
        Assert.ThrowsAny<CryptographicException>(() => KeyStore.LoadOrCreate(path));
    }
}

public class VaultBoundaryTests
{
    private static readonly byte[] Key = Enumerable.Repeat((byte)5, 32).ToArray();

    [Fact]
    public void Abi_matches() => Vault.EnsureAbi();

    [Fact]
    public void Text_roundtrip_dedup_filters_and_search()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        const string text = "Riunione alle 15 — caffè ☕";
        var r = v.IngestText(text, "outlook.exe");
        Assert.Equal(IngestStatus.Stored, r.Status);
        Assert.Equal(IngestStatus.Duplicate, v.IngestText(text, null).Status);
        var card = v.IngestText("5555 5555 5555 4444", null);
        Assert.Equal((IngestStatus.Filtered, SecretKind.Card), (card.Status, card.Secret));

        var page = v.Query("caffè", Tab.All, 0, 50);
        Assert.Equal(1UL, page.Total);
        var item = page.Items[0];
        Assert.Equal(ItemKind.Text, item.Kind);
        Assert.Equal("outlook.exe", item.SourceApp);
        Assert.Equal(text, v.GetContent(item.Id).Content);
        Assert.Equal(1UL, v.Query("app:outlook", Tab.Text, 0, 10).Total);
    }

    [Fact]
    public void Files_videos_images_and_notes()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        Assert.Equal(IngestStatus.Stored, v.IngestFiles([@"C:\v\film.mp4"], "explorer.exe").Status);
        Assert.Equal(IngestStatus.Stored, v.IngestFiles([@"C:\d\a.pdf", @"C:\d\b.txt"], "explorer.exe").Status);
        Assert.Equal(1UL, v.Query("", Tab.Videos, 0, 10).Total);
        var files = v.Query("", Tab.Files, 0, 10).Items.Single();
        Assert.Equal(2U, files.FileCount);
        Assert.Equal("a.pdf, b.txt", files.Preview);

        var img = v.IngestImage(TestImages.Dib(64, 32), ImageFormat.Dib, null);
        Assert.Equal(IngestStatus.Stored, img.Status);
        byte[] png = v.GetImage(img.Id, ImageFormat.Png);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        Assert.Equal(40 + 64 * 32 * 4, v.GetImage(img.Id, ImageFormat.Dib).Length);
        Assert.NotEmpty(v.GetThumbnail(img.Id));

        long note = v.UpsertNote(null, "Spesa", "latte, pane");
        Assert.Equal(note, v.UpsertNote(note, "Spesa", "latte, pane, uova"));
        Assert.Equal("latte, pane, uova", v.GetContent(note).Content);
        Assert.Equal(1UL, v.Query("uova", Tab.Notes, 0, 10).Total);
    }

    [Fact]
    public void Pins_delete_clear_and_errors_map_to_exceptions()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        long a = v.IngestText("primo", null).Id;
        v.IngestText("secondo", null);
        v.SetPinned(a, true);
        Assert.True(v.Query("", Tab.All, 0, 10).Items[0].Pinned);
        Assert.Equal(1UL, v.ClearAll(keepPinnedAndNotes: true));
        v.Delete(a);
        var e = Assert.Throws<VaultException>(() => v.Delete(a));
        Assert.True(e.IsNotFound);
        Assert.DoesNotContain("primo", e.Message);
    }

    [Fact]
    public void Wrong_key_is_reported()
    {
        using var dir = new TempDir();
        string path = dir.File("v.db");
        Vault.Open(path, Key).Dispose();
        var e = Assert.Throws<VaultException>(() => Vault.Open(path, new byte[32]));
        Assert.True(e.IsWrongKey);
        Assert.Throws<VaultException>(() => Vault.Open(path, new byte[7]));
    }

    [Fact]
    public void Settings_roundtrip_and_defaults()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        var s = v.GetSettings();
        Assert.Equal(30U, s.Retention.TextDays);
        Assert.Equal(7U, s.Retention.ImageDays);
        Assert.Equal(10_000U, s.Retention.MaxItems);
        Assert.Equal(1UL << 30, s.Retention.MaxBytes);
        Assert.Equal(20UL << 20, s.MaxImageBytes);
        Assert.True(s.Filters.ApiKeys);
        s.Theme = "dark";
        s.Filters.Cards = false;
        s.ExcludedApps = [" KeePassXC.exe "];
        v.SetSettings(s);
        var back = v.GetSettings();
        Assert.Equal("dark", back.Theme);
        Assert.False(back.Filters.Cards);
        Assert.Equal(["keepassxc.exe"], back.ExcludedApps);
        Assert.Equal(IngestStatus.ExcludedApp, v.IngestText("x", "KEEPASSXC.EXE").Status);
    }

    [Fact]
    public void Retention_uses_injected_clock()
    {
        using var dir = new TempDir();
        var clock = new ManualClock(DateTimeOffset.Parse("2026-11-01T10:00:00Z"));
        using var v = Vault.Open(dir.File("v.db"), Key, clock);
        v.IngestText("vecchio", null);
        long keep = v.UpsertNote(null, "", "nota");
        clock.Now = clock.Now.AddDays(31);
        Assert.Equal(1UL, v.Purge());
        Assert.Equal(keep, v.Query("", Tab.All, 0, 10).Items.Single().Id);
    }

    [Fact]
    public void Own_expiry_stats_and_retention_preview()
    {
        using var dir = new TempDir();
        var clock = new ManualClock(DateTimeOffset.Parse("2026-11-01T10:00:00Z"));
        using var v = Vault.Open(dir.File("v.db"), Key, clock);
        long a = v.IngestText("primo", null).Id;
        long b = v.IngestText("secondo", null).Id;
        v.ExpireAfter(a, TimeSpan.FromHours(1));
        var item = v.Query("", Tab.All, 0, 10).Items.Single(i => i.Id == a);
        Assert.True(item.ExpirySet);
        Assert.Equal(clock.Now.AddHours(1).ToUnixTimeMilliseconds(), item.ExpiresMs);
        v.KeepForever(b);
        Assert.True(v.Query("", Tab.All, 0, 10).Items.Single(i => i.Id == b).Pinned);
        v.UseDefaultExpiry(b);

        clock.Now = clock.Now.AddHours(2);
        Assert.Equal([b], v.Query("", Tab.All, 0, 10).Items.Select(i => i.Id));
        var stats = v.GetStats();
        Assert.Equal((1UL, 1UL, 7UL), (stats.Items, stats.Counted, stats.Bytes));

        v.IngestText("terzo", null);
        var stricter = v.GetSettings().Retention;
        stricter.MaxItems = 1;
        Assert.Equal(1UL, v.PreviewRetention(stricter));
        Assert.Equal(2UL, v.GetStats().Items);
    }

    [Fact]
    public void Sensitive_apps_language_and_appearance_cross_the_boundary()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        var apps = Vault.SensitiveApps();
        Assert.Equal(["passwordManagers", "authenticators", "wallets"], apps.Select(c => c.Category));
        Assert.Contains("keepass.exe", apps[0].Apps);
        Assert.Equal(IngestStatus.ExcludedApp, v.IngestText("x", "KeePass.exe").Status);

        var s = v.GetSettings();
        s.Sensitive.Enabled = false;
        s.Language = "pt-BR";
        s.Preset = "carta";
        s.Accent = "#112233";
        s.Backdrop = "solid";
        s.Density = "compact";
        v.SetSettings(s);
        var back = v.GetSettings();
        Assert.False(back.Sensitive.Enabled);
        Assert.Equal(("pt-BR", "carta", "#112233", "solid", "compact"), (back.Language, back.Preset, back.Accent, back.Backdrop, back.Density));
        Assert.Equal(IngestStatus.Stored, v.IngestText("x", "KeePass.exe").Status);
    }

    [Fact]
    public void Parallel_calls_are_safe()
    {
        using var dir = new TempDir();
        using var v = Vault.Open(dir.File("v.db"), Key);
        Parallel.For(0, 200, i =>
        {
            v.IngestText($"voce {i}", null);
            v.Query("voce", Tab.All, 0, 5);
        });
        Assert.Equal(200UL, v.Query("", Tab.All, 0, 1).Total);
    }
}

public sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

public static class TestImages
{
    /// <summary>32-bit bottom-up DIB with opaque pixels.</summary>
    public static byte[] Dib(int w, int h)
    {
        var b = new byte[40 + w * h * 4];
        BitConverter.GetBytes(40).CopyTo(b, 0);
        BitConverter.GetBytes(w).CopyTo(b, 4);
        BitConverter.GetBytes(h).CopyTo(b, 8);
        BitConverter.GetBytes((short)1).CopyTo(b, 12);
        BitConverter.GetBytes((short)32).CopyTo(b, 14);
        BitConverter.GetBytes(w * h * 4).CopyTo(b, 20);
        for (int i = 40; i < b.Length; i += 4)
        {
            b[i] = 200;
            b[i + 1] = 100;
            b[i + 2] = 50;
            b[i + 3] = 255;
        }
        return b;
    }
}

public class PlatformLogicTests
{
    [Theory]
    [InlineData(true, false, null, true)]
    [InlineData(false, true, null, true)]
    [InlineData(false, false, 0u, true)]
    [InlineData(false, false, 1u, false)]
    [InlineData(false, false, null, false)]
    public void Exclusion_policy(bool exclude, bool ignore, uint? canInclude, bool expected) =>
        Assert.Equal(expected, ExclusionPolicy.IsExcluded(exclude, ignore, canInclude));

    [Theory]
    [InlineData("Win+V", true, "Win+V")]
    [InlineData("ctrl+shift+v", false, "Ctrl+Shift+V")]
    [InlineData("Alt + F12", false, "Alt+F12")]
    [InlineData("Win+Ctrl+Space", false, "Win+Ctrl+Space")]
    public void Hotkey_parse(string text, bool isWinV, string normalized)
    {
        Assert.True(Hotkey.TryParse(text, out var h));
        Assert.Equal(isWinV, h.IsWinV);
        Assert.Equal(normalized, h.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("V")]
    [InlineData("Shift+V")]
    [InlineData("Ctrl+V+B")]
    [InlineData("Ctrl+Nope")]
    public void Hotkey_rejects(string text) => Assert.False(Hotkey.TryParse(text, out _));

    [Fact]
    public void A_reset_that_cannot_be_requested_does_not_restart()
    {
        using var dir = new TempDir();
        using var vault = Vault.Open(dir.File("v.db"), Enumerable.Repeat((byte)7, 32).ToArray());
        string saved = DiagLog.Path;
        DiagLog.Path = dir.File("e.log");
        try
        {
            var page = new DataViewModel(vault, new NowWorker(), dir.File("gone"), () => Assert.Fail("restarted"));
            Assert.False(page.ResetAll());
        }
        finally
        {
            DiagLog.Path = saved;
        }
    }

    [Fact]
    public void Event_log_never_accepts_free_text()
    {
        Assert.True(DiagLog.IsSafe("store-failed:-3"));
        Assert.False(DiagLog.IsSafe("password hunter2"));
        Assert.False(DiagLog.IsSafe(new string('a', 65)));
        using var dir = new TempDir();
        string saved = DiagLog.Path;
        DiagLog.Path = dir.File("e.log");
        try
        {
            DiagLog.Write("il mio IBAN è IT60X0542811101000000123456");
            string log = File.ReadAllText(DiagLog.Path);
            Assert.Contains("invalid-event-code", log);
            Assert.DoesNotContain("IT60", log);
        }
        finally
        {
            DiagLog.Path = saved;
        }
    }
}

public class SystemIntegrationTests : IDisposable
{
    private readonly string _sub = $@"Software\ClipVaultTests\{Guid.NewGuid():N}";
    private readonly RegistryKey _root;
    private readonly RegistryKey _saved = SystemIntegration.Root;

    public SystemIntegrationTests()
    {
        _root = Registry.CurrentUser.CreateSubKey(_sub);
        SystemIntegration.Root = _root;
    }

    public void Dispose()
    {
        SystemIntegration.Root = _saved;
        _root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_sub, false);
    }

    private object? History() => _root.OpenSubKey(@"Software\Microsoft\Clipboard")?.GetValue("EnableClipboardHistory");

    [Fact]
    public void History_is_restored_to_previous_value()
    {
        using (var k = _root.CreateSubKey(@"Software\Microsoft\Clipboard")) k.SetValue("EnableClipboardHistory", 1);
        SystemIntegration.SetWindowsHistoryDisabled(true);
        SystemIntegration.SetWindowsHistoryDisabled(true); // a second call must keep the first saved value
        Assert.Equal(0, History());
        SystemIntegration.SetWindowsHistoryDisabled(false);
        Assert.Equal(1, History());
    }

    [Fact]
    public void History_value_absent_before_is_removed_again()
    {
        SystemIntegration.SetWindowsHistoryDisabled(true);
        Assert.Equal(0, History());
        SystemIntegration.RestoreAll();
        Assert.Null(History());
    }

    [Fact]
    public void Startup_and_restore_all()
    {
        SystemIntegration.SetStartup(true, @"C:\Apps\ClipVault.exe");
        Assert.True(SystemIntegration.IsStartupEnabled(@"C:\Apps\ClipVault.exe"));
        SystemIntegration.SetWindowsHistoryDisabled(true);
        SystemIntegration.RestoreAll();
        Assert.False(SystemIntegration.IsStartupEnabled(@"C:\Apps\ClipVault.exe"));
        Assert.Null(_root.OpenSubKey(@"Software\ClipVault"));
    }
}

public class MessageThreadTests
{
    [Fact]
    public void Invoke_runs_on_the_message_thread_and_returns_values()
    {
        using var t = new MessageThread("ClipVault.Tests.Window." + Guid.NewGuid().ToString("N"), "test");
        int caller = Environment.CurrentManagedThreadId;
        int ran = t.Invoke(() => Environment.CurrentManagedThreadId);
        Assert.NotEqual(caller, ran);
        Assert.True(t.Invoke(() => t.IsCurrent));
        Assert.Equal(42, t.Invoke(() => t.Invoke(() => 42))); // re-entrant call runs inline
        Assert.Throws<InvalidOperationException>(() => t.Invoke(() => throw new InvalidOperationException()));
    }

    [Fact]
    public void Same_class_name_can_be_used_again_after_dispose()
    {
        string cls = "ClipVault.Tests.Reuse." + Guid.NewGuid().ToString("N");
        new MessageThread(cls, "a").Dispose();
        using var again = new MessageThread(cls, "b"); // throws if the class was left registered
        Assert.NotEqual(0, again.Hwnd);
    }

    [Fact]
    public void Post_after_dispose_throws_instead_of_hanging()
    {
        var t = new MessageThread("ClipVault.Tests.Disposed." + Guid.NewGuid().ToString("N"), "test");
        t.Dispose();
        Assert.Throws<ObjectDisposedException>(() => t.Invoke(() => { }));
    }

    [Fact]
    public void New_shortcut_is_registered_before_the_old_one_is_released()
    {
        using var t = new MessageThread("ClipVault.Tests.Hotkey." + Guid.NewGuid().ToString("N"), "test");
        Assert.True(Hotkey.TryParse("Ctrl+Alt+Shift+F11", out var a));
        Assert.True(Hotkey.TryParse("Ctrl+Alt+Shift+F12", out var b));
        var first = new RegisteredHotkey(t, a);
        using var second = new RegisteredHotkey(t, b); // both alive at once, as during a switch
        first.Dispose();
        // Releasing the first must not release the second: registering b again has to fail.
        Assert.Throws<InvalidOperationException>(() => new RegisteredHotkey(t, b));
    }

    [Fact]
    public async Task Handlers_receive_posted_messages()
    {
        using var t = new MessageThread("ClipVault.Tests.Window." + Guid.NewGuid().ToString("N"), "test");
        const uint msg = 0x8000 + 77;
        var got = new TaskCompletionSource<nint>();
        t.AddHandler((m, w, _) =>
        {
            if (m != msg) return null;
            got.TrySetResult(w);
            return 0;
        });
        ClipVault.Core.Interop.Win32.PostMessageW(t.Hwnd, msg, 123, 0);
        Assert.Equal(123, await got.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
