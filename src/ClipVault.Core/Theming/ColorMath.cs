using System.Globalization;

namespace ClipVault.Core.Theming;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Black => new(0, 0, 0);
    public static Rgb White => new(255, 255, 255);

    /// <summary>Reads "#RRGGBB".</summary>
    public static bool TryParse(string text, out Rgb color)
    {
        color = default;
        if (text.Length != 7 || text[0] != '#'
            || !uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value))
            return false;
        color = new((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        return true;
    }

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";

    /// <param name="amount">0 keeps this color, 1 gives <paramref name="other"/>.</param>
    public Rgb Mix(Rgb other, double amount)
    {
        byte Between(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return new(Between(R, other.R), Between(G, other.G), Between(B, other.B));
    }

    /// <summary>WCAG 2 contrast ratio, from 1 to 21.</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        double x = a.Luminance, y = b.Luminance;
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private double Luminance
    {
        get
        {
            static double Linear(byte channel)
            {
                double c = channel / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);
        }
    }
}

/// <summary>An accent in the shades Windows controls ask for.</summary>
public sealed record AccentShades(Rgb Base, Rgb Light1, Rgb Light2, Rgb Light3, Rgb Dark1, Rgb Dark2, Rgb Dark3)
{
    private const double Readable = 4.5;

    /// <summary>
    /// Dark theme controls fill with Light2 under black text, light theme ones with Dark1 under white text. Both
    /// are pushed lighter or darker until they read well there and on the window background.
    /// </summary>
    public static AccentShades From(Rgb accent, Rgb darkBackground, Rgb lightBackground)
    {
        var light2 = Reach(accent.Mix(Rgb.White, 0.3), Rgb.White, Rgb.Black, darkBackground);
        var dark1 = Reach(accent.Mix(Rgb.Black, 0.15), Rgb.Black, Rgb.White, lightBackground);
        return new(accent,
            accent.Mix(light2, 0.5), light2, light2.Mix(Rgb.White, 0.25),
            dark1, dark1.Mix(Rgb.Black, 0.25), dark1.Mix(Rgb.Black, 0.5));
    }

    private static Rgb Reach(Rgb from, Rgb toward, Rgb first, Rgb second)
    {
        for (int step = 0; step < 20; step++)
        {
            var color = from.Mix(toward, step / 20.0);
            if (Rgb.Contrast(color, first) >= Readable && Rgb.Contrast(color, second) >= Readable) return color;
        }
        return toward;
    }
}
