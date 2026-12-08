using System.Diagnostics;
using System.Text.Json;

namespace Dorbit.ShareUSB.Core;

public sealed record UsbDevice(string BusId, string Description);
public static class NativeTools
{
    public static string? Find(string tool)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), tool == "usbipd" ? "usbipd-win" : "USBip", tool + ".exe")
        };
        candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(p => p.Length > 0).Select(p => Path.Combine(p, tool + ".exe")));
        return candidates.FirstOrDefault(File.Exists);
    }
    public static async Task<string> RunAsync(string tool, IEnumerable<string> args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Find(tool) ?? throw new InvalidOperationException($"Install {tool} first."))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException($"Cannot start {tool}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        var text = await output; var errors = await error;
        if (process.ExitCode != 0) throw new IOException($"{tool} exited {process.ExitCode}: {errors} {text}");
        return text;
    }
    public static async Task<IReadOnlyList<UsbDevice>> ListAsync(CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await RunAsync("usbipd", ["state"], ct));
        return json.RootElement.GetProperty("Devices").EnumerateArray()
            .Where(d => d.TryGetProperty("BusId", out var bus) && bus.ValueKind == JsonValueKind.String)
            .Select(d => new UsbDevice(d.GetProperty("BusId").GetString()!, d.GetProperty("Description").GetString() ?? "USB device")).ToArray();
    }
}
