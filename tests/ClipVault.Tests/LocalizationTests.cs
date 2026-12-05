using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using ClipVault.Core.ViewModels;

namespace ClipVault.Tests;

public class LanguageResolverTests
{
    /// <summary>Every tag a translation can ship under.</summary>
    internal static readonly string[] All =
    [
        "en", "en-GB", "ar", "bg", "ca", "cs", "da", "de", "el", "es", "es-MX", "et", "eu", "fi", "fr", "fr-CA",
        "gl", "he", "hr", "hu", "id", "it", "ja", "ko", "lt", "lv", "nb", "nl", "pl", "pt-BR", "pt-PT", "ro",
        "ru", "sk", "sl", "sr-Latn", "sv", "th", "tr", "uk", "vi", "zh-Hans", "zh-Hant",
    ];

    [Theory]
    [InlineData("it-IT", "it")]
    [InlineData("it-CH", "it")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en-GB")]
    [InlineData("es-ES", "es")]
    [InlineData("es", "es")]
    [InlineData("es-AR", "es-MX")]
    [InlineData("es-419", "es-MX")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt", "pt-BR")]
    [InlineData("pt-AO", "pt-PT")]
    [InlineData("fr-BE", "fr")]
    [InlineData("fr-CA", "fr-CA")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-SG", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("zh-Hant-TW", "zh-Hant")]
    [InlineData("zh-Hans-HK", "zh-Hans")]
    [InlineData("nb-NO", "nb")]
    [InlineData("nn-NO", "nb")]
    [InlineData("sr-Cyrl-RS", "sr-Latn")]
    [InlineData("iw-IL", "he")]
    [InlineData("ca-ES-valencia", "ca")]
    [InlineData("cy-GB", "en")]
    [InlineData("", "en")]
    public void Follows_the_Windows_display_language(string windows, string expected) =>
        Assert.Equal(expected, LanguageResolver.Resolve("", windows, All));

    [Fact]
    public void A_choice_wins_over_Windows_and_an_unknown_one_is_ignored()
    {
        Assert.Equal("de", LanguageResolver.Resolve("de", "it-IT", All));
        Assert.Equal("pt-PT", LanguageResolver.Resolve("PT-pt", "it-IT", All));
        Assert.Equal("it", LanguageResolver.Resolve("xx", "it-IT", All));
    }

    [Fact]
    public void A_missing_variant_falls_back_to_the_plain_language()
    {
        string[] few = ["en", "es", "it"];
        Assert.Equal("es", LanguageResolver.Resolve("", "es-AR", few));
        Assert.Equal("en", LanguageResolver.Resolve("", "en-GB", few));
        Assert.Equal("en", LanguageResolver.Resolve("", "zh-TW", few));
    }
}

public partial class TranslationTests
{
    [GeneratedRegex(@"\{\d+[^{}]*\}")]
    private static partial Regex Placeholder();

    private static Dictionary<string, string> Texts(CultureInfo culture) =>
        Strings.Manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string)e.Value!);

    private static string[] Placeholders(string text) =>
        [.. Placeholder().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal)];

    public static TheoryData<string> Translated() =>
        new(Languages.Shipped.Select(l => l.Tag).Where(t => t != "en"));

    [Fact]
    public void Every_text_has_a_member_and_every_member_a_text()
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var members = typeof(Strings).GetProperties(flags).Select(p => p.Name)
            .Concat(typeof(Strings).GetMethods(flags).Where(m => !m.IsSpecialName).Select(m => m.Name));
        Assert.Equal(Texts(CultureInfo.InvariantCulture).Keys.Order(StringComparer.Ordinal),
            members.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Translated))]
    public void Every_language_has_the_same_texts_and_placeholders(string tag)
    {
        var english = Texts(CultureInfo.InvariantCulture);
        var other = Texts(CultureInfo.GetCultureInfo(tag));
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), other.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, text) in english)
        {
            Assert.False(string.IsNullOrWhiteSpace(other[key]), key);
            Assert.True(Placeholders(text).SequenceEqual(Placeholders(other[key])), $"{tag} {key}: {other[key]}");
        }
    }

    [Fact]
    public void Every_Windows_language_pack_ships()
    {
        Assert.Equal(LanguageResolverTests.All.Order(StringComparer.Ordinal),
            Languages.Shipped.Select(l => l.Tag).Order(StringComparer.Ordinal));
        foreach (var language in Languages.Shipped)
            Assert.Equal(CultureInfo.GetCultureInfo(language.Tag).TwoLetterISOLanguageName,
                CultureInfo.GetCultureInfo(language.WindowsTag).TwoLetterISOLanguageName);
    }

    [Fact]
    public void Arabic_and_Hebrew_read_right_to_left()
    {
        Assert.Equal(["ar", "he"], Languages.Shipped.Where(l => l.RightToLeft).Select(l => l.Tag).Order(StringComparer.Ordinal));
        Assert.Equal((0x10u, 0x180010u), (MessageBoxes.ErrorFlags(false), MessageBoxes.ErrorFlags(true)));
        Assert.Equal(0x8000u, TrayIcon.MenuFlags(true) ^ TrayIcon.MenuFlags(false));
    }

    private static bool IsRightToLeftLetter(char c) => c is >= '֐' and <= 'ࣿ' && char.IsLetter(c);

    /// <summary>A text block takes its direction from the first strong letter, and a placeholder may be filled with Latin.</summary>
    [Theory]
    [InlineData("ar")]
    [InlineData("he")]
    public void Right_to_left_texts_open_right_to_left(string tag)
    {
        foreach (var (key, text) in Texts(CultureInfo.GetCultureInfo(tag)).Where(t => t.Value.Any(IsRightToLeftLetter)))
        {
            char first = text.First(c => char.IsLetter(c) || c is '{' or '‏');
            Assert.True(first == '‏' || IsRightToLeftLetter(first), $"{tag} {key}: {text}");
        }
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("he")]
    public void Right_to_left_sizes_keep_number_and_unit_together(string tag) =>
        Assert.StartsWith("‎{0}", Texts(CultureInfo.GetCultureInfo(tag))[nameof(Strings.Megabytes)], StringComparison.Ordinal);

    [Fact]
    public void The_detail_line_keeps_its_parts_in_reading_order_right_to_left()
    {
        Assert.Equal("a · b", ItemViewModel.Line(["a", "b"], rightToLeft: false));
        Assert.Equal("‏a‏ · b", ItemViewModel.Line(["a", "b"], rightToLeft: true));
    }

    /// <summary>The search box understands the English and Italian operators only, so hints must show those.</summary>
    [Theory]
    [MemberData(nameof(Translated))]
    public void Search_examples_keep_operators_that_work(string tag)
    {
        string hint = Texts(CultureInfo.GetCultureInfo(tag))[nameof(Strings.EmptySearchHint)];
        Assert.Contains("app:", hint);
        Assert.True(hint.Contains("date:2026-11-28") || hint.Contains("data:2026-11-28"), hint);
    }

    [Fact]
    public void Italian_is_loaded_from_its_own_file() =>
        Assert.Equal("Esci", Strings.Manager.GetString(nameof(Strings.TrayExit), CultureInfo.GetCultureInfo("it")));

    [Fact]
    public void Dates_use_the_Gregorian_calendar_in_every_language()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        foreach (string tag in new[] { "ar-SA", "th-TH", "he-IL", "ja-JP" })
        {
            var format = AppLanguage.FormattingCulture(tag, english);
            Assert.IsType<GregorianCalendar>(format.DateTimeFormat.Calendar);
            Assert.StartsWith("2026", new DateTime(2026, 3, 5).ToString("yyyy", format));
        }
    }

    [Fact]
    public void Regional_formats_are_kept_only_when_they_match_the_language()
    {
        var swiss = CultureInfo.GetCultureInfo("it-CH");
        Assert.Equal("it-CH", AppLanguage.FormattingCulture("it-IT", swiss).Name);
        Assert.Equal("en-US", AppLanguage.FormattingCulture("en-US", swiss).Name);
    }

    [Fact]
    public void A_shortcut_problem_explains_itself_and_names_the_key()
    {
        Assert.True(Hotkey.TryParse("Ctrl+Alt+K", out var key));
        foreach (var problem in Enum.GetValues<ShortcutProblem>())
        {
            string text = new ShortcutIssue(problem, key).Text;
            Assert.False(string.IsNullOrWhiteSpace(text));
            if (problem != ShortcutProblem.WinVBlocked) Assert.Contains("Ctrl+Alt+K", text);
        }
    }
}
