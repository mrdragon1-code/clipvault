using ClipVault.Core.Localization;
using ClipVault.Core.Vault;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipVault.Core.ViewModels;

public sealed partial class DataViewModel : ObservableObject
{
    private readonly Vault.Vault _vault;
    private readonly IWorker _worker;
    private readonly Action _restart;

    public DataViewModel(Vault.Vault vault, IWorker worker, string folder, Action restart)
    {
        _vault = vault;
        _worker = worker;
        _restart = restart;
        Folder = folder;
        Summary = "";
    }

    public string Folder { get; }

    [ObservableProperty]
    public partial string Summary { get; set; }

    public async Task RefreshAsync()
    {
        try
        {
            var stats = await _worker.Run(_vault.GetStats);
            Summary = Strings.DataSummary(stats.Items.ToString("N0", AppLanguage.Format), ExpiryViewModel.Megabytes(stats.Bytes));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"stats-failed:{e.Code}");
        }
    }

    /// <param name="keepProtected">Pinned items and notes survive.</param>
    public async Task ClearAsync(bool keepProtected)
    {
        try
        {
            await _worker.Run(() => _vault.ClearAll(keepProtected));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"clear-failed:{e.Code}");
        }
        await RefreshAsync();
    }

    /// <summary>Asks the next start to erase everything, then restarts.</summary>
    /// <returns>False when the request could not be written: nothing happens then.</returns>
    public bool ResetAll()
    {
        try
        {
            DataReset.Request(Folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("reset-request-failed-" + e.GetType().Name);
            return false;
        }
        _restart();
        return true;
    }
}
