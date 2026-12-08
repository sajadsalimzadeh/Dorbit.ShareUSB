using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Dorbit.ShareUSB.App;

internal static class AppAssets
{
    public static WindowIcon WindowIcon { get; } = LoadIcon();
    private static Bitmap Mark { get; } = LoadMark();
    private static Stream Open(string suffix)
    {
        var assembly = typeof(AppAssets).Assembly;
        return assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(name => name.EndsWith(suffix, StringComparison.Ordinal)))!;
    }
    private static WindowIcon LoadIcon() { using var stream = Open(".ShareUSB.ico"); return new WindowIcon(stream); }
    private static Bitmap LoadMark() { using var stream = Open(".ShareUSB.png"); return new Bitmap(stream); }
    public static Image BrandMark(double size) => new() { Source = Mark, Width = size, Height = size, Stretch = Stretch.Uniform };
}
