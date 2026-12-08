using System.Globalization;
using System.Text.RegularExpressions;
using Dorbit.ShareUSB.Core.Network;

namespace Dorbit.ShareUSB.Core;

public sealed class DeviceConnection(Uri address, string busId, string? password)
{
    public Action<string>? StatusChanged { get; set; }
    public async Task RunAsync(CancellationToken ct)
    {
        int? nativePort = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Every attach owns its transport. A failed native attach must not leave
                // a stream holding the provider's device lease during the next attempt.
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var disconnected = new SemaphoreSlim(0, 1);
                var listener = new ConsumerListener(address, 0, DeviceCredentials.Headers(password), rawTransport: false);
                listener.StatusChanged = text => StatusChanged?.Invoke(text);
                listener.StreamClosed += () => { try { disconnected.Release(); } catch (SemaphoreFullException) { } };
                var listenerTask = listener.RunAsync(attempt.Token);
                try
                {
                    await listener.Started.Task.WaitAsync(ct);
                    StatusChanged?.Invoke("Connecting device…");
                    var result = await NativeTools.RunAsync("usbip", ["--tcp-port", listener.BoundPort.ToString(CultureInfo.InvariantCulture), "attach", "--remote", "127.0.0.1", "--bus-id", busId, "--once", "--terse"], ct);
                    var match = Regex.Match(result.Trim(), @"(?:^|\n)\s*(\d+)\s*$");
                    if (!match.Success || !int.TryParse(match.Groups[1].Value, out var port) || port is < 1 or > 255)
                        throw new IOException("USB driver did not return an attached port number.");
                    nativePort = port; StatusChanged?.Invoke($"Connected · virtual USB port {port}");
                    // Closing a tunnel invalidates the device. Re-attach rather than replaying USB requests.
                    while (!await disconnected.WaitAsync(TimeSpan.FromSeconds(5), ct))
                    {
                        var status = await NativeTools.RunAsync("usbip", ["port", port.ToString(CultureInfo.InvariantCulture)], ct);
                        if (!status.Contains("usbip://", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException && e is not OutOfMemoryException)
                { StatusChanged?.Invoke($"Reconnect pending: {e.Message}"); }
                finally
                {
                    await attempt.CancelAsync();
                    try { await listenerTask; }
                    finally { await Detach(); }
                }
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
        finally
        {
            await Detach();
        }
        async Task Detach()
        {
            if (nativePort is not { } port) return;
            nativePort = null;
            try { await NativeTools.RunAsync("usbip", ["detach", "--port", port.ToString(CultureInfo.InvariantCulture)], CancellationToken.None); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { StatusChanged?.Invoke($"Detach: {e.Message}"); }
        }
    }
}
