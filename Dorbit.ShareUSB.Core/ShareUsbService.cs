using System.Net.WebSockets;
using System.Threading.RateLimiting;
using Dorbit.ShareUSB.Core.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Dorbit.ShareUSB.Core;

public sealed class ShareUsbService : IAsyncDisposable
{
    private readonly WebApplication app;
    public Uri Address { get; }
    private ShareUsbService(WebApplication app) { this.app = app; Address = new Uri(app.Urls.Single()); }
    public static async Task<ShareUsbService> StartAsync(SharedDeviceRegistry registry, int port = 4000, bool allowLan = false, CancellationToken ct = default)
    {
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://{(allowLan ? "0.0.0.0" : "127.0.0.1")}:{port}");
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
        builder.Services.AddRateLimiter(o =>
        {
            o.AddPolicy("device-auth", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.RejectionStatusCode = 429;
        });
        var app = builder.Build(); app.UseRateLimiter();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
        app.MapGet("/", () => Results.Ok(new { Application = "Dorbit.ShareUSB", Version = 2, Devices = "api/devices" }));
        app.MapGet("/api/devices", () => Results.Ok(registry.List()));
        app.MapGet("/api/devices/{id}/access", (HttpContext context, string id) =>
        {
            var status = registry.CheckAccess(id, Headers(context));
            return Results.StatusCode(status == 200 ? 204 : status);
        }).RequireRateLimiting("device-auth");
        app.MapGet("/devices/{id}/connect", async (HttpContext context, string id) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
            var admission = registry.TryOpen(id, Headers(context));
            if (admission.Lease is null) { context.Response.StatusCode = admission.Status; return; }
            using var lease = admission.Lease;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lease.CancellationToken, app.Lifetime.ApplicationStopping);
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                using var stream = new TunnelWebSocketStream(socket, leaveOpen: true);
                await lease.ServeAsync(stream, lifetime.Token);
                // Finish the WebSocket before disposal so final USB/IP status bytes cannot be lost to a reset.
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "USB stream ended", closeTimeout.Token);
            }
            catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException) { }
        }).RequireRateLimiting("device-auth");
        try { await app.StartAsync(ct); return new ShareUsbService(app); }
        catch { await app.DisposeAsync(); throw; }
    }
    private static Dictionary<string, string> Headers(HttpContext context) => context.Request.Headers
        .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}
