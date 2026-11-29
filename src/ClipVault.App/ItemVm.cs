using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using ClipVault.Core.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace ClipVault.App;

public sealed partial class ItemVm(ItemSummary s) : INotifyPropertyChanged
{
    private const int ThumbPx = 80; // 40 px box at 200 % scale
    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");
    private ImageSource? _thumb;
    private bool _thumbRequested;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ItemSummary Summary { get; private set; } = s;
    public long Id => Summary.Id;
    public ItemKind Kind => Summary.Kind;

    public string Title => Summary.Kind switch
    {
        ItemKind.Image => $"Immagine {Summary.Width} × {Summary.Height}",
        ItemKind.Note when !string.IsNullOrEmpty(Summary.Title) => Summary.Title!,
        _ => string.IsNullOrEmpty(Summary.Preview) ? "(vuoto)" : Summary.Preview,
    };

    public string Meta
    {
        get
        {
            var parts = new List<string>(3) { KindLabel };
            if (Summary.Kind == ItemKind.Note && !string.IsNullOrEmpty(Summary.Title) && Summary.Preview.Length > 0)
                parts[0] = Summary.Preview;
            if (!string.IsNullOrEmpty(Summary.SourceApp)) parts.Add(Summary.SourceApp!.Replace(".exe", ""));
            parts.Add(RelativeTime(DateTimeOffset.FromUnixTimeMilliseconds(Summary.LastUsedMs), DateTimeOffset.Now));
            return string.Join(" · ", parts);
        }
    }

    private string KindLabel => Summary.Kind switch
    {
        ItemKind.Link => "Link",
        ItemKind.Image => "Immagine",
        ItemKind.File => Summary.FileCount == 1 ? "File" : $"{Summary.FileCount} file",
        ItemKind.Video => Summary.FileCount == 1 ? "Video" : $"{Summary.FileCount} video",
        ItemKind.Note => "Nota",
        _ => "Testo",
    };

    public string Glyph => Summary.Kind switch
    {
        ItemKind.Link => "",
        ItemKind.Image => "",
        ItemKind.File => "",
        ItemKind.Video => "",
        ItemKind.Note => "",
        _ => "",
    };

    public string AccessibleName => $"{KindLabel}: {Title}{(Summary.Pinned ? ", fissata" : "")}";

    public ImageSource? Thumbnail
    {
        get => _thumb;
        private set
        {
            _thumb = value;
            PropertyChanged?.Invoke(this, new(nameof(Thumbnail)));
            PropertyChanged?.Invoke(this, new(nameof(GlyphVisibility)));
        }
    }

    public Visibility GlyphVisibility => _thumb == null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PinVisibility => Summary.Pinned ? Visibility.Visible : Visibility.Collapsed;

    public void SetPinned(bool pinned)
    {
        Summary = Summary with { Pinned = pinned };
        PropertyChanged?.Invoke(this, new(nameof(PinVisibility)));
    }

    /// <summary>Loads the preview image once, when the row first becomes visible.</summary>
    public async Task EnsureThumbnailAsync(Vault vault)
    {
        if (_thumbRequested) return;
        _thumbRequested = true;
        try
        {
            if (Summary.HasThumb)
            {
                byte[] png = await Task.Run(() => vault.GetThumbnail(Summary.Id));
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(png.AsBuffer());
                ms.Seek(0);
                var bmp = new BitmapImage { DecodePixelWidth = ThumbPx };
                await bmp.SetSourceAsync(ms);
                Thumbnail = bmp;
            }
            else if (Summary.Kind is ItemKind.Video or ItemKind.File)
            {
                // Previews of files are made by the shell on demand and never stored.
                // Off the UI thread: File.Exists on an offline network path can hang for seconds.
                string? first = await Task.Run(() =>
                {
                    string p = vault.GetContent(Summary.Id).Content.Split('\n')[0];
                    return File.Exists(p) ? p : null;
                });
                if (first == null) return;
                var file = await StorageFile.GetFileFromPathAsync(first);
                var mode = Summary.Kind == ItemKind.Video ? ThumbnailMode.VideosView : ThumbnailMode.SingleItem;
                using var t = await file.GetThumbnailAsync(mode, ThumbPx, ThumbnailOptions.ResizeThumbnail);
                if (t == null || t.Type == ThumbnailType.Icon && Summary.Kind == ItemKind.Video) return;
                var bmp = new BitmapImage { DecodePixelWidth = ThumbPx };
                await bmp.SetSourceAsync(t);
                Thumbnail = bmp;
            }
        }
        catch (Exception)
        {
            // Any failure only means "no preview"; the kind icon stays.
        }
    }

    public static string RelativeTime(DateTimeOffset t, DateTimeOffset now)
    {
        var d = now - t;
        if (d < TimeSpan.FromMinutes(1)) return "ora";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min fa";
        if (t.LocalDateTime.Date == now.LocalDateTime.Date) return t.LocalDateTime.ToString("HH:mm", It);
        if (t.LocalDateTime.Date == now.LocalDateTime.Date.AddDays(-1)) return "ieri " + t.LocalDateTime.ToString("HH:mm", It);
        if (t.Year == now.Year) return t.LocalDateTime.ToString("d MMM", It);
        return t.LocalDateTime.ToString("d MMM yyyy", It);
    }
}
