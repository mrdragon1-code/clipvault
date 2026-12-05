namespace ClipVault.Tests;

internal static class RepoFiles
{
    /// <summary>A file of the checkout the tests run from, found by walking up to the build script.</summary>
    public static string Find(params string[] parts)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "build.ps1"))) folder = folder.Parent;
        Assert.NotNull(folder);
        return Path.Combine([folder.FullName, .. parts]);
    }
}
