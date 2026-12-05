using ClipVault.Core.Platform;

namespace ClipVault.Tests;

public sealed class IconTests
{
    /// <summary>One drawing for every size Windows asks for between 100% and 250% scale, so none is blurred.</summary>
    [Fact]
    public void The_app_icon_has_each_size_windows_asks_for()
    {
        byte[] ico = File.ReadAllBytes(RepoFiles.Find("src", "ClipVault.App", "Assets", "AppIcon.ico"));
        var sizes = new List<int>();
        for (int i = 0; i < BitConverter.ToUInt16(ico, 4); i++)
        {
            int entry = 6 + i * 16;
            Assert.Equal(32, BitConverter.ToUInt16(ico, entry + 6)); // bits per pixel
            Assert.True(BitConverter.ToInt32(ico, entry + 8) + BitConverter.ToInt32(ico, entry + 12) <= ico.Length);
            sizes.Add(ico[entry] == 0 ? 256 : ico[entry]);
        }
        Assert.Equal([16, 20, 24, 32, 40, 48, 64, 256], sizes.Order());
    }

    [Theory]
    [InlineData(96, 16)]
    [InlineData(144, 24)]
    [InlineData(192, 32)]
    public void The_tray_asks_for_the_small_icon_of_the_screen(uint dpi, int size) =>
        Assert.Equal(size, TrayIcon.IconSize(dpi));
}
