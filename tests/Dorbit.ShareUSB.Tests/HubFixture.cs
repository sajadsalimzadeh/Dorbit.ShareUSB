using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

// Optional black-box fixture: only the public HTTP API of a separately deployed test Hub.
internal static class HubFixture
{
 public static async Task Upsert(Uri hub,string user,string password,CancellationToken ct)
 {
  var admin=Environment.GetEnvironmentVariable("SHAREUSB_TEST_HUB_ADMIN") ?? "admin";
  var secret=Environment.GetEnvironmentVariable("SHAREUSB_TEST_HUB_PASSWORD")
      ?? throw new InvalidOperationException("Set SHAREUSB_TEST_HUB_PASSWORD for an initialized, disposable Hub.");
  using var http=new HttpClient(new HttpClientHandler {CookieContainer=new CookieContainer()}) {BaseAddress=hub};
  using var login=await http.PostAsJsonAsync("/api/login",new {user=admin,password=secret},ct); login.EnsureSuccessStatusCode();
  var session=await http.GetFromJsonAsync<JsonElement>("/api/session",ct);
  using var request=new HttpRequestMessage(HttpMethod.Post,"/api/users") {Content=JsonContent.Create(new {name=user,password,maxTunnels=1,enabled=true})};
  request.Headers.Add("X-CSRF",session.GetProperty("csrf").GetString());
  using var response=await http.SendAsync(request,ct); response.EnsureSuccessStatusCode();
 }
}
