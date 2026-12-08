using Dorbit.ShareUSB.Core.Platform;

namespace Dorbit.ShareUSB.Core;

public sealed record ShareUsbSettings(int Port = 4000, bool AllowLan = false, bool SharingEnabled = true, string? Address = null)
{
    public static string DefaultDirectory => OperatingSystem.IsWindows()
        ? Path.Combine(SecureConfiguration.MachineDirectory, "ShareUSB")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dorbit");
    public static string ResolveDirectory(string? custom)
    {
        if (custom is not null) { var full = Path.GetFullPath(custom); Directory.CreateDirectory(full); return full; }
        var directory = DefaultDirectory;
        if (OperatingSystem.IsWindows())
        {
            SecureConfiguration.EnsurePrivateDirectory(directory);
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dorbit");
            foreach (var file in new[] { "settings.json", "shares.json" })
                if (!File.Exists(Path.Combine(directory, file)) && File.Exists(Path.Combine(old, file)))
                { File.Copy(Path.Combine(old, file), Path.Combine(directory, file)); SecureConfiguration.ProtectFile(Path.Combine(directory, file)); }
        }
        else Directory.CreateDirectory(directory);
        return directory;
    }
    public static ShareUsbSettings Load(string directory) => SecureConfiguration.Read<ShareUsbSettings>(Path.Combine(directory, "settings.json")) ?? new();
    public void Save(string directory) { Validate(); SecureConfiguration.Write(Path.Combine(directory, "settings.json"), this); }
    public void Validate()
    {
        if (Port is < 1024 or > 65535) throw new ArgumentException("Service port must be 1024–65535.");
    }
}

public sealed record ShareUsbRuntimeStatus(int ProcessId, int Port, bool SharingReady, string Message, DateTimeOffset UpdatedAt);
