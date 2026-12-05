using ClipVault.Core.Vault;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipVault.Core.ViewModels;

/// <summary>
/// The settings as stored. Every writer, a settings page or the tray, changes them through here one edit at a
/// time, so none overwrites another's change. Used from the UI thread only.
/// </summary>
public sealed class SettingsStore(Vault.Vault vault, IWorker worker)
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    public Settings Current { get; private set; } = vault.GetSettings();

    /// <summary>Raised after every edit, saved or not, with the values before and the ones now stored.</summary>
    public event Action<Settings, Settings>? Changed;

    public async Task UpdateAsync(Action<Settings> edit)
    {
        await _turn.WaitAsync();
        try
        {
            var before = Current;
            var next = before.Clone();
            edit(next);
            try
            {
                Current = await worker.Run(() =>
                {
                    vault.SetSettings(next); // clamps values and applies retention
                    return vault.GetSettings();
                });
            }
            catch (VaultException e)
            {
                DiagLog.Write($"settings-save-failed:{e.Code}");
            }
            Changed?.Invoke(before, Current);
        }
        finally
        {
            _turn.Release();
        }
    }
}

/// <summary>A settings page: its values are read from the store and every change goes back through it.</summary>
public abstract class SettingsPageViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _store;

    protected SettingsPageViewModel(SettingsStore store)
    {
        _store = store;
        store.Changed += OnStoreChanged;
    }

    protected Settings Current => _store.Current;

    protected Task SaveAsync(Action<Settings> edit) => _store.UpdateAsync(edit);

    /// <summary>Saves a value a control set, unless it is the one already stored.</summary>
    protected void Change<T>(T value, T current, Action<Settings> edit)
    {
        if (!EqualityComparer<T>.Default.Equals(value, current)) _ = SaveAsync(edit);
    }

    /// <summary>Tells the page to read every value again.</summary>
    protected virtual void Reload() => OnPropertyChanged(string.Empty);

    private void OnStoreChanged(Settings before, Settings now) => Reload();

    public void Dispose() => _store.Changed -= OnStoreChanged;
}
