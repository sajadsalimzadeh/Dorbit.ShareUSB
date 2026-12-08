using Dorbit.ShareUSB.Core.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace Dorbit.ShareUSB.Core;

public static class ShareUsbWindowsService
{
    public const string Name = "Dorbit.ShareUSB";
    public static WindowsServicePlan Plan(string directory) => new(Name, Path.Combine(directory, "bin", "Dorbit.ShareUSB.exe"),
        ["--windows-service", "--data-dir", directory], "Dorbit shared USB service and Hub publisher; runs before user sign-in.");
    public static async Task InstallAsync(string directory, CancellationToken ct)
    {
        WindowsServices.RequireAdministrator();
        var source = WindowsServices.CurrentSingleFile("Dorbit.ShareUSB.exe");
        SecureConfiguration.EnsurePrivateDirectory(directory);
        await WindowsServices.InstallAsync(Plan(directory), source, ct);
    }
    public static async Task RunAsync(string directory, bool windowsService, CancellationToken ct = default)
    {
        if (windowsService && !OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows service mode requires Windows.");
        var builder = Host.CreateApplicationBuilder();
        if (windowsService && OperatingSystem.IsWindows())
        {
            builder.Services.AddWindowsService(o => o.ServiceName = Name);
            builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Information);
        }
        builder.Services.AddSingleton(new ShareUsbRuntime(directory)); builder.Services.AddHostedService<Worker>();
        using var host = builder.Build(); await host.RunAsync(ct);
    }
    private sealed class Worker(ShareUsbRuntime runtime, ILogger<Worker> logger) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            string? last = null;
            runtime.StatusChanged += status => { if (last == status.Message) return; last = status.Message; logger.LogInformation("{ShareUsbStatus}", status.Message); };
            return runtime.RunAsync(stoppingToken);
        }
    }
}
