using System.Text.Json;

namespace HuiYi.Tests;

public class DesktopThemeSettingsTests
{
    [Fact]
    public void OlderSettingsFollowWindowsAndKeepTheirOverlayPreferences()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(
            """{"subtitleFontSize":30,"overlayOpacity":0.6,"livePanelReadingScale":1.3}""", Json.Options)!;
        Assert.Equal(DesktopThemeMode.System, settings.DesktopTheme);
        Assert.Equal(30, settings.SubtitleFontSize);
        Assert.Equal(.6, settings.OverlayOpacity);
        Assert.Equal(1.3, settings.LivePanelReadingScale);
    }

    [Theory]
    [InlineData(DesktopThemeMode.Light)]
    [InlineData(DesktopThemeMode.Dark)]
    public void ExplicitModeRoundTripsIndependentlyOfOpacity(DesktopThemeMode mode)
    {
        var source = new AppSettings { DesktopTheme = mode, OverlayOpacity = .6 };
        var saved = JsonSerializer.Serialize(source, Json.Options);
        var settings = JsonSerializer.Deserialize<AppSettings>(saved, Json.Options)!;
        Assert.Equal(mode, settings.DesktopTheme);
        Assert.Equal(.6, settings.OverlayOpacity);
    }
}
