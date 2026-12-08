using System.Security.Cryptography;
using System.Text;

namespace Dorbit.ShareUSB.Core;

public sealed record DeviceAuthorization(int Status = 200);

public sealed record DeviceCredentialState(string? Salt, string? PasswordHash);

public sealed class DeviceCredentials
{
    private readonly DeviceCredentialState state;
    public bool RequiresAuthentication => state.PasswordHash is not null;
    public DeviceCredentials(string? password)
    {
        if (password?.Length > 256) throw new ArgumentException("Device password must be at most 256 characters.");
        var salt = RandomNumberGenerator.GetBytes(16);
        state = string.IsNullOrEmpty(password) ? new(null, null)
            : new(Convert.ToBase64String(salt), Convert.ToBase64String(Derive(password, salt)));
    }
    private DeviceCredentials(DeviceCredentialState state)
    {
        if (state.PasswordHash is null)
        {
            if (state.Salt is not null) throw new InvalidDataException("Invalid device credentials.");
        }
        else if (state.Salt is null
            || Convert.FromBase64String(state.Salt).Length != 16 || Convert.FromBase64String(state.PasswordHash).Length != 32)
            throw new InvalidDataException("Invalid device credentials.");
        this.state = state;
    }
    public DeviceCredentialState Export() => state;
    public static DeviceCredentials Restore(DeviceCredentialState state) => new(state);
    public DeviceAuthorization Authorize(IReadOnlyDictionary<string, string> headers)
    {
        if (!RequiresAuthentication) return new();
        var value = headers.FirstOrDefault(h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).Value;
        if (value is null || value.Length > 2048 || !value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return new(401);
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(value[6..]));
            var split = text.IndexOf(':');
            if (split < 0 || text.Length - split - 1 > 256) return new(401);
            var validPass = CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(state.PasswordHash!), Derive(text[(split + 1)..], Convert.FromBase64String(state.Salt!)));
            return new(validPass ? 200 : 401);
        }
        catch (FormatException) { return new(401); }
    }
    private static byte[] Derive(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, 210000, HashAlgorithmName.SHA256, 32);
    // Basic's username slot is empty; device identity is selected by the endpoint, not a username.
    public static Dictionary<string, string> Headers(string? password) => string.IsNullOrEmpty(password) ? [] :
        new() { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($":{password}")) };
}
