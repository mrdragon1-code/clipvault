using System.Runtime.InteropServices.WindowsRuntime;
using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace ClipVault.App;

/// <summary>A popup row with its preview picture.</summary>
public sealed partial class ItemView(ItemSummary summary, TimeProvider clock) : ItemViewModel(summary, clock)
{
    private const int ThumbPx = 80; // 40 px box at 200 % scale
    private ImageSource? _thumb;
    private bool _thumbRequested;

    public ImageSource? Thumbnail
    {
        get => _thumb;
        private set
        {
            if (SetProperty(ref _thumb, value)) OnPropertyChanged(nameof(ShowGlyph));
        }
    }

    public bool ShowGlyph => _thumb == null;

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
}
