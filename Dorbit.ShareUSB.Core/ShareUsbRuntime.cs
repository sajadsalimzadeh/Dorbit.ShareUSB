using Dorbit.ShareUSB.Core.Platform;

namespace Dorbit.ShareUSB.Core;

// Session-0 host: watches machine configuration and owns the one shared service.
public sealed class ShareUsbRuntime(string directory, Func<SharedDeviceRegistry, CancellationToken, Task<bool>>? prepareBackend = null)
{
    public event Action<ShareUsbRuntimeStatus>? StatusChanged;
    private readonly object statusGate = new();
    private string message = "Starting";
    private int port;
    private bool ready;
    public async Task RunAsync(CancellationToken ct)
    {
        var registry = new SharedDeviceRegistry(Path.Combine(directory, "shares.json"), backendReady: false);
        ShareUsbService? service = null;
        (int Port, bool Lan)? currentService = null;
        var lastDevices = ""; var nextBackend = DateTimeOffset.MinValue; var wasEnabled = false;
        var bound = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var settings = ShareUsbSettings.Load(directory); settings.Validate(); registry.Reload();
                    if (currentService != (settings.Port, settings.AllowLan))
                    {
                        if (service is not null) await service.DisposeAsync();
                        service = await ShareUsbService.StartAsync(registry, settings.Port, settings.AllowLan, ct);
                        currentService = (settings.Port, settings.AllowLan); port = service.Address.Port;
                    }
                    var deviceIds = string.Join('\n', registry.List().Select(d => d.Id));
                    if (!settings.SharingEnabled) { registry.SetBackendReady(false); ready = false; }
                    else if (!wasEnabled || deviceIds != lastDevices || DateTimeOffset.UtcNow >= nextBackend)
                    {
                        var prepared = prepareBackend is not null ? await prepareBackend(registry, ct) : await PrepareNativeBackend(registry, bound, ct);
                        registry.SetBackendReady(prepared); ready = prepared; nextBackend = DateTimeOffset.UtcNow.AddSeconds(10);
                    }
                    wasEnabled = settings.SharingEnabled; lastDevices = deviceIds;
                    message = settings.SharingEnabled ? ready ? "Sharing ready" : "USB backend not ready" : "Sharing paused";
                    PublishStatus();
                }
                catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested)
                { registry.SetBackendReady(false); ready = false; lock (statusGate) message = e.Message; PublishStatus(); }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        finally
        {
            registry.DisconnectAll();
            if (service is not null) await service.DisposeAsync();
            ready = false; message = "Windows service stopped"; PublishStatus();
        }
    }
    private void PublishStatus()
    {
        lock (statusGate)
        {
            var status = new ShareUsbRuntimeStatus(Environment.ProcessId, port, ready, message, DateTimeOffset.UtcNow);
            SecureConfiguration.Write(Path.Combine(directory, "status.json"), status); StatusChanged?.Invoke(status);
        }
    }
    private static async Task<bool> PrepareNativeBackend(SharedDeviceRegistry registry, HashSet<string> bound, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || NativeTools.Find("usbipd") is null || !WindowsServices.Running("usbipd")
            || !await BackendProtection.IsProtectedAsync(ct)) return false;
        var present = (await NativeTools.ListAsync(ct)).Select(d => d.BusId).ToHashSet(StringComparer.Ordinal);
        var wanted = registry.List().Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        bound.RemoveWhere(id => !present.Contains(id) || !wanted.Contains(id));
        foreach (var id in wanted.Where(id => present.Contains(id) && !bound.Contains(id)))
        { await NativeTools.RunAsync("usbipd", ["bind", "--busid", id], ct); bound.Add(id); }
        return true;
    }
}
