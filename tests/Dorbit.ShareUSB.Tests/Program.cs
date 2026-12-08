using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dorbit.ShareUSB.Core;
Environment.SetEnvironmentVariable("Logging__LogLevel__Default", "Warning");
var checks=0;
void Check(bool condition,string name) { if(!condition) throw new Exception("FAIL: "+name); Console.WriteLine("PASS: "+name); checks++; }
using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct=deadline.Token;
var hubText=Environment.GetEnvironmentVariable("SHAREUSB_TEST_HUB_URL");
Uri? hub=string.IsNullOrEmpty(hubText)?null:new Uri(hubText);
Console.WriteLine(hub is null ? "Standalone ShareUSB checks (no Hub required)" : "HTTP/WebSocket compatibility with external Hub: "+hub);
    var credentials = new DeviceCredentials("usb-password");
    Check(credentials.Authorize(DeviceCredentials.Headers("wrong")).Status == 401, "Independent device password rejected");
    Check(credentials.Authorize(DeviceCredentials.Headers("usb-password")).Status == 200, "Independent device password accepted");
    Check(new DeviceCredentials((string?)null).Authorize(new Dictionary<string, string>()).Status == 200, "Optional device authentication");

await UsbGatewayTests(ct);
await ShareUsbServiceChecks.RunAsync(hub,Check,ct);
await StartupChecks.RunAsync(hub,Check,ct);
await PauseChecks.RunAsync(Check,ct);
Console.WriteLine($"ALL {checks} CHECKS PASSED");
async Task UsbGatewayTests(CancellationToken token)
{
    var upstream = new TcpListener(IPAddress.Loopback, 0); upstream.Start();
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    var backendTask = Task.Run(async () =>
    {
        var handlers = new List<Task>();
        try
        {
            while (true)
            {
                var client = await upstream.AcceptTcpClientAsync(stop.Token);
                handlers.Add(Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var s = client.GetStream(); var h = new byte[8]; await s.ReadExactlyAsync(h, stop.Token);
                            var command = BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(2));
                            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(2), (ushort)(command & 0x7fff));
                            await s.WriteAsync(h, stop.Token);
                            if (command == 0x8005)
                            {
                                await s.WriteAsync(new byte[] { 0, 0, 0, 2 }, stop.Token);
                                await s.WriteAsync(Descriptor("1-1"), stop.Token); await s.WriteAsync(Descriptor("2-2"), stop.Token);
                            }
                            else
                            {
                                var requested = new byte[32]; await s.ReadExactlyAsync(requested, stop.Token);
                                await s.WriteAsync(Descriptor("1-1"), stop.Token);
                                var buffer = new byte[100]; int n;
                                while ((n = await s.ReadAsync(buffer, stop.Token)) != 0) await s.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                            }
                        }
                        catch (Exception e) when (e is IOException or OperationCanceledException) { }
                    }
                }, CancellationToken.None));
            }
        }
        catch (OperationCanceledException) { }
        finally { await Task.WhenAll(handlers); }
    }, CancellationToken.None);
    var gateway = new UsbIpGateway("1-1", 0, ((IPEndPoint)upstream.LocalEndpoint).Port);
    var gatewayTask = gateway.RunAsync(stop.Token); await gateway.Started.Task;
    try
    {
        var visible = await RemoteDevices.QueryAsync(gateway.BoundPort, token);
        Check(visible.Count == 1 && visible[0].BusId == "1-1", "USB list exposes only selected device");
        using (var wrong = await Import("2-2"))
        {
            var h = new byte[8]; await wrong.GetStream().ReadExactlyAsync(h, token);
            Check(BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4)) != 0, "Other USB devices cannot be imported");
        }
        using (var first = await Import("1-1"))
        {
            var h = new byte[320]; await first.GetStream().ReadExactlyAsync(h, token);
            Check(BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4)) == 0, "Selected USB device import succeeds");
            using var second = await Import("1-1"); var rejected = new byte[8]; await second.GetStream().ReadExactlyAsync(rejected, token);
            Check(BinaryPrimitives.ReadUInt32BigEndian(rejected.AsSpan(4)) != 0, "Device has exactly one consumer");
            await first.GetStream().WriteAsync(new byte[] { 1, 0, 255 }, token); var echo = new byte[3]; await first.GetStream().ReadExactlyAsync(echo, token);
            Check(echo.SequenceEqual(new byte[] { 1, 0, 255 }), "USB binary transfer passes both directions");
        }
        await Task.Delay(150, token);
        using var reconnected = await Import("1-1"); var response = new byte[320]; await reconnected.GetStream().ReadExactlyAsync(response, token);
        Check(BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(4)) == 0, "USB device reservation releases on disconnect");
    }
    finally { await stop.CancelAsync(); upstream.Stop(); await gatewayTask; await backendTask; }
    async Task<TcpClient> Import(string bus)
    {
        var tcp = new TcpClient(); await tcp.ConnectAsync("127.0.0.1", gateway.BoundPort, token);
        var bytes = new byte[40]; new byte[] { 1, 17, 128, 3 }.CopyTo(bytes, 0); Encoding.ASCII.GetBytes(bus).CopyTo(bytes, 8);
        await tcp.GetStream().WriteAsync(bytes, token); return tcp;
    }
    static byte[] Descriptor(string bus)
    { var bytes = new byte[312]; Encoding.ASCII.GetBytes(bus).CopyTo(bytes, 256); return bytes; }
}

