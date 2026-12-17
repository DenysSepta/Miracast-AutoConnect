using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using Microsoft.Win32;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly HashSet<string> _listenersStarting = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _companionOperationsInProgress = new(StringComparer.OrdinalIgnoreCase);
    private bool _initializing = true;
    private bool _adbOperationInProgress;
    private string? _adbOperationSelectedProfileId;
    private (FrameworkElement Element, bool WasEnabled)[]? _adbOperationUiState;
    private bool _loadingProfile;
    private bool _startupListenersAttempted;
    private bool _allowClose;
    private readonly WindowsListenerService _windowsListener = new();

    public AppSettings Settings => _settings;
    internal bool SkipStartupDiscovery { get; init; }
    public event EventHandler? TrayRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? SettingsChanged;
    public event Action<string, string>? NotificationRequested;
    internal event Action<string, ListenerStatusEventArgs>? ConnectionChanged;
    internal event Action<string>? ConnectionCancelled;
    public event Action<string>? TrayStatusRequested;

    public MainWindow(AppSettings settings, SettingsService settingsService)
    {
        InitializeComponent();
        ReceiverAppsCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler((_, _) =>
            {
                if (!_initializing) UpdateKeyAppButtons(GetSelectedTvProfile());
            }));
        ReceiverAppsCombo.SelectionChanged += (_, _) =>
        {
            if (!_initializing) UpdateKeyAppButtons(GetSelectedTvProfile());
        };
        _settings = settings;
        _settingsService = settingsService;
        var statusText = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
            System.Windows.Controls.TextBlock.TextProperty, typeof(System.Windows.Controls.TextBlock));
        EventHandler updateSummary = (_, _) =>
        {
            var firstLine = SystemStatus.Text.Split(['\r', '\n'], 2)[0].Trim();
            SetFeedback(ActionFooter, firstLine.Length > 145 ? firstLine[..142].TrimEnd() + "…" : firstLine);
        };
        statusText.AddValueChanged(SystemStatus, updateSummary);
        Closed += (_, _) => statusText.RemoveValueChanged(SystemStatus, updateSummary);
        _windowsListener.StatusChanged += (_, args) => PostToUi(() =>
        {
            if (GetSelectedTvProfile()?.Id == args.ProfileId)
                SetFeedback(ListenerStatus, args.Message);
            ListenerDiagnosticOutput.Text = $"{args.Title}{Environment.NewLine}{args.Message}";
            var profile = _settings.TvProfiles.FirstOrDefault(tv => tv.Id == args.ProfileId);
            if (profile != null && _windowsListener.IsRunning(args.ProfileId))
                ConnectionChanged?.Invoke(profile.WindowsProjectionDeviceName ?? profile.DisplayName, args);
        });
        _windowsListener.Exited += (_, args) => PostToUi(() =>
        {
            // Refresh global/tray state for every profile, not only the selected one.
            ConnectionCancelled?.Invoke(args.ProfileId);
            UpdateListenerControls();
            if (GetSelectedTvProfile()?.Id == args.ProfileId)
                ListenerStatus.Text = $"Listener for the selected TV stopped unexpectedly (exit code {args.ExitCode}). Check the listener log.";
            NotificationRequested?.Invoke("Miracast listener stopped", $"A TV listener exited unexpectedly (code {args.ExitCode}).");
        });
        TrayCheck.IsChecked = settings.ShowTrayIcon;
        NotificationCheck.IsChecked = settings.EnableNotifications;
        AutoStartListenersCheck.IsChecked = settings.AutoStartListeners;
        CloseToTrayCheck.IsChecked = settings.CloseToTray;
        CloseToTrayCheck.IsEnabled = true;
        HideToTrayButton.Content = settings.ShowTrayIcon ? "Hide to tray" : "Hide to background";
        PortBox.Text = settings.DefaultUdpPort.ToString();
        StopListenerButton.IsEnabled = false;
        TvProfilesList.ItemsSource = _settings.TvProfiles;
        _initializing = false;
        if (TvProfilesList.Items.Count > 0) TvProfilesList.SelectedIndex = 0;
        else TvProfilesList_SelectionChanged(TvProfilesList, null!);
        LoadNetworkAddresses();
        InitializeSetup();
    }

    private bool HasOtherAdbOperationInProgress() =>
        // Only controls that are disabled exclusively while their operation runs
        // belong here. Profile-dependent controls are also disabled when no TV is
        // selected or connected; treating that UI state as "busy" deadlocks the
        // first ADB discovery on a fresh installation.
        !CheckAdbButton.IsEnabled ||
        !PairButton.IsEnabled ||
        _discoveringWindowsTargets ||
        _keyHandlerOperationInProgress ||
        _adbOperationInProgress;

    private bool TryBeginAdbOperation()
    {
        if (_adbOperationInProgress || _companionOperationsInProgress.Count > 0 ||
            _keyHandlerOperationInProgress || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or TV operation is already running. Wait for it to finish before starting another operation.";
            return false;
        }

        FrameworkElement[] controls =
        [
            TvProfilesList, TvDisplayNameBox,
            PairEndpointBox, PairCodeBox, ConnectEndpointBox, PairButton, CheckAdbButton,
            ReceiverAppsCombo, LoadAppsButton, LaunchAppButton, SyncCompanionButton,
            AccessibilitySettingsButton, CaptureKeyButton, InstallApkButton,
            InstallCustomApkButton, InspectSignatureButton, RecoverCompanionButton,
            DisableOriginalHandlerButton, RestoreOriginalHandlerButton,
            AndroidKeyCodesBox, PortBox, PcAddressCombo, RefreshNetworkButton,
            WindowsDeviceNameBox, DiscoverWindowsTargetsButton, UseDiscoveredDisplayButton, StartListenerButton, StopListenerButton, FastReconnectCheck,
            TrayCheck, NotificationCheck, AutoStartListenersCheck, CloseToTrayCheck
        ];
        _adbOperationSelectedProfileId = GetSelectedTvProfile()?.Id;
        _adbOperationUiState = controls
            .Distinct()
            .Select(control => (control, control.IsEnabled))
            .ToArray();
        _adbOperationInProgress = true;
        foreach (var (control, _) in _adbOperationUiState)
            control.IsEnabled = false;
        return true;
    }

    private void EndAdbOperation()
    {
        var previousState = _adbOperationUiState;
        var previousProfileId = _adbOperationSelectedProfileId;
        _adbOperationUiState = null;
        _adbOperationSelectedProfileId = null;
        _adbOperationInProgress = false;
        if (previousState is not null)
        {
            foreach (var (control, wasEnabled) in previousState)
                control.IsEnabled = wasEnabled;
        }

        // ADB discovery / pairing may have created or selected a different
        // profile while the UI was locked. Refresh only on an actual selection
        // change so a completed "Load installed apps" result is not discarded.
        var selectedProfile = GetSelectedTvProfile();
        if (selectedProfile is null ||
            !string.Equals(previousProfileId, selectedProfile.Id, StringComparison.OrdinalIgnoreCase))
        {
            TvProfilesList_SelectionChanged(this, null!);
        }
        else
        {
            // These buttons reflect durable per-profile state that may have
            // changed during the operation; do not restore their stale pre-op
            // IsEnabled values from the UI snapshot.
            UpdateKeyAppButtons(selectedProfile);
            RecoverCompanionButton.IsEnabled =
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(selectedProfile);
        }
        UpdateListenerControls();
        UpdateBindingButtons();
    }

    private void PostToUi(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        try { _ = Dispatcher.BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    private void SectionNavigation_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, SectionNavigation))
            PageScroll?.ScrollToTop();
    }

    private void NavigationRail_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Height < 430;
        SectionNavigation.Tag = compact ? "Compact" : null;
        Brand.Margin = new Thickness(5, 0, 0, compact ? 12 : 28);
        QuickSetupButton.Margin = new Thickness(0, 0, 0, compact ? 12 : 20);
        Pages.Margin = compact ? new Thickness(18, 12, 18, 8) : new Thickness(30, 26, 26, 14);
    }

    internal void StartInBackground()
    {
        if (_startupListenersAttempted) return;
        _startupListenersAttempted = true;
        StartSavedListenersIfEnabled(signIn: true);
    }

    private bool _workspaceLoaded;
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceLoaded) return;
        _workspaceLoaded = true;
        ReadLoginPreference();
        if (_settings.TvProfiles.Count == 0)
        {
            OpenQuickSetup();
            return;
        }
        if (!_startupListenersAttempted)
        {
            _startupListenersAttempted = true;
            StartSavedListenersIfEnabled();
        }
        if (!SkipStartupDiscovery) CheckAdb_Click(sender, e);
    }

    internal void RefreshAfterTray()
    {
        if (_workspaceLoaded && !_setupBusy && Setup.Visibility != Visibility.Visible &&
            !HasOtherAdbOperationInProgress() && _settings.TvProfiles.Count > 0)
            CheckAdb_Click(this, new RoutedEventArgs());
    }

    private void PreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing || _loadingProfile) return;
        SavePreferences();
    }

    private void PortBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_initializing || _loadingProfile) return;
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            NetworkStatus.Text = "UDP port must be between 1 and 65535.";
            return;
        }

        var profile = GetSelectedTvProfile();
        var conflictingProfile = profile is null ? null : _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) && other.UdpPort == port);
        if (conflictingProfile is not null)
        {
            NetworkStatus.Text = $"UDP {port} is already assigned to '{conflictingProfile.DisplayName}'. Choose a unique port for each TV profile.";
            return;
        }

        var previousPort = profile?.UdpPort;
        if (!SavePreferences())
        {
            NetworkStatus.Text = "The UDP port could not be saved; the previous port remains in use.";
            return;
        }
        if (profile is not null && previousPort != port)
        {
            NetworkStatus.Text =
                $"UDP {port} saved for {profile.DisplayName}. Choose Sync to TV before using the remote.";
        }
    }

    private void FastReconnectChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing || _loadingProfile || _adbOperationInProgress ||
            GetSelectedTvProfile() is not { } profile || _windowsListener.IsRunning(profile.Id) ||
            _listenersStarting.Contains(profile.Id) || WindowsListenerService.ExpectedTriggerIpv4(profile.AdbSerial) is null)
            return;

        var previous = profile.EnableFastReconnect;
        profile.EnableFastReconnect = FastReconnectCheck.IsChecked == true;
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            profile.EnableFastReconnect = previous;
            _loadingProfile = true;
            try { FastReconnectCheck.IsChecked = previous; }
            finally { _loadingProfile = false; }
            ListenerStatus.Text = $"Could not save fast reconnect preference. {ex.Message}";
        }
    }

    private bool SavePreferences()
    {
        var old = (_settings.ShowTrayIcon, _settings.EnableNotifications,
            _settings.AutoStartListeners, _settings.CloseToTray);
        var profile = GetSelectedTvProfile();
        var previousPort = profile?.UdpPort;

        _settings.ShowTrayIcon = TrayCheck.IsChecked == true;
        _settings.EnableNotifications = NotificationCheck.IsChecked == true;
        _settings.AutoStartListeners = AutoStartListenersCheck.IsChecked == true;
        _settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        if (profile is not null && int.TryParse(PortBox.Text, out var port) && port is >= 1 and <= 65535)
        {
            var conflictingProfile = _settings.TvProfiles.FirstOrDefault(other =>
                !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) && other.UdpPort == port);
            if (conflictingProfile is null)
                profile.UdpPort = port;
            else
                NetworkStatus.Text = $"UDP {port} is also assigned to '{conflictingProfile.DisplayName}'. Choose a unique port before syncing or starting this listener.";
        }

        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            (_settings.ShowTrayIcon, _settings.EnableNotifications, _settings.AutoStartListeners, _settings.CloseToTray) = old;
            _loadingProfile = true;
            try
            {
                TrayCheck.IsChecked = old.ShowTrayIcon;
                NotificationCheck.IsChecked = old.EnableNotifications;
                AutoStartListenersCheck.IsChecked = old.AutoStartListeners;
                CloseToTrayCheck.IsChecked = old.CloseToTray;
                if (profile is not null)
                {
                    profile.UdpPort = previousPort ?? _settings.DefaultUdpPort;
                    PortBox.Text = profile.UdpPort.ToString();
                }
            }
            finally { _loadingProfile = false; }
            PreferencesStatus.Text = $"Preferences could not be saved. Check write access to the settings folder and retry. {ex.Message}";
            SystemStatus.Text = PreferencesStatus.Text;
            return false;
        }

        SetFeedback(PreferencesStatus, "Settings saved.");
        HideToTrayButton.Content = _settings.ShowTrayIcon ? "Hide to tray" : "Hide to background";
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e) =>
        SectionNavigation.SelectedIndex = 2;

    private void OpenDevices_Click(object sender, RoutedEventArgs e) =>
        SectionNavigation.SelectedIndex = 0;

    private static void SetFeedback(System.Windows.Controls.TextBlock control, string message)
    {
        if (control.Text == message) return;
        control.Text = message;
        if (FrameworkElementAutomationPeer.FromElement(control) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void CheckAdb_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginAdbOperation())
        {
            SetFeedback(AdbDiscoveryStatus, "Another device operation is running. Wait, then retry.");
            return;
        }
        AdbDiagnosticsButton.Visibility = Visibility.Collapsed;
        SetFeedback(AdbDiscoveryStatus, "Checking ADB and looking for TVs…");
        var diagnostics = new AdbDiscoveryDiagnostics();
        AdbDiagnosticOutput.Text = AdbDiscoveryDiagnostics.Running;
        SystemStatus.Text = "ADB discovery running…";
        CheckAdbButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        var progress = new Progress<string>(message =>
        {
            if (diagnostics.Report(message) is { } current)
                AdbDiagnosticOutput.Text = current;
        });
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync(progress);
            var adb = new AdbService(new ProcessRunner());
            var start = await adb.StartServerAsync(adbPath);
            if (!start.Success)
                throw new InvalidOperationException($"ADB server could not start: {start.StandardError}");

            SetFeedback(AdbDiscoveryStatus, "ADB is ready. Looking for devices on the network…");
            IReadOnlyList<AdbMdnsService> mdns = [];
            string? mdnsDiscoveryWarning = null;
            try
            {
                mdns = await adb.GetMdnsServicesAsync(adbPath);
            }
            catch (Exception ex)
            {
                // Older ADB builds or TV firmware may not expose mDNS. Keep
                // device listing and manual IP:port connection available.
                mdnsDiscoveryWarning =
                    $"Wireless debugging mDNS discovery is unavailable. You can still connect manually using the TV's ADB IP:port. Details: {ex.Message}";
            }
            var initialDevices = await adb.GetDevicesAsync(adbPath);
            var connect = mdns.Where(s => s.Service.Contains("connect", StringComparison.Ordinal)).ToArray();
            var autoConnectNotes = new List<string>();
            foreach (var service in connect)
            {
                var endpoint = $"{service.Endpoint}:{service.Port}";
                if (initialDevices.Any(device =>
                    device.State == "device" &&
                    SameAdbHost(device.Serial, service.Endpoint)))
                    continue;

                var connection = await adb.ConnectAsync(adbPath, endpoint);
                if (!connection.Success ||
                    !connection.StandardOutput.Contains("connected", StringComparison.OrdinalIgnoreCase))
                    autoConnectNotes.Add($"Automatic reconnect to {endpoint} did not complete. If this TV has not been paired with this PC, use Pair & connect TV. {connection.StandardError}".Trim());
            }

            var devices = await adb.GetDevicesAsync(adbPath);
            var saved = _settings.TvProfiles.Select(p => p.AdbSerial)
                .Where(serial => !devices.Any(d => d.State is "device" or "unauthorized" &&
                    SameAdbHost(d.Serial, serial))).ToArray();
            if (saved.Length != 0)
            {
                SetFeedback(AdbDiscoveryStatus, "Reconnecting to saved TVs…");
                devices = await adb.RestoreSavedAsync(adbPath, saved, devices);
            }
            var paired = devices.Where(d => d.State == "device").ToArray();
            var tvApps = new TvAppService(adb, new ProcessRunner());
            var detectedTvProfiles = new List<TvProfile>();
            var identificationNotes = new List<string>();
            var nonTvCount = 0;
            var identificationFailureCount = 0;
            foreach (var device in paired)
            {
                try
                {
                    if (!await tvApps.IsAndroidTvAsync(adbPath, device.Serial))
                    {
                        nonTvCount++;
                        identificationNotes.Add(
                            $"ADB device {device.Serial} is connected but does not advertise Android TV features. If this is your TV, add it manually with Pair / connect TV using its ADB IP:port.");
                        continue;
                    }

                    var profile = _settings.TvProfiles.FirstOrDefault(p =>
                        p.AdbSerial.Equals(device.Serial, StringComparison.OrdinalIgnoreCase) ||
                        SameAdbHost(p.AdbSerial, device.Serial));
                    if (profile is not null)
                        profile.AdbSerial = device.Serial;
                    if (profile is null)
                    {
                        var modelMatch = Regex.Match(device.Details, @"model:(?<model>\S+)");
                        var displayName = modelMatch.Success
                            ? modelMatch.Groups["model"].Value.Replace('_', ' ')
                            : $"Android TV ({device.Serial})";
                        profile = new TvProfile
                        {
                            DisplayName = displayName,
                            AdbSerial = device.Serial,
                            UdpPort = GetSuggestedUdpPort()
                        };
                        _settings.TvProfiles.Add(profile);
                    }
                    detectedTvProfiles.Add(profile);
                }
                catch (Exception ex)
                {
                    identificationFailureCount++;
                    identificationNotes.Add($"Could not identify {device.Serial} as an Android TV: {ex.Message}");
                }
            }

            if (detectedTvProfiles.Count > 0)
            {
                var previouslySelectedProfile = GetSelectedTvProfile();
                _settingsService.Save(_settings);
                TvProfilesList.ItemsSource = null;
                TvProfilesList.ItemsSource = _settings.TvProfiles;
                if (detectedTvProfiles.Count == 1)
                    TvProfilesList.SelectedItem = detectedTvProfiles[0];
                else if (previouslySelectedProfile is not null &&
                    detectedTvProfiles.Any(profile =>
                        profile.Id.Equals(previouslySelectedProfile.Id, StringComparison.OrdinalIgnoreCase)))
                    TvProfilesList.SelectedItem = previouslySelectedProfile;
                // With multiple newly discovered TVs, do not silently select
                // the first one. Leave selection to the user to avoid sending
                // later configuration to an arbitrary device.
            }
            var unauthorized = devices.Where(d => d.State == "unauthorized").ToArray();
            var offline = devices.Where(d => d.State == "offline").ToArray();
            var other = devices.Where(d => d.State is not ("device" or "unauthorized" or "offline")).ToArray();
            var pairing = mdns.Where(s => s.Service.Contains("pairing", StringComparison.Ordinal)).ToArray();
            // Legacy ADB advertises itself before the PC is authorized. Offer
            // the endpoint for explicit selection, not automatic connection.
            var legacy = mdns.Where(s => s.Service.TrimEnd('.').Equals("_adb._tcp", StringComparison.Ordinal)).ToArray();

            var pairingEndpoints = pairing.Select(s => $"{s.Endpoint}:{s.Port}").Distinct().ToArray();
            var connectEndpoints = connect.Concat(legacy).Select(s => $"{s.Endpoint}:{s.Port}").Distinct().ToArray();
            PairEndpointBox.ItemsSource = pairingEndpoints;
            ConnectEndpointBox.ItemsSource = connectEndpoints;
            if (pairingEndpoints.Length == 1 && legacy.Length == 0) PairEndpointBox.SelectedIndex = 0;
            if (connectEndpoints.Length == 1) ConnectEndpointBox.SelectedIndex = 0;

            var lines = new List<string>
            {
                $"ADB ready: {adbPath}",
                $"Paired/connected devices: {paired.Length}",
                $"Devices awaiting authorization: {unauthorized.Length}",
                $"Offline devices: {offline.Length}",
                $"Wireless debugging pairing services: {pairing.Length}",
                $"Wireless debugging connect services: {connect.Length}",
                $"Legacy ADB services: {legacy.Length}",
                $"Android TV profiles detected: {detectedTvProfiles.Count}"
            };
            if (detectedTvProfiles.Count > 1 && GetSelectedTvProfile() is null)
                lines.Add("Multiple Android TVs were found. Select the intended TV profile before configuring its companion or remote button.");
            lines.AddRange(autoConnectNotes);
            if (!string.IsNullOrWhiteSpace(mdnsDiscoveryWarning)) lines.Add(mdnsDiscoveryWarning);
            lines.AddRange(identificationNotes);
            lines.AddRange(paired.Select(d => $"• {d.Serial} ({d.Details})"));
            lines.AddRange(unauthorized.Select(d => $"• Authorization required: {d.Serial}. Accept the ADB prompt on the TV."));
            lines.AddRange(offline.Select(d => $"• Offline: {d.Serial} ({d.Details})"));
            lines.AddRange(other.Select(d => $"• {d.State}: {d.Serial} ({d.Details})"));
            lines.AddRange(pairing.Select(s => $"• Pair: {s.Instance} at {s.Endpoint}:{s.Port}"));
            lines.AddRange(connect.Select(s => $"• Connect: {s.Instance} at {s.Endpoint}:{s.Port}"));
            lines.AddRange(legacy.Select(s => $"• Legacy ADB: {s.Instance} at {s.Endpoint}:{s.Port}"));
            var outcome = AdbDiscoveryFeedback.Format(detectedTvProfiles.Select(p => p.Id).Distinct().Count(),
                unauthorized.Length, offline.Length, pairingEndpoints.Length, connectEndpoints.Length, nonTvCount,
                identificationFailureCount, other.Length, mdnsDiscoveryWarning is not null);
            AdbDiagnosticOutput.Text = diagnostics.Complete(outcome.Headline, lines);
            SetFeedback(AdbDiscoveryStatus, detectedTvProfiles.Count == 0 && _settings.TvProfiles.Count > 0
                ? "No saved TV connected over ADB. Your profiles and buttons are still saved. " + outcome.Message
                : outcome.Message);
            SystemStatus.Text = outcome.Headline;
            AdbDiagnosticsButton.Visibility = Visibility.Visible;
            if (pairingEndpoints.Length > 0 || connectEndpoints.Length > 0)
                ManualAdbDetails.IsExpanded = true;
        }
        catch (Exception ex)
        {
            AdbDiagnosticOutput.Text = diagnostics.Fail(ex.Message);
            SetFeedback(AdbDiscoveryStatus, "ADB discovery failed. Open Diagnostics for details, then retry.");
            SystemStatus.Text = "ADB discovery failed.";
            AdbDiagnosticsButton.Visibility = Visibility.Visible;
            NotificationRequested?.Invoke("ADB/system check failed", ex.Message);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            CheckAdbButton.IsEnabled = true;
            EndAdbOperation();
        }
    }


    private async void StartSavedListenersIfEnabled(bool signIn = false)
    {
        if (!signIn && !_settings.AutoStartListeners)
        {
            UpdateListenerControls();
            return;
        }

        var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "windows", "miracast_connect.ps1");
        if (!File.Exists(scriptPath))
        {
            const string message = "The bundled Windows Miracast listener script is missing. Reinstall or extract the complete application package; saved listeners were not started.";
            ListenerStatus.Text = message;
            NotificationRequested?.Invoke("Miracast listener startup failed", message);
            UpdateListenerControls();
            return;
        }

        var started = 0;
        var failures = new List<string>();
        foreach (var profile in _settings.TvProfiles)
        {
            if (string.IsNullOrWhiteSpace(profile.WindowsProjectionDeviceName) ||
                _windowsListener.IsRunning(profile.Id) ||
                !_listenersStarting.Add(profile.Id))
                continue;

            UpdateListenerControls();
            try
            {
                if (!new NetworkService().IsUdpPortAvailable(profile.UdpPort))
                {
                    failures.Add($"{profile.DisplayName}: UDP {profile.UdpPort} is already in use.");
                    continue;
                }

                if (signIn && !await _windowsListener.HasFirewallRuleAsync(profile.UdpPort))
                {
                    failures.Add($"{profile.DisplayName}: open Projection and start the listener to review firewall access.");
                    continue;
                }
                if (!signIn && !await EnsureFirewallAccessAsync(profile.UdpPort, scriptPath, profile.Id))
                {
                    failures.Add($"{profile.DisplayName}: Windows Firewall permission was not granted; listener was not started.");
                    continue;
                }

                // The Android companion may use unicast, but legacy companion
                // versions still broadcast. Keep the listener on all interfaces.
                _windowsListener.Start(
                    profile.Id, scriptPath, profile.UdpPort, profile.WindowsProjectionDeviceName, "0.0.0.0", profile.AdbSerial, profile.EnableFastReconnect);
                started++;
            }
            catch (Exception ex)
            {
                failures.Add($"{profile.DisplayName}: {ex.Message}");
            }
            finally
            {
                _listenersStarting.Remove(profile.Id);
                UpdateListenerControls();
            }
        }

        if (started > 0)
            NotificationRequested?.Invoke("Miracast listeners started", $"Started {started} saved TV listener(s) in the background.");
        if (failures.Count > 0)
            NotificationRequested?.Invoke("Some TV listeners could not start", string.Join(" ", failures));

        UpdateListenerControls();
    }

    private async void PairConnect_Click(object sender, RoutedEventArgs e) => await PairConnectAsync();

    private async Task<TvProfile?> PairConnectAsync(bool requireTv = false)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return null;
        }
        var pairingEndpoint = PairEndpointBox.Text.Trim();
        var connectEndpoint = ConnectEndpointBox.Text.Trim();
        var pairingCode = PairCodeBox.Text.Trim();
        var pairingRequested = !string.IsNullOrWhiteSpace(pairingEndpoint) ||
                               !string.IsNullOrWhiteSpace(pairingCode);

        if (string.IsNullOrWhiteSpace(connectEndpoint))
        {
            System.Windows.MessageBox.Show(
                "Enter the TV's ADB connection IP:port. For Android 11+ Wireless debugging, select the connection endpoint shown on the TV.",
                "ADB connection endpoint required", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        if (pairingRequested &&
            (string.IsNullOrWhiteSpace(pairingEndpoint) ||
             pairingCode.Length != 6 || !pairingCode.All(char.IsDigit)))
        {
            System.Windows.MessageBox.Show(
                "For Android 11+ pairing, enter both the pairing IP:port and the six-digit pairing code. " +
                "For older Android TV devices using ADB over TCP/IP, leave both pairing fields empty and enter the connection IP:port only.",
                "Pairing details incomplete", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        if (!TryBeginAdbOperation()) return null;
        PairButton.IsEnabled = false;
        SetFeedback(PairStatus, pairingRequested ? "Pairing with the TV…" : "Connecting to the TV…");
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        try
        {
            SystemStatus.Text = "Checking ADB…";
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var adb = new AdbService(new ProcessRunner());
            var start = await adb.StartServerAsync(adbPath);
            if (!start.Success)
                throw new InvalidOperationException($"ADB server could not start: {start.StandardError}");

            if (pairingRequested)
            {
                SystemStatus.Text = "Pairing with Android TV…";
                var pair = await adb.PairAsync(adbPath, pairingEndpoint, pairingCode);
                if (!pair.Success)
                    throw new InvalidOperationException($"ADB pairing failed: {pair.StandardError} {pair.StandardOutput}".Trim());
                SystemStatus.Text = "Pairing succeeded. Connecting to the ADB endpoint…";
            }
            else
            {
                SystemStatus.Text = "Connecting to the TV using existing ADB-over-network access…";
            }

            var connected = requireTv && !pairingRequested && (await adb.GetDevicesAsync(adbPath))
                .Any(d => d.State == "device" && d.Serial.Equals(connectEndpoint, StringComparison.OrdinalIgnoreCase));
            var connect = connected
                ? new ProcessResult(0, "Already connected", "", false)
                : await adb.ConnectAsync(adbPath, connectEndpoint);
            if (!connect.Success ||
                !(connect.StandardOutput.Contains("connected", StringComparison.OrdinalIgnoreCase) ||
                  connect.StandardOutput.Contains("already connected", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"ADB connection did not complete. Check the TV IP:port, network debugging, and firewall. Details: {connect.StandardError} {connect.StandardOutput}".Trim());

            IReadOnlyList<AdbDevice> devices = [];
            AdbDevice? device = null;
            AdbDevice? unauthorized = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                devices = await adb.GetDevicesAsync(adbPath);
                device = devices.FirstOrDefault(d =>
                    d.State == "device" &&
                    (d.Serial.Equals(connectEndpoint, StringComparison.OrdinalIgnoreCase) ||
                     (!requireTv && SameAdbHost(d.Serial, connectEndpoint))));
                unauthorized = devices.FirstOrDefault(d =>
                    d.State == "unauthorized" &&
                    (d.Serial.Equals(connectEndpoint, StringComparison.OrdinalIgnoreCase) ||
                     SameAdbHost(d.Serial, connectEndpoint)));
                if (device is not null || unauthorized is not null)
                    break;
                if (attempt < 4)
                    await Task.Delay(TimeSpan.FromSeconds(1));
            }

            if (device is null)
            {
                if (unauthorized is not null)
                    throw new InvalidOperationException(
                        "The TV is waiting for ADB authorization. Accept the debugging prompt on the TV and select Always allow if you trust this PC, then retry.");
                throw new InvalidOperationException(
                    "ADB accepted the connection request but the TV did not become available in the authorized 'device' state. Refresh ADB discovery and check the TV's debugging prompt.");
            }

            if (requireTv && !await new TvAppService(adb, new ProcessRunner()).IsAndroidTvAsync(adbPath, device.Serial))
                throw new InvalidOperationException("This device does not advertise Android TV features. Check the TV address.");
            var modelMatch = Regex.Match(device.Details, @"model:(?<model>\S+)");
            var detectedName = modelMatch.Success
                ? modelMatch.Groups["model"].Value.Replace('_', ' ')
                : $"Android TV ({device.Serial})";
            var existing = _settings.TvProfiles.FirstOrDefault(p =>
                p.AdbSerial.Equals(device.Serial, StringComparison.OrdinalIgnoreCase) ||
                SameAdbHost(p.AdbSerial, device.Serial));
            if (requireTv && existing != null && _windowsListener.IsRunning(existing.Id))
                throw new InvalidOperationException("This TV already has a running listener. Use a different TV or stop its listener in Projection first.");
            var previousSerial = existing?.AdbSerial;
            TvProfile profile;
            if (existing is null)
            {
                profile = new TvProfile
                {
                    DisplayName = detectedName,
                    AdbSerial = device.Serial,
                    PendingRemoteSetup = requireTv,
                    UdpPort = GetSuggestedUdpPort()
                };
                _settings.TvProfiles.Add(profile);
            }
            else
            {
                profile = existing;
                profile.AdbSerial = device.Serial;
                // Preserve a user-customized profile name on reconnect.
            }

            try { _settingsService.Save(_settings); }
            catch
            {
                if (existing == null) _settings.TvProfiles.Remove(profile);
                else existing.AdbSerial = previousSerial!;
                throw;
            }
            TvProfilesList.ItemsSource = null;
            TvProfilesList.ItemsSource = _settings.TvProfiles;
            TvProfilesList.SelectedItem = profile;
            SystemStatus.Text = pairingRequested
                ? $"Paired and connected: {device.Serial}{Environment.NewLine}{connect.StandardOutput.Trim()}"
                : $"Connected using existing ADB-over-network access: {device.Serial}{Environment.NewLine}{connect.StandardOutput.Trim()}";
            NotificationRequested?.Invoke("Android TV connected", $"ADB connected to {device.Serial}.");
            SetFeedback(PairStatus, $"Connected to {profile.DisplayName}. Its profile is selected under Saved TVs.");
            if (requireTv && AdbDiscoveryStatus.Text.Length == 0) AdbDiagnosticsButton.Visibility = Visibility.Collapsed;
            PairCodeBox.Clear();
            return profile;
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not connect to Android TV: {ex.Message}";
            SetFeedback(PairStatus, "Connection failed. Check the TV for an authorization prompt and open Diagnostics for details.");
            AdbDiagnosticsButton.Visibility = Visibility.Visible;
            NotificationRequested?.Invoke("Android TV connection failed", ex.Message);
            return null;
        }
        finally
        {
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            PairButton.IsEnabled = true;
            EndAdbOperation();
        }
    }

    private void SaveProfileName_Click(object sender, RoutedEventArgs e)
    {
        var profile = GetSelectedTvProfile();
        var name = TvDisplayNameBox.Text.Trim();
        if (profile is null || string.IsNullOrWhiteSpace(name))
        {
            System.Windows.MessageBox.Show("Select a TV profile and enter a non-empty display name.",
                "Profile name required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        profile.DisplayName = name;
        _settingsService.Save(_settings);
        TvProfilesList.ItemsSource = null;
        TvProfilesList.ItemsSource = _settings.TvProfiles;
        TvProfilesList.SelectedItem = profile;
        SystemStatus.Text = $"Saved profile name: {name}";
    }

    private void RemoveProfile_Click(object sender, RoutedEventArgs e)
    {
        var profile = GetSelectedTvProfile();
        if (profile is null) return;

        if (_listenersStarting.Contains(profile.Id))
        {
            System.Windows.MessageBox.Show(
                "A listener is still starting for this TV profile. Wait for the operation to finish before removing the profile.",
                "Listener startup in progress",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_companionOperationsInProgress.Contains(profile.Id) || _keyHandlerOperationInProgress || HasOtherAdbOperationInProgress())
        {
            System.Windows.MessageBox.Show(
                "A TV operation is still in progress for this profile. Wait for it to finish before removing the profile.",
                "TV operation in progress",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (Guid.TryParse(profile.PendingCompanionRollbackId, out var pendingBackupId) &&
            Directory.Exists(GetCompanionRollbackDirectory(profile, pendingBackupId.ToString("N"))))
        {
            System.Windows.MessageBox.Show(
                "This TV profile owns a pending companion recovery backup. Recover the previous companion before removing the profile; otherwise the manager would lose the recovery reference.",
                "Recover companion before removing TV",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (profile.OriginalKeyHandlerDisabledByManager &&
            !string.IsNullOrWhiteSpace(profile.DetectedKeyHandlerPackage))
        {
            System.Windows.MessageBox.Show(
                $"This profile tracks {profile.DetectedKeyHandlerPackage}, which Miracast AutoConnect disabled on the TV. Restore that app before removing the profile; otherwise the manager would lose the information needed to restore it.",
                "Restore the original TV app first",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirmation = System.Windows.MessageBox.Show(
            $"Remove the saved profile '{profile.DisplayName}' from this PC? This does not uninstall anything from the TV and does not remove its ADB pairing.",
            "Remove TV profile", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.OK) return;

        if (_windowsListener.IsRunning(profile.Id))
        {
            _windowsListener.Stop(profile.Id);
            ConnectionCancelled?.Invoke(profile.Id);
            ListenerStatus.Text = $"Listener stopped because TV profile '{profile.DisplayName}' was removed.";
        }

        _settings.TvProfiles.Remove(profile);
        _settingsService.Save(_settings);
        TvProfilesList.ItemsSource = null;
        TvProfilesList.ItemsSource = _settings.TvProfiles;
        if (TvProfilesList.Items.Count > 0) TvProfilesList.SelectedIndex = 0;
        else
        {
            TvDisplayNameBox.Clear();
            WindowsDeviceNameBox.Text = "";
            ReceiverAppsCombo.Text = "";
            CapturedKeyStatus.Text = "No remote button captured yet.";
            RecoverCompanionButton.IsEnabled = false;
        }
        SystemStatus.Text = $"Removed local profile '{profile.DisplayName}'. TV apps and ADB pairing were left untouched.";
    }

    private void TvProfilesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        DiscoveredDisplaysBox.SelectedItem = null;
        if (GetSelectedTvProfile() is not { } profile)
        {
            // Do not leave the previous TV's values visible or actionable after
            // the last profile is removed or the selection is cleared.
            TvDisplayNameBox.Clear();
            TvDisplayNameBox.IsEnabled = false;
            WindowsDeviceNameBox.Text = "";
            WindowsDeviceNameBox.IsEnabled = false;
            FastReconnectCheck.IsChecked = false;
            PortBox.Clear();
            ReceiverAppsCombo.ItemsSource = null;
            ReceiverAppsCombo.Text = "";
            AccessibilityStatus.Text = "No TV selected.";
            AndroidKeyCodesBox.Clear();
            LoadNetworkAddresses();
            PortBox.IsEnabled = false;
            ReceiverAppsCombo.IsEnabled = false;
            AndroidKeyCodesBox.IsEnabled = false;
            LoadAppsButton.IsEnabled = false;
            LaunchAppButton.IsEnabled = false;
            SyncCompanionButton.IsEnabled = false;
            AccessibilitySettingsButton.IsEnabled = false;
            CaptureKeyButton.IsEnabled = false;
            InstallApkButton.IsEnabled = false;
            InstallCustomApkButton.IsEnabled = false;
            InspectSignatureButton.IsEnabled = false;
            RecoverCompanionButton.IsEnabled = false;
            DisableOriginalHandlerButton.IsEnabled = false;
            RestoreOriginalHandlerButton.IsEnabled = false;
            CapturedKeyStatus.Text = "No remote button captured yet.";
            OriginalKeyHandlerStatus.Text = "No TV profile selected.";
            UpdateListenerControls();
            return;
        }
        ReceiverAppsCombo.ItemsSource = null;
        AccessibilityStatus.Text = "Load TV apps to check the accessibility permission.";
        var profileControlsEnabled = !_adbOperationInProgress;
        TvDisplayNameBox.IsEnabled = profileControlsEnabled;
        WindowsDeviceNameBox.IsEnabled = profileControlsEnabled;
        PortBox.IsEnabled = profileControlsEnabled;
        ReceiverAppsCombo.IsEnabled = profileControlsEnabled;
        AndroidKeyCodesBox.IsEnabled = profileControlsEnabled;
        PcAddressCombo.IsEnabled = profileControlsEnabled;
        LoadAppsButton.IsEnabled = profileControlsEnabled;
        LaunchAppButton.IsEnabled = profileControlsEnabled;
        SyncCompanionButton.IsEnabled = profileControlsEnabled;
        AccessibilitySettingsButton.IsEnabled = profileControlsEnabled;
        CaptureKeyButton.IsEnabled = profileControlsEnabled;
        InstallApkButton.IsEnabled = profileControlsEnabled;
        InstallCustomApkButton.IsEnabled = profileControlsEnabled;
        InspectSignatureButton.IsEnabled = profileControlsEnabled;

        _loadingProfile = true;
        try
        {
            TvDisplayNameBox.Text = profile.DisplayName;
            WindowsDeviceNameBox.Text = profile.WindowsProjectionDeviceName ?? "";
            FastReconnectCheck.IsChecked = profile.EnableFastReconnect;
            PortBox.Text = profile.UdpPort.ToString();
            ReceiverAppsCombo.Text = profile.ReceiverPackage ?? "";
            AndroidKeyCodesBox.Text = profile.PendingRemoteSetup ? "" : profile.AndroidTriggerKeyCodes;
            // Identical codes across TVs or restarts do not raise TextChanged.
            RefreshRemoteBindings();
            CapturedKeyStatus.Text = profile.PendingRemoteSetup
                ? "No button selected yet. Continue Quick setup or add a remote button here."
                : string.IsNullOrWhiteSpace(profile.LearnedKeyName)
                ? ""
                : $"Previously captured: {profile.LearnedKeyName}";
            OriginalKeyHandlerStatus.Text = profile.OriginalKeyHandlerDisabledByManager
                ? $"{profile.DetectedKeyHandlerPackage} has a recovery record. Use Restore app to enable it."
                : GetEligibleObservedKeyApp(profile) is { } observed
                    ? $"{observed.PackageName} opened after the key press. No app was changed."
                    : "No recently observed, verified user app. No app can be disabled.";
            RecoverCompanionButton.IsEnabled = profileControlsEnabled &&
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(profile);
            if (RecoverCompanionButton.IsEnabled)
                SystemStatus.Text = "A previous companion backup is available for this TV. Recover it before starting another replacement or removing this profile.";
            LoadNetworkAddresses();
        }
        finally
        {
            _loadingProfile = false;
        }
        UpdateKeyAppButtons(profile);
        UpdateListenerControls();
        var conflictingProfile = _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
            other.UdpPort == profile.UdpPort);
        if (conflictingProfile is not null)
        {
            ListenerStatus.Text =
                $"UDP {profile.UdpPort} is also assigned to '{conflictingProfile.DisplayName}'. Choose a free port in Advanced network, then use Sync to TV.";
        }
    }


    private bool _discoveringWindowsTargets;
    private bool _keyHandlerOperationInProgress;

    private async void DiscoverWindowsTargets_Click(object sender, RoutedEventArgs e) => await DiscoverWindowsTargetsAsync();

    private async Task DiscoverWindowsTargetsAsync()
    {
        if (_discoveringWindowsTargets) return;
        _discoveringWindowsTargets = true;
        DiscoverWindowsTargetsButton.IsEnabled = false;
        UseDiscoveredDisplayButton.IsEnabled = false;
        DisplayResultsPanel.Visibility = Visibility.Collapsed;
        DiscoveredDisplaysBox.ItemsSource = null;
        ProjectionDiagnosticsButton.Visibility = Visibility.Collapsed;
        SetFeedback(ProjectionDiscoveryStatus, "Looking for wireless displays in Windows…");
        ProjectionDiagnosticOutput.Text = "Discovery is running…";
        try
        {
            var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "windows", "miracast_connect.ps1");
            var result = await _windowsListener.DiscoverTargetsAsync(scriptPath);
            ProjectionDiagnosticOutput.Text = string.IsNullOrWhiteSpace(result.RawOutput)
                ? $"Verified displays: {result.Targets.Count}. Local: {result.WiredCount}. Unverified: {result.UnverifiedCount}."
                : result.RawOutput;
            DiscoveredDisplaysBox.ItemsSource = result.Targets;
            DisplayResultsPanel.Visibility = result.Targets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            var count = result.Targets.Count;
            var excluded = result.WiredCount + result.UnverifiedCount;
            var excludedText = excluded == 0 ? "" : $" Excluded {excluded} local or unverified output{(excluded == 1 ? "" : "s")}.";
            SetFeedback(ProjectionDiscoveryStatus, count == 0
                ? "No verified Miracast receiver found." + excludedText +
                  " Open Miracast on the TV, check Win+K, then choose Find displays again."
                : result.Targets.Any(target => target.Ambiguous)
                    ? "Rename one of the TVs with duplicate names, then search again."
                    : $"Found {count} verified Miracast receiver{(count == 1 ? "" : "s")}." + excludedText);
        }
        catch (Exception ex)
        {
            ProjectionDiagnosticOutput.Text = ex.Message;
            SetFeedback(ProjectionDiscoveryStatus, "Display discovery failed. Open Diagnostics for details.");
        }
        finally
        {
            _discoveringWindowsTargets = false;
            DiscoverWindowsTargetsButton.IsEnabled = !_adbOperationInProgress;
            ProjectionDiagnosticsButton.Visibility = Visibility.Visible;
            UpdateDisplayPicker();
        }
    }

    private void DiscoveredDisplays_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateDisplayPicker();

    private void UpdateDisplayPicker()
    {
        if (_initializing) return;
        var profile = GetSelectedTvProfile();
        ProjectionSetupHint.Text = profile is null
            ? "Add and select a TV in Devices to save a display and start its listener."
            : _windowsListener.IsRunning(profile.Id)
            ? "Stop the listener before changing the display."
            : $"Choose a display for {profile.DisplayName}. Starting the listener saves your choice.";
        OpenDevicesButton.Visibility = profile is null ? Visibility.Visible : Visibility.Collapsed;
        UseDiscoveredDisplayButton.IsEnabled = profile is not null && WindowsDeviceNameBox.IsEnabled &&
            !_discoveringWindowsTargets && !_adbOperationInProgress && !_windowsListener.IsRunning(profile.Id) &&
            DiscoveredDisplaysBox.SelectedItem is WirelessDisplayChoice { Ambiguous: false };
    }

    private void UseDiscoveredDisplay_Click(object sender, RoutedEventArgs e)
    {
        if (!UseDiscoveredDisplayButton.IsEnabled ||
            DiscoveredDisplaysBox.SelectedItem is not WirelessDisplayChoice { Ambiguous: false } target ||
            GetSelectedTvProfile() is not { } profile) return;
        WindowsDeviceNameBox.Text = target.Name;
        SetFeedback(ProjectionDiscoveryStatus, $"Selected {target.Name} for {profile.DisplayName}. Start its listener to save.");
    }

    private async void StartListener_Click(object sender, RoutedEventArgs e) => await StartListenerAsync();

    private async Task StartListenerAsync()
    {
        var profile = GetSelectedTvProfile();
        if (profile is null)
        {
            System.Windows.MessageBox.Show("Pair and select a TV first.", "No TV selected",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            ListenerStatus.Text = "Enter a valid UDP port between 1 and 65535.";
            return;
        }

        var deviceName = WindowsDeviceNameBox.Text.Trim();
        if (DiscoveredDisplaysBox.ItemsSource is IEnumerable<WirelessDisplayChoice> displays &&
            displays.Any(display => display.Ambiguous && display.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase)))
        {
            ListenerStatus.Text = "More than one wireless display has this name. Rename your TV or the other display, then find displays again.";
            return;
        }
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            ListenerStatus.Text = "Find displays, select the intended Miracast receiver, and choose Use for selected TV first.";
            return;
        }
        var conflictingProfile = _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
            other.UdpPort == port);
        if (conflictingProfile is not null)
        {
            ListenerStatus.Text =
                $"UDP {port} is assigned to '{conflictingProfile.DisplayName}'. Choose a unique port for each TV profile.";
            return;
        }

        if (!new NetworkService().IsUdpPortAvailable(port))
        {
            ListenerStatus.Text = $"UDP {port} is already in use. Stop the other listener or choose another port.";
            return;
        }

        if (!_listenersStarting.Add(profile.Id))
        {
            ListenerStatus.Text = $"Listener startup is already in progress for {profile.DisplayName}.";
            return;
        }
        UpdateListenerControls();

        try
        {
            var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "windows", "miracast_connect.ps1");
            if (!await EnsureFirewallAccessAsync(port, scriptPath, profile.Id))
            {
                ListenerStatus.Text = $"Listener not started. Windows Firewall must allow UDP {port} on the private local network.";
                return;
            }

            // Persist the selected target and port before starting the process.
            // If settings cannot be saved, do not leave an untracked listener running.
            var previous = (profile.UdpPort, profile.WindowsProjectionDeviceName);
            profile.UdpPort = port;
            profile.WindowsProjectionDeviceName = deviceName;
            try { _settingsService.Save(_settings); }
            catch
            {
                (profile.UdpPort, profile.WindowsProjectionDeviceName) = previous;
                throw;
            }

            // The selected IPv4 is sent to the companion as its unicast target.
            // Binding to all interfaces also preserves legacy UDP broadcast support.
            var startMessage = _windowsListener.Start(profile.Id, scriptPath, port, deviceName, "0.0.0.0", profile.AdbSerial, profile.EnableFastReconnect);
            UpdateListenerControls();
            if (string.Equals(GetSelectedTvProfile()?.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                ListenerStatus.Text =
                    startMessage + $" If you changed the port to UDP {port}, use Sync to TV in Devices.";
            NotificationRequested?.Invoke("Miracast listener started", $"Listening on UDP {port} for {deviceName}.");
        }
        catch (Exception ex)
        {
            if (string.Equals(GetSelectedTvProfile()?.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                ListenerStatus.Text = $"Could not start Windows listener: {ex.Message}";
            NotificationRequested?.Invoke("Miracast listener error", $"{profile.DisplayName}: {ex.Message}");
        }
        finally
        {
            _listenersStarting.Remove(profile.Id);
            var outcome = ListenerStatus.Text;
            UpdateListenerControls();
            if (string.Equals(GetSelectedTvProfile()?.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                SetFeedback(ListenerStatus, outcome);
        }
    }

    private async Task<bool> EnsureFirewallAccessAsync(int port, string scriptPath, string profileId)
    {
        if (await _windowsListener.HasFirewallRuleAsync(port))
            return true;

        var confirmation = System.Windows.MessageBox.Show(
            $"Windows Firewall does not have an enabled Miracast AutoConnect rule for UDP {port}. " +
            "Create one for Private networks only, limited to the local subnet? Windows will request administrator approval (UAC).",
            "Allow local Miracast traffic",
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes)
            return false;

        if (string.Equals(GetSelectedTvProfile()?.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ListenerStatus.Text = $"Requesting Windows administrator approval to allow UDP {port} on the local network…";
        await _windowsListener.EnsureFirewallRuleAsync(scriptPath, port);
        if (!await _windowsListener.HasFirewallRuleAsync(port))
            throw new InvalidOperationException($"Windows Firewall still does not report an enabled inbound rule for UDP {port}.");
        return true;
    }

    private void StopListener_Click(object sender, RoutedEventArgs e)
    {
        var profile = GetSelectedTvProfile();
        if (profile is null) return;
        _windowsListener.Stop(profile.Id);
        ConnectionCancelled?.Invoke(profile.Id);
        UpdateListenerControls();
        ListenerStatus.Text = $"Windows Miracast listener stopped for {profile.DisplayName}.";
        NotificationRequested?.Invoke("Miracast listener stopped", $"Stopped listener for {profile.DisplayName}.");
    }

    private bool IsUdpPortAvailableForProfile(TvProfile profile, int port)
    {
        if (_windowsListener.IsRunning(profile.Id) && profile.UdpPort == port)
            return true;
        return new NetworkService().IsUdpPortAvailable(port);
    }

    private void UpdateListenerControls()
    {
        var profile = GetSelectedTvProfile();
        var running = profile is not null && _windowsListener.IsRunning(profile.Id);
        var starting = profile is not null && _listenersStarting.Contains(profile.Id);
        var companionBusy = _companionOperationsInProgress.Count > 0;
        var profileBusy = starting || companionBusy || _adbOperationInProgress;
        StartListenerButton.IsEnabled = profile is not null && !running && !profileBusy;
        StopListenerButton.IsEnabled = running && !_adbOperationInProgress;
        StartListenerButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopListenerButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        PortBox.IsEnabled = profile is not null && !running && !profileBusy;
        FastReconnectCheck.IsEnabled = profile is not null && !running && !profileBusy &&
            WindowsListenerService.ExpectedTriggerIpv4(profile.AdbSerial) is not null;
        if (profile is not null)
        {
            WindowsDeviceNameBox.IsEnabled = !profileBusy && !running;
        }
        PcAddressCombo.IsEnabled = !profileBusy;
        ListenerStatus.Text = profile is null ? "Choose a TV in Devices to start listening." : starting
                ? $"Starting the listener for {profile.DisplayName}…"
                : running
                ? $"Listening on UDP {profile.UdpPort} for {profile.DisplayName}." +
                  (_windowsListener.RunningCount > 1 ? $" Active listeners: {_windowsListener.RunningCount}." : "")
                : $"Listener stopped for {profile.DisplayName}.";
        UpdateDisplayPicker();
        var count = _windowsListener.RunningCount;
        TrayStatusRequested?.Invoke(count == 0
            ? "Miracast AutoConnect — no active listener"
            : $"Miracast AutoConnect — {count} listener(s) active");
    }

    public void StopAllListeners() => _windowsListener.Dispose();

    public bool TryAllowCloseForShutdown()
    {
        if (_setupBusy || _adbOperationInProgress || _companionOperationsInProgress.Count > 0 || _keyHandlerOperationInProgress)
        {
            _allowClose = false;
            System.Windows.MessageBox.Show(
                "A TV operation is still running. Wait for it to finish before exiting; closing now could interrupt a companion update or leave remote-key capture active.",
                "TV operation in progress", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        _allowClose = true;
        return true;
    }

    // Windows logoff / shutdown cannot be postponed by the application.
    public void AllowCloseForShutdown() => _allowClose = true;

    private static readonly NetworkAddress AutomaticAddress = new("Automatic (Windows route to the TV)", "", null, "");
    private IReadOnlyList<NetworkAddress> _networkAddresses = [];

    private bool LoadNetworkAddresses()
    {
        try
        {
            _networkAddresses = new NetworkService().GetUsableIpv4Addresses();
            ShowNetworkSelection();
            return true;
        }
        catch (Exception ex)
        {
            _networkAddresses = [];
            PcAddressCombo.ItemsSource = null;
            NetworkStatus.Text = "Could not read the PC’s IPv4 addresses. Open Diagnostics for details.";
            SystemStatus.Text = $"Network enumeration failed: {ex.Message}";
            return false;
        }
    }

    private void ShowNetworkSelection()
    {
        var wasLoading = _loadingProfile;
        _loadingProfile = true;
        try
        {
            var profile = GetSelectedTvProfile();
            var addresses = _networkAddresses.ToList();
            NetworkAddress? selected = null;
            if (profile is not null)
            {
                addresses.Insert(0, AutomaticAddress);
                if (string.IsNullOrWhiteSpace(profile.PreferredPcAddress))
                    selected = AutomaticAddress;
                else
                {
                    selected = addresses.FirstOrDefault(a => a.Address == profile.PreferredPcAddress) ??
                        new NetworkAddress($"Saved IPv4 {profile.PreferredPcAddress} (unavailable)", profile.PreferredPcAddress, null, "");
                    if (!addresses.Contains(selected)) addresses.Insert(1, selected);
                }
            }
            PcAddressCombo.ItemsSource = addresses;
            PcAddressCombo.SelectedItem = selected;
            ShowNetworkStatus(profile);
        }
        finally { _loadingProfile = wasLoading; }
    }

    private void ShowNetworkStatus(TvProfile? profile)
    {
        if (profile is null)
        {
            NetworkStatus.Text = $"{_networkAddresses.Count} PC IPv4 adapter address(es) available to browse. Add and select a TV in Devices to save an address or set its listener port.";
            return;
        }

        var resolved = ResolvePcAddress(profile, _networkAddresses);
        if (!string.IsNullOrWhiteSpace(profile.PreferredPcAddress))
            NetworkStatus.Text = resolved is null
                ? $"Saved IPv4 {profile.PreferredPcAddress} is unavailable. Reconnect that adapter, pick another, or choose Automatic."
                : $"Using saved PC IPv4 {resolved}. Sync the companion on the TV after changing its address or port.";
        else
            NetworkStatus.Text = resolved is null
                ? "Automatic could not verify an IPv4 route to this TV. Connect it by ADB over IPv4 or select the adapter the TV can reach."
                : $"Windows routes to this TV through PC IPv4 {resolved}. Sync the companion if this address changes.";
    }

    private void PcAddressChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initializing || _loadingProfile || _adbOperationInProgress ||
            PcAddressCombo.SelectedItem is not NetworkAddress selected) return;
        if (GetSelectedTvProfile() is not { } profile)
        {
            NetworkStatus.Text = $"Preview: {selected.DisplayName}. Add and select a TV in Devices to save an address for it.";
            return;
        }
        var previous = profile.PreferredPcAddress;
        if (selected == AutomaticAddress)
            profile.PreferredPcAddress = null;
        else if (_networkAddresses.Contains(selected))
            profile.PreferredPcAddress = selected.Address;
        else
            return;
        try
        {
            _settingsService.Save(_settings);
            ShowNetworkStatus(profile);
        }
        catch (Exception ex)
        {
            profile.PreferredPcAddress = previous;
            ShowNetworkSelection();
            NetworkStatus.Text = "Could not save the selected IPv4 adapter. The previous setting is unchanged.";
            SystemStatus.Text = $"Could not save the selected IPv4 adapter: {ex.Message}";
        }
    }

    private static string? ResolvePcAddress(TvProfile? profile, IReadOnlyList<NetworkAddress>? addresses = null)
    {
        if (profile is null) return null;
        var network = new NetworkService();
        try
        {
            var available = addresses ?? network.GetUsableIpv4Addresses();
            var candidate = !string.IsNullOrWhiteSpace(profile.PreferredPcAddress) ? profile.PreferredPcAddress :
                network.GetSourceIpv4(WindowsListenerService.ExpectedTriggerIpv4(profile.AdbSerial));
            return available.Any(address => address.Address == candidate) ? candidate : null;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return null; }
    }

    private void RefreshNetwork_Click(object sender, RoutedEventArgs e)
    {
        if (!LoadNetworkAddresses()) return;
        var profile = GetSelectedTvProfile();
        var refreshed = $"Addresses refreshed at {DateTime.Now:T}.";
        if (profile is null)
        {
            SetFeedback(NetworkStatus, $"{refreshed} {NetworkStatus.Text} Select a TV to check its UDP port.");
            SystemStatus.Text = $"{refreshed} Select a TV to check its UDP port.";
            return;
        }
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            SetFeedback(NetworkStatus, $"{refreshed} {NetworkStatus.Text}{Environment.NewLine}UDP port must be between 1 and 65535.");
            SystemStatus.Text = $"{refreshed} Enter a valid UDP port.";

            return;
        }

        var conflicting = _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) && other.UdpPort == port);
        var portResult = conflicting is not null
            ? $"UDP {port} is already assigned to '{conflicting.DisplayName}'."
            : _windowsListener.IsRunning(profile.Id) && profile.UdpPort == port
                ? $"UDP {port} is in use by this TV’s listener."
                : new NetworkService().IsUdpPortAvailable(port)
                    ? $"UDP {port} is available."
                    : $"UDP {port} is in use. It may be your existing listener. Do not start a second listener on this port.";
        SetFeedback(NetworkStatus, $"{refreshed} {NetworkStatus.Text}{Environment.NewLine}{portResult}");
        SystemStatus.Text = $"{refreshed} {portResult}";
    }

    private static bool SameAdbHost(string firstSerial, string secondSerial)
    {
        static string Host(string serial)
        {
            var value = serial.Trim();
            if (value.StartsWith("[", StringComparison.Ordinal))
            {
                var closingBracket = value.IndexOf(']');
                if (closingBracket >= 0)
                    return value[1..closingBracket];
            }

            var lastColon = value.LastIndexOf(':');
            return lastColon > 0 ? value[..lastColon] : value;
        }

        return Host(firstSerial).Equals(Host(secondSerial), StringComparison.OrdinalIgnoreCase);
    }

    private int GetSuggestedUdpPort()
    {
        var usedPorts = _settings.TvProfiles.Select(profile => profile.UdpPort).ToHashSet();
        var network = new NetworkService();
        var startPort = Math.Clamp(_settings.DefaultUdpPort, 1, 65535);
        for (var offset = 0; offset < 256; offset++)
        {
            var candidate = startPort + offset;
            if (candidate > 65535) candidate = 1024 + (candidate - 65536);
            if (!usedPorts.Contains(candidate) && network.IsUdpPortAvailable(candidate))
                return candidate;
        }
        return _settings.DefaultUdpPort;
    }

    private TvProfile? GetSelectedTvProfile() =>
        TvProfilesList.SelectedItem as TvProfile;

    private static string GetCompanionRollbackDirectory(TvProfile profile, string rollbackId)
    {
        if (!Guid.TryParse(profile.Id, out var profileId) ||
            !Guid.TryParse(rollbackId, out var backupId))
            throw new InvalidOperationException("The saved TV profile or companion backup identifier is invalid.");

        return Path.Combine(
            DesktopProfile.Current.DirectoryPath, "rollback",
            profileId.ToString("N"), backupId.ToString("N"));
    }

    private static bool AreApkSetsIdentical(
        IReadOnlyList<string> firstApkSet, IReadOnlyList<string> secondApkSet)
    {
        if (firstApkSet.Count == 0 || firstApkSet.Count != secondApkSet.Count)
            return false;

        var secondByName = secondApkSet.ToDictionary(
            path => Path.GetFileName(path) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        foreach (var firstPath in firstApkSet)
        {
            var fileName = Path.GetFileName(firstPath);
            if (string.IsNullOrWhiteSpace(fileName) ||
                !secondByName.TryGetValue(fileName, out var secondPath))
                return false;

            using var firstStream = File.OpenRead(firstPath);
            using var secondStream = File.OpenRead(secondPath);
            var firstHash = SHA256.HashData(firstStream);
            var secondHash = SHA256.HashData(secondStream);
            if (!CryptographicOperations.FixedTimeEquals(firstHash, secondHash))
                return false;
        }

        return true;
    }

    private void ClearPendingCompanionRollback(TvProfile profile, string rollbackId)
    {
        var previousId = profile.PendingCompanionRollbackId;
        if (!string.Equals(previousId, rollbackId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The pending companion recovery marker changed during the operation. The backup was retained.");

        profile.PendingCompanionRollbackId = null;
        try
        {
            _settingsService.Save(_settings);
        }
        catch
        {
            // Do not let the caller's finally block delete the only recovery copy
            // when the cleared marker could not be committed to durable settings.
            profile.PendingCompanionRollbackId = previousId;
            throw;
        }
    }

    private static bool HasPendingCompanionRollback(TvProfile profile)
    {
        if (!Guid.TryParse(profile.PendingCompanionRollbackId, out var backupId))
            return false;
        try
        {
            var directory = GetCompanionRollbackDirectory(profile, backupId.ToString("N"));
            return File.Exists(Path.Combine(directory, "base.apk"));
        }
        catch { return false; }
    }

    private async void LoadReceiverApps_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        if (profile is null)
        {
            System.Windows.MessageBox.Show("Pair and connect a TV first.", "No TV selected",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Looking for apps installed on the selected TV…";
        LoadAppsButton.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var adb = new AdbService(runner);
            var tvApps = new TvAppService(adb, runner);
            var packages = await tvApps.GetInstalledPackagesAsync(adbPath, profile.AdbSerial);
            var packageNames = packages.Select(p => p.PackageName).ToArray();

            // Never select the alphabetically first package: it is often a
            // system component, not a Miracast receiver. Prefer the saved
            // choice, then a known vendor receiver, otherwise leave it blank.
            var suggestedReceiver = packageNames.FirstOrDefault(name =>
                !string.IsNullOrWhiteSpace(profile.ReceiverPackage) &&
                name.Equals(profile.ReceiverPackage, StringComparison.OrdinalIgnoreCase))
                ?? RemoteKeySafety.KnownMiracastReceiverPackages.FirstOrDefault(candidate =>
                    packageNames.Contains(candidate, StringComparer.OrdinalIgnoreCase));

            var accessibility = await tvApps.GetAccessibilityStateAsync(adbPath, profile.AdbSerial);
            if (!string.Equals(GetSelectedTvProfile()?.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
            {
                SystemStatus.Text =
                    $"Finished inspecting {profile.DisplayName}, but another TV profile is now selected. Select that TV and load its apps to refresh the receiver list.";
                return;
            }

            // Apply all TV-specific UI data only after confirming that the
            // user has not switched profiles during either ADB request.
            ReceiverAppsCombo.ItemsSource = packageNames;
            ReceiverAppsCombo.SelectedItem = suggestedReceiver;
            if (suggestedReceiver is null)
                ReceiverAppsCombo.Text = "";
            var companionInstalled = packageNames.Contains(
                "io.github.denyssepta.miracastautoconnect", StringComparer.OrdinalIgnoreCase);
            var companionServiceEnabled = RemoteKeySafety.IsDevAccessibilityEnabled(accessibility);
            AccessibilityStatus.Text = companionServiceEnabled
                ? "Accessibility is enabled for Miracast AutoConnect."
                : companionInstalled
                    ? "Enable the Miracast AutoConnect service in TV accessibility settings to use the remote."
                    : "Install the TV companion, then enable Miracast AutoConnect in TV accessibility settings.";

            SystemStatus.Text = suggestedReceiver is null
                ? $"Loaded {packages.Count} installed packages from {profile.DisplayName}. No known vendor Miracast receiver package was found. Choose the correct installed receiver manually; no arbitrary system app was selected."
                : $"Loaded {packages.Count} installed packages from {profile.DisplayName}. Suggested receiver: {suggestedReceiver}. You can select a different installed app at any time.";
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not inspect TV apps: {ex.Message}";
            NotificationRequested?.Invoke("TV app inspection failed", ex.Message);
        }
        finally
        {
            LoadAppsButton.IsEnabled = true;
            EndAdbOperation();
        }
    }

    private async void LaunchReceiverApp_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        var packageName = ReceiverAppsCombo.Text.Trim();
        if (profile is null || string.IsNullOrWhiteSpace(packageName))
        {
            System.Windows.MessageBox.Show("Select a connected TV and an installed app package first.",
                "Receiver app required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Sending the open-app request to the TV…";
        LaunchAppButton.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            var result = await tvApps.LaunchPackageAsync(adbPath, profile.AdbSerial, packageName);
            if (!result.Success)
                throw new InvalidOperationException($"{result.StandardError} {result.StandardOutput}".Trim());

            profile.ReceiverPackage = packageName;
            _settingsService.Save(_settings);
            SystemStatus.Text = $"Launch request sent to {packageName} on {profile.DisplayName}. Verify on the TV that this is the intended Miracast receiver.";
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not launch selected app: {ex.Message}";
            NotificationRequested?.Invoke("TV app launch failed", ex.Message);
        }
        finally
        {
            LaunchAppButton.IsEnabled = true;
            EndAdbOperation();
        }
    }



    private async void SyncCompanionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        var packageName = ReceiverAppsCombo.Text.Trim();
        if (string.IsNullOrWhiteSpace(packageName))
            packageName = profile?.ReceiverPackage ?? "";
        var pcAddress = ResolvePcAddress(profile) ?? "";
        if (profile is null)
        {
            System.Windows.MessageBox.Show(
                "Select or pair an Android TV first.",
                "No TV selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            SystemStatus.Text = "Enter a valid UDP port between 1 and 65535.";
            return;
        }
        var conflictingListenerProfile = _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
            other.UdpPort == port);
        if (conflictingListenerProfile is not null)
        {
            System.Windows.MessageBox.Show(
                $"UDP port {port} is already used by the active listener for '{conflictingListenerProfile.DisplayName}'. " +
                "Each active TV profile must use its own UDP port; otherwise this TV's remote-button trigger could connect the wrong display. " +
                "Stop the other listener or assign a different port.",
                "UDP port belongs to another TV",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!IsUdpPortAvailableForProfile(profile, port))
        {
            var continueWithExistingListener = System.Windows.MessageBox.Show(
                $"UDP port {port} is already in use by another application. If this is your existing legacy Miracast listener, the companion can still be configured to send to it. Do not start another listener on the same port. Continue?",
                "UDP port already in use",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (continueWithExistingListener != MessageBoxResult.Yes) return;
        }

        var keyCodes = AndroidKeyCodesBox.Text.Trim();
        if (!Regex.IsMatch(keyCodes, @"^\d{1,5}(,\d{1,5})*$") ||
            keyCodes.Split(',').Any(value => !int.TryParse(value, out var code) || code is < 0 or > 65535))
        {
            SystemStatus.Text = "Android KeyEvent codes must be comma-separated integers from 0 to 65535. A Linux getevent code cannot be copied here without a verified mapping.";
            return;
        }

        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Sending the selected configuration to the TV…";
        SyncCompanionButton.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            var result = await tvApps.ConfigureCompanionAsync(
                adbPath, profile.AdbSerial,
                string.IsNullOrWhiteSpace(packageName) ? null : packageName,
                pcAddress, port, keyCodes,
                preserveExistingReceiver: string.IsNullOrWhiteSpace(packageName));
            if (!result.Success)
                throw new InvalidOperationException($"{result.StandardError} {result.StandardOutput}".Trim());

            if (!string.IsNullOrWhiteSpace(packageName))
                profile.ReceiverPackage = packageName;
            profile.UdpPort = port;
            profile.AndroidTriggerKeyCodes = keyCodes;
            profile.PendingRemoteSetup = false;
            _settingsService.Save(_settings);
            SystemStatus.Text = $"TV confirmed settings saved on {profile.DisplayName}. Remote keys: {keyCodes}. UDP port: {port}. No app reinstall is needed when changing key bindings.";
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not configure Android companion: {ex.Message}";
            NotificationRequested?.Invoke("Companion configuration failed", ex.Message);
        }
        finally
        {
            SyncCompanionButton.IsEnabled = true;
            EndAdbOperation();
        }
    }

    private async void OpenAccessibilitySettings_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        if (profile is null) return;
        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Opening Accessibility settings on the TV…";
        AccessibilitySettingsButton.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var result = await new ProcessRunner().RunAsync(
                adbPath,
                ["-s", profile.AdbSerial, "shell", "am", "start", "-a", "android.settings.ACCESSIBILITY_SETTINGS"],
                TimeSpan.FromSeconds(15));
            if (!result.Success)
                throw new InvalidOperationException($"{result.StandardError} {result.StandardOutput}".Trim());
            SystemStatus.Text = "Accessibility settings opened on the TV.";
            AccessibilityStatus.Text = "Opened Accessibility settings on the TV. Enable the Miracast AutoConnect service manually if the installed APK provides it; Windows cannot silently grant this user consent.";
        }
        catch (Exception ex)
        {
            AccessibilityStatus.Text = $"Could not open Accessibility settings: {ex.Message}";
            SystemStatus.Text = AccessibilityStatus.Text;
            NotificationRequested?.Invoke("Could not open TV Accessibility settings", ex.Message);
        }
        finally
        {
            AccessibilitySettingsButton.IsEnabled = true;
            EndAdbOperation();
        }
    }

    private async void InspectCompanionSignature_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        if (profile is null)
        {
            System.Windows.MessageBox.Show("Pair and select a TV first.", "No TV selected",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Checking the TV companion’s signing certificate…";
        InspectSignatureButton.IsEnabled = false;
        string? pulledApk = null;
        string? tempDirectory = null;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            tempDirectory = Path.Combine(Path.GetTempPath(), "MiracastAutoConnect", Guid.NewGuid().ToString("N"));
            SystemStatus.Text = "Reading installed companion APK set from the TV…";
            var installedApks = await tvApps.PullInstalledApksAsync(
                adbPath, profile.AdbSerial, "io.github.denyssepta.miracastautoconnect", tempDirectory);
            pulledApk = installedApks.FirstOrDefault(path =>
                Path.GetFileName(path).Equals("base.apk", StringComparison.OrdinalIgnoreCase));
            if (pulledApk is null)
                throw new InvalidDataException("The installed companion backup does not contain base.apk.");

            SystemStatus.Text = "Checking Android SDK Build-Tools…";
            var buildTools = new AndroidBuildToolsManager();
            await buildTools.EnsureBuildToolsAsync(new Progress<string>(message => SystemStatus.Text = message));
            var signatures = new ApkSignatureService(runner);
            var installed = await signatures.ReadSignerAsync(pulledApk);
            var installedFingerprint = installed.CertificateSha256;

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select the companion APK to compare",
                Filter = "Android application package (*.apk)|*.apk",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog(this) == true)
            {
                var candidate = await signatures.ReadSignerAsync(dialog.FileName);
                var same = string.Equals(
                    installedFingerprint, candidate.CertificateSha256, StringComparison.OrdinalIgnoreCase);
                SystemStatus.Text = same
                    ? $"SIGNATURE MATCH. Installed companion and candidate APK use the same signer certificate (SHA-256: {installedFingerprint}). This is a necessary, but not sufficient, condition for an in-place update; package identity and Android version rules must also match."
                    : $"SIGNATURE MISMATCH. Installed companion SHA-256: {installedFingerprint}. Candidate APK SHA-256: {candidate.CertificateSha256}. An in-place update will be rejected; use Install / update again; it will offer a confirmed uninstall-and-reinstall fallback for the companion.";
            }
            else
            {
                SystemStatus.Text = $"Installed companion signer SHA-256: {installedFingerprint}. Select a candidate APK later to compare. The certificate is public metadata; this does not reveal the private signing key.";
            }
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not inspect installed companion signature: {ex.Message}";
            NotificationRequested?.Invoke("Companion signature check failed", ex.Message);
        }
        finally
        {
            try
            {
                if (tempDirectory is not null && Directory.Exists(tempDirectory))
                    Directory.Delete(tempDirectory, recursive: true);
            }
            catch { }
            InspectSignatureButton.IsEnabled = true;
            EndAdbOperation();
        }
    }

    private async void InstallCompanionApk_Click(object sender, RoutedEventArgs e) =>
        await InstallCompanionApkAsync(forceCustom: false);

    private async void InstallCustomCompanionApk_Click(object sender, RoutedEventArgs e) =>
        await InstallCompanionApkAsync(forceCustom: true);

    private async Task InstallCompanionApkAsync(bool forceCustom)
    {
        if (HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB operation is already running. Wait for it to finish before starting this operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        if (profile is null)
        {
            System.Windows.MessageBox.Show("Pair and select a TV first.", "No TV selected",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (Guid.TryParse(profile.PendingCompanionRollbackId, out var pendingBackupId))
        {
            var pendingDirectory = GetCompanionRollbackDirectory(profile, pendingBackupId.ToString("N"));
            if (Directory.Exists(pendingDirectory))
            {
                SystemStatus.Text = $"A previous companion replacement has an unresolved backup at {pendingDirectory}. Recover it before starting another replacement.";
                RecoverCompanionButton.IsEnabled = GetSelectedTvProfile() is { } selectedProfile &&
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(selectedProfile);
                return;
            }

            // The user removed the backup outside the application. Do not keep
            // a dead recovery pointer that blocks future installation attempts.
            profile.PendingCompanionRollbackId = null;
            _settingsService.Save(_settings);
            RecoverCompanionButton.IsEnabled = false;
        }

        var bundledApk = Path.Combine(AppContext.BaseDirectory, "companion", "MiracastAutoConnect.apk");
        var selectedApk = !forceCustom && File.Exists(bundledApk) ? bundledApk : null;
        if (selectedApk is null)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Miracast AutoConnect Android TV APK",
                Filter = "Android application package (*.apk)|*.apk",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true) return;
            selectedApk = dialog.FileName;
        }

        if (!Presentation.StyledConfirmation.Ask(this, "Install TV companion",
            $"Install or update Miracast AutoConnect on {profile.DisplayName}? An in-place update preserves the companion’s data. If Android cannot update it safely, we’ll ask separately before replacing it.",
            "Install")) return;
        if (!TryBeginAdbOperation()) return;
        if (!_companionOperationsInProgress.Add(profile.Id))
        {
            EndAdbOperation();
            SystemStatus.Text = "A companion installation or recovery operation is already running. Wait for it to finish before starting another.";
            return;
        }
        if (!TrySaveCompanionUiSettings(profile, out var companionSettingsError))
        {
            _companionOperationsInProgress.Remove(profile.Id);
            EndAdbOperation();
            SystemStatus.Text = companionSettingsError;
            return;
        }

        RecoverCompanionButton.IsEnabled = false;
        InstallApkButton.IsEnabled = false;
        InstallCustomApkButton.IsEnabled = false;
        ReceiverAppsCombo.IsEnabled = false;
        LoadAppsButton.IsEnabled = false;
        SyncCompanionButton.IsEnabled = false;
        PcAddressCombo.IsEnabled = false;
        RefreshNetworkButton.IsEnabled = false;
        PortBox.IsEnabled = false;
        AndroidKeyCodesBox.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);

            SystemStatus.Text = "Validating APK package identity…";
            var buildTools = new AndroidBuildToolsManager();
            await buildTools.EnsureBuildToolsAsync(new Progress<string>(message => SystemStatus.Text = message));
            var signatureService = new ApkSignatureService(runner);
            var candidatePackage = await signatureService.ReadPackageNameAsync(selectedApk);
            const string companionPackage = "io.github.denyssepta.miracastautoconnect";
            if (!string.Equals(candidatePackage, companionPackage, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Selected APK package is {candidatePackage}, not {companionPackage}. Nothing was installed.");

            var result = await tvApps.InstallOrUpdateApkAsync(adbPath, profile.AdbSerial, selectedApk);
            if (!result.Success)
            {
                var errorText = $"{result.StandardError} {result.StandardOutput}";
                var isSignatureMismatch =
                    errorText.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
                    errorText.Contains("signatures do not match", StringComparison.OrdinalIgnoreCase) ||
                    errorText.Contains("signatures are inconsistent", StringComparison.OrdinalIgnoreCase) ||
                    errorText.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase) ||
                    errorText.Contains("version downgrade", StringComparison.OrdinalIgnoreCase);

                if (!isSignatureMismatch)
                    throw new InvalidOperationException(errorText.Trim());

                var packageName = candidatePackage;
                if (!string.Equals(packageName, companionPackage, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"The APK package is {packageName}, not the companion package {companionPackage}. It was not uninstalled.");

                var replacementConfirmation = Presentation.StyledConfirmation.Ask(this,
                    "Replace companion application",
                    "Android rejected the in-place update because the signing certificate or version code is incompatible.\n\n" +
                    "Replace the old companion by uninstalling it and installing this APK? " +
                    "This erases the old companion's private app data and may require enabling its Accessibility service again. " +
                    "Your Windows TV profile and its saved configuration remain on this PC. " +
                    "Only the Miracast AutoConnect companion will be removed; the TV receiver app and other apps are untouched.",
                    "Replace companion", warning: true);
                if (!replacementConfirmation)
                {
                    SystemStatus.Text = "Update cancelled. The installed companion remains unchanged.";
                    return;
                }

                // Preserve a copy of the currently installed APK before the destructive
                // step. If the candidate APK cannot be installed, restore the previous
                // binary so the TV is not left without a working companion.
                var rollbackId = Guid.NewGuid().ToString("N");
                var rollbackDirectory = GetCompanionRollbackDirectory(profile, rollbackId);
                try
                {
                    SystemStatus.Text = "Backing up all installed companion APK components before replacement…";
                    var rollbackApks = await tvApps.PullInstalledApksAsync(
                        adbPath, profile.AdbSerial, companionPackage, rollbackDirectory);

                    // Persist the recovery pointer only after the complete backup
                    // exists, but before the destructive uninstall. If the process
                    // or PC exits mid-upgrade, the next launch can still recover it.
                    profile.PendingCompanionRollbackId = rollbackId;
                    _settingsService.Save(_settings);
                    RecoverCompanionButton.IsEnabled = false;

                    SystemStatus.Text = "Removing the old companion…";
                    var uninstall = await tvApps.UninstallPackageAsync(adbPath, profile.AdbSerial, companionPackage);
                    if (!uninstall.Success)
                    {
                        var stillInstalled = await tvApps.IsPackageInstalledAsync(
                            adbPath, profile.AdbSerial, companionPackage);
                        if (!stillInstalled)
                        {
                            var recovery = await tvApps.InstallMultipleApksAsync(
                                adbPath, profile.AdbSerial, rollbackApks);
                            if (recovery.Success)
                            {
                                var recoveryConfiguration = await ConfigureCompanionAfterInstallAsync(adbPath, profile);
                                ClearPendingCompanionRollback(profile, rollbackId);
                                RecoverCompanionButton.IsEnabled = false;
                                throw new InvalidOperationException(
                                    $"ADB reported an uninstall error, but the old companion had already been removed. The previous APK set was restored. Re-enable Accessibility if needed. {recoveryConfiguration} Original uninstall error: {uninstall.StandardError} {uninstall.StandardOutput}".Trim());
                            }

                            throw new InvalidOperationException(
                                $"ADB reported an uninstall error and the companion is no longer installed. Automatic recovery failed: {recovery.StandardError} {recovery.StandardOutput}. Complete backup retained; use Recover previous companion backup.");
                        }

                        ClearPendingCompanionRollback(profile, rollbackId);
                        RecoverCompanionButton.IsEnabled = false;
                        throw new InvalidOperationException(
                            $"Could not uninstall the old companion; it is still installed. {uninstall.StandardError} {uninstall.StandardOutput}".Trim());
                    }

                    SystemStatus.Text = "Installing the new companion…";
                    var replacement = await tvApps.InstallOrUpdateApkAsync(adbPath, profile.AdbSerial, selectedApk);
                    if (!replacement.Success)
                    {
                        SystemStatus.Text = "The new APK failed to install. Restoring the previous companion version…";
                        var rollback = await tvApps.InstallMultipleApksAsync(adbPath, profile.AdbSerial, rollbackApks);
                        var installError = $"{replacement.StandardError} {replacement.StandardOutput}".Trim();
                        if (rollback.Success)
                        {
                            var rollbackConfiguration = await ConfigureCompanionAfterInstallAsync(adbPath, profile);
                            ClearPendingCompanionRollback(profile, rollbackId);
                            RecoverCompanionButton.IsEnabled = false;
                            throw new InvalidOperationException(
                                $"The new APK could not be installed. The previous companion APK set was restored, but its private app data was erased by the uninstall and Accessibility may need to be enabled again. {rollbackConfiguration} Candidate error: {installError}");
                        }

                        throw new InvalidOperationException(
                            $"The new APK could not be installed, and automatic rollback also failed. Candidate error: {installError}. Rollback error: {rollback.StandardError} {rollback.StandardOutput}. Complete backup retained; use Recover previous companion backup.");
                    }

                    var replacementConfigurationStatus = await ConfigureCompanionAfterInstallAsync(adbPath, profile);
                    ClearPendingCompanionRollback(profile, rollbackId);
                    RecoverCompanionButton.IsEnabled = false;
                    SystemStatus.Text =
                        $"Companion replaced on {profile.DisplayName}. Windows profile settings were preserved. " +
                        "Re-enable the companion Accessibility service on the TV if necessary. " + replacementConfigurationStatus;
                    return;
                }
                finally
                {
                    if (!string.Equals(profile.PendingCompanionRollbackId, rollbackId, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (Directory.Exists(rollbackDirectory)) Directory.Delete(rollbackDirectory, recursive: true); } catch { }
                    }
                    else
                    {
                        RecoverCompanionButton.IsEnabled = GetSelectedTvProfile() is { } selectedProfile &&
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(selectedProfile);
                    }
                }
            }

            var configurationStatus = await ConfigureCompanionAfterInstallAsync(adbPath, profile);
            SystemStatus.Text = $"APK installed/updated on {profile.DisplayName}. Existing app data was preserved by adb install -r. {configurationStatus} {result.StandardOutput.Trim()}";
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"APK installation/replacement failed: {ex.Message}";
            NotificationRequested?.Invoke("Companion installation failed", ex.Message);
        }
        finally
        {
            _companionOperationsInProgress.Remove(profile.Id);
            InstallApkButton.IsEnabled = true;
            InstallCustomApkButton.IsEnabled = true;
            ReceiverAppsCombo.IsEnabled = true;
            LoadAppsButton.IsEnabled = true;
            SyncCompanionButton.IsEnabled = true;
            PcAddressCombo.IsEnabled = true;
            RefreshNetworkButton.IsEnabled = true;
            AndroidKeyCodesBox.IsEnabled = true;
            UpdateListenerControls();
            RecoverCompanionButton.IsEnabled = GetSelectedTvProfile() is { } selectedProfile &&
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(selectedProfile);
            EndAdbOperation();
        }
    }

    private async void RecoverCompanionBackup_Click(object sender, RoutedEventArgs e)
    {
        if (HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB operation is already running. Wait for it to finish before starting this operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        if (profile is null || !Guid.TryParse(profile.PendingCompanionRollbackId, out var backupId))
            return;

        var backupDirectory = GetCompanionRollbackDirectory(profile, backupId.ToString("N"));
        if (!HasPendingCompanionRollback(profile))
        {
            SystemStatus.Text = $"The saved companion backup is missing or incomplete: {backupDirectory}";
            RecoverCompanionButton.IsEnabled = false;
            return;
        }

        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Preparing to recover the previous TV companion…";
        if (!_companionOperationsInProgress.Add(profile.Id))
        {
            EndAdbOperation();
            SystemStatus.Text = "A companion installation or recovery operation is already running. Wait for it to finish before starting another.";
            return;
        }
        if (!TrySaveCompanionUiSettings(profile, out var companionSettingsError))
        {
            _companionOperationsInProgress.Remove(profile.Id);
            EndAdbOperation();
            SystemStatus.Text = companionSettingsError;
            return;
        }

        RecoverCompanionButton.IsEnabled = false;
        InstallApkButton.IsEnabled = false;
        InstallCustomApkButton.IsEnabled = false;
        ReceiverAppsCombo.IsEnabled = false;
        LoadAppsButton.IsEnabled = false;
        SyncCompanionButton.IsEnabled = false;
        PcAddressCombo.IsEnabled = false;
        RefreshNetworkButton.IsEnabled = false;
        PortBox.IsEnabled = false;
        AndroidKeyCodesBox.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var adb = new AdbService(new ProcessRunner());
            var start = await adb.StartServerAsync(adbPath);
            if (!start.Success)
                throw new InvalidOperationException($"ADB server could not start: {start.StandardError}");

            var runner = new ProcessRunner();
            var tvApps = new TvAppService(adb, runner);
            var backupApks = Directory.GetFiles(backupDirectory, "*.apk", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path).Equals("base.apk", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ToArray();
            var baseApk = backupApks.FirstOrDefault(path =>
                Path.GetFileName(path).Equals("base.apk", StringComparison.OrdinalIgnoreCase));
            if (baseApk is null)
                throw new InvalidDataException("The saved backup does not contain base.apk.");

            // Validate the backup package identity before uninstalling anything
            // from the TV. The recovery folder is local data and must not be
            // trusted merely because its ID was persisted in settings.
            var buildTools = new AndroidBuildToolsManager();
            await buildTools.EnsureBuildToolsAsync(new Progress<string>(message => SystemStatus.Text = message));
            var packageName = await new ApkSignatureService(runner).ReadPackageNameAsync(baseApk);
            if (!string.Equals(packageName, "io.github.denyssepta.miracastautoconnect", StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The saved backup belongs to {packageName}, not the Miracast AutoConnect companion. No TV apps were changed.");

            var currentlyInstalled = await tvApps.IsPackageInstalledAsync(
                adbPath, profile.AdbSerial, "io.github.denyssepta.miracastautoconnect");
            if (currentlyInstalled)
            {
                // The app may have exited after persisting the recovery marker
                // but before uninstalling the old companion. Compare the live
                // installed APK set with the backup first; if identical, clear
                // the stale marker without uninstalling or erasing app data.
                var comparisonDirectory = Path.Combine(
                    Path.GetTempPath(), "MiracastAutoConnect", "recovery-check", Guid.NewGuid().ToString("N"));
                try
                {
                    var currentApks = await tvApps.PullInstalledApksAsync(
                        adbPath, profile.AdbSerial, "io.github.denyssepta.miracastautoconnect", comparisonDirectory);
                    if (AreApkSetsIdentical(currentApks, backupApks))
                    {
                        ClearPendingCompanionRollback(profile, backupId.ToString("N"));
                        try { Directory.Delete(backupDirectory, recursive: true); } catch { }
                        RecoverCompanionButton.IsEnabled = false;
                        SystemStatus.Text =
                            $"The installed companion on {profile.DisplayName} already matches the saved backup. No uninstall was needed and its current app data was preserved; the stale recovery marker was cleared.";
                        NotificationRequested?.Invoke("Companion recovery not needed", profile.DisplayName);
                        return;
                    }
                }
                finally
                {
                    try { if (Directory.Exists(comparisonDirectory)) Directory.Delete(comparisonDirectory, recursive: true); } catch { }
                }

                var confirm = System.Windows.MessageBox.Show(
                    "A different companion version is currently installed on this TV. Recovering the saved backup requires uninstalling that package first and will erase its current private app data. The saved Windows TV profile will remain unchanged. Continue?",
                    "Recover previous companion",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;

                var uninstall = await tvApps.UninstallPackageAsync(
                    adbPath, profile.AdbSerial, "io.github.denyssepta.miracastautoconnect");
                if (!uninstall.Success)
                {
                    if (await tvApps.IsPackageInstalledAsync(
                        adbPath, profile.AdbSerial, "io.github.denyssepta.miracastautoconnect"))
                        throw new InvalidOperationException(
                            $"The current companion could not be safely removed. The saved backup remains available. {uninstall.StandardError} {uninstall.StandardOutput}".Trim());
                }
            }

            SystemStatus.Text = "Restoring the previous companion APK set…";
            var restored = await tvApps.InstallMultipleApksAsync(adbPath, profile.AdbSerial, backupApks);
            if (!restored.Success)
                throw new InvalidOperationException(
                    $"Android rejected the saved companion backup. The backup was retained at {backupDirectory}. {restored.StandardError} {restored.StandardOutput}".Trim());

            var configurationStatus = await ConfigureCompanionAfterInstallAsync(adbPath, profile);
            ClearPendingCompanionRollback(profile, backupId.ToString("N"));
            try { Directory.Delete(backupDirectory, recursive: true); } catch { }
            RecoverCompanionButton.IsEnabled = false;
            SystemStatus.Text =
                $"Previous companion APK restored on {profile.DisplayName}. Its private app data was not part of the backup, so Accessibility may need to be enabled again. {configurationStatus}";
            NotificationRequested?.Invoke("Previous companion restored", profile.DisplayName);
        }
        catch (Exception ex)
        {
            SystemStatus.Text = $"Could not recover the previous companion: {ex.Message}";
            NotificationRequested?.Invoke("Companion recovery failed", ex.Message);
        }
        finally
        {
            _companionOperationsInProgress.Remove(profile.Id);
            InstallApkButton.IsEnabled = true;
            InstallCustomApkButton.IsEnabled = true;
            ReceiverAppsCombo.IsEnabled = true;
            LoadAppsButton.IsEnabled = true;
            SyncCompanionButton.IsEnabled = true;
            PcAddressCombo.IsEnabled = true;
            RefreshNetworkButton.IsEnabled = true;
            AndroidKeyCodesBox.IsEnabled = true;
            UpdateListenerControls();
            RecoverCompanionButton.IsEnabled = GetSelectedTvProfile() is { } selectedProfile &&
                _companionOperationsInProgress.Count == 0 && HasPendingCompanionRollback(selectedProfile);
            EndAdbOperation();
        }
    }

    private bool TrySaveCompanionUiSettings(TvProfile profile, out string error)
    {
        error = "";
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            error = "Enter a valid UDP port between 1 and 65535 before installing or recovering the companion.";
            return false;
        }

        var pcAddress = ResolvePcAddress(profile) ?? "";
        if (!System.Net.IPAddress.TryParse(pcAddress, out var parsedAddress) ||
            parsedAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            error = "Select a usable PC IPv4 adapter before installing or recovering the companion.";
            return false;
        }

        var keyCodes = AndroidKeyCodesBox.Text.Trim();
        if (!Regex.IsMatch(keyCodes, @"^\d{1,5}(,\d{1,5})*$") ||
            keyCodes.Split(',').Any(value => !int.TryParse(value, out var code) || code is < 0 or > 65535))
        {
            error = "Enter valid comma-separated Android KeyEvent codes before installing or recovering the companion.";
            return false;
        }

        var receiverPackage = ReceiverAppsCombo.Text.Trim();
        if (!string.IsNullOrWhiteSpace(receiverPackage) &&
            !Regex.IsMatch(receiverPackage, @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
        {
            error = "The selected receiver must be a valid Android package name.";
            return false;
        }

        profile.UdpPort = port;
        if (profile.AndroidTriggerKeyCodes != keyCodes) profile.PendingRemoteSetup = false;
        profile.AndroidTriggerKeyCodes = keyCodes;
        if (!string.IsNullOrWhiteSpace(receiverPackage))
            profile.ReceiverPackage = receiverPackage;
        try
        {
            _settingsService.Save(_settings);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not save the selected TV companion settings: {ex.Message}";
            return false;
        }
    }

    private async Task<string> ConfigureCompanionAfterInstallAsync(string adbPath, TvProfile profile)
    {
        // Use the immutable profile snapshot captured before the asynchronous
        // operation. The user may switch the selected TV while ADB is running.
        var packageName = profile.ReceiverPackage;
        var pcAddress = ResolvePcAddress(profile);
        if (pcAddress is null)
            return "The APK is installed, but no usable PC IPv4 address was available. Choose an adapter in Projection and sync the companion.";
        var port = profile.UdpPort;
        var keyCodes = profile.AndroidTriggerKeyCodes;

        var portConflict = _settings.TvProfiles.FirstOrDefault(other =>
            !other.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
            other.UdpPort == port);
        if (portConflict is not null)
            return $"The APK is installed, but UDP port {port} is also assigned to '{portConflict.DisplayName}'. Choose a unique port and sync the companion before using the remote button.";

        try
        {
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            var configured = await tvApps.ConfigureCompanionAsync(
                adbPath, profile.AdbSerial, packageName, pcAddress, port, keyCodes,
                preserveExistingReceiver: string.IsNullOrWhiteSpace(packageName));
            if (!configured.Success)
                return $"The APK is installed, but automatic configuration failed: {configured.StandardError} {configured.StandardOutput}".Trim();

            if (!string.IsNullOrWhiteSpace(packageName))
                profile.ReceiverPackage = packageName;
            profile.UdpPort = port;
            profile.AndroidTriggerKeyCodes = keyCodes;
            profile.PendingRemoteSetup = false;
            _settingsService.Save(_settings);

            var accessibility = await tvApps.GetAccessibilityStateAsync(adbPath, profile.AdbSerial);
            var serviceEnabled = RemoteKeySafety.IsDevAccessibilityEnabled(accessibility);
            var receiverStatus = string.IsNullOrWhiteSpace(packageName)
                ? "No receiver app is selected yet; choose one and sync it later."
                : $"Receiver package {packageName} was configured.";
            var portWarning = IsUdpPortAvailableForProfile(profile, port)
                ? ""
                : $" UDP {port} is already in use; this may be the existing legacy listener. Do not start a second listener on the same port.";
            return serviceEnabled
                ? $"PC IP {pcAddress}, UDP port {port}, and key codes were sent to the companion. {receiverStatus} Accessibility service is enabled.{portWarning}"
                : $"PC IP {pcAddress}, UDP port {port}, and key codes were sent to the companion. {receiverStatus} IMPORTANT: enable Miracast AutoConnect under TV Settings → Accessibility before using the remote button.{portWarning}";
        }
        catch (Exception ex)
        {
            return $"The APK is installed, but automatic configuration could not be completed: {ex.Message}";
        }
    }

    private sealed record ObservedKeyApp(string ProfileId, string Serial, TvPackage Package, DateTimeOffset ObservedAt);
    private ObservedKeyApp? _observedKeyApp;

    private TvPackage? GetEligibleObservedKeyApp(TvProfile profile)
    {
        if (_observedKeyApp is not { } observation || profile.OriginalKeyHandlerDisabledByManager ||
            observation.ProfileId != profile.Id || observation.Serial != profile.AdbSerial ||
            DateTimeOffset.UtcNow - observation.ObservedAt > TimeSpan.FromMinutes(5))
            return null;

        return RemoteKeySafety.IsEligibleUserApp(observation.Package, profile.ReceiverPackage, ReceiverAppsCombo.Text.Trim())
            ? observation.Package : null;
    }

    private void UpdateKeyAppButtons(TvProfile? profile)
    {
        var available = !_initializing && !_loadingProfile && !_adbOperationInProgress && !_keyHandlerOperationInProgress;
        DisableOriginalHandlerButton.IsEnabled = available && profile is not null && GetEligibleObservedKeyApp(profile) is not null;
        RestoreOriginalHandlerButton.IsEnabled = available && profile?.OriginalKeyHandlerDisabledByManager == true &&
            !string.IsNullOrWhiteSpace(profile.DetectedKeyHandlerPackage);
    }

    private void SetRemoteCaptureFeedback(string message)
    {
        CapturedKeyStatus.Text = message;
        // The global footer is an accessible live region. Don't announce each countdown tick twice.
        SystemStatus.Text = message;
    }

    private sealed record RemoteBindingRow(int Code, string Label);

    private static string RemoteLabel(int code, string fallback = "Remote button") => code switch
    {
        3 => "Home", 4 => "Back", 19 => "D-pad up", 20 => "D-pad down",
        21 => "D-pad left", 22 => "D-pad right", 23 => "D-pad center",
        24 => "Volume up", 25 => "Volume down", 26 => "Power", 66 => "Enter",
        82 => "Menu", 85 => "Play / pause", 86 => "Stop", 87 => "Next", 88 => "Previous",
        >= 7 and <= 16 => $"Number {code - 7}",
        >= 131 and <= 142 => $"F{code - 130}",
        >= 188 and <= 203 => $"Button {code - 187}",
        _ => fallback
    };
    private System.Windows.Controls.ListBox? BindingList =>
        FindName("RemoteBindingsList") as System.Windows.Controls.ListBox;
    private int? SelectedBinding => (BindingList?.SelectedItem as RemoteBindingRow)?.Code;

    private void RefreshRemoteBindings()
    {
        if (BindingList is not { } list) return;
        var selected = SelectedBinding;
        var rows = RemoteBindings.Parse(AndroidKeyCodesBox.Text)
            .Select(code => new RemoteBindingRow(code, RemoteLabel(code))).ToArray();
        list.ItemsSource = rows;
        list.SelectedItem = rows.FirstOrDefault(row => row.Code == selected);
        UpdateBindingButtons();
    }

    private void UpdateBindingButtons()
    {
        var enabled = !_initializing && !_adbOperationInProgress && GetSelectedTvProfile() is not null && SelectedBinding is not null;
        if (FindName("RemoveRemoteBindingButton") is System.Windows.Controls.Button remove)
        {
            remove.IsEnabled = enabled && BindingList?.Items.Count > 1;
            remove.ToolTip = BindingList?.Items.Count == 1 ? "Replace the last binding. At least one key is required." : null;
        }
        if (FindName("ReplaceRemoteBindingButton") is System.Windows.Controls.Button replace) replace.IsEnabled = enabled;
    }

    private void RemoteBindingsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateBindingButtons();

    private void RemoteBindingCodes_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_initializing) RefreshRemoteBindings();
    }

    private void SaveRemoteBindings(TvProfile profile, int[] keys)
    {
        var previous = (profile.AndroidTriggerKeyCodes, profile.PendingRemoteSetup);
        profile.AndroidTriggerKeyCodes = RemoteBindings.Format(keys);
        profile.PendingRemoteSetup = false;
        try { _settingsService.Save(_settings); }
        catch { (profile.AndroidTriggerKeyCodes, profile.PendingRemoteSetup) = previous; throw; }
        AndroidKeyCodesBox.Text = profile.AndroidTriggerKeyCodes;
        RefreshRemoteBindings();
    }

    private void RemoveSelectedRemoteBinding_Click(object sender, RoutedEventArgs e)
    {
        if (_adbOperationInProgress || GetSelectedTvProfile() is not { } profile || SelectedBinding is not int code) return;
        var keys = RemoteBindings.Parse(AndroidKeyCodesBox.Text);
        if (keys.Length < 2) return;
        try
        {
            SaveRemoteBindings(profile, keys.Where(key => key != code).ToArray());
            SetRemoteCaptureFeedback($"Removed Android key {code} on this PC. Choose Sync to TV to apply the change.");
        }
        catch (Exception ex) { SetRemoteCaptureFeedback($"Could not remove the key: {ex.Message}"); }
    }

    private async void ReplaceSelectedRemoteBinding_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedBinding is int code) await CaptureRemoteKeyAsync(code);
    }

    private async void CaptureRemoteKey_Click(object sender, RoutedEventArgs e) => await CaptureRemoteKeyAsync(null);

    private async Task CaptureRemoteKeyAsync(int? replaceCode, Action<int, string>? previewOnly = null)
    {
        if (!TryBeginAdbOperation())
        {
            SetRemoteCaptureFeedback("Another TV operation is running. Wait, then retry remote capture.");
            return;
        }

        if (GetSelectedTvProfile() is not { } profile)
        {
            SetRemoteCaptureFeedback("Add and select a TV before capturing a remote button.");
            EndAdbOperation();
            return;
        }

        _observedKeyApp = null;
        UpdateKeyAppButtons(profile);
        UpdateBindingButtons();
        if (!profile.OriginalKeyHandlerDisabledByManager)
            OriginalKeyHandlerStatus.Text = "No app change was made. Looking for a remote key.";
        SetRemoteCaptureFeedback("Preparing remote capture. Wait for the prompt before pressing the button.");

        string? adbPath = null;
        TvAppService? tvApps = null;
        var modeRequested = false;
        var previewActive = false;
        try
        {
            var tools = new AdbToolManager();
            adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var adb = new AdbService(runner);
            tvApps = new TvAppService(adb, runner);
            var accessibility = await tvApps.GetAccessibilityStateAsync(adbPath, profile.AdbSerial);
            if (!RemoteKeySafety.IsDevAccessibilityEnabled(accessibility))
            {
                SetRemoteCaptureFeedback("The TV companion’s Accessibility service is off. Open Accessibility on the TV, enable this companion, and retry.");
                return;
            }

            // Even if ADB drops during the enable command, try to turn off this app's
            // temporary capture mode in finally. The companion also expires it itself.
            modeRequested = true;
            var mode = await tvApps.SetRemoteKeyCaptureModeAsync(adbPath, profile.AdbSerial, enabled: true);
            if (!mode.Success)
                throw new InvalidOperationException($"Could not enable temporary key capture: {mode.StandardError} {mode.StandardOutput}".Trim());
            var marker = await tvApps.MarkRemoteKeyCaptureAsync(adbPath, profile.AdbSerial);

            const int duration = 8;
            string? detected = null;
            previewActive = true;
            var preview = new Progress<string>(name =>
            {
                if (!previewActive) return;
                detected = $"Detected {name}. No more presses needed.";
                if (previewOnly != null)
                {
                    var label = name.Replace("KEYCODE_", "").Replace("DPAD_", "D-pad ").Replace('_', ' ');
                    Setup.Title.Text = $"{label} detected";
                    Setup.Intro.Text = "Release the button. AutoConnect will check that only one button was pressed.";
                    Setup.Detail.Text = "";
                    detected = "Checking the captured button…";
                    Setup.Next.Content = "Checking button…";
                }
                SetRemoteCaptureFeedback(detected);
            });
            var captureTask = tvApps.CaptureAndroidRemoteKeyAsync(adbPath, profile.AdbSerial, TimeSpan.FromSeconds(duration),
                onOutputLine: RemoteKeySafety.PreviewFirstKey(marker, preview));
            SetRemoteCaptureFeedback("Ready. Press the remote button once now. 8 seconds remaining.");
            if (previewOnly != null)
            {
                Setup.Title.Text = "Press your button now";
                Setup.Intro.Text = "Press once and release. Avoid the navigation and power buttons.";
                Setup.Next.Content = "Listening for a button…";
            }
            for (var left = duration - 1; left > 0; left--)
            {
                if (await Task.WhenAny(captureTask, Task.Delay(1000)) == captureTask) break;
                CapturedKeyStatus.Text = $"{detected ?? "Press the remote button once."} {left} second{(left == 1 ? "" : "s")} remaining.";
            }
            if (!captureTask.IsCompleted)
                CapturedKeyStatus.Text = "Finishing remote capture…";
            var observation = RemoteKeySafety.Observe(await captureTask, marker);
            previewActive = false;
            if (!observation.CaptureMarkerFound)
            {
                SetRemoteCaptureFeedback("Could not verify the start of this capture. No key or app setting changed. Try again.");
                return;
            }

            var playHint = !observation.OpenedPlayStore ? "" : observation.PlayStoreTarget is { } marketTarget
                ? $" Google Play opened the store page for {RemoteKeySafety.DisplayApp(marketTarget)}. The shortcut app might be missing or turned off. This is not a Google Play key binding; Google Play won’t be disabled."
                : " Google Play opened. It may be a redirect for a missing or disabled shortcut app. Google Play won’t be disabled.";
            if (observation.DifferentKeys)
            {
                SetRemoteCaptureFeedback("Detected different buttons. Nothing was saved. Retry with just one button." + playHint);
                if (!profile.OriginalKeyHandlerDisabledByManager)
                    OriginalKeyHandlerStatus.Text = "No app was associated with this capture.";
                return;
            }
            if (observation.Code is not { } code || observation.KeyName is not { } keyName)
            {
                var devices = await adb.GetDevicesAsync(adbPath);
                if (!devices.Any(device => device.Serial == profile.AdbSerial && device.State == "device"))
                    SetRemoteCaptureFeedback("ADB disconnected during capture. Reconnect or authorize the TV and try again. No key or app setting changed." + playHint);
                else
                    SetRemoteCaptureFeedback("No button press appeared in the companion log. Retry with an arrow after Ready. Nothing was saved." + playHint);
                if (!profile.OriginalKeyHandlerDisabledByManager)
                    OriginalKeyHandlerStatus.Text = observation.OpenedPlayStore
                        ? playHint.Trim()
                        : "No app was associated with this capture.";
                return;
            }

            if (previewOnly is not null)
            {
                previewOnly(code, keyName);
                SetRemoteCaptureFeedback($"Detected {keyName} (Android key {code}).");
                return;
            }

            var originalKeys = RemoteBindings.Parse(AndroidKeyCodesBox.Text);
            var keys = RemoteBindings.Apply(originalKeys, code, replaceCode);
            SaveRemoteBindings(profile, keys);
            var outcome = keys.SequenceEqual(originalKeys)
                ? $"{keyName} (Android key {code}) was already bound. No duplicate added."
                : $"Saved {keyName} (Android key {code}) on this PC. Choose Sync to TV to apply the change.";
            outcome += playHint;
            SetRemoteCaptureFeedback(outcome);
            NotificationRequested?.Invoke("Remote button captured", $"{keyName} (Android key {code}) was saved on this PC.");

            if (profile.OriginalKeyHandlerDisabledByManager)
                return; // Do not lose the previous recovery record.
            OriginalKeyHandlerStatus.Text = observation.OpenedPlayStore ? playHint.Trim() : "No eligible user app was identified. Nothing was disabled.";
            if (observation.LaunchedPackage is not { } package ||
                RemoteKeySafety.IsProtectedPackage(package, profile.ReceiverPackage, ReceiverAppsCombo.Text.Trim()))
                return;

            // This is an observation, not proof of a binding. Only positively
            // classified user apps can be offered for a separate manual action.
            try
            {
                var apps = await tvApps.GetInstalledPackagesAsync(adbPath, profile.AdbSerial);
                var target = apps.FirstOrDefault(app => app.PackageName.Equals(package, StringComparison.OrdinalIgnoreCase));
                if (RemoteKeySafety.IsEligibleUserApp(target, profile.ReceiverPackage, ReceiverAppsCombo.Text.Trim()))
                {
                    _observedKeyApp = new(profile.Id, profile.AdbSerial, target!, DateTimeOffset.UtcNow);
                    OriginalKeyHandlerStatus.Text = $"{package} opened after the key press. This is not proof of a binding. No app was changed.";
                }
            }
            catch (Exception ex)
            {
                OriginalKeyHandlerStatus.Text = $"The key was saved, but the app could not be verified. No app was changed. {ex.Message}";
            }
        }
        catch (Exception ex)
        {
            var result = RemoteKeySafety.IsAdbDisconnected(ex.Message)
                ? "ADB disconnected or lost authorization. Reconnect the TV and try again."
                : $"Remote capture did not complete: {ex.Message}";
            SetRemoteCaptureFeedback(result);
            NotificationRequested?.Invoke("Remote capture did not complete", result);
        }
        finally
        {
            previewActive = false;
            if (modeRequested && adbPath is not null && tvApps is not null)
            {
                try { await tvApps.SetRemoteKeyCaptureModeAsync(adbPath, profile.AdbSerial, enabled: false); }
                catch { /* The companion also expires its temporary mode. */ }
            }
            EndAdbOperation();
        }
    }

    private async void DisableDetectedKeyHandler_Click(object sender, RoutedEventArgs e)
    {
        var profile = GetSelectedTvProfile();
        if (profile is null || GetEligibleObservedKeyApp(profile) is not { } candidate)
        {
            UpdateKeyAppButtons(profile);
            SetFeedback(OriginalKeyHandlerStatus, "No recent, eligible user app is available to disable. Capture the remote key again.");
            SystemStatus.Text = OriginalKeyHandlerStatus.Text;
            return;
        }

        var packageName = candidate.PackageName;
        var savedReceiver = profile.ReceiverPackage;
        var selectedReceiver = ReceiverAppsCombo.Text.Trim();
        if (!TryBeginAdbOperation()) return;
        _keyHandlerOperationInProgress = true;

        try
        {
            SystemStatus.Text = $"Checking whether {packageName} can be disabled…";
            var adbPath = await new AdbToolManager().EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            var installed = (await tvApps.GetInstalledPackagesAsync(adbPath, profile.AdbSerial)).FirstOrDefault(app =>
                app.PackageName.Equals(packageName, StringComparison.OrdinalIgnoreCase));
            if (!RemoteKeySafety.IsEligibleUserApp(installed, savedReceiver, selectedReceiver))
            {
                _observedKeyApp = null;
                SystemStatus.Text = "The app is not an enabled, unprotected user-installed app. Nothing was changed.";
                OriginalKeyHandlerStatus.Text = SystemStatus.Text;
                return;
            }

            var confirm = Presentation.StyledConfirmation.Ask(this, "Disable TV app?",
                $"Disable {RemoteKeySafety.DisplayApp(packageName)} on {profile.DisplayName}? This turns off the app without uninstalling it. " +
                "It may affect the app even if it is not bound to the remote button. You can turn it back on with Restore app.",
                "Disable app", warning: true);
            if (!confirm)
            {
                SystemStatus.Text = "No app was changed.";
                OriginalKeyHandlerStatus.Text = SystemStatus.Text;
                return;
            }

            var oldPackage = profile.DetectedKeyHandlerPackage;
            profile.DetectedKeyHandlerPackage = packageName;
            profile.OriginalKeyHandlerDisabledByManager = true;
            try { _settingsService.Save(_settings); }
            catch
            {
                profile.DetectedKeyHandlerPackage = oldPackage;
                profile.OriginalKeyHandlerDisabledByManager = false;
                throw;
            }

            var result = await tvApps.DisableVerifiedKeyAppAsync(
                adbPath, profile.AdbSerial, packageName, savedReceiver, selectedReceiver);
            if (!result.Success)
                throw new InvalidOperationException($"{result.StandardError} {result.StandardOutput}".Trim());
            _observedKeyApp = null;
            SystemStatus.Text = $"{packageName} was disabled. Use Restore app to turn it back on.";
            OriginalKeyHandlerStatus.Text = SystemStatus.Text;
            NotificationRequested?.Invoke("TV app disabled", packageName);
        }
        catch (Exception ex)
        {
            SystemStatus.Text = profile.OriginalKeyHandlerDisabledByManager
                ? "The TV did not confirm the change. The recovery record was kept."
                : "The app could not be disabled.";
            OriginalKeyHandlerStatus.Text = $"{SystemStatus.Text} {ex.Message}";
            NotificationRequested?.Invoke("Could not disable key app", ex.Message);
        }
        finally
        {
            _keyHandlerOperationInProgress = false;
            EndAdbOperation();
        }
    }

    private async void RestoreDetectedKeyHandler_Click(object sender, RoutedEventArgs e)
    {
        if (_companionOperationsInProgress.Count > 0 || HasOtherAdbOperationInProgress())
        {
            SystemStatus.Text = "Another ADB or companion operation is already running. Wait for it to finish before starting another TV operation.";
            return;
        }
        var profile = GetSelectedTvProfile();
        var packageName = profile?.DetectedKeyHandlerPackage;
        if (profile is null || string.IsNullOrWhiteSpace(packageName) || !profile.OriginalKeyHandlerDisabledByManager) return;

        if (!Presentation.StyledConfirmation.Ask(this, "Restore TV app?",
                $"Turn {RemoteKeySafety.DisplayApp(packageName)} back on for {profile.DisplayName}?", "Restore app"))
        {
            SystemStatus.Text = "No app was changed.";
            return;
        }
        if (!TryBeginAdbOperation()) return;
        SystemStatus.Text = "Restoring the original button app…";
        _keyHandlerOperationInProgress = true;
        RestoreOriginalHandlerButton.IsEnabled = false;
        try
        {
            var tools = new AdbToolManager();
            var adbPath = await tools.EnsureAdbAsync();
            var runner = new ProcessRunner();
            var tvApps = new TvAppService(new AdbService(runner), runner);
            var result = await tvApps.SetPackageEnabledAsync(adbPath, profile.AdbSerial, packageName, enabled: true);
            if (!result.Success)
                throw new InvalidOperationException($"{result.StandardError} {result.StandardOutput}".Trim());

            profile.OriginalKeyHandlerDisabledByManager = false;
            _settingsService.Save(_settings);
            _observedKeyApp = null;
            SystemStatus.Text = $"{packageName} was restored.";
            OriginalKeyHandlerStatus.Text = $"{packageName} has been re-enabled for user 0.";
            RestoreOriginalHandlerButton.IsEnabled = false;
            NotificationRequested?.Invoke("Original key app restored", packageName);
        }
        catch (Exception ex)
        {
            OriginalKeyHandlerStatus.Text = $"Could not restore {packageName}: {ex.Message}";
            SystemStatus.Text = OriginalKeyHandlerStatus.Text;
            NotificationRequested?.Invoke("Could not restore key app", ex.Message);
        }
        finally
        {
            RestoreOriginalHandlerButton.IsEnabled = profile.OriginalKeyHandlerDisabledByManager;
            _keyHandlerOperationInProgress = false;
            EndAdbOperation();
        }
    }


    private void HideToTray_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.ShowTrayIcon)
        {
            TrayRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        // With the tray disabled, keep all background listeners alive and
        // reactivate this hidden window when the user launches the app again.
        Hide();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowsListener.Dispose();
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Application.Shutdown() closes the window after Exit_Click or the
        // close-without-tray path. Let that second close pass complete instead
        // of cancelling it and recursively requesting another shutdown.
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        if (!_settings.CloseToTray &&
            (_setupBusy || _adbOperationInProgress || _companionOperationsInProgress.Count > 0 || _keyHandlerOperationInProgress))
        {
            e.Cancel = true;
            System.Windows.MessageBox.Show(
                "A TV operation is still running. Wait for it to finish before exiting; closing now could interrupt a companion update or leave remote-key capture active.",
                "TV operation in progress", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_settings.CloseToTray)
        {
            e.Cancel = true;
            if (_settings.ShowTrayIcon)
                TrayRequested?.Invoke(this, EventArgs.Empty);
            else
                Hide(); // Tray-free background mode; relaunching the app restores this window.
            return;
        }

        // Alt+F4 with tray mode disabled should exit cleanly. The first close
        // request is cancelled while Application.Shutdown() is initiated;
        // the subsequent close is allowed by _allowClose.
        e.Cancel = true;
        _allowClose = true;
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }
}
