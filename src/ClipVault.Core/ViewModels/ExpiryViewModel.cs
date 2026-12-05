using ClipVault.Core.Localization;
using ClipVault.Core.Vault;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipVault.Core.ViewModels;

/// <summary>How long one category is kept: a quick choice, or a typed number of days.</summary>
public sealed class RetentionRow(ExpiryViewModel page, string label, string glyph,
    Func<RetentionSettings, uint> read, Action<RetentionSettings, uint> write) : ObservableObject
{
    private static readonly uint[] Quick = [0, 1, 7, 30, 90, 365];
    private bool _custom;

    public string Label { get; } = label;
    public string CustomName => Strings.CustomDaysName(Label);
    public string Glyph { get; } = glyph;

    public IReadOnlyList<string> Choices { get; } =
    [
        Strings.QuickNever, Strings.Quick1, Strings.Quick7, Strings.Quick30, Strings.Quick90, Strings.Quick365,
        Strings.QuickCustom,
    ];

    private uint Stored => read(page.Rules);

    /// <summary>Index in <see cref="Choices"/>; the last one is the custom number.</summary>
    public int Choice
    {
        get
        {
            int quick = Array.IndexOf(Quick, Stored);
            return _custom || quick < 0 ? Quick.Length : quick;
        }
        set
        {
            if (value < 0 || value > Quick.Length || value == Choice) return;
            _custom = value == Quick.Length;
            if (_custom) Refresh(); // nothing changes until a number is typed
            else _ = page.ChangeAsync(r => write(r, Quick[value]));
        }
    }

    public bool IsCustom => Choice == Quick.Length;

    public double CustomDays
    {
        get => Stored;
        set
        {
            if (double.IsNaN(value))
            {
                Refresh();
                return;
            }
            uint days = (uint)Math.Clamp(Math.Round(value), 0, 3650);
            if (days != Stored) _ = page.ChangeAsync(r => write(r, days));
        }
    }

    internal void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class ExpiryViewModel : SettingsPageViewModel
{
    private readonly Vault.Vault _vault;
    private readonly IWorker _worker;
    private readonly Func<ulong, Task<bool>> _confirm;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private VaultStats _stats = new(0, 0, 0);

    /// <param name="confirm">Asks the user before a change that deletes the given number of items.</param>
    public ExpiryViewModel(SettingsStore store, Vault.Vault vault, IWorker worker, Func<ulong, Task<bool>> confirm)
        : base(store)
    {
        _vault = vault;
        _worker = worker;
        _confirm = confirm;
        Rows =
        [
            new(this, Strings.TabText, "", r => r.TextDays, (r, d) => r.TextDays = d),
            new(this, Strings.TabLinks, "", r => r.LinkDays, (r, d) => r.LinkDays = d),
            new(this, Strings.TabImages, "", r => r.ImageDays, (r, d) => r.ImageDays = d),
            new(this, Strings.TabFiles, "", r => r.FileDays, (r, d) => r.FileDays = d),
            new(this, Strings.TabVideos, "", r => r.VideoDays, (r, d) => r.VideoDays = d),
        ];
        _ = RefreshStatsAsync();
    }

    internal RetentionSettings Rules => Current.Retention;

    public IReadOnlyList<RetentionRow> Rows { get; }

    public double MaxItems
    {
        get => Rules.MaxItems;
        set
        {
            if (double.IsNaN(value)) Reload();
            else
            {
                uint items = (uint)Math.Clamp(Math.Round(value), 0, 1_000_000);
                if (items != Rules.MaxItems) _ = ChangeAsync(r => r.MaxItems = items);
            }
        }
    }

    public double MaxMb
    {
        get => Rules.MaxBytes >> 20;
        set
        {
            if (double.IsNaN(value)) Reload();
            else
            {
                ulong mb = (ulong)Math.Clamp(Math.Round(value), 0, 1_048_576);
                if (mb != Rules.MaxBytes >> 20) _ = ChangeAsync(r => r.MaxBytes = mb << 20);
            }
        }
    }

    // ---------- space in use ----------

    /// <summary>Items that count toward the item limit, against that limit.</summary>
    public string ItemsUsed => Used(_stats.Counted.ToString("N0", AppLanguage.Format),
        Rules.MaxItems == 0 ? null : Rules.MaxItems.ToString("N0", AppLanguage.Format));

    public string SpaceUsed => Used(Megabytes(_stats.Bytes), Rules.MaxBytes == 0 ? null : Megabytes(Rules.MaxBytes));

    public double ItemsPercent => Percent(_stats.Counted, Rules.MaxItems);

    public double SpacePercent => Percent(_stats.Bytes, Rules.MaxBytes);

    private static string Used(string used, string? limit) =>
        limit == null ? Strings.UsedUnlimited(used) : Strings.UsedOf(used, limit);

    private static double Percent(ulong used, ulong limit) => limit == 0 ? 0 : Math.Min(100, 100.0 * used / limit);

    internal static string Megabytes(ulong bytes) =>
        Strings.Megabytes((bytes / 1048576.0).ToString("#,0.#", AppLanguage.Format));

    public async Task RefreshStatsAsync()
    {
        try
        {
            _stats = await _worker.Run(_vault.GetStats);
        }
        catch (VaultException e)
        {
            DiagLog.Write($"stats-failed:{e.Code}");
        }
        Reload();
    }

    // ---------- changes ----------

    /// <summary>
    /// Saves a change of rules. When it would delete items right away, says how many and waits for a yes.
    /// Changes asked meanwhile wait their turn.
    /// </summary>
    public async Task ChangeAsync(Action<RetentionSettings> edit)
    {
        await _turn.WaitAsync();
        try
        {
            var next = Current.Clone().Retention;
            edit(next);
            ulong doomed = await _worker.Run(() => _vault.PreviewRetention(next));
            if (doomed == 0 || await _confirm(doomed)) await SaveAsync(s => edit(s.Retention));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"preview-failed:{e.Code}");
        }
        finally
        {
            _turn.Release();
            await RefreshStatsAsync(); // also puts a refused value back
        }
    }

    protected override void Reload()
    {
        foreach (var row in Rows ?? []) row.Refresh();
        base.Reload();
    }
}
