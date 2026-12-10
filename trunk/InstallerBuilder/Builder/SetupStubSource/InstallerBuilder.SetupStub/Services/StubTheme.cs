using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstallerBuilder.Package;
using Microsoft.Win32;

namespace InstallerBuilder.SetupStub.Services;

public static class StubTheme
{
    public static bool IsDark(SetupManifest manifest)
    {
        if (manifest.Appearance.Theme == "Dark") return true;
        if (manifest.Appearance.Theme == "Light") return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void Apply(ResourceDictionary resources, SetupManifest manifest)
    {
        var dark = IsDark(manifest);
        var accent = ParseColor(manifest.Appearance.AccentColor, Color.FromRgb(0x25, 0x63, 0xEB));
        var accentText = RelativeLuminance(accent) > 0.5 ? Colors.Black : Colors.White;
        Set(resources, "WindowBackground", dark ? "#182235" : "#FFFFFF");
        Set(resources, "SidebarBackground", dark ? "#111A2B" : "#F3F5F9");
        Set(resources, "SurfaceBackground", dark ? "#223149" : "#FFFFFF");
        Set(resources, "Foreground", dark ? "#F3F5F9" : "#17243B");
        Set(resources, "MutedForeground", dark ? "#B5C4DA" : "#526581");
        Set(resources, "BorderBrush", dark ? "#3B4A63" : "#D7DEE9");
        Set(resources, "AccentBrush", accent);
        Set(resources, "AccentForeground", accentText);
        Set(resources, "ErrorBrush", dark ? "#FDA29B" : "#B42318");
        Set(resources, "SuccessBrush", dark ? "#75E0A7" : "#067647");
    }

    public static BitmapImage? LoadImage(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(data);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static Color ParseColor(string? text, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(text ?? "");
        }
        catch
        {
            return fallback;
        }
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var v = value / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static void Set(ResourceDictionary resources, string key, Color color)
        => Set(resources, key, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    private static void Set(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        if (resources[key] is SolidColorBrush brush && !brush.IsFrozen)
        {
            brush.Color = color;
            return;
        }
        resources[key] = new SolidColorBrush(color);
    }
}
