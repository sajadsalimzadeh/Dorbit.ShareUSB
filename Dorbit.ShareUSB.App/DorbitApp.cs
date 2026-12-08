using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;

namespace Dorbit.ShareUSB.App;

public sealed class DorbitApp : Application
{
    public override void Initialize() { Styles.Add(new FluentTheme()); RequestedThemeVariant = ThemeVariant.Dark; }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            string? Option(string name) { var index = Array.IndexOf(args, name); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }
            var portText = Option("--service-port");
            int? port = portText is null ? null : int.TryParse(portText, out var parsed) && parsed is >= 0 and <= 65535 ? parsed : throw new ArgumentException("Invalid --service-port.");
            desktop.MainWindow = new MainWindow(Option("--data-dir"), port);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
