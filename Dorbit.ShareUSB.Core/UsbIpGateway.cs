using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Dorbit.ShareUSB.Core;

// Device-scoped gateway. Never exposes other devices exported by usbipd on the same host.
public sealed class UsbIpGateway(string busId, int port, int upstreamPort = 3240)
{
    private readonly SemaphoreSlim imported = new(1);
    public int BoundPort { get; private set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Action<string>? StatusChanged { get; set; }
    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        var tasks = new ConcurrentDictionary<long, Task>(); long sequence = 0;
        try
        {
            listener.Start(); BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port; Started.TrySetResult();
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                var id = Interlocked.Increment(ref sequence);
                var task = Task.Run(() => Serve(client, ct), CancellationToken.None);
                tasks[id] = task;
                _ = task.ContinueWith(_ => { tasks.TryRemove(id, out var ignored); }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Started.TrySetException(e); throw; }
        finally { listener.Stop(); await Task.WhenAll(tasks.Values); }
    }
    private async Task Serve(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            await HandleAsync(client.GetStream(), ct);
        }
    }
    // Shared service calls this directly; no per-device TCP listener is opened.
    public async Task HandleAsync(Stream stream, CancellationToken ct)
    {
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var lease = false;
            try
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                var header = new byte[8];
                await stream.ReadExactlyAsync(header, handshake.Token);
                if (BinaryPrimitives.ReadUInt16BigEndian(header) != 0x0111 || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) != 0) return;
                var command = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                if (command == 0x8005)
                {
                    using var upstream = new TcpClient { NoDelay = true };
                    await upstream.ConnectAsync("127.0.0.1", upstreamPort, handshake.Token);
                    var source = upstream.GetStream(); await source.WriteAsync(header, handshake.Token);
                    var response = new byte[12]; await source.ReadExactlyAsync(response, handshake.Token);
                    if (BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2)) != 5 || BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(4)) != 0) return;
                    var count = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(8));
                    if (count > 1024) throw new InvalidDataException("Invalid device count.");
                    var selected = new List<byte[]>();
                    for (var i = 0; i < count; i++)
                    {
                        var device = new byte[312]; await source.ReadExactlyAsync(device, handshake.Token);
                        var interfaces = new byte[device[311] * 4]; await source.ReadExactlyAsync(interfaces, handshake.Token);
                        if (ReadBusId(device.AsSpan(256, 32)) == busId) selected.Add([.. device, .. interfaces]);
                    }
                    BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(8), (uint)selected.Count);
                    await stream.WriteAsync(response, handshake.Token);
                    foreach (var device in selected) await stream.WriteAsync(device, handshake.Token);
                }
                else if (command == 0x8003)
                {
                    var requested = new byte[32]; await stream.ReadExactlyAsync(requested, handshake.Token);
                    if (ReadBusId(requested) != busId || !(lease = await imported.WaitAsync(0, handshake.Token)))
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), 3);
                        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1);
                        await stream.WriteAsync(header, handshake.Token); return;
                    }
                    using var upstream = new TcpClient { NoDelay = true };
                    await upstream.ConnectAsync("127.0.0.1", upstreamPort, handshake.Token);
                    var source = upstream.GetStream(); await source.WriteAsync(header, handshake.Token); await source.WriteAsync(requested, handshake.Token);
                    // Finish import handshake before giving the connection an unlimited lifetime.
                    var response = new byte[8]; await source.ReadExactlyAsync(response, handshake.Token);
                    await stream.WriteAsync(response, handshake.Token);
                    if (BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(4)) != 0) return;
                    var descriptor = new byte[312]; await source.ReadExactlyAsync(descriptor, handshake.Token); await stream.WriteAsync(descriptor, handshake.Token);
                    StatusChanged?.Invoke($"Device {busId} attached");
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var up = stream.CopyToAsync(source, lifetime.Token); var down = source.CopyToAsync(stream, lifetime.Token);
                    try { await await Task.WhenAny(up, down); }
                    finally { await lifetime.CancelAsync(); upstream.Close(); try { await Task.WhenAll(up, down); } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException) { } }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            { if (!ct.IsCancellationRequested) StatusChanged?.Invoke($"USB stream closed: {e.Message}"); }
            finally { if (lease) { imported.Release(); StatusChanged?.Invoke($"Device {busId} detached"); } }
        }
    }
    private static string ReadBusId(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0); return Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
