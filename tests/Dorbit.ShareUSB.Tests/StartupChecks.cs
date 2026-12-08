using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using Dorbit.ShareUSB.Core.Platform;
using Dorbit.ShareUSB.Core;


internal static class StartupChecks
{
    public static async Task RunAsync(Uri? hub, Action<bool, string> check, CancellationToken ct)
    {
        var credential = new DeviceCredentials("colon: رمز pass"); var state = credential.Export();
        var basic = Encoding.UTF8.GetString(Convert.FromBase64String(DeviceCredentials.Headers("colon: رمز pass")["Authorization"][6..]));
        check(basic == ":colon: رمز pass" && credential.Authorize(DeviceCredentials.Headers("colon: رمز pass")).Status == 200,
            "Device authorization needs only a password and supports colons and Unicode");
        var legacy = JsonSerializer.Serialize(new { User = "old-user", state.Salt, state.PasswordHash });
        var migrated = DeviceCredentials.Restore(JsonSerializer.Deserialize<DeviceCredentialState>(legacy)!);
        check(migrated.Authorize(DeviceCredentials.Headers("colon: رمز pass")).Status == 200 && !JsonSerializer.Serialize(migrated.Export()).Contains("User"),
            "Existing username/password shares migrate without changing their password");

        var directory = Path.Combine(Path.GetTempPath(), "Dorbit-startup-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        if (hub is not null) await HubFixture.Upsert(hub, "boot-user", "Boot-password-123", ct);
        string? encrypted = null;
        if (OperatingSystem.IsWindows())
        {
            encrypted = SecureConfiguration.Protect("Boot-password-123");
            check(encrypted != "Boot-password-123" && SecureConfiguration.Unprotect(encrypted) == "Boot-password-123", "DPAPI machine-scoped Hub secret round trip");
        }
        var writer = new SharedDeviceRegistry(Path.Combine(directory, "shares.json"));
        writer.Add(new("boot-1", "Persisted USB fixture"), new DeviceCredentials("first-password"));
        var settings = new ShareUsbSettings(FreePort(), SharingEnabled: false, HubEnabled: encrypted is not null && hub is not null,
            Hub: hub?.AbsoluteUri, User: "boot-user", ProtectedHubPassword: encrypted);
        settings.Save(directory);
        check(!File.ReadAllText(Path.Combine(directory, "settings.json")).Contains("Boot-password-123"), "Persisted startup configuration never stores the plaintext Hub password");
        var plainSettings = Path.Combine(directory, "old-settings.json");
        File.WriteAllText(plainSettings, "{\"Port\":\"4000\",\"Hub\":\"https://example.com\",\"User\":\"legacy\"}");
        check(SecureConfiguration.Read<ShareUsbSettings>(plainSettings) is { Port: 4000, User: "legacy" }, "Settings migration accepts the previous string port format");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runtime = new ShareUsbRuntime(directory, (_, _) => Task.FromResult(true));
        var task = runtime.RunAsync(stop.Token);
        try
        {
            var root = new Uri($"http://127.0.0.1:{settings.Port}/");
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).Count == 1, ct);
            check((await SharedServiceClient.DiscoverAsync(root, ct)).All(d => !d.Available), "Headless runtime restores saved shares while respecting persisted pause state");
            settings = settings with { SharingEnabled = true }; settings.Save(directory);
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).All(d => d.Available), ct);
            check(true, "Headless runtime applies resume from disk without a GUI or restart");
            writer.Add(new("boot-2", "Added from another controller"), new DeviceCredentials((string?)null));
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).Count == 2, ct);
            check(true, "Background service observes shared-list changes from the GUI's separate registry");
            using (var socket = new ClientWebSocket())
            {
                socket.Options.SetRequestHeader("Authorization", DeviceCredentials.Headers("first-password")["Authorization"]);
                await socket.ConnectAsync(SharedServiceClient.ConnectionAddress(root, "boot-1"), ct);
                writer.ChangeCredentials("boot-1", new DeviceCredentials("second-password"));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    var close = await socket.ReceiveAsync(new byte[8].AsMemory(), timeout.Token);
                    if (close.MessageType != WebSocketMessageType.Close) throw new Exception("Expected connection cancellation after password change.");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
                }
                catch (WebSocketException) { }
            }
            await Wait(async () => !(await SharedServiceClient.DiscoverAsync(root, ct)).Single(d => d.Id == "boot-1").Connected, ct);
            await SharedServiceClient.CheckAccessAsync(root, "boot-1", "second-password", ct);
            check(true, "Cross-process password edit disconnects the old consumer and activates the new password");
            if (encrypted is not null && hub is not null)
            {
                await Wait(() => Task.FromResult(SecureConfiguration.Read<ShareUsbRuntimeStatus>(Path.Combine(directory, "status.json"))?.PublicAddress is not null), ct);
                var published = SecureConfiguration.Read<ShareUsbRuntimeStatus>(Path.Combine(directory, "status.json"))!.PublicAddress!;
                check((await SharedServiceClient.DiscoverAsync(new Uri(published), ct)).Count == 2, "Headless boot runtime automatically publishes its saved service through Hub");
            }
            var oldPort = settings.Port;
            settings = settings with { Port = FreePort() }; settings.Save(directory);
            root = new Uri($"http://127.0.0.1:{settings.Port}/");
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).Count == 2, ct);
            check(!await Listening(oldPort), "Background service switches the shared port and releases the previous port");
            writer.Remove("boot-2");
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).Count == 1, ct);
            check(true, "Background service applies shared-device removal without restarting");
            check(!File.ReadAllText(Path.Combine(directory, "status.json")).Contains("Boot-password-123"), "Service status shared with the GUI does not expose credentials");
        }
        finally
        {
            await stop.CancelAsync(); try { await task; } catch (OperationCanceledException) { }
        }
        check(!await Listening(settings.Port), "Stopping the headless runtime releases its listening port");
        using var restartStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var restarted = new ShareUsbRuntime(directory, (_, _) => Task.FromResult(true)); var restartedTask = restarted.RunAsync(restartStop.Token);
        try
        {
            var root = new Uri($"http://127.0.0.1:{settings.Port}/");
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).Count == 1, ct);
            await Wait(async () => (await SharedServiceClient.DiscoverAsync(root, ct)).All(d => d.Available), ct);
            await SharedServiceClient.CheckAccessAsync(root, "boot-1", "second-password", ct);
            check(true, "A new background process restores the last port, shares and changed password from persisted settings");
        }
        finally { await restartStop.CancelAsync(); try { await restartedTask; } catch (OperationCanceledException) { } }
        settings = settings with { Port = FreePort(), HubEnabled = false, SharingEnabled = false }; settings.Save(directory);
        using (var hostStop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var serviceHost = ShareUsbWindowsService.RunAsync(directory, windowsService: false, hostStop.Token);
            try
            {
                await Wait(async () => (await SharedServiceClient.DiscoverAsync(new Uri($"http://127.0.0.1:{settings.Port}/"), ct)).Count == 1, ct);
                check(true, "ShareUSB generic service host starts its persisted provider without initializing a GUI");
            }
            finally { await hostStop.CancelAsync(); await serviceHost; }
        }
        Directory.Delete(directory, true);
    }
    private static int FreePort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
    private static async Task<bool> Listening(int port)
    { using var tcp = new TcpClient(); try { using var stop = new CancellationTokenSource(500); await tcp.ConnectAsync("127.0.0.1", port, stop.Token); return true; } catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; } }
    private static async Task Wait(Func<Task<bool>> condition, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            try { if (await condition()) return; } catch (HttpRequestException) { }
            await Task.Delay(50, timeout.Token);
        }
    }
}
