namespace ClipVault.Core.ViewModels;

public sealed class CaptureViewModel(SettingsStore store) : SettingsPageViewModel(store)
{
    public bool Paused
    {
        get => Current.Paused;
        set => Change(value, Current.Paused, s => s.Paused = value);
    }

    public bool CaptureText
    {
        get => Current.Capture.Text;
        set => Change(value, Current.Capture.Text, s => s.Capture.Text = value);
    }

    public bool CaptureLinks
    {
        get => Current.Capture.Links;
        set => Change(value, Current.Capture.Links, s => s.Capture.Links = value);
    }

    public bool CaptureImages
    {
        get => Current.Capture.Images;
        set => Change(value, Current.Capture.Images, s => s.Capture.Images = value);
    }

    public bool CaptureFiles
    {
        get => Current.Capture.Files;
        set => Change(value, Current.Capture.Files, s => s.Capture.Files = value);
    }

    public bool CaptureVideos
    {
        get => Current.Capture.Videos;
        set => Change(value, Current.Capture.Videos, s => s.Capture.Videos = value);
    }

    public double MaxImageMb
    {
        get => Current.MaxImageBytes >> 20;
        set
        {
            if (double.IsNaN(value)) Reload(); // an emptied box keeps the stored value
            else
            {
                ulong bytes = (ulong)Math.Clamp(Math.Round(value), 1, 200) << 20;
                Change(bytes, Current.MaxImageBytes, s => s.MaxImageBytes = bytes);
            }
        }
    }
}
