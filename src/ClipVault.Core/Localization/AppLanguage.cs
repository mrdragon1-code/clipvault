using System.Globalization;
using ClipVault.Core.Interop;

namespace ClipVault.Core.Localization;

/// <summary>The language of the running app. English until <see cref="Use"/> is called.</summary>
public static class AppLanguage
{
    /// <summary>The language Windows is shown in, read once before anything here changes the process.</summary>
    private static readonly string WindowsLanguage = CultureInfo.CurrentUICulture.Name;

    /// <summary>Which translation <see cref="Strings"/> reads.</summary>
    public static CultureInfo Resources { get; private set; } = CultureInfo.InvariantCulture;

    public static bool IsRightToLeft => Resources.TextInfo.IsRightToLeft;

    /// <summary>How numbers and dates are written.</summary>
    public static CultureInfo Format { get; private set; } = FormattingCulture("en-US", CultureInfo.CurrentCulture);

    /// <summary>
    /// Switches to <paramref name="chosen"/>, or to the Windows display language when it is empty. Windows is
    /// told too, so the built-in texts of its controls match; call before the windows are created.
    /// </summary>
    public static void Use(string chosen)
    {
        string tag = LanguageResolver.Resolve(chosen, WindowsLanguage, [.. Languages.Shipped.Select(l => l.Tag)]);
        var language = Languages.Shipped.First(l => l.Tag == tag);
        Resources = CultureInfo.GetCultureInfo(language.Tag);
        Format = FormattingCulture(language.WindowsTag, CultureInfo.CurrentCulture);
        Win32.SetProcessPreferredUILanguages(Win32.MUI_LANGUAGE_NAME, language.WindowsTag + "\0", out _);
    }

    /// <summary>
    /// The user's own regional formats when they are in the app's language, otherwise the language's. Always
    /// with the Gregorian calendar, which the dates stored and searched for use.
    /// </summary>
    public static CultureInfo FormattingCulture(string windowsTag, CultureInfo user)
    {
        var language = CultureInfo.GetCultureInfo(windowsTag);
        var culture = (CultureInfo)(user.TwoLetterISOLanguageName == language.TwoLetterISOLanguageName ? user : language).Clone();
        if (culture.DateTimeFormat.Calendar is not GregorianCalendar
            && culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault() is { } gregorian)
            culture.DateTimeFormat.Calendar = gregorian;
        return culture;
    }
}
