using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Dorbit.ShareUSB.App;

internal static class DependencyInstaller
{
    public static async Task InstallAsync(bool provider)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("USB drivers are currently supported on Windows only.");
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (!arm && RuntimeInformation.OSArchitecture != Architecture.X64) throw new PlatformNotSupportedException("Windows x64 or ARM64 is required.");
        var name = provider ? $"usbipd-win_5.3.0_{(arm ? "arm64" : "x64")}.msi" : $"USBip-0.9.8.1-{(arm ? "arm64" : "x64")}.exe";
        var expected = (provider, arm) switch
        {
            (true, false) => "1c984914aec944de19b64eff232421439629699f8138e3ddc29301175bc6d938",
            (true, true) => "efd7c4eb99b144c1623e616064a7b262f83d0994b0d7fde16c95d4b07528b24d",
            (false, false) => "38cad6d4432b52d5bb9409d9ad03b72fdffc4ada4cd3a48fbeca1a2752a8518a",
            _ => "cab7ff97f79275eeb5c5b8bb2eb3111ff6b6c4eead07d9bec9be5bd1e3a35800"
        };
        var assembly = Assembly.GetExecutingAssembly();
        var resource = assembly.GetManifestResourceNames().SingleOrDefault(n => n.EndsWith(name, StringComparison.Ordinal))
            ?? throw new FileNotFoundException("Bundled installer is missing. Build using the packaging instructions.");
        var directory = Path.Combine(Path.GetTempPath(), "Dorbit", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, name);
        try
        {
            await using (var source = assembly.GetManifestResourceStream(resource)!)
            await using (var target = File.Create(file)) await source.CopyToAsync(target);
            await using (var source = File.OpenRead(file))
                if (!Convert.ToHexStringLower(await SHA256.HashDataAsync(source)).Equals(expected, StringComparison.Ordinal)) throw new IOException("Installer checksum mismatch.");
            // Interactive vendor installer preserves its license, driver and restart prompts.
            var start = new ProcessStartInfo(provider ? "msiexec.exe" : file) { UseShellExecute = true, Verb = "runas", WorkingDirectory = directory };
            if (provider) { start.ArgumentList.Add("/i"); start.ArgumentList.Add(file); }
            using var process = Process.Start(start) ?? throw new IOException("Installer could not start.");
            await process.WaitForExitAsync();
            if (process.ExitCode is not (0 or 3010 or 1641)) throw new IOException($"Installer exited {process.ExitCode}.");
        }
        finally { if (File.Exists(file)) File.Delete(file); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }
}
