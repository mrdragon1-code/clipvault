using System.Globalization;

namespace ClipVault.Core.Localization;

/// <summary>A translation shipped with the app and the full tag Windows knows the same language by.</summary>
public sealed record Language(string Tag, string WindowsTag)
{
    public bool RightToLeft => CultureInfo.GetCultureInfo(Tag).TextInfo.IsRightToLeft;
}

public static class Languages
{
    /// <summary>The full Windows language packs. English first: it is the fallback.</summary>
    public static IReadOnlyList<Language> Shipped { get; } =
    [
        new("en", "en-US"), new("ar", "ar-SA"), new("bg", "bg-BG"), new("ca", "ca-ES"), new("cs", "cs-CZ"),
        new("da", "da-DK"), new("de", "de-DE"), new("el", "el-GR"), new("en-GB", "en-GB"), new("es", "es-ES"),
        new("es-MX", "es-MX"), new("et", "et-EE"), new("eu", "eu-ES"), new("fi", "fi-FI"), new("fr", "fr-FR"),
        new("fr-CA", "fr-CA"), new("gl", "gl-ES"), new("he", "he-IL"), new("hr", "hr-HR"), new("hu", "hu-HU"),
        new("id", "id-ID"), new("it", "it-IT"), new("ja", "ja-JP"), new("ko", "ko-KR"), new("lt", "lt-LT"),
        new("lv", "lv-LV"), new("nb", "nb-NO"), new("nl", "nl-NL"), new("pl", "pl-PL"), new("pt-BR", "pt-BR"),
        new("pt-PT", "pt-PT"), new("ro", "ro-RO"), new("ru", "ru-RU"), new("sk", "sk-SK"), new("sl", "sl-SI"),
        new("sr-Latn", "sr-Latn-RS"), new("sv", "sv-SE"), new("th", "th-TH"), new("tr", "tr-TR"),
        new("uk", "uk-UA"), new("vi", "vi-VN"), new("zh-Hans", "zh-CN"), new("zh-Hant", "zh-TW")
    ];
}

public static class LanguageResolver
{
    /// <summary>
    /// The shipped tag for the user's choice, else for the Windows display language, else English.
    /// </summary>
    public static string Resolve(string chosen, string windows, IReadOnlyCollection<string> shipped) =>
        Match(chosen, shipped) ?? Match(windows, shipped) ?? "en";

    private static string? Match(string tag, IReadOnlyCollection<string> shipped)
    {
        if (tag.Length == 0) return null;
        return Find(tag) ?? Find(Variant(tag)) ?? Find(tag.Split('-')[0]);

        string? Find(string candidate) =>
            shipped.FirstOrDefault(s => s.Equals(candidate, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Which of the shipped variants a Windows tag reads: script and region decide.</summary>
    private static string Variant(string tag)
    {
        string[] parts = tag.Split('-');
        string language = parts[0].ToLowerInvariant();
        bool Has(params string[] values) => parts.Skip(1).Any(p => values.Contains(p, StringComparer.OrdinalIgnoreCase));
        string? region = parts.Skip(1).FirstOrDefault(p => p.Length == 2 || p.Length == 3 && char.IsAsciiDigit(p[0]));
        return language switch
        {
            "zh" => Has("Hant") || !Has("Hans") && Has("TW", "HK", "MO") ? "zh-Hant" : "zh-Hans",
            "pt" => region == null || Has("BR") ? "pt-BR" : "pt-PT",
            "es" => region == null || Has("ES") ? "es" : "es-MX",
            "fr" => Has("CA") ? "fr-CA" : "fr",
            "en" => Has("GB") ? "en-GB" : "en",
            "nn" or "no" => "nb",
            "sr" => "sr-Latn",
            "iw" => "he",
            _ => language,
        };
    }
}
