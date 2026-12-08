using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Dorbit.ShareUSB.Core.Network;
using Dorbit.ShareUSB.Core;

internal static class ShareUsbServiceChecks
{
    public static async Task RunAsync(Uri? hub, Action<bool, string> check, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Dorbit-shared-service-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var native = new TcpListener(IPAddress.Loopback, 0); native.Start();
        var upstreamPort = ((IPEndPoint)native.LocalEndpoint).Port;
        var requests = new ConcurrentBag<string>();
        var nativeTask = RunNative();
        var file = Path.Combine(directory, "shares.json");
        var registry = new SharedDeviceRegistry(file, upstreamPort);
        registry.Add(new("1-1", "Bluetooth dongle"), new DeviceCredentials("bt-password"));
        registry.Add(new("2-2", "USB serial adapter"), new DeviceCredentials("serial-password"));
        registry.Add(new("3-3", "Public USB"), new DeviceCredentials((string?)null));
        check(!File.ReadAllText(file).Contains("bt-password") && !File.ReadAllText(file).Contains("serial-password"), "Device passwords persist as salted hashes, not plaintext");
        var restored = new SharedDeviceRegistry(file, upstreamPort);
        check(restored.List().Length == 3 && restored.CheckAccess("1-1", DeviceCredentials.Headers("bt-password")) == 200,
            "Shared list and independent credentials survive reload");
        await using var service = await ShareUsbService.StartAsync(registry, 0, ct: ct);
        check(service.Address.Port > 0, "One internal HTTP/WebSocket service starts without a shared-device listener");
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false });
        var catalogue = await http.GetStringAsync(SharedServiceClient.Endpoint(service.Address, "api/devices"), ct);
        check(!catalogue.Contains("PasswordHash", StringComparison.OrdinalIgnoreCase) && !catalogue.Contains("bt-user") && !catalogue.Contains("bt-password"),
            "Public catalogue contains no usernames, passwords or credential hashes");
        var local = await SharedServiceClient.DiscoverAsync(service.Address, ct);
        check(local.Count == 3 && local.Count(d => d.RequiresAuthentication) == 2, "One catalogue lists all configured shares with authentication flags");
        await Reject(service.Address, "1-1", "serial-password", HttpStatusCode.Unauthorized);
        check(true, "A second device's credentials cannot unlock the first device");
        await SharedServiceClient.CheckAccessAsync(service.Address, "1-1", "bt-password", ct);
        check(true, "Device-specific credential preflight succeeds");
        if (hub is not null) await HubFixture.Upsert(hub, "shared-service", "Shared-service-password-123", ct);
        var published = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = hub is null ? null : new ProviderAgent(hub, "shared-service", "Shared-service-password-123", service.Address.Port)
        { StatusChanged = text => { if (text.StartsWith("BASE_URL: ")) published.TrySetResult(new Uri(text[10..])); } };
        var providerTask = provider?.RunAsync(lifetime.Token) ?? Task.CompletedTask;
        try
        {
            var baseUrl = hub is null ? service.Address : await published.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var remote = await SharedServiceClient.DiscoverAsync(baseUrl, ct);
            check(remote.Count == 3 && remote.Select(d => d.Id).SequenceEqual(local.Select(d => d.Id)), hub is null ? "Direct service exposes the complete shared-device catalogue" : "One Hub tunnel exposes the same complete shared-device catalogue");
            await Reject(baseUrl, "1-1", "wrong-password", HttpStatusCode.Unauthorized);
            check(true, hub is null ? "Wrong device password rejected before direct WebSocket upgrade" : "Wrong device password rejected before WebSocket upgrade through Hub");
            await Reject(baseUrl, "9-9", null, HttpStatusCode.NotFound);
            check(true, "Unshared device has no connection endpoint");

            using (var first = await Connect(baseUrl, "1-1", "bt-password"))
            using (var second = await Connect(baseUrl, "2-2", "serial-password"))
            {
                await Import(first, "1-1", 0); await Import(second, "2-2", 0);
                check(true, hub is null ? "Two different USB devices import simultaneously through the direct service" : "Two different USB devices import simultaneously through one service port and one Hub tunnel");
                await Reject(baseUrl, "1-1", "bt-password", HttpStatusCode.Conflict);
                check(true, "A device rejects its second consumer before WebSocket upgrade");
                var busy = await SharedServiceClient.DiscoverAsync(baseUrl, ct);
                check(busy.Count(d => d.Connected) == 2 && !busy.Single(d => d.Id == "3-3").Connected, "Catalogue reports connection status independently for each device");
                await Task.WhenAll(Echo(first, new byte[] { 0, 255, 31, 12 }), Echo(second, Encoding.UTF8.GetBytes("serial-data-سلام")));
                check(true, "Simultaneous device byte streams stay independent and bidirectional");
                registry.SetPaused("1-1", true);
                await Closed(first);
                await Reject(baseUrl, "1-1", "bt-password", HttpStatusCode.ServiceUnavailable);
                var paused = await SharedServiceClient.DiscoverAsync(baseUrl, ct);
                check(paused.Single(d => d.Id == "1-1") is { Paused: true, Available: false }
                    && paused.Single(d => d.Id == "2-2") is { Paused: false, Available: true, Connected: true },
                    "Pausing one provider device disconnects it and blocks admission without affecting another device");
                await Echo(second, "still-connected"u8.ToArray());
                var pausedStore = new SharedDeviceRegistry(file, upstreamPort);
                check(pausedStore.List().Single(d => d.Id == "1-1").Paused
                    && pausedStore.CheckAccess("1-1", DeviceCredentials.Headers("bt-password")) == 503,
                    "Per-device pause survives application restart");
                registry.SetBackendReady(false); registry.SetBackendReady(true);
                check(!registry.List().Single(d => d.Id == "1-1").Available,
                    "Global sharing resume preserves individual device pauses");
                await Closed(second);
                registry.SetPaused("1-1", false);
                first.Abort(); second.Abort();
            }
            await Wait(() => registry.List().All(d => !d.Connected));
            using (var resumedDevice = await Connect(baseUrl, "1-1", "bt-password"))
            { await Import(resumedDevice, "1-1", 0); await Echo(resumedDevice, "resumed"u8.ToArray()); resumedDevice.Abort(); }
            check(true, "Resuming one provider device retains its password and endpoint");
            await Wait(() => registry.List().All(d => !d.Connected));
            var serviceRegistry = new SharedDeviceRegistry(file, upstreamPort);
            using (var activeLease = serviceRegistry.TryOpen("1-1", DeviceCredentials.Headers("bt-password")).Lease!)
            {
                registry.SetPaused("1-1", true); serviceRegistry.Reload();
                check(activeLease.CancellationToken.IsCancellationRequested && serviceRegistry.List().Single(d => d.Id == "1-1").Paused,
                    "Background service reload applies a saved per-device pause and stops its active lease");
            }
            registry.SetPaused("1-1", false); serviceRegistry.Reload();
            check(serviceRegistry.CheckAccess("1-1", DeviceCredentials.Headers("bt-password")) == 200,
                "Background service reload applies a saved per-device resume");
            var importCount = requests.Count;
            using (var wrongBus = await Connect(baseUrl, "1-1", "bt-password"))
            { await Import(wrongBus, "2-2", 1); wrongBus.Abort(); }
            check(requests.Count == importCount, "A connection authorized for one device cannot import another bus ID");
            await Wait(() => registry.List().All(d => !d.Connected));

            using (var publicDevice = await Connect(baseUrl, "3-3", null))
            { await Import(publicDevice, "3-3", 0); await Echo(publicDevice, "public-data"u8.ToArray()); publicDevice.Abort(); }
            check(true, "A password-free device works on the same shared service");
            await Wait(() => registry.List().All(d => !d.Connected));

            using (var active = await Connect(baseUrl, "1-1", "bt-password"))
            {
                await Import(active, "1-1", 0);
                registry.ChangeCredentials("1-1", new DeviceCredentials("new-bt-password"));
                await Closed(active);
            }
            await Wait(() => registry.List().All(d => !d.Connected));
            await Reject(baseUrl, "1-1", "bt-password", HttpStatusCode.Unauthorized);
            using (var updated = await Connect(baseUrl, "1-1", "new-bt-password"))
            { await Import(updated, "1-1", 0); updated.Abort(); }
            check(true, "Changing one device's credentials disconnects its consumer and invalidates only its old credentials");
            await Wait(() => registry.List().All(d => !d.Connected));

            using (var active = await Connect(baseUrl, "2-2", "serial-password"))
            {
                await Import(active, "2-2", 0); registry.Remove("2-2"); await Closed(active);
            }
            var afterRemoval = await SharedServiceClient.DiscoverAsync(baseUrl, ct);
            check(afterRemoval.Count == 2 && afterRemoval.All(d => d.Id != "2-2"), "Removing a shared device disconnects it and updates the same catalogue without restarting the service");
            await Reject(baseUrl, "2-2", "serial-password", HttpStatusCode.NotFound);

            registry.Add(new("2-2", "USB serial adapter"), new DeviceCredentials("serial-password"));
            check((await SharedServiceClient.DiscoverAsync(baseUrl, ct)).Count == 3, "New devices are immediately visible at the existing BASE_URL");
            using (var active = await Connect(baseUrl, "1-1", "new-bt-password"))
            {
                await Import(active, "1-1", 0); registry.SetBackendReady(false); await Closed(active);
            }
            await Wait(() => registry.List().All(d => !d.Connected));
            await Reject(baseUrl, "3-3", null, HttpStatusCode.ServiceUnavailable);
            check((await SharedServiceClient.DiscoverAsync(baseUrl, ct)).All(d => !d.Available), "Pausing sharing keeps discovery available while blocking all new device connections");
            registry.SetBackendReady(true);
            using (var resumed = await Connect(baseUrl, "1-1", "new-bt-password"))
            { await Import(resumed, "1-1", 0); resumed.Abort(); }
            check(true, "A device reconnects after sharing resumes without changing port or tunnel URL");
            await Wait(() => registry.List().All(d => !d.Connected));

            var endpoint = SharedServiceClient.ConnectionAddress(baseUrl, "3-3");
            using (var bridgeStop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var bridge = new ConsumerListener(endpoint, 0, rawTransport: false);
                var closedStreams = 0;
                bridge.StreamClosed += () => Interlocked.Increment(ref closedStreams);
                var rejectedStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bridge.StatusChanged = text => { if (text.Contains("HTTP 409")) rejectedStream.TrySetResult(); };
                var task = bridge.RunAsync(bridgeStop.Token); await bridge.Started.Task;
                try
                {
                    using var driverTcp = new TcpClient(); await driverTcp.ConnectAsync("127.0.0.1", bridge.BoundPort, ct);
                    var stream = driverTcp.GetStream(); await stream.WriteAsync(ImportRequest("3-3"), ct);
                    var response = new byte[320]; await stream.ReadExactlyAsync(response, ct);
                    check(BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(4)) == 0, "Receiving driver can import through the loopback adapter and the shared-device WebSocket endpoint");
                    using (var duplicate = new TcpClient())
                    {
                        await duplicate.ConnectAsync("127.0.0.1", bridge.BoundPort, ct);
                        var end = new byte[1];
                        check(await duplicate.GetStream().ReadAsync(end, ct) == 0,
                            "A duplicate driver stream is closed after its rejected handshake");
                        await rejectedStream.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        check(Volatile.Read(ref closedStreams) == 0,
                            "A rejected second handshake does not signal disconnection of the attached device");
                    }
                    await stream.WriteAsync(new byte[] { 19, 255, 0 }, ct); var data = new byte[3]; await stream.ReadExactlyAsync(data, ct);
                    check(data.SequenceEqual(new byte[] { 19, 255, 0 }), "Receiving driver's TCP data crosses the single shared service in both directions");
                    // Continuous camera-sized traffic must survive WebSocket fragmentation and backpressure.
                    var videoData = new byte[2 * 1024 * 1024 + 317]; Random.Shared.NextBytes(videoData);
                    var received = new byte[videoData.Length];
                    await Task.WhenAll(stream.WriteAsync(videoData, ct).AsTask(), stream.ReadExactlyAsync(received, ct).AsTask());
                    check(received.SequenceEqual(videoData), "Multi-megabyte USB traffic crosses the driver adapter and WebSocket frames without truncation or corruption");
                    // Cover the 15-second handshake deadline and both keepalive intervals.
                    await Task.Delay(TimeSpan.FromSeconds(32), ct);
                    await stream.WriteAsync("after-idle"u8.ToArray(), ct);
                    var idleEcho = new byte[10]; await stream.ReadExactlyAsync(idleEcho, ct);
                    check(idleEcho.SequenceEqual("after-idle"u8.ToArray()) && Volatile.Read(ref closedStreams) == 0,
                        "An idle imported device survives handshake deadlines and WebSocket keepalives");
                }
                finally { await bridgeStop.CancelAsync(); await task; }
                check(Volatile.Read(ref closedStreams) == 1,
                    "Stopping an attach transport waits for its established stream to close");
            }
            await Wait(() => registry.List().All(d => !d.Connected));
            using (var retry = await Connect(baseUrl, "3-3", null))
            { await Import(retry, "3-3", 0); await Echo(retry, "retry"u8.ToArray()); retry.Abort(); }
            check(true, "A fresh attach can acquire the device after the previous transport is cancelled");
            var updatedStore = new SharedDeviceRegistry(file, upstreamPort);
            check(updatedStore.CheckAccess("1-1", DeviceCredentials.Headers("new-bt-password")) == 200,
                "Credential changes persist for the next application startup");
        }
        finally
        {
            await lifetime.CancelAsync(); native.Stop(); registry.DisconnectAll();
            try { await providerTask; } catch (OperationCanceledException) { }
            await nativeTask; Directory.Delete(directory, true);
        }

        async Task<ClientWebSocket> Connect(Uri root, string id, string? password)
        {
            var socket = new ClientWebSocket();
            foreach (var header in DeviceCredentials.Headers(password)) socket.Options.SetRequestHeader(header.Key, header.Value);
            try { await socket.ConnectAsync(SharedServiceClient.ConnectionAddress(root, id), ct); return socket; }
            catch { socket.Dispose(); throw; }
        }
        async Task Reject(Uri root, string id, string? password, HttpStatusCode expected)
        {
            using var socket = new ClientWebSocket(); socket.Options.CollectHttpResponseDetails = true;
            foreach (var header in DeviceCredentials.Headers(password)) socket.Options.SetRequestHeader(header.Key, header.Value);
            try { await socket.ConnectAsync(SharedServiceClient.ConnectionAddress(root, id), ct); throw new Exception("Unexpected USB connection accepted."); }
            catch (WebSocketException) { if (socket.HttpStatusCode != expected) throw new Exception($"Expected {expected}, got {socket.HttpStatusCode}"); }
        }
        async Task Import(WebSocket socket, string bus, uint expectedStatus)
        {
            await socket.SendAsync(ImportRequest(bus).AsMemory(), WebSocketMessageType.Binary, true, ct);
            var bytes = await ReadBytes(socket, expectedStatus == 0 ? 320 : 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)) != expectedStatus) throw new Exception("USB import status mismatch.");
        }
        async Task Echo(WebSocket socket, byte[] bytes)
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, ct);
            if (!(await ReadBytes(socket, bytes.Length)).SequenceEqual(bytes)) throw new Exception("USB data mixed or corrupted.");
        }
        async Task<byte[]> ReadBytes(WebSocket socket, int count)
        {
            var bytes = new byte[count]; var offset = 0;
            while (offset < count)
            {
                var r = await socket.ReceiveAsync(bytes.AsMemory(offset), ct);
                if (r.MessageType != WebSocketMessageType.Binary || r.Count == 0) throw new IOException("Unexpected end of USB stream."); offset += r.Count;
            }
            return bytes;
        }
        async Task Closed(WebSocket socket)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { var result = await socket.ReceiveAsync(new byte[8].AsMemory(), timeout.Token); if (result.MessageType != WebSocketMessageType.Close) throw new Exception("USB session did not stop."); }
            catch (WebSocketException) { }
        }
        async Task Wait(Func<bool> ready)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!ready()) await Task.Delay(20, timeout.Token);
        }
        async Task RunNative()
        {
            var tasks = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await native.AcceptTcpClientAsync(lifetime.Token);
                    tasks.Add(Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                var stream = client.GetStream(); var header = new byte[8]; await stream.ReadExactlyAsync(header, lifetime.Token);
                                var op = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)(op & 0x7fff));
                                if (op != 0x8003) throw new Exception("Unexpected native operation.");
                                var id = new byte[32]; await stream.ReadExactlyAsync(id, lifetime.Token); var bus = Encoding.ASCII.GetString(id).TrimEnd('\0');
                                requests.Add("import:" + bus);
                                var descriptor = new byte[312]; id.CopyTo(descriptor, 256);
                                await stream.WriteAsync(header, lifetime.Token); await stream.WriteAsync(descriptor, lifetime.Token);
                                var data = new byte[65536]; int n;
                                while ((n = await stream.ReadAsync(data, lifetime.Token)) != 0) await stream.WriteAsync(data.AsMemory(0, n), lifetime.Token);
                            }
                            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
                        }
                    }, CancellationToken.None));
                }
            }
            catch (OperationCanceledException) { }
            finally { await Task.WhenAll(tasks); }
        }
    }
    private static byte[] ImportRequest(string bus)
    { var bytes = new byte[40]; new byte[] { 1, 17, 128, 3 }.CopyTo(bytes, 0); Encoding.ASCII.GetBytes(bus).CopyTo(bytes, 8); return bytes; }
}

