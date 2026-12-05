using System.Collections.ObjectModel;
using ClipVault.Core.Localization;
using ClipVault.Core.Vault;

namespace ClipVault.Core.ViewModels;

public sealed class PrivacyViewModel : SettingsPageViewModel
{
    private string _newApp = "";
    private string _newAppError = "";

    public PrivacyViewModel(SettingsStore store, IReadOnlyList<SensitiveCategory> shipped) : base(store)
    {
        PasswordManagerApps = Names("passwordManagers");
        AuthenticatorApps = Names("authenticators");
        WalletApps = Names("wallets");
        Reload();

        string Names(string category) =>
            string.Join(", ", shipped.Where(c => c.Category == category).SelectMany(c => c.Apps));
    }

    // ---------- secrets ----------

    public bool FilterPasswords
    {
        get => Current.Filters.Passwords;
        set => Change(value, Current.Filters.Passwords, s => s.Filters.Passwords = value);
    }

    public bool FilterTokens
    {
        get => Current.Filters.Tokens;
        set => Change(value, Current.Filters.Tokens, s => s.Filters.Tokens = value);
    }

    public bool FilterApiKeys
    {
        get => Current.Filters.ApiKeys;
        set => Change(value, Current.Filters.ApiKeys, s => s.Filters.ApiKeys = value);
    }

    public bool FilterCards
    {
        get => Current.Filters.Cards;
        set => Change(value, Current.Filters.Cards, s => s.Filters.Cards = value);
    }

    public bool FilterIbans
    {
        get => Current.Filters.Ibans;
        set => Change(value, Current.Filters.Ibans, s => s.Filters.Ibans = value);
    }

    // ---------- sensitive apps ----------

    public bool SensitiveEnabled
    {
        get => Current.Sensitive.Enabled;
        set => Change(value, Current.Sensitive.Enabled, s => s.Sensitive.Enabled = value);
    }

    public bool PasswordManagers
    {
        get => Current.Sensitive.PasswordManagers;
        set => Change(value, Current.Sensitive.PasswordManagers, s => s.Sensitive.PasswordManagers = value);
    }

    public bool Authenticators
    {
        get => Current.Sensitive.Authenticators;
        set => Change(value, Current.Sensitive.Authenticators, s => s.Sensitive.Authenticators = value);
    }

    public bool Wallets
    {
        get => Current.Sensitive.Wallets;
        set => Change(value, Current.Sensitive.Wallets, s => s.Sensitive.Wallets = value);
    }

    public string PasswordManagerApps { get; }
    public string AuthenticatorApps { get; }
    public string WalletApps { get; }

    // ---------- the user's own list ----------

    public ObservableCollection<string> ExcludedApps { get; } = [];

    public string NewApp
    {
        get => _newApp;
        set => SetProperty(ref _newApp, value);
    }

    public string NewAppError
    {
        get => _newAppError;
        private set
        {
            if (SetProperty(ref _newAppError, value)) OnPropertyChanged(nameof(HasNewAppError));
        }
    }

    public bool HasNewAppError => NewAppError.Length > 0;

    /// <summary>Accepts a program name or a full path and keeps the lowercase file name.</summary>
    public async Task AddAppAsync()
    {
        string name = Path.GetFileName(NewApp.Trim().Trim('"')).Trim().ToLowerInvariant();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            NewAppError = Strings.AppNameInvalid;
            return;
        }
        if (!name.EndsWith(".exe", StringComparison.Ordinal)) name += ".exe";
        NewAppError = "";
        NewApp = "";
        await SaveAsync(s => s.ExcludedApps.Add(name)); // the core sorts and removes repeats
    }

    public Task RemoveAppAsync(string name) => SaveAsync(s => s.ExcludedApps.Remove(name));

    protected override void Reload()
    {
        if (!ExcludedApps.SequenceEqual(Current.ExcludedApps))
        {
            ExcludedApps.Clear();
            foreach (string app in Current.ExcludedApps) ExcludedApps.Add(app);
        }
        base.Reload();
    }
}
