using System.Net;
using System.Net.Http.Json;
using Dorbit.ShareUSB.Core.Network;

namespace Dorbit.ShareUSB.Core;

public static class SharedServiceClient
{
    public static Uri Endpoint(Uri address, string path)
    {
        if (address.Scheme is not ("http" or "https" or "ws" or "wss") || address.UserInfo.Length != 0)
            throw new ArgumentException("Enter the ShareUSB service BASE_URL using http, https, ws or wss.");
        var root = new UriBuilder(address)
        {
            Scheme = address.Scheme is "wss" or "https" ? "https" : "http",
            Path = address.AbsolutePath.TrimEnd('/') + "/", Query = "", Fragment = ""
        }.Uri;
        return new Uri(root, path);
    }
    public static Uri ConnectionAddress(Uri address, string id)
    {
        var endpoint = Endpoint(address, $"devices/{Uri.EscapeDataString(id)}/connect");
        return Wire.WebSocketUri(endpoint, endpoint.AbsolutePath);
    }
    public static async Task<IReadOnlyList<SharedUsbDevice>> DiscoverAsync(Uri address, CancellationToken ct)
    {
        using var client = Client();
        return await client.GetFromJsonAsync<SharedUsbDevice[]>(Endpoint(address, "api/devices"), ct) ?? [];
    }
    public static async Task CheckAccessAsync(Uri address, string id, string? password, CancellationToken ct)
    {
        using var client = Client(); using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(address, $"api/devices/{Uri.EscapeDataString(id)}/access"));
        foreach (var header in DeviceCredentials.Headers(password)) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await client.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return;
        throw new HttpRequestException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The selected device's password is incorrect.",
            HttpStatusCode.Conflict => "This USB device is already connected to another consumer.",
            HttpStatusCode.NotFound => "This device is no longer shared. Refresh the remote list.",
            HttpStatusCode.ServiceUnavailable => "The provider has paused USB sharing or its backend is not ready.",
            _ => $"Device access failed ({(int)response.StatusCode})."
        }, null, response.StatusCode);
    }
    private static HttpClient Client() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };
}
