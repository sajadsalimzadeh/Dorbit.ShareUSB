using Avalonia;
using Dorbit.ShareUSB.Core;

namespace Dorbit.ShareUSB.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--windows-service") || args.Contains("--background"))
        {
            var index = Array.IndexOf(args, "--data-dir");
            var directory = index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : ShareUsbSettings.DefaultDirectory;
            ShareUsbWindowsService.RunAsync(directory, args.Contains("--windows-service")).GetAwaiter().GetResult();
            return 0;
        }
        return AppBuilder.Configure<DorbitApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
