namespace ClipVault.Core.ViewModels;

/// <summary>Runs slow work, like database calls, away from the UI thread.</summary>
public interface IWorker
{
    Task<T> Run<T>(Func<T> work);
}

public sealed class ThreadPoolWorker : IWorker
{
    public Task<T> Run<T>(Func<T> work) => Task.Run(work);
}
