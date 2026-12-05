using System.Security;
using ClipVault.Core;

namespace ClipVault.Tests;

public sealed class DataResetTests : IDisposable
{
    private static readonly string[] Data =
    [
        "vault.db", "vault.db-wal", "vault.db-shm", "vault.db.unreadable-20260101-120000",
        "vault.db-wal.unreadable-20260101-120000", "key.bin", "key.bin.tmp", "key.bin.unreadable-20260101-120000",
        "events.log", "events.log.old",
    ];

    private readonly TempDir _dir = new();

    public DataResetTests()
    {
        foreach (string name in Data) File.WriteAllText(_dir.File(name), "x");
        File.WriteAllText(_dir.File("mine.txt"), "x");
        Directory.CreateDirectory(_dir.File("sub"));
        File.WriteAllText(Path.Combine(_dir.File("sub"), "vault.db"), "x");
    }

    public void Dispose() => _dir.Dispose();

    private string[] Files() =>
        [.. Directory.EnumerateFiles(_dir.Path, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_dir.Path, f)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Nothing_happens_without_a_request()
    {
        string[] before = Files();
        Assert.False(DataReset.RunIfPending(_dir.Path, () => Assert.Fail("system restored")));
        Assert.Equal(before, Files());
    }

    [Fact]
    public void A_requested_reset_removes_every_data_file_and_nothing_else()
    {
        int restored = 0;
        DataReset.Request(_dir.Path);
        Assert.True(DataReset.RunIfPending(_dir.Path, () => restored++));
        Assert.Equal(["mine.txt", Path.Combine("sub", "vault.db")], Files());
        Assert.Equal(1, restored);
        Assert.False(DataReset.RunIfPending(_dir.Path, () => restored++));
    }

    [Fact]
    public void An_interrupted_reset_is_finished_at_the_next_start()
    {
        DataReset.Request(_dir.Path);
        using (new FileStream(_dir.File("vault.db"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => DataReset.RunIfPending(_dir.Path, () => { }));
        Assert.False(File.Exists(_dir.File("key.bin"))); // the key goes first: what is left cannot be read
        Assert.True(DataReset.RunIfPending(_dir.Path, () => { }));
        Assert.Equal(["mine.txt", Path.Combine("sub", "vault.db")], Files());
    }

    /// <summary>Windows can refuse a registry change for good, and the app must still start.</summary>
    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(SecurityException))]
    [InlineData(typeof(IOException))]
    public void A_refused_system_restore_does_not_hold_back_the_reset(Type refusal)
    {
        DataReset.Request(_dir.Path);
        Assert.True(DataReset.RunIfPending(_dir.Path, () => throw (Exception)Activator.CreateInstance(refusal)!));
        Assert.Equal(["mine.txt", Path.Combine("sub", "vault.db")], Files());
    }
}
