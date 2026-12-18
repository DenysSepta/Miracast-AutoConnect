using System.Windows;
using System.Windows.Controls;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Presentation;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

public partial class MainWindow
{
    private readonly Stack<SetupStep> _history = new();
    private SetupStep _step;
    private bool _setupBusy;
    private string? _setupApk;
    private string _setupAdb = "";
    private TvProfile? _setupProfile;
    private string? _setupKeys;
    private string? _setupKeyName;
    private bool NeedsFirstButton => _setupProfile?.PendingRemoteSetup == true;
    private bool _installed;
    private string SetupButtonNames => _setupKeyName != null && _setupKeys != null && !_setupKeys.Contains(',')
        ? _setupKeyName : string.Join(" or ", RemoteBindings.Parse(_setupKeys ?? _setupProfile!.AndroidTriggerKeyCodes)
            .Select(code => RemoteLabel(code, $"Key {code}")));

    private void InitializeSetup()
    {
        Setup.Skip.Click += (_, _) =>
        {
            if (_step == SetupStep.Startup && !_setupBusy) ShowStep(SetupStep.Complete);
            else LeaveSetup();
        };
        Setup.Back.Click += (_, _) =>
        {
            if (!_setupBusy && _history.TryPop(out var previous)) ShowStep(previous);
        };
        Setup.Next.Click += async (_, _) => await RunSetupAsync(AdvanceAsync);
        Setup.Alternative.Click += async (_, _) => await RunSetupAsync(AlternativeAsync);
        Setup.Build.Click += async (_, _) => await RunSetupAsync(BuildCompanionAsync);
    }

    private void ReadLoginPreference()
    {
        try { LoginCheck.IsChecked = LoginStartup.Enabled(); }
        catch (Exception ex)
        {
            LoginCheck.IsEnabled = false;
            PreferencesStatus.Text = $"Could not read Windows startup settings. {ex.Message}";
        }
    }

    private void LoginCheck_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            LoginStartup.Set(LoginCheck.IsChecked == true);
            SystemStatus.Text = PreferencesStatus.Text = "Settings saved. Windows startup preference updated.";
        }
        catch (Exception ex)
        {
            LoginCheck.IsChecked = LoginCheck.IsChecked != true;
            SystemStatus.Text = PreferencesStatus.Text = $"Could not change Windows startup. {ex.Message}";
        }
    }

    private void QuickSetup_Click(object sender, RoutedEventArgs e)
    {
        if (HasOtherAdbOperationInProgress() || _listenersStarting.Count > 0 || _companionOperationsInProgress.Count > 0)
        {
            SystemStatus.Text = "Another operation is running. Wait for it to finish before starting quick setup.";
            return;
        }
        OpenQuickSetup();
    }

    private void OpenQuickSetup()
    {
        _history.Clear();
        _setupProfile = null;
        _setupKeys = _setupKeyName = null;
        _setupApk = Path.Combine(AppContext.BaseDirectory, "companion", "MiracastAutoConnect.apk");
        Setup.Endpoint.ItemsSource = Setup.PairAddress.ItemsSource = Setup.Displays.ItemsSource = null;
        Setup.Endpoint.Text = Setup.PairAddress.Text = Setup.Code.Text = "";
        Setup.Pair.IsExpanded = false;
        Setup.NetworkOptions.IsExpanded = false;
        Workspace.Visibility = Visibility.Collapsed;
        Setup.Visibility = Visibility.Visible;
        ShowStep(SetupStep.Tools);
    }

    private void LeaveSetup()
    {
        if (_setupBusy && _step != SetupStep.Complete) return;
        Setup.Code.Clear();
        if (_step == SetupStep.Complete)
        {
            UpdateListenerControls();
            SystemStatus.Text = _windowsListener.IsRunning(_setupProfile!.Id)
                ? $"Settings saved. Setup complete for {_setupProfile.DisplayName}."
                : ListenerStatus.Text;
        }
        else
            SystemStatus.Text = _setupProfile == null
                ? "Quick setup closed. You can start again from the sidebar."
                : $"Quick setup closed. The profile for {_setupProfile.DisplayName} is saved on this PC.";
        Setup.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible;
        SectionNavigation.SelectedIndex = _step == SetupStep.Complete ? 1 : 0;
        PageScroll.ScrollToTop();
        SectionNavigation.Focus();
    }

    private void Go(SetupStep next)
    {
        _history.Push(_step);
        ShowStep(next);
    }

    private void ShowStep(SetupStep step)
    {
        _step = step;
        Setup.Back.Visibility = _history.Count == 0 || step == SetupStep.Complete ? Visibility.Hidden : Visibility.Visible;
        Setup.Device.Text = step <= SetupStep.Connect ? "" : _setupProfile?.DisplayName;
        var tv = _setupProfile?.DisplayName;
        switch (step)
        {
            case SetupStep.Tools:
                var adb = new AdbToolManager().FindAdb();
                var apk = File.Exists(_setupApk);
                Setup.Present(step, "Let’s set up your TV",
                    "Use your TV remote to start wireless projection from this PC.",
                    !apk ? "Choose a signed APK…" : adb == null ? "Install ADB and continue" : "Check tools and continue",
                    apk ? "Choose another APK…" : null);
                Setup.ShowToolStatus(Setup.AdbState, adb != null, "Android Debug Bridge");
                Setup.ShowToolStatus(Setup.ApkState, apk, "TV companion APK");
                Setup.Build.Visibility = apk ? Visibility.Collapsed : Visibility.Visible;
                Setup.Detail.Text = !apk ? "Choose the companion APK or build it from the project source folder."
                    : adb == null ? "AutoConnect will download Android Platform-Tools from Google."
                    : "Both files are available on this PC.";
                break;
            case SetupStep.Debugging:
                Setup.Present(step, "Enable debugging on your TV",
                    "Use the same home network for both devices. On the TV, open Developer options and turn on Wireless debugging or Network debugging.", "Find my TV");
                Setup.Detail.Text = "Developer options missing? In Settings → About, select Build seven times. Then return to Settings.";
                break;
            case SetupStep.Connect:
                Setup.Present(step, "Connect to your TV",
                    "Select a detected TV or enter the IP and port shown under Wireless debugging. Accept any connection prompt on your TV.", "Connect", "Search again");
                break;
            case SetupStep.Install:
                Setup.Present(step, _installed ? "Your TV app is installed" : "Install the TV companion",
                    _installed ? $"AutoConnect is already on {tv}. For versions before 1.3, select Update from APK to enable secure pairing."
                    : $"Install AutoConnect on {tv} to receive button presses. Windows may download Android tools to check the APK.",
                    _installed ? "Continue" : "Install on TV", _installed ? "Update from APK…" : null);
                Setup.Detail.Text = Path.GetFileName(_setupApk);
                break;
            case SetupStep.Access:
                Setup.Present(step, "Allow remote button access",
                    "AutoConnect needs permission to detect remote buttons. Open Accessibility on the TV to review and grant access.",
                    "Open accessibility settings on TV", "I already enabled it");
                break;
            case SetupStep.Verify:
                Setup.Present(step, "Turn on Miracast AutoConnect",
                    "On your TV, scroll down to Services and select Miracast AutoConnect. Turn it on and confirm with OK.", "Check access", "Reopen accessibility settings");
                Setup.Detail.Text = "When the service shows On, return here to check access.";
                break;
            case SetupStep.Remote:
                _setupKeys = null;
                Setup.Present(step, "Choose a remote button",
                    "Start capture, wait for Ready, then press the button once. Choose a spare button so you can still navigate your TV.", "Start capture",
                    NeedsFirstButton ? null : "Keep saved buttons");
                Setup.Detail.Text = NeedsFirstButton ? "You can change this later without reinstalling the TV app."
                    : $"Saved buttons · {SetupButtonNames}. Capturing adds one button.";
                break;
            case SetupStep.Sync:
                Setup.Present(step, "Choose the Miracast app",
                    "Select the app that opens screen mirroring on your TV. If you don’t know its name, open it on the TV and select Detect open app.", "Save to TV", "Detect open app");
                Setup.KeySummary.Text = SetupButtonNames;
                break;
            case SetupStep.Receiver:
                Setup.Present(step, "Open Miracast on the TV",
                    "The receiver needs to be visible before Windows can find it. The TV may temporarily leave your home network.", "Open receiver", "It’s already open");
                break;
            case SetupStep.Search:
                Setup.Present(step, "Find the wireless display",
                    "Keep the Miracast screen open on the TV. Windows will look for verified wireless displays.", "Find displays");
                break;
            case SetupStep.Display:
                Setup.Present(step, "Select your display", "Choose the name shown on the TV’s Miracast screen.", "Use selected display", "Search again");
                break;
            case SetupStep.Listen:
                Setup.Present(step, "Listen for your remote",
                    $"Let this PC listen for button presses from {tv} and project to {WindowsDeviceNameBox.Text}.", "Start listening");
                Setup.Detail.Text = $"Windows may ask to allow UDP port {_setupProfile!.UdpPort} on your private network.";
                break;
            case SetupStep.Startup:
                Setup.Present(step, "Start with Windows",
                    "Start in the tray to use your remote after sign-in. You can open the window from the tray at any time.", "Save preferences");
                Setup.Detail.Text = LoginCheck.IsEnabled ? "These preferences apply to all saved TVs." : "Windows sign-in settings are unavailable.";
                Setup.Login.IsEnabled = LoginCheck.IsEnabled;
                Setup.Login.IsChecked = LoginCheck.IsChecked;
                Setup.Listeners.IsChecked = _settings.AutoStartListeners;
                break;
            case SetupStep.Complete:
                var running = _windowsListener.IsRunning(_setupProfile!.Id);
                Setup.Present(step, running ? "Setup complete" : "Settings saved", running
                    ? $"Press {SetupButtonNames} on the remote to project this PC to {WindowsDeviceNameBox.Text}."
                    : "The listener stopped. Open Projection to start it again.", "Open projection");
                Setup.Detail.Text = running ? "You can change remote buttons in Devices at any time." : "";
                break;
        }
        if (!_setupBusy) Setup.Next.Focus();
    }

    private async Task RunSetupAsync(Func<Task> action)
    {
        if (_setupBusy) return;
        _setupBusy = true;
        Setup.SetBusy(true);
        Setup.Status.Text = "Working…";
        try { await action(); }
        catch (Exception ex)
        {
            Setup.Status.Text = SystemStatus.Text = $"Could not finish this step. {ex.Message}";
        }
        finally
        {
            _setupBusy = false;
            Setup.SetBusy(false);
            if (Setup.Visibility == Visibility.Visible) Setup.Next.Focus();
        }
    }

    private async Task BuildCompanionAsync()
    {
        Setup.Status.Text = "";
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the android-companion project folder" };
        if (dialog.ShowDialog(this) != true ||
            !StyledConfirmation.Ask(this, "Build the TV companion?",
                $"Gradle will run build scripts from {dialog.FolderName} and may download dependencies. Use a trusted project with JDK 17, Android SDK 36.1 and Gradle 9.4.1. The debug build uses your local debug certificate.", "Build APK")) return;
        Setup.Status.Text = "Building the debug APK…";
        _setupApk = await CompanionBuild.BuildDebugAsync(dialog.FolderName);
        ShowStep(SetupStep.Tools);
        Setup.Status.Text = "Saved a debug APK in the source project.";
    }

    private void ChooseSetupApk()
    {
        Setup.Status.Text = "";
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Android application (*.apk)|*.apk" };
        if (dialog.ShowDialog(this) != true) return;
        _setupApk = dialog.FileName;
        ShowStep(SetupStep.Tools);
        Setup.Detail.Text = Path.GetFileName(_setupApk);
    }

    private async Task AdvanceAsync()
    {
        switch (_step)
        {
            case SetupStep.Tools:
                if (!File.Exists(_setupApk))
                {
                    ChooseSetupApk();
                    return;
                }
                Setup.Status.Text = "Checking Android platform tools…";
                _setupAdb = await new AdbToolManager().EnsureAdbAsync();
                Go(SetupStep.Debugging);
                break;
            case SetupStep.Debugging:
                await FindSetupDevicesAsync();
                break;
            case SetupStep.Connect:
                await ConnectSetupTvAsync();
                break;
            case SetupStep.Install:
                if (!_installed && !await InstallSetupApkAsync()) return;
                Go(SetupStep.Access);
                break;
            case SetupStep.Access:
                await OpenSetupAccessAsync();
                break;
            case SetupStep.Verify:
                await VerifySetupAccessAsync();
                break;
            case SetupStep.Remote:
                await CaptureSetupButtonAsync();
                break;
            case SetupStep.Sync:
                await SyncSetupAsync();
                break;
            case SetupStep.Receiver:
                var result = await SetupTvApps().LaunchPackageAsync(_setupAdb, _setupProfile!.AdbSerial, _setupProfile.ReceiverPackage!);
                if (!result.Success) throw new InvalidOperationException($"Open Miracast manually on the TV. {result.StandardError}");
                Go(SetupStep.Search);
                break;
            case SetupStep.Search:
                await SearchSetupDisplaysAsync();
                break;
            case SetupStep.Display:
                if (Setup.Displays.SelectedItem is not WirelessDisplayChoice { Ambiguous: false } display)
                {
                    Setup.Status.Text = Setup.Displays.SelectedItem == null
                        ? "Choose your TV in the display list."
                        : "Rename one of the TVs so each name is unique, then search again.";
                    Setup.Reveal(Setup.Displays);
                    return;
                }
                DiscoveredDisplaysBox.SelectedItem = display;
                WindowsDeviceNameBox.Text = display.Name;
                Go(SetupStep.Listen);
                break;
            case SetupStep.Listen:
                Setup.Status.Text = "Starting the Windows listener…";
                await StartListenerAsync();
                if (!_windowsListener.IsRunning(_setupProfile!.Id))
                {
                    Setup.Status.Text = ListenerStatus.Text;
                    return;
                }
                _history.Clear();
                ShowStep(SetupStep.Startup);
                break;
            case SetupStep.Startup:
                // The wizard disables its fields during a save. Use the independent
                // preference control to check whether Windows startup is available.
                if (LoginCheck.IsEnabled && Setup.Login.IsChecked != LoginCheck.IsChecked)
                {
                    LoginStartup.Set(Setup.Login.IsChecked == true);
                    LoginCheck.IsChecked = Setup.Login.IsChecked;
                }
                AutoStartListenersCheck.IsChecked = Setup.Listeners.IsChecked;
                if (_settings.AutoStartListeners != (Setup.Listeners.IsChecked == true))
                    throw new InvalidOperationException(PreferencesStatus.Text);
                ShowStep(SetupStep.Complete);
                break;
            case SetupStep.Complete:
                LeaveSetup();
                break;
        }
    }

    private async Task AlternativeAsync()
    {
        switch (_step)
        {
            case SetupStep.Tools: ChooseSetupApk(); break;
            case SetupStep.Connect: await FindSetupDevicesAsync(); break;
            case SetupStep.Install:
                if (await InstallSetupApkAsync()) Go(SetupStep.Access);
                break;
            case SetupStep.Access: await VerifySetupAccessAsync(); break;
            case SetupStep.Verify: await OpenSetupAccessAsync(); break;
            case SetupStep.Remote:
                _setupKeys = _setupProfile!.AndroidTriggerKeyCodes;
                _setupKeyName = null;
                await PrepareSyncAsync();
                break;
            case SetupStep.Sync: await DetectSetupReceiverAsync(); break;
            case SetupStep.Receiver: Go(SetupStep.Search); break;
            case SetupStep.Display: await SearchSetupDisplaysAsync(); break;
        }
    }
}
