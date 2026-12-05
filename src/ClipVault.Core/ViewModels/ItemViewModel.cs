using ClipVault.Core.Localization;
using ClipVault.Core.Vault;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipVault.Core.ViewModels;

/// <summary>One row of the list. The app adds the preview picture.</summary>
public partial class ItemViewModel(ItemSummary summary, TimeProvider clock) : ObservableObject
{
    /// <summary>A deadline set by a category is announced only this close to its end.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromDays(3);

    public ItemSummary Summary { get; } = summary;
    public long Id => Summary.Id;
    public ItemKind Kind => Summary.Kind;
    public bool IsPinned => Summary.Pinned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActions), nameof(ShowPinMark))]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActions), nameof(ShowPinMark))]
    public partial bool IsHovered { get; set; }

    /// <summary>The row buttons appear on the selected row and under the pointer.</summary>
    public bool ShowActions => IsSelected || IsHovered;

    public bool ShowPinMark => IsPinned && !ShowActions;

    public string Title => Summary.Kind switch
    {
        ItemKind.Image => Strings.ImageSize(Summary.Width.ToString(AppLanguage.Format), Summary.Height.ToString(AppLanguage.Format)),
        ItemKind.Note when !string.IsNullOrEmpty(Summary.Title) => Summary.Title!,
        _ => string.IsNullOrEmpty(Summary.Preview) ? Strings.EmptyPreview : Summary.Preview,
    };

    /// <summary>Kind, the deadline when it matters, source app and age. The deadline comes early so it is not cut off.</summary>
    public string Meta
    {
        get
        {
            var now = clock.GetLocalNow();
            bool titledNote = Summary.Kind == ItemKind.Note && !string.IsNullOrEmpty(Summary.Title) && Summary.Preview.Length > 0;
            var parts = new List<string>(4) { titledNote ? Summary.Preview : KindLabel };
            if (Summary.ExpiresMs is long ms)
            {
                var left = DateTimeOffset.FromUnixTimeMilliseconds(ms) - now;
                if (Summary.ExpirySet || left <= Soon) parts.Add(Strings.Expires(Remaining(left)));
            }
            if (!string.IsNullOrEmpty(Summary.SourceApp)) parts.Add(Summary.SourceApp!.Replace(".exe", ""));
            var used = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(Summary.LastUsedMs), clock.LocalTimeZone);
            parts.Add(RelativeTime(used, now));
            return Line(parts, AppLanguage.IsRightToLeft);
        }
    }

    // A text block takes its direction from the first strong letter, often a note's own words or an app name.
    // The marks keep the line and each of its parts in the language's reading order.
    internal static string Line(IReadOnlyList<string> parts, bool rightToLeft)
    {
        string mark = rightToLeft ? "\u200F" : "";
        return mark + string.Join(mark + " · ", parts);
    }

    private string KindLabel => Summary.Kind switch
    {
        ItemKind.Link => Strings.KindLink,
        ItemKind.Image => Strings.KindImage,
        ItemKind.File => Summary.FileCount == 1 ? Strings.KindFile : Strings.KindFiles(Summary.FileCount.ToString(AppLanguage.Format)),
        ItemKind.Video => Summary.FileCount == 1 ? Strings.KindVideo : Strings.KindVideos(Summary.FileCount.ToString(AppLanguage.Format)),
        ItemKind.Note => Strings.KindNote,
        _ => Strings.KindText,
    };

    /// <summary>Segoe Fluent Icons code of the kind.</summary>
    public string Glyph => Summary.Kind switch
    {
        ItemKind.Link => "\uE71B",
        ItemKind.Image => "\uEB9F",
        ItemKind.File => "\uE8A5",
        ItemKind.Video => "\uE714",
        ItemKind.Note => "\uE70B",
        _ => "\uE8D2",
    };

    public string PinGlyph => IsPinned ? "\uE77A" : "\uE718";

    public string PinLabel => IsPinned ? Strings.Unpin : Strings.Pin;

    public string AccessibleName => IsPinned ? Strings.ItemPinned(KindLabel, Title) : $"{KindLabel}: {Title}";

    public static string RelativeTime(DateTimeOffset then, DateTimeOffset now)
    {
        var format = AppLanguage.Format;
        var age = now - then;
        if (age < TimeSpan.FromMinutes(1)) return Strings.TimeNow;
        if (age < TimeSpan.FromHours(1)) return Strings.TimeMinutesAgo(((int)age.TotalMinutes).ToString(format));
        if (then.Date == now.Date) return then.ToString("t", format);
        if (then.Date == now.Date.AddDays(-1)) return Strings.TimeYesterday(then.ToString("t", format));
        if (then.Year == now.Year) return then.ToString(format.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), format);
        return then.ToString("d", format);
    }

    /// <summary>Time left, rounded up: days above one day, then hours, then minutes.</summary>
    private static string Remaining(TimeSpan left)
    {
        static string Up(double v) => Math.Max(1, (int)Math.Ceiling(v)).ToString(AppLanguage.Format);
        if (left > TimeSpan.FromDays(1)) return Strings.DurationDays(Up(left.TotalDays));
        if (left > TimeSpan.FromHours(1)) return Strings.DurationHours(Up(left.TotalHours));
        return Strings.DurationMinutes(Up(left.TotalMinutes));
    }
}
