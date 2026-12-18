using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Presentation;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

public partial class MainWindow
{
    private static string? _previews;

    [STAThread]
    public static void Main(string[] args)
    {
        // Load resources and arrange content in memory only. Do not start the app
        // or show a window. All external service implementations are test doubles.
        if (args.Length != 0) _previews = Directory.CreateDirectory(args[0]).FullName;
        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        string root = Path.Combine(Path.GetTempPath(), "MiracastSetupSmoke-" + Guid.NewGuid().ToString("N"));
        var service = new SettingsService(root);
        var pairingId = Guid.NewGuid();
        var key = TriggerKey.Load(root, pairingId);
        Check(key.Length == 64 && key == TriggerKey.Load(root, pairingId), "DPAPI pairing key survives reload");
        Check(key != TriggerKey.Load(root, Guid.NewGuid()), "different TVs have different keys");
        var saved = new AppSettings { AutoStartListeners = false, TvProfiles = [new TvProfile
        {
            AdbSerial = ProcessRunner.Serial, AndroidTriggerKeyCodes = "193,194", UdpPort = 8890,
            WindowsProjectionDeviceName = "Living room", EnableFastReconnect = true
        }] };
        service.Save(saved);
        var restored = new MainWindow(service.Load(), service) { SkipStartupDiscovery = true };
        Check(restored.Icon is BitmapFrame { Decoder: IconBitmapDecoder icons } &&
            new[] {16, 24, 32, 40, 48, 64, 256}.All(size => icons.Frames.Any(f =>
                f.PixelWidth == size && f.PixelHeight == size)), "window loads the multi-size Windows icon");
        Check(restored.RemoteBindingsList.Items.Cast<RemoteBindingRow>().Select(r => r.Code).SequenceEqual([193, 194]),
            "both saved remote buttons are shown on cold launch without discovery");
        Check(restored.FastReconnectCheck.IsChecked == true, "saved TV preferences are restored");
        restored.Snapshot("saved-buttons");
        restored.StartInBackground();
        Check(!restored.IsVisible && restored._windowsListener.RunningCount == 1 && ProcessRunner.Calls.Count == 0,
            "sign-in starts listeners without opening the window or contacting ADB");
        restored.Window_Loaded(restored, new RoutedEventArgs());
        Check(restored._windowsListener.RunningCount == 1 && !restored.AutoStartListenersCheck.IsChecked!.Value,
            "showing the tray window keeps the listener and separate manual preference");
        ProcessRunner.Devices = "";
        ProcessRunner.RestoreOnConnect = true;
        restored.RefreshAfterTray();
        Check(ProcessRunner.Calls.Count(c => c == "connect " + ProcessRunner.Serial) == 1 &&
            restored.AdbDiscoveryStatus.Text.Contains("Found 1 Android TV") && restored.RemoteBindingsList.Items.Count == 2,
            "saved TV reconnects after reboot without mDNS and still shows both buttons");
        restored.RefreshAfterTray();
        Check(ProcessRunner.Calls.Count(c => c == "connect " + ProcessRunner.Serial) == 1,
            "already connected devices are not reconnected");
        ProcessRunner.Devices = ProcessRunner.Serial + " unauthorized";
        restored.RefreshAfterTray();
        Check(ProcessRunner.Calls.Count(c => c == "connect " + ProcessRunner.Serial) == 1,
            "unauthorized devices require approval on TV");
        ProcessRunner.Devices = ProcessRunner.Serial + " offline";
        restored.RefreshAfterTray();
        Check(ProcessRunner.Calls.Count(c => c == "connect " + ProcessRunner.Serial) == 2 &&
            restored.Settings.TvProfiles.Count == 1 && service.Load().TvProfiles.Single().EnableFastReconnect,
            "offline transport recovers without a duplicate or lost preferences");
        ProcessRunner.RestoreOnConnect = false;
        ProcessRunner.Calls.Clear();
        restored.StopAllListeners();
        foreach (var name in new[] { "settings.json", "settings.json.bak" }) File.Delete(Path.Combine(root, name));
        var view = new MainWindow(new AppSettings(), service);
        view.ExerciseWizard();
        var existing = new MainWindow(service.Load(), service);
        existing.Window_Loaded(existing, new RoutedEventArgs());
        Check(existing.Setup.Visibility == Visibility.Collapsed, "configured profiles start in the workspace");
        existing.QuickSetup_Click(existing, new RoutedEventArgs());
        Check(existing._step == SetupStep.Tools && existing.Setup.Visibility == Visibility.Visible, "add another TV");
        existing.AdvanceTo(SetupStep.Debugging);
        existing.AdvanceTo(SetupStep.Connect);
        Check(string.IsNullOrEmpty(existing.Setup.Endpoint.Text), "saved TV is not preselected for a second setup");
        existing.LeaveSetup();
        Check(existing.Settings.TvProfiles.Count == 1, "skip keeps the existing profile");
        ProcessRunner.Devices += "\n192.0.2.2:5555 device model:Second_TV";
        existing.QuickSetup_Click(existing, new RoutedEventArgs());
        existing.AdvanceTo(SetupStep.Debugging);
        existing.AdvanceTo(SetupStep.Connect);
        existing.Setup.Endpoint.Text = "192.0.2.2:5555";
        existing.AdvanceTo(SetupStep.Install);
        Check(existing._installed && existing._setupProfile is { AdbSerial: "192.0.2.2:5555", UdpPort: not 8890 },
            "second TV gets a separate port and detects its existing installation");
        ProcessRunner.InstallFailed = true;
        existing.AdvanceTo(SetupStep.Install, true);
        Check(existing.Setup.Status.Text.Contains("Installation was not confirmed"), "old package cannot mask failed update");
        int calls = ProcessRunner.Calls.Count;
        existing.AdvanceTo(SetupStep.Access);
        Check(ProcessRunner.Calls.Count == calls, "continue without reinstalling");
        existing.LeaveSetup();
        var profiles = service.Load().TvProfiles;
        Check(profiles.Count == 2 && profiles.Single(tv => tv.AdbSerial == ProcessRunner.Serial) is
            { UdpPort: 8890, AndroidTriggerKeyCodes: "193", WindowsProjectionDeviceName: "Living room" },
            "first TV settings intact after adding another TV");
        foreach (var name in new[] { "settings.json", "settings.json.bak" }) File.Delete(Path.Combine(root, name));
        foreach (var file in Directory.EnumerateFiles(root, "pairing-*.bin")) File.Delete(file);
        Directory.Delete(root);
    }

    private static void Check(bool success, string title)
    {
        if (!success) throw new InvalidOperationException(title);
        Console.WriteLine("PASS " + title);
    }

    private void AdvanceTo(SetupStep expected, bool alternative = false)
    {
        var task = RunSetupAsync(alternative ? AlternativeAsync : AdvanceAsync);
        if (!task.IsCompleted) throw new InvalidOperationException("Unexpected pending external operation.");
        task.GetAwaiter().GetResult();
        Check(_step == expected && !_setupBusy && Setup.Next.IsEnabled,
            $"expected {expected}, reached {_step} {Setup.Status.Text}");
    }

    private void ExerciseWizard()
    {
        AdbToolManager.Missing = true;
        Window_Loaded(this, new RoutedEventArgs());
        Check(Setup.Visibility == Visibility.Visible && Setup.Build.Visibility == Visibility.Collapsed &&
            Workspace.Visibility == Visibility.Collapsed && ProcessRunner.Calls.Count == 0, "fresh startup performs no ADB actions");
        Snapshot("setup");
        Snapshot("compact", 634, 381);
        _setupApk = null;
        ShowStep(SetupStep.Tools);
        Check(Setup.Build.Visibility == Visibility.Visible && Setup.Next.Content.ToString() == "Choose a signed APK…" &&
              ProcessRunner.Calls.Count == 0, "missing APK offers file selection and local build without running tools");
        Snapshot("missing-apk");
        LeaveSetup();
        Check(Workspace.Visibility == Visibility.Visible && LoginStartup.Writes == 0, "skip before discovery");
        Snapshot("empty");
        Snapshot("empty-small", 634, 381);
        SectionNavigation.SelectedIndex = 1;
        Snapshot("projection-empty", 800, 540);
        Check(StopListenerButton.Visibility == Visibility.Collapsed && !StartListenerButton.IsEnabled &&
              OpenDevicesButton.Visibility == Visibility.Visible, "no listener controls available without a TV");
        SectionNavigation.SelectedIndex = 0;
        QuickSetup_Click(this, new RoutedEventArgs());
        AdvanceTo(SetupStep.Debugging);
        Setup.Back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(_step == SetupStep.Tools && !AdbToolManager.Missing, "back refreshes available tools");
        AdvanceTo(SetupStep.Debugging);
        AdvanceTo(SetupStep.Connect);
        Snapshot("connect");
        Setup.Pair.IsExpanded = true;
        Setup.Code.Text = "12";
        AdvanceTo(SetupStep.Connect);
        Snapshot("pair-error", 800, 540);
        Snapshot("pair-small", 634, 381);
        Check(IsInView(Setup.Code, Setup.Page) && IsInView(Setup.PairAddress, Setup.Page),
            "compact layout keeps both pairing inputs visible after validation");
        Check(_settings.TvProfiles.Count == 0, "incomplete pairing does not create profiles");
        Setup.PairAddress.Text = Setup.Endpoint.Text;
        Setup.Code.Text = "123456";
        AdvanceTo(SetupStep.Connect);
        Check(Setup.Status.Text.Contains("different") && !ProcessRunner.Calls.Any(call => call.StartsWith("pair ")),
            "same pairing and connection address rejected before pairing");
        Setup.Pair.IsExpanded = false;
        ProcessRunner.Offline = true;
        AdvanceTo(SetupStep.Connect);
        ProcessRunner.Offline = false;
        AdvanceTo(SetupStep.Install);
        Check(_settings.TvProfiles.Count == 1 && !_installed, "TV verified before install");
        Setup.Skip.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(AndroidKeyCodesBox.Text.Length == 0 && RemoteBindingsList.Items.Count == 0, "skipping before capture hides placeholder keys in Devices");
        QuickSetup_Click(this, new RoutedEventArgs());
        AdvanceTo(SetupStep.Debugging);
        AdvanceTo(SetupStep.Connect);
        Setup.Endpoint.Text = ProcessRunner.Serial;
        AdvanceTo(SetupStep.Install);
        Check(_settings.TvProfiles.Count == 1 && NeedsFirstButton && _settingsService.Load().TvProfiles.Single().PendingRemoteSetup,
            "reopening a partial setup does not treat placeholder buttons as saved bindings");
        StyledConfirmation.Confirm = false;
        AdvanceTo(SetupStep.Install);
        StyledConfirmation.Confirm = true;
        ApkSignatureService.Package = "com.example.wrong";
        AdvanceTo(SetupStep.Install);
        Check(!ProcessRunner.Installed, "cancel and wrong package block installation");
        ApkSignatureService.Package = RemoteKeySafety.CompanionPackage;
        AdvanceTo(SetupStep.Access);
        Snapshot("access");
        AdvanceTo(SetupStep.Verify);
        AdvanceTo(SetupStep.Verify);
        Check(Setup.Status.Text.StartsWith("Permission missing") && Setup.Intro.Text.Contains("Services"),
            "disabled permission shows where to find the service");
        Setup.Back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(_step == SetupStep.Access, "back from verification returns to access");
        AdvanceTo(SetupStep.Verify);
        ProcessRunner.Access = true;
        AdvanceTo(SetupStep.Remote);
        Check(Setup.Alternative.Visibility == Visibility.Collapsed, "unfinished setup never offers to keep default keys");
        Snapshot("remote");
        ProcessRunner.Mixed = true;
        AdvanceTo(SetupStep.Remote);
        Check(Setup.Title.Text == "Choose a remote button" && Setup.Next.Content.ToString() == "Start capture" &&
            Setup.Status.Text.StartsWith("Detected different"), "failed capture restores retry action and feedback");
        ProcessRunner.Mixed = false;
        AdvanceTo(SetupStep.Sync);
        Check(!ProcessRunner.Calls.Any(c => c.Contains(".CONFIGURE")), "install and capture do not sync");
        Snapshot("sync");
        Check(Setup.KeySummary.Text == "Button 6" && Setup.Receiver.Items.Count == 1 &&
            Setup.Receiver.Text == "com.xiaomi.mitv.smartshare", "readable binding and receiver without system services or store");
        Setup.Receiver.Text = "";
        AdvanceTo(SetupStep.Sync, true);
        Check(Setup.Receiver.Text == "com.xiaomi.mitv.smartshare" && !ProcessRunner.Calls.Any(c => c.Contains(".CONFIGURE")),
            "detecting the app only updates the choice");
        Setup.Port.Text = "8888";
        AdvanceTo(SetupStep.Sync);
        Snapshot("network-error");
        Snapshot("network-small", 634, 381);
        Check(IsInView(Setup.Port, Setup.Page), "invalid port remains visible in compact setup");
        Setup.Port.Text = "8890";
        AdvanceTo(SetupStep.Sync);
        Check(_settingsService.Load().TvProfiles.Single().UdpPort != 8890, "missing ACK keeps persisted settings");
        ProcessRunner.Ack = true;
        AdvanceTo(SetupStep.Receiver);
        Check(_settingsService.Load().TvProfiles.Single() is { UdpPort: 8890, AndroidTriggerKeyCodes: "193", PendingRemoteSetup: false },
            "first capture replaces defaults after ACK");
        AdvanceTo(SetupStep.Search);
        WindowsListenerService.Ambiguous = true;
        AdvanceTo(SetupStep.Display);
        Setup.Displays.SelectedIndex = 0;
        AdvanceTo(SetupStep.Display);
        Snapshot("display-error");
        WindowsListenerService.Ambiguous = false;
        AdvanceTo(SetupStep.Display, true);
        Setup.Displays.SelectedIndex = 0;
        AdvanceTo(SetupStep.Listen);
        Setup.Back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(_step == SetupStep.Display && Setup.Displays.SelectedIndex == 0 && _windowsListener.RunningCount == 0,
            "back from listener keeps display selection without starting anything");
        AdvanceTo(SetupStep.Listen);
        AdvanceTo(SetupStep.Startup);
        Snapshot("startup");
        Check(!LoginStartup.Enabled() && LoginStartup.Writes == 0, "no implicit sign-in changes");
        Setup.Login.IsChecked = true;
        Setup.Listeners.IsChecked = false;
        AdvanceTo(SetupStep.Complete);
        Check(LoginStartup.Enabled() && !_settingsService.Load().AutoStartListeners, "startup and listener options independent");
        Snapshot("complete");
        Check(Setup.Intro.Text.Contains("Button 6") && Setup.Intro.Text.Contains("Living room"),
            "finish identifies the configured button and target");
        AdvanceTo(SetupStep.Complete);
        Check(Workspace.Visibility == Visibility.Visible, "finish returns to workspace");
        Check(StartListenerButton.Visibility == Visibility.Collapsed && StopListenerButton.Visibility == Visibility.Visible &&
              StopListenerButton.IsEnabled, "active listener shows one stop action");
        Check(RemoteLabel(193) == "Button 6" && RemoteLabel(22) == "D-pad right" && RemoteLabel(500) == "Remote button",
            "readable key labels with a neutral fallback");
        foreach (int i in new[] { 0, 1, 2, 3 })
        {
            SectionNavigation.SelectedIndex = i;
            Snapshot("workspace-" + i);
            Snapshot("small-" + i, 634, 381);
            Check(SectionNavigation.Items.Cast<ListBoxItem>().All(item => IsInView(item, SectionNavigation)), $"all navigation items visible on compact page {i}");
        }
        SectionNavigation.SelectedIndex = 0;
        Snapshot("medium-devices", 938, 620);
        Check(ManualSetup.TranslatePoint(new System.Windows.Point(), Pages).X < RemoteBindingsList.TranslatePoint(new System.Windows.Point(), Pages).X,
            "manual setup sits beside remote buttons when space allows");
        EditProfile.IsExpanded = ApkTools.IsExpanded = true;
        Snapshot("profile-tools");
        EditProfile.IsExpanded = ApkTools.IsExpanded = false;
        Snapshot("compact-devices", 680, 600);
        Check(ManualSetup.TranslatePoint(new System.Windows.Point(), Pages).Y > RemoteBindingsList.TranslatePoint(new System.Windows.Point(), Pages).Y,
            "compact layout prioritizes saved buttons over manual setup");
        NetworkDetails.IsExpanded = true;
        SectionNavigation.SelectedIndex = 1;
        Snapshot("advanced-network", 1124, 850);
        Check(!IsVisible && new System.Windows.Interop.WindowInteropHelper(this).Handle == IntPtr.Zero,
            "no window handle was created");
    }

    private static bool IsInView(FrameworkElement child, FrameworkElement viewport)
    {
        var top = child.TranslatePoint(new System.Windows.Point(), viewport).Y;
        return child.ActualHeight > 0 && top >= 0 && top + child.ActualHeight <= viewport.ActualHeight;
    }

    private void Snapshot(string name, int width = 1124, int height = 725)
    {
        var root = (Grid)Content;
        var size = new System.Windows.Size(width, height);
        for (int i = 0; i < 3; i++)
        {
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
        if (Setup.Visibility == Visibility.Visible)
            Check(Setup.Next.ActualWidth > 200 && Setup.Next.ActualHeight >= 36 &&
                  Setup.Next.TranslatePoint(new System.Windows.Point(), root).Y + Setup.Next.ActualHeight <= height,
                  name + " primary action fits");
        if (_previews == null) return;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(_previews, name + ".png"));
        png.Save(file);
    }
}
