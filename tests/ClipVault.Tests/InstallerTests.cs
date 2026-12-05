using System.Text.RegularExpressions;

namespace ClipVault.Tests;

public sealed class InstallerTests
{
    private static string Section(string script, string name) =>
        Regex.Match(script, $@"^\[{name}\]?$(.*?)(?=^\[\w+\]?$|\z)", RegexOptions.Multiline | RegexOptions.Singleline)
            .Groups[1].Value;

    /// <summary>The languages Inno Setup ships that ClipVault ships too; English is what any other one gets.</summary>
    [Fact]
    public void Setup_speaks_every_language_it_offers_with_English_first()
    {
        string script = File.ReadAllText(RepoFiles.Find("installer", "ClipVault.iss"));
        string[] offered = [.. Regex.Matches(Section(script, "Languages"), @"(?m)^Name: ""(\w+)""").Select(m => m.Groups[1].Value)];
        Assert.Equal("en", offered.FirstOrDefault());
        Assert.Equal("ar bg ca cs da de en es fi fr he hu it ja ko nb nl pl ptbr ptpt ru sk sl sv th tr uk".Split(' '),
            offered.Order(StringComparer.Ordinal));
        string messages = Section(script, "CustomMessages");
        foreach (string language in offered)
            foreach (string key in new[] { "DeleteHistory", "DeleteHistoryWarning" })
                Assert.Matches($@"(?m)^{language}\.{key}=\S", messages);
    }
}
