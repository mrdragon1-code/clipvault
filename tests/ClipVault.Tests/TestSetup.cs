using System.Runtime.CompilerServices;
using ClipVault.Core;

namespace ClipVault.Tests;

internal static class TestSetup
{
    /// <summary>Failures a test provokes are logged: never into the installed app's own log.</summary>
    [ModuleInitializer]
    internal static void KeepTheLogAway() => DiagLog.Path = Path.Combine(Path.GetTempPath(), "clipvault-tests.log");
}
