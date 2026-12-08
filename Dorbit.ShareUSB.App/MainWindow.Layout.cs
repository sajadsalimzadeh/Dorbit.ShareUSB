using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Dorbit.ShareUSB.App;

public sealed partial class MainWindow
{
    private readonly TextBlock sharedCount = Label("0 devices"), connectionCount = Label("0 devices"), latestActivity = Label("Ready");
    private readonly Border serviceIndicator = new();
    private static readonly IBrush Surface = new SolidColorBrush(Color.Parse("#111D30"));

    private void BuildLayout()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 18) };
        header.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children =
        { AppAssets.BrandMark(36), new TextBlock { Text = "Dorbit", FontSize = 24, FontWeight = FontWeight.Bold },
          new TextBlock { Text = "ShareUSB", FontSize = 24, Foreground = Brushes.LightSlateGray } } });
        Grid.SetColumn(serviceIndicator, 1); header.Children.Add(serviceIndicator); SetServiceStatus("Starting internal service…");

        var share = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Margin = new Thickness(0, 18, 0, 0) };
        var toolbar = Toolbar("Shared devices", sharedCount,
            ActionButton("play", "Resume sharing", EnableSharing, true),
            ActionButton("pause", "Pause sharing", async () => { sharingEnabled = false; registry.SetBackendReady(false); SaveSettings(); await RenderShares(); Write("USB sharing paused. The catalogue remains available."); }, true),
            ActionButton("plus", "Add USB device", ShowAddDevice, true));
        share.Children.Add(toolbar);
        var shareHeader = TableHeader("Device", "Access", "Status", "Actions", "*,170,130,170");
        Grid.SetRow(shareHeader, 1); share.Children.Add(shareHeader);
        var shareScroll = new ScrollViewer { Content = sharedPanel, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetRow(shareScroll, 2); share.Children.Add(shareScroll);

        var remote = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), Margin = new Thickness(0, 18, 0, 0) };
        var connectForm = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 20) };
        var urlRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        address.Watermark = "https://hub.example.com/tunnels/HASH/";
        urlRow.Children.Add(address);
        var load = ActionButton("refresh", "Load devices", Discover, true); Grid.SetColumn(load, 1); urlRow.Children.Add(load);
        var deviceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        remoteDevices.MinWidth = 0; deviceRow.Children.Add(remoteDevices);
        var connect = ActionButton("network", "Connect device", Connect, true); Grid.SetColumn(connect, 1); deviceRow.Children.Add(connect);
        connectForm.Children.Add(Field("Remote service address", urlRow)); connectForm.Children.Add(deviceRow);
        remote.Children.Add(connectForm);
        var receiverToolbar = Toolbar("Remote connections", connectionCount); Grid.SetRow(receiverToolbar, 1); remote.Children.Add(receiverToolbar);
        var receiverHeader = TableHeader("Device", "Remote endpoint", "Status", "Actions", "2*,2*,2*,120"); Grid.SetRow(receiverHeader, 2); remote.Children.Add(receiverHeader);
        var receiverScroll = new ScrollViewer { Content = sessionsPanel }; Grid.SetRow(receiverScroll, 3); remote.Children.Add(receiverScroll);

        var settings = new StackPanel { Spacing = 14, Margin = new Thickness(0, 18) };
        settings.Children.Add(Card("Local service", serviceStatus, Field("Local service BASE_URL", localAddress),
            Row(Field("Shared service port", servicePort), ActionButton("refresh", "Save and restart", () => RestartService(), true)), allowLan,
            Label("All shared devices use this one port. Loopback is sufficient for Hub publishing.")));
        settings.Children.Add(Card("Windows startup", startup,
            Row(ActionButton("check", "Apply startup setting", ApplyStartup, true), ActionButton("play", "Start service", StartWindowsService, true), ActionButton("power", "Stop service", StopWindowsService, true)),
            Label("Runs before sign-in and keeps serving after this window closes. Saved settings and shares are used by the service.")));
        settings.Children.Add(Card("Publish through Hub", Row(Field("Hub server", hub), Field("Hub username", hubUser), Field("Hub password", hubPassword)),
            Row(ActionButton("network", "Publish service", PublishService, true), ActionButton("power", "Stop publishing", StopPublishing, true)), Field("Public service BASE_URL", publicAddress)));
        settings.Children.Add(Card("Windows USB drivers", dependencyStatus, Row(ActionButton("plus", "Install provider driver", () => Install(true), true), ActionButton("plus", "Install client driver", () => Install(false), true),
            ActionButton("refresh", "Check installation", () => { CheckDependencies(); return Task.CompletedTask; }, true))));
        var tabs = new TabControl { ItemsSource = new[] {
            new TabItem { Header = IconLabel("usb", "Share local USB"), Content = share },
            new TabItem { Header = IconLabel("network", "Connect Remote USB"), Content = remote },
            new TabItem { Header = IconLabel("settings", "Settings"), Content = new ScrollViewer { Content = settings } } } };
        var activity = new Expander { Header = IconLabel("activity", "Activity"), Content = log, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 12, 0, 0) };
        var footer = new StackPanel { Spacing = 6, Children = { latestActivity, activity } };
        latestActivity.TextTrimming = TextTrimming.CharacterEllipsis; latestActivity.TextWrapping = TextWrapping.NoWrap;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24) };
        root.Children.Add(header); Grid.SetRow(tabs, 1); root.Children.Add(tabs); Grid.SetRow(footer, 2); root.Children.Add(footer);
        Content = root; RenderConnections();
    }

    private async Task ShowAddDevice()
    {
        localDevices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Refresh to discover connected USB devices" };
        devicePassword = Secret(); devicePassword.MaxLength = 256;
        var dialog = new Window { Icon = AppAssets.WindowIcon, Title = "Add local USB device", Width = 620, Height = 420, MinWidth = 500, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var error = Label("");
        var refresh = Button("Refresh devices", async () => { try { await RefreshDevices(); } catch (Exception e) { error.Text = e.Message; } });
        refresh.Content = IconLabel("refresh", "Refresh devices");
        var add = Button("Add device", async () => { try { await AddShare(); dialog.Close(); } catch (Exception e) { error.Text = e.Message; } });
        add.Content = IconLabel("plus", "Add device");
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 10) }; cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children = {
            DialogHeading("Add local USB device", "plus", "Share a connected device"), Field("Connected USB device", localDevices), refresh, Field("Password · optional", devicePassword), error, Row(add, cancel) } };
        await dialog.ShowDialog(this);
        devicePassword.Text = "";
    }

    private static Grid DialogHeading(string title, string icon, string subtitle)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14, Margin = new Thickness(0, 0, 0, 6) };
        grid.Children.Add(AppAssets.BrandMark(48));
        var copy = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Children = {
            new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold }, IconLabel(icon, subtitle) } };
        Grid.SetColumn(copy, 1); grid.Children.Add(copy); return grid;
    }

    private void SetServiceStatus(string message)
    {
        serviceStatus.Text = message;
        var starting = message.Contains("starting", StringComparison.OrdinalIgnoreCase);
        var stopped = message.Contains("stop", StringComparison.OrdinalIgnoreCase) || message.Contains("not installed", StringComparison.OrdinalIgnoreCase);
        var color = starting ? "#FBBF24" : stopped ? "#FB7185" : "#34D399";
        serviceIndicator.Child = Badge(starting ? "Service starting" : stopped ? "Service stopped" : "Service running", color, "power");
        ToolTip.SetTip(serviceIndicator, message);
    }
    private Button ActionButton(string icon, string label, Func<Task> action, bool showText = false)
    {
        var button = Button(label, action); button.Content = showText ? IconLabel(icon, label) : VectorIcon(icon);
        button.Padding = new Thickness(showText ? 13 : 10, 9); ToolTip.SetTip(button, label); AutomationProperties.SetName(button, label);
        return button;
    }
    private static Grid Toolbar(string title, TextBlock count, params Control[] actions)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        grid.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center, Children = {
            new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold }, count } });
        var buttons = Row(actions); Grid.SetColumn(buttons, 1); grid.Children.Add(buttons); return grid;
    }
    private static Border TableHeader(string a, string b, string c, string d, string columns) => TableRow(Label(a.ToUpperInvariant()), Label(b.ToUpperInvariant()), Label(c.ToUpperInvariant()), Label(d.ToUpperInvariant()), columns, true);
    private static Border TableRow(Control a, Control b, Control c, Control d, string columns, bool header = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 12 };
        var cells = new[] { a, b, c, d };
        for (var index = 0; index < cells.Length; index++) { cells[index].VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(cells[index], index); grid.Children.Add(cells[index]); }
        return new Border { Background = header ? new SolidColorBrush(Color.Parse("#17263C")) : Surface, Padding = new Thickness(16, header ? 12 : 14), Child = grid };
    }
    private static Control DeviceCell(string title, string? id) => new StackPanel { Spacing = 4, Children = {
        new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, Label(id ?? "") } };
    private static Border Badge(string text, string color, string icon)
    {
        var content = IconLabel(icon, text, color);
        return new Border { Background = new SolidColorBrush(Color.Parse(color), .10), BorderBrush = new SolidColorBrush(Color.Parse(color), .20), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 6), HorizontalAlignment = HorizontalAlignment.Left, Child = content };
    }
    private static Control EmptyState(string icon, string title, string subtitle) => new Border { Background = Surface, Padding = new Thickness(28, 48), Child = new StackPanel {
        Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Children = { VectorIcon(icon, "#64748B", 32), new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center }, Label(subtitle) } } };
    private static Grid IconLabel(string icon, string text, string color = "#CBD5E1")
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        grid.Children.Add(VectorIcon(icon, color));
        var label = new TextBlock { Text = text, Foreground = new SolidColorBrush(Color.Parse(color)), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(label, 1); grid.Children.Add(label); return grid;
    }
    private static Control VectorIcon(string name, string color = "#CBD5E1", double size = 18)
    {
        var geometry = name switch {
            "usb" => "M12,3 L12,17 M9,6 L12,3 L15,6 M12,13 L6,10 L6,7 M12,16 L18,12 L18,8 M4,5 L8,5 L8,8 L4,8 Z M16,5 L20,5 L20,8 L16,8 Z M12,17 A2,2 0 1 1 11.99,17",
            "plus" => "M12,5 L12,19 M5,12 L19,12",
            "pause" => "M8,5 L8,19 M16,5 L16,19",
            "play" => "M7,4 L20,12 L7,20 Z",
            "power" => "M12,2 L12,11 M6,5 A9,9 0 1 0 18,5",
            "refresh" => "M20,5 L20,11 L14,11 M20,11 A8,8 0 1 0 19,17",
            "lock" => "M6,10 L18,10 L18,21 L6,21 Z M8,10 L8,6 A4,4 0 0 1 16,6 L16,10 M12,14 L12,17",
            "unlock" => "M6,10 L18,10 L18,21 L6,21 Z M8,10 L8,6 A4,4 0 0 1 16,6 M12,14 L12,17",
            "trash" => "M4,6 L20,6 M9,6 L9,3 L15,3 L15,6 M6,6 L7,21 L17,21 L18,6 M10,10 L10,17 M14,10 L14,17",
            "check" => "M5,12 L10,17 L20,6",
            "network" => "M8,3 L16,3 L16,9 L8,9 Z M12,9 L12,14 M4,14 L20,14 M4,14 L4,18 M20,14 L20,18 M1,18 L7,18 L7,22 L1,22 Z M17,18 L23,18 L23,22 L17,22 Z",
            "settings" => "M12,8 A4,4 0 1 0 12.01,8 M12,2 L15,5 L19,5 L19,9 L22,12 L19,15 L19,19 L15,19 L12,22 L9,19 L5,19 L5,15 L2,12 L5,9 L5,5 L9,5 Z",
            _ => "M2,12 L6,12 L9,4 L14,20 L18,12 L22,12" };
        return new Viewbox { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, Child = new Canvas { Width = 24, Height = 24, Children = {
            new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(geometry), Stroke = new SolidColorBrush(Color.Parse(color)), StrokeThickness = 1.7, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round } } } };
    }
}
