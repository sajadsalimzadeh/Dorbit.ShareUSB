using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Dorbit.ShareUSB.Core.Network;
using Dorbit.ShareUSB.Core;
using Dorbit.ShareUSB.Core.Platform;
using System.Net;

namespace Dorbit.ShareUSB.App;

public sealed partial class MainWindow : Window
{
    private readonly TextBox servicePort = Input("4000"), localAddress = ReadOnly(), publicAddress = ReadOnly();
    private readonly CheckBox allowLan = new() { Content = "Allow direct LAN access on this same port" };
    private readonly TextBox hub = Input("https://hub.example.com"), hubUser = Input(), hubPassword = Secret();
    private TextBox devicePassword = Secret();
    private readonly TextBox address = Input("http://127.0.0.1:4000/");
    private readonly CheckBox startup = new() { Content = "Run sharing before sign-in (Windows service)" };
    private ComboBox localDevices = new() { MinWidth = 390, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox remoteDevices = new() { MinWidth = 450, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock serviceStatus = Label("Starting the internal service…"), dependencyStatus = Label("");
    private readonly StackPanel sharedPanel = new() { Spacing = 1 }, sessionsPanel = new() { Spacing = 1 };
    private readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, Height = 140, TextWrapping = TextWrapping.Wrap };
    private readonly List<RunningSession> sessions = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim serviceGate = new(1);
    private readonly SharedDeviceRegistry registry;
    private readonly string settingsPath;
    private readonly string dataDirectory;
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private ShareUsbSettings savedSettings = new();
    private bool serviceManaged, sharingEnabled = true, publishEnabled, refreshing;
    private ShareUsbService? service;
    private RunningSession? hubSession;
    private bool closing;

    public MainWindow(string? dataDirectory = null, int? initialPort = null)
    {
        var directory = ShareUsbSettings.ResolveDirectory(dataDirectory);
        this.dataDirectory = directory;
        settingsPath = Path.Combine(directory, "settings.json");
        registry = new SharedDeviceRegistry(Path.Combine(directory, "shares.json"), backendReady: false);
        registry.Changed += () => Dispatcher.UIThread.Post(() => _ = RenderShares());
        Icon = AppAssets.WindowIcon; Title = "Dorbit · ShareUSB"; Width = 1120; Height = 780; MinWidth = 860; MinHeight = 620;
        hub.MinWidth = 300; Background = new SolidColorBrush(Color.Parse("#0B1220"));
        BuildLayout();
        RestoreSettings(); CheckDependencies(); _ = RenderShares();
        startup.IsEnabled = IsMachineProfile;
        startup.IsChecked = IsMachineProfile && WindowsServices.Installed(ShareUsbWindowsService.Name);
        statusTimer.Tick += async (_, _) => { if (serviceManaged) await RefreshBackgroundStatus(); };
        Opened += async (_, _) =>
        {
            try
            {
                serviceManaged = IsMachineProfile && WindowsServices.Installed(ShareUsbWindowsService.Name);
                if (serviceManaged) { await RefreshBackgroundStatus(); statusTimer.Start(); return; }
                await RestartService(initialPort);
                if (sharingEnabled && OperatingSystem.IsWindows() && NativeTools.Find("usbipd") is not null && await BackendProtection.IsProtectedAsync(lifetime.Token))
                    registry.SetBackendReady(true);
                else if (registry.List().Length > 0) Write("Saved shares loaded. Click Enable / resume sharing to prepare the USB backend.");
            }
            catch (Exception e) when (e is not OutOfMemoryException) { SetServiceStatus(service is null ? "Service stopped · check Activity and Settings" : "Service running · check Activity for details"); Write(e.Message); }
        };
        Closing += async (_, e) =>
        {
            if (closing) return;
            e.Cancel = true; IsEnabled = false; statusTimer.Stop(); await lifetime.CancelAsync(); registry.DisconnectAll();
            await Task.WhenAll(sessions.ToArray().Select(s => s.StopAsync()));
            await serviceGate.WaitAsync();
            try { if (service is not null) await service.DisposeAsync(); service = null; }
            finally { serviceGate.Release(); }
            closing = true; Close();
        };
    }
    private async Task RestartService(int? initialPort = null)
    {
        var port = initialPort ?? (int.TryParse(servicePort.Text, out var parsed) && parsed is >= 1024 and <= 65535 ? parsed : throw new ArgumentException("Service port must be 1024–65535."));
        if (serviceManaged) { SaveSettings(); Write("Windows service settings saved; the background service will apply them automatically."); return; }
        await serviceGate.WaitAsync(lifetime.Token);
        try
        {
            if (hubSession is not null) { await hubSession.StopAsync(); hubSession = null; publicAddress.Text = ""; }
            if (service is not null) { await service.DisposeAsync(); service = null; }
            localAddress.Text = ""; SetServiceStatus("Starting internal service…");
            service = await ShareUsbService.StartAsync(registry, port, allowLan.IsChecked == true, lifetime.Token);
            servicePort.Text = service.Address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            localAddress.Text = $"http://127.0.0.1:{service.Address.Port}/";
            SetServiceStatus($"Service listening on port {service.Address.Port} · {(allowLan.IsChecked == true ? "LAN and loopback" : "loopback / Hub mode")}");
            SaveSettings(); Write($"Internal service started: {localAddress.Text}");
        }
        catch { SetServiceStatus("Service stopped · choose an available port in Settings"); throw; }
        finally { serviceGate.Release(); }
        if (publishEnabled && hubSession is null) await PublishService();
    }
    private void CheckDependencies() => dependencyStatus.Text = !OperatingSystem.IsWindows()
        ? "The service and interface are cross-platform. USB driver operations currently require Windows."
        : $"Provider: {(NativeTools.Find("usbipd") is null ? "not installed" : "installed")}     Client: {(NativeTools.Find("usbip") is null ? "not installed" : "installed")}";
    private async Task Install(bool provider)
    {
        if (await Confirm("Install USB driver", provider
            ? "Install bundled usbipd-win 5.3.0? The vendor installer adds a service and a LAN firewall rule. Hub mode needs no inbound firewall opening."
            : "Install bundled USBip 0.9.8.1 and its signed virtual USB driver? USB hubs may restart briefly. The vendor installer shows its license and installation prompts."))
        { await DependencyInstaller.InstallAsync(provider); CheckDependencies(); Write("Installer finished. Restart if requested by the installer."); }
    }
    private async Task<bool> EnsureDependency(bool provider)
    {
        var tool = provider ? "usbipd" : "usbip"; if (NativeTools.Find(tool) is not null) return true;
        await Install(provider); if (NativeTools.Find(tool) is not null) return true;
        Write($"{tool} is not available. Complete installation and restart if requested, then retry."); return false;
    }
    private async Task<bool> PrepareBackend()
    {
        RequireWindows(); if (!await EnsureDependency(true)) return false;
        if (!await BackendProtection.IsProtectedAsync(lifetime.Token) && !await Confirm("Protect USB backend",
            "The native USB/IP service has no passwords. Allow Dorbit to block external access to raw TCP port 3240, preserving loopback forwarding? Raw USB/IP access from the LAN is also blocked. No incoming port is opened.")) return false;
        await BackendProtection.EnsureAsync(lifetime.Token); return true;
    }
    private async Task RefreshDevices()
    {
        RequireWindows(); if (!await EnsureDependency(true)) return;
        var devices = await NativeTools.ListAsync(lifetime.Token);
        localDevices.ItemsSource = devices.Select(d => new DeviceChoice(d)).ToArray(); localDevices.SelectedIndex = devices.Count > 0 ? 0 : -1;
        Write($"Found {devices.Count} local USB devices.");
    }
    private async Task AddShare()
    {
        var selected = (localDevices.SelectedItem as DeviceChoice)?.Device ?? throw new InvalidOperationException("Refresh and select a local USB device first.");
        var credentials = new DeviceCredentials(devicePassword.Text);
        registry.Reload();
        if (registry.List().Any(d => d.Id == selected.BusId)) throw new InvalidOperationException("Already shared. Use Edit credentials in its row.");
        if (!await PrepareBackend()) return;
        await NativeTools.RunAsync("usbipd", ["bind", "--busid", selected.BusId], lifetime.Token);
        registry.Add(selected, credentials); registry.SetBackendReady(true); sharingEnabled = true; SaveSettings(); devicePassword.Text = "";
        Write($"Added {selected.BusId} to the shared list on service port {service?.Address.Port}.");
    }
    private async Task EnableSharing()
    {
        if (!await PrepareBackend()) return;
        registry.Reload();
        var present = (await NativeTools.ListAsync(lifetime.Token)).Select(d => d.BusId).ToHashSet(StringComparer.Ordinal);
        foreach (var device in registry.List().Where(d => present.Contains(d.Id)))
            await NativeTools.RunAsync("usbipd", ["bind", "--busid", device.Id], lifetime.Token);
        registry.SetBackendReady(true); sharingEnabled = true; SaveSettings(); Write("USB sharing enabled. Saved devices that are physically connected are prepared.");
    }
    private async Task RenderShares()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
        var devices = registry.List();
        if (serviceManaged) devices = devices.Select(d => d with { Available = false, Connected = false }).ToArray();
        if (serviceManaged && WindowsServices.Running(ShareUsbWindowsService.Name))
        {
            var status = SecureConfiguration.Read<ShareUsbRuntimeStatus>(Path.Combine(dataDirectory, "status.json"));
            if (status is { Port: > 0 })
                try { devices = (await SharedServiceClient.DiscoverAsync(new Uri($"http://127.0.0.1:{status.Port}/"), lifetime.Token)).ToArray(); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        }
        sharedPanel.Children.Clear();
        sharedCount.Text = $"{devices.Length} device{(devices.Length == 1 ? "" : "s")}";
        if (devices.Length == 0) { sharedPanel.Children.Add(EmptyState("usb", "No shared devices", "Add a USB device to make it available from this service.")); return; }
        foreach (var device in devices)
        {
            var state = !device.Available ? "Paused" : device.Connected ? "In use" : "Ready";
            sharedPanel.Children.Add(TableRow(DeviceCell(device.Description, device.Id),
                IconLabel(device.RequiresAuthentication ? "lock" : "unlock", device.RequiresAuthentication ? "Protected" : "No password"),
                Badge(state, !device.Available ? "#FBBF24" : device.Connected ? "#60A5FA" : "#34D399", !device.Available ? "pause" : "check"),
                Row(ActionButton(device.Paused ? "play" : "pause", device.Paused ? "Resume device" : "Pause device", () => ToggleShare(device)),
                    ActionButton("lock", "Change password", () => EditCredentials(device)),
                    ActionButton("trash", "Remove device", () => { registry.Reload(); registry.Remove(device.Id); Write($"Removed {device.Id} from sharing."); return Task.CompletedTask; })), "*,170,130,170"));
        }
        }
        finally { refreshing = false; }
    }
    private async Task ToggleShare(SharedUsbDevice device)
    {
        registry.Reload();
        registry.SetPaused(device.Id, !device.Paused);
        await RenderShares();
        Write(device.Paused ? $"Resumed {device.Id}. Global sharing must also be enabled to accept connections."
            : $"Paused {device.Id}; its consumer is disconnected. Other shares remain available.");
    }
    private async Task EditCredentials(SharedUsbDevice device)
    {
        var password = Secret(); var error = Label("");
        var dialog = new Window { Icon = AppAssets.WindowIcon, Title = $"Password · {device.Id}", Width = 560, Height = 365, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var save = new Button { Content = "Save password", Padding = new Thickness(16, 10) }; var cancel = new Button { Content = "Cancel", Padding = new Thickness(16, 10) };
        save.Click += (_, _) =>
        {
            try { var credentials = new DeviceCredentials(password.Text); registry.Reload(); registry.ChangeCredentials(device.Id, credentials); dialog.Close(); }
            catch (ArgumentException e) { error.Text = e.Message; }
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children = { DialogHeading("Change device password", "lock", device.Id), Label("Enter a new password, or leave empty to remove authentication. Saving disconnects the current consumer."),
            Field("New device password", password), error, Row(save, cancel) } };
        await dialog.ShowDialog(this);
    }
    private async Task PublishService()
    {
        if (service is null && !serviceManaged) throw new InvalidOperationException("Start the internal service in Settings first.");
        if (hubSession is { Task.IsCompleted: false }) throw new InvalidOperationException("This service is already published. Stop its active connection first.");
        var uri = ParseAddress(hub.Text);
        var password = HubPassword();
        if (string.IsNullOrWhiteSpace(hubUser.Text) || string.IsNullOrEmpty(password)) throw new ArgumentException("Hub username and password are required.");
        publishEnabled = true; SaveSettings();
        if (serviceManaged) { Write("Background Hub publishing enabled."); return; }
        var session = AddSession("hub", "Hub · entire ShareUSB service"); hubSession = session;
        var provider = new ProviderAgent(uri, hubUser.Text!, password, service!.Address.Port)
        {
            StatusChanged = text =>
            {
                Update(session, text);
                if (text.StartsWith("BASE_URL: ", StringComparison.Ordinal)) Dispatcher.UIThread.Post(() => { session.Address.Text = text[10..]; publicAddress.Text = text[10..]; });
            }
        };
        session.Task = provider.RunAsync(session.Stop.Token); Observe(session); SaveSettings(); await Task.CompletedTask;
    }
    private async Task Discover()
    {
        var uri = ParseAddress(address.Text);
        var devices = await SharedServiceClient.DiscoverAsync(uri, lifetime.Token);
        remoteDevices.ItemsSource = devices.Select(d => new RemoteChoice(d)).ToArray(); remoteDevices.SelectedIndex = devices.Count > 0 ? 0 : -1;
        Write($"Loaded {devices.Count} shared device(s) from one service address."); SaveSettings();
    }
    private async Task Connect()
    {
        RequireWindows();
        var uri = ParseAddress(address.Text);
        var device = (remoteDevices.SelectedItem as RemoteChoice)?.Device ?? throw new InvalidOperationException("Load and select a remote shared device first.");
        var endpoint = SharedServiceClient.ConnectionAddress(uri, device.Id); var key = $"receive:{endpoint}";
        var existing = sessions.FirstOrDefault(s => s.Key == key);
        if (existing is not null) { if (existing.Paused || existing.Task.IsCompleted) await ResumeReceiver(existing); else Write("This device is already connected or reconnecting."); return; }
        string? password = null;
        if (device.RequiresAuthentication)
        {
            string? error = null;
            while (true)
            {
                password = await AskDevicePassword(device, error); if (password is null) return;
                try { await SharedServiceClient.CheckAccessAsync(uri, device.Id, password, lifetime.Token); break; }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { error = "Incorrect password. Try again."; }
            }
        }
        else await SharedServiceClient.CheckAccessAsync(uri, device.Id, null, lifetime.Token);
        if (!await EnsureDependency(false)) return;
        var session = AddSession(key, device.Description); session.DeviceId = device.Id; session.Address.Text = endpoint.ToString();
        session.Receiver = new PausableDeviceConnection(endpoint, device.Id, password);
        session.Receiver.StatusChanged = text => Update(session, text);
        await ResumeReceiver(session); SaveSettings();
    }
    private async Task<string?> AskDevicePassword(SharedUsbDevice device, string? error)
    {
        var password = Secret(); password.MaxLength = 256;
        var dialog = new Window { Icon = AppAssets.WindowIcon, Title = $"Device password · {device.Id}", Width = 500, Height = 340, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var connect = new Button { Content = "Connect", IsDefault = true, Padding = new Thickness(18, 10) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(18, 10) };
        connect.Click += (_, _) => { if (!string.IsNullOrEmpty(password.Text)) dialog.Close(password.Text); };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Opened += (_, _) => password.Focus();
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = { DialogHeading("Enter device password", "lock", device.Id), Label(device.Description), Label(error ?? "This device requires a password."), Field("Password", password), Row(connect, cancel) } };
        return await dialog.ShowDialog<string?>(this);
    }
    private bool IsMachineProfile => OperatingSystem.IsWindows() && Path.GetFullPath(dataDirectory).Equals(Path.GetFullPath(ShareUsbSettings.DefaultDirectory), StringComparison.OrdinalIgnoreCase);
    private string? HubPassword() => !string.IsNullOrEmpty(hubPassword.Text) ? hubPassword.Text
        : savedSettings.ProtectedHubPassword is { } value ? SecureConfiguration.Unprotect(value) : null;
    private async Task StopPublishing()
    {
        publishEnabled = false; SaveSettings();
        if (hubSession is not null) { await hubSession.StopAsync(); hubSession = null; }
        publicAddress.Text = ""; Write("Hub publishing stopped.");
    }
    private async Task ApplyStartup()
    {
        RequireWindows();
        if (!IsMachineProfile) throw new InvalidOperationException("Run the default machine profile to configure Windows startup; custom preview profiles cannot install a service.");
        WindowsServices.RequireAdministrator();
        var enabled = startup.IsChecked == true;
        if (enabled)
        {
            _ = WindowsServices.CurrentSingleFile("Dorbit.ShareUSB.exe");
            registry.Reload();
            if (sharingEnabled && registry.List().Length > 0 && !await PrepareBackend()) { startup.IsChecked = WindowsServices.Installed(ShareUsbWindowsService.Name); return; }
            SaveSettings();
            await serviceGate.WaitAsync(lifetime.Token);
            try
            {
                if (hubSession is not null) { await hubSession.StopAsync(); hubSession = null; }
                if (service is not null) { await service.DisposeAsync(); service = null; }
            }
            finally { serviceGate.Release(); }
            try { await ShareUsbWindowsService.InstallAsync(dataDirectory, lifetime.Token); }
            catch
            {
                serviceManaged = WindowsServices.Installed(ShareUsbWindowsService.Name);
                if (!serviceManaged) await RestartService();
                throw;
            }
            serviceManaged = true; statusTimer.Start(); await RefreshBackgroundStatus();
            Write("Dorbit.ShareUSB installed with Automatic startup. It runs before sign-in and keeps running after the window closes.");
        }
        else
        {
            await WindowsServices.RemoveAsync(ShareUsbWindowsService.Name, lifetime.Token);
            serviceManaged = false; statusTimer.Stop(); await RestartService();
            Write("Startup service removed. Settings and saved shares were preserved; this window now hosts the service.");
        }
    }
    private async Task StartWindowsService()
    {
        if (!IsMachineProfile || !WindowsServices.Installed(ShareUsbWindowsService.Name)) throw new InvalidOperationException("Enable Windows startup first.");
        await WindowsServices.StartAsync(ShareUsbWindowsService.Name, lifetime.Token); serviceManaged = true; statusTimer.Start(); await RefreshBackgroundStatus();
    }
    private async Task StopWindowsService()
    {
        if (!IsMachineProfile) throw new InvalidOperationException("Windows startup belongs to the default machine profile.");
        await WindowsServices.StopAsync(ShareUsbWindowsService.Name, lifetime.Token); await RefreshBackgroundStatus();
    }
    private async Task RefreshBackgroundStatus()
    {
        try
        {
            registry.Reload(); var state = WindowsServices.Status(ShareUsbWindowsService.Name);
            if (state != "Running") { SetServiceStatus($"Windows service: {state ?? "not installed"}"); publicAddress.Text = ""; await RenderShares(); return; }
            var status = SecureConfiguration.Read<ShareUsbRuntimeStatus>(Path.Combine(dataDirectory, "status.json"));
            if (status is null || DateTimeOffset.UtcNow - status.UpdatedAt > TimeSpan.FromSeconds(30)) { SetServiceStatus("Windows service starting…"); return; }
            SetServiceStatus($"Windows service · {status.Message}");
            localAddress.Text = $"http://127.0.0.1:{status.Port}/"; publicAddress.Text = status.PublicAddress ?? "";
            await RenderShares();
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException) { if (!lifetime.IsCancellationRequested) Write(e.Message); }
    }
    private RunningSession AddSession(string key, string title)
    {
        var session = new RunningSession(key, title, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)); sessions.Add(session);
        return session;
    }
    private async Task ResumeReceiver(RunningSession session)
    {
        if (session.Receiver is null) return;
        session.Paused = false;
        await session.Receiver.ResumeAsync(lifetime.Token);
        session.Task = session.Receiver.Completion;
        RenderConnections();
    }
    private void RenderConnections()
    {
        sessionsPanel.Children.Clear();
        var receivers = sessions.Where(s => s.Receiver is not null).ToArray();
        connectionCount.Text = $"{receivers.Length} device{(receivers.Length == 1 ? "" : "s")}";
        if (receivers.Length == 0) { sessionsPanel.Children.Add(EmptyState("network", "No remote connections", "Load a remote service and connect to a device. Paused devices stay in this list.")); return; }
        foreach (var session in receivers)
        {
            var state = session.Paused ? "Paused" : session.Task.IsCompleted ? "Stopped" : session.Status.Text ?? "Connecting…";
            var display = state.StartsWith("Reconnect", StringComparison.Ordinal) ? "Reconnecting…" : state.StartsWith("Stopped", StringComparison.Ordinal) ? "Stopped" : state;
            var badge = Badge(display, session.Paused || display.StartsWith("Reconnect", StringComparison.Ordinal) ? "#FBBF24" : display == "Stopped" ? "#FB7185" : state.StartsWith("Connected", StringComparison.Ordinal) ? "#34D399" : "#60A5FA", session.Paused ? "pause" : "network");
            ToolTip.SetTip(badge, state);
            sessionsPanel.Children.Add(TableRow(DeviceCell(session.Title, session.DeviceId),
                new TextBlock { Text = session.Address.Text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightSlateGray },
                badge,
                Row(ActionButton(session.Paused || session.Task.IsCompleted ? "play" : "pause", session.Paused || session.Task.IsCompleted ? "Resume" : "Pause", async () =>
                {
                    if (session.Paused || session.Task.IsCompleted) await ResumeReceiver(session);
                    else { await session.Receiver!.PauseAsync(); session.Paused = true; RenderConnections(); }
                }), ActionButton("trash", "Remove connection", async () => { await session.StopAsync(); sessions.Remove(session); RenderConnections(); })), "2*,2*,2*,120"));
        }
    }
    private void Update(RunningSession session, string status) { Write(status); Dispatcher.UIThread.Post(() => { session.Status.Text = status; if (session.Receiver is not null) RenderConnections(); }); }
    private async void Observe(RunningSession session)
    {
        try { await session.Task; }
        catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { }
        catch (Exception e) { Write(e.Message); }
        finally { Update(session, "Connection stopped"); }
    }
    private void Write(string text) => Dispatcher.UIThread.Post(() =>
    {
        var value = $"{DateTime.Now:HH:mm:ss}  {text}\n{log.Text}"; log.Text = value[..Math.Min(value.Length, 20000)]; latestActivity.Text = text;
    });
    private Button Button(string label, Func<Task> action)
    {
        var button = new Button { Content = label, Padding = new Thickness(16, 10), HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += async (_, _) => { button.IsEnabled = false; try { await action(); } catch (OperationCanceledException) { } catch (Exception e) { Write(e.Message); } finally { button.IsEnabled = true; } }; return button;
    }
    private async Task<bool> Confirm(string title, string message)
    {
        var dialog = new Window { Icon = AppAssets.WindowIcon, Title = title, Width = 560, Height = 270, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var yes = new Button { Content = "Continue", Padding = new Thickness(20, 10) }; var no = new Button { Content = "Cancel", Padding = new Thickness(20, 10) };
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 24, Children = { Label(message), Row(yes, no) } }; return await dialog.ShowDialog<bool>(this);
    }
    private static TextBlock Label(string text) => new() { Text = text, Foreground = Brushes.LightSlateGray, TextWrapping = TextWrapping.Wrap };
    private static TextBox Input(string text = "") => new() { Text = text, MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static TextBox Secret() => new() { PasswordChar = '●', MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static TextBox ReadOnly() => new() { IsReadOnly = true, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static StackPanel Field(string title, Control input) => new() { Spacing = 7, Children = { Label(title), input } };
    private static WrapPanel Row(params Control[] controls)
    { var row = new WrapPanel { Orientation = Orientation.Horizontal }; foreach (var control in controls) { control.Margin = new Thickness(0, 0, 12, 8); row.Children.Add(control); } return row; }
    private static Border Card(string title, params Control[] children)
    {
        var panel = new StackPanel { Spacing = 12 }; panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold }); foreach (var child in children) panel.Children.Add(child);
        return new Border { Background = new SolidColorBrush(Color.Parse("#132037")), CornerRadius = new CornerRadius(12), Padding = new Thickness(20), Child = panel };
    }
    private static Uri ParseAddress(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ws" or "wss") || uri.UserInfo.Length != 0)
            throw new ArgumentException("Enter an http, https, ws or wss service BASE_URL without embedded credentials."); return uri;
    }
    private static void RequireWindows() { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("USB driver operations currently require Windows."); }
    private void SaveSettings()
    {
        var port = int.TryParse(servicePort.Text, out var value) ? value : throw new ArgumentException("Invalid service port.");
        var protectedPassword = savedSettings.ProtectedHubPassword;
        if (OperatingSystem.IsWindows() && !string.IsNullOrEmpty(hubPassword.Text))
        {
            var same = false;
            if (protectedPassword is not null)
                try { same = SecureConfiguration.Unprotect(protectedPassword) == hubPassword.Text; } catch (System.Security.Cryptography.CryptographicException) { }
            if (!same) protectedPassword = SecureConfiguration.Protect(hubPassword.Text);
        }
        savedSettings = new ShareUsbSettings(port, allowLan.IsChecked == true, sharingEnabled, publishEnabled, hub.Text, hubUser.Text, protectedPassword, address.Text);
        savedSettings.Save(dataDirectory);
    }
    private void RestoreSettings()
    {
        try
        {
            savedSettings = ShareUsbSettings.Load(dataDirectory);
            hub.Text = savedSettings.Hub ?? "https://hub.example.com"; hubUser.Text = savedSettings.User;
            servicePort.Text = savedSettings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            address.Text = savedSettings.Address ?? "http://127.0.0.1:4000/"; allowLan.IsChecked = savedSettings.AllowLan;
            sharingEnabled = savedSettings.SharingEnabled; publishEnabled = savedSettings.HubEnabled;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Write("Settings could not be loaded."); }
    }
    private sealed record DeviceChoice(UsbDevice Device) { public override string ToString() => $"{Device.BusId} · {Device.Description}"; }
    private sealed record RemoteChoice(SharedUsbDevice Device)
    { public override string ToString() => $"{Device.Id} · {Device.Description} · {(Device.Connected ? "in use" : Device.Available ? "ready" : "paused")} · {(Device.RequiresAuthentication ? "password required" : "no password")}"; }
    private sealed class RunningSession(string key, string title, CancellationTokenSource stop)
    {
        public string Title { get; } = title; public string DeviceId { get; set; } = ""; public bool Paused { get; set; }
        public PausableDeviceConnection? Receiver { get; set; }
        public string Key { get; } = key; public CancellationTokenSource Stop { get; } = stop;
        public Task Task { get; set; } = Task.CompletedTask;
        public TextBlock Status { get; } = Label("Connecting…"); public TextBox Address { get; } = ReadOnly();
        public async Task StopAsync() { if (Receiver is not null) { await Receiver.DisposeAsync(); return; } await Stop.CancelAsync(); try { await Task; } catch (Exception e) when (e is not OutOfMemoryException) { } }
    }
}
