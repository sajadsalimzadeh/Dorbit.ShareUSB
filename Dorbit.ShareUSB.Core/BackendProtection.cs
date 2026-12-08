using System.Diagnostics;

namespace Dorbit.ShareUSB.Core;

public static class BackendProtection
{
    // usbipd-win listens on all interfaces and does not implement device passwords.
    // Block external access to its raw port, while preserving the IPv4 loopback gateway.
    private const string Rule = "Dorbit-USBIP-Backend";
    public static async Task<bool> IsProtectedAsync(CancellationToken ct)
    {
        var result = await ExecuteAsync($"$r=Get-NetFirewallRule -Name '{Rule}' -ErrorAction SilentlyContinue; if($r -and $r.Enabled -eq 'True' -and $r.Action -eq 'Block' -and -not (Get-NetFirewallProfile | Where-Object {{ -not $_.Enabled }})){{'yes'}}else{{'no'}}", ct);
        return result.Trim() == "yes";
    }
    public static async Task EnsureAsync(CancellationToken ct)
    {
        await ExecuteAsync("""
            $ErrorActionPreference='Stop'
            if(Get-NetFirewallProfile | Where-Object { -not $_.Enabled }) { throw 'Windows Firewall must be enabled on all profiles to protect the unauthenticated USB/IP backend.' }
            $name='Dorbit-USBIP-Backend'
            $addresses=@('0.0.0.0-126.255.255.255','128.0.0.0-255.255.255.255','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
            if(Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue) {
              Set-NetFirewallRule -Name $name -Direction Inbound -Action Block -Enabled True -Profile Any -Protocol TCP -LocalPort 3240 -RemoteAddress $addresses | Out-Null
            } else {
              New-NetFirewallRule -Name $name -DisplayName 'Dorbit: protect raw USB/IP backend' -Direction Inbound -Action Block -Enabled True -Profile Any -Protocol TCP -LocalPort 3240 -RemoteAddress $addresses | Out-Null
            }
            """, ct);
    }
    private static async Task<string> ExecuteAsync(string script, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows is required.");
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Cannot configure USB backend protection.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        var text = await output; var errors = await error;
        if (process.ExitCode != 0) throw new IOException($"USB backend protection failed: {errors}");
        return text;
    }
}
