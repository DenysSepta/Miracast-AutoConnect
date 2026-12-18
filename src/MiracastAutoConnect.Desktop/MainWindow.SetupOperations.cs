using System.Windows;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Presentation;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

public partial class MainWindow
{
    private static TvAppService SetupTvApps()
    {
        var runner = new ProcessRunner();
        return new TvAppService(new AdbService(runner), runner);
    }

    private async Task FindSetupDevicesAsync()
    {
        Setup.Status.Text = "Looking for TVs on this network…";
        var adb = new AdbService(new ProcessRunner());
        var start = await adb.StartServerAsync(_setupAdb);
        if (!start.Success) throw new InvalidOperationException(start.StandardError);
        var devices = await adb.GetDevicesAsync(_setupAdb);
        IReadOnlyList<AdbMdnsService> services = [];
        string? warning = null;
        try { services = await adb.GetMdnsServicesAsync(_setupAdb); }
        catch (InvalidOperationException ex) { warning = ex.Message; }
        static string Endpoint(AdbMdnsService service) => $"{service.Endpoint}:{service.Port}";
        var endpoints = devices.Where(d => d.State == "device").Select(d => d.Serial)
            .Concat(services.Where(s => !s.Service.Contains("pairing", StringComparison.Ordinal)).Select(Endpoint))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Setup.Endpoint.ItemsSource = endpoints;
        Setup.Endpoint.Text = endpoints.Length == 1 && !_settings.TvProfiles.Any(p => SameAdbHost(p.AdbSerial, endpoints[0]))
            ? endpoints[0] : "";
        Setup.PairAddress.ItemsSource = services.Where(s => s.Service.Contains("pairing", StringComparison.Ordinal))
            .Select(Endpoint).Distinct().ToArray();
        Setup.PairAddress.Text = "";
        Setup.Code.Clear();
        Setup.Pair.IsExpanded = false;
        AdbDiagnosticOutput.Text = $"Quick setup · Connection addresses: {endpoints.Length} · Pairing addresses: {Setup.PairAddress.Items.Count}" +
            (warning == null ? "" : Environment.NewLine + warning);
        Setup.Found.Text = endpoints.Length > 0 && endpoints.All(address => devices.Any(d => d.State == "device" && d.Serial == address))
            ? "Devices in the list already have ADB access. You can connect without pairing."
            : devices.Any(d => d.State == "unauthorized")
            ? "Accept the debugging prompt on your TV, then search again."
            : endpoints.Length == 0 ? "No connection address found. Enter the address manually, for example 192.0.2.10:5555."
            : "";
        if (_step == SetupStep.Connect) ShowStep(_step);
        else Go(SetupStep.Connect);
        if (warning != null && endpoints.Length == 0) Setup.Status.Text = "Automatic discovery unavailable. Enter the TV address manually.";
    }

    private async Task ConnectSetupTvAsync()
    {
        if (string.IsNullOrWhiteSpace(Setup.Endpoint.Text))
        {
            Setup.Reveal(Setup.Endpoint);
            Setup.Status.Text = "Enter the TV address and port, for example 192.0.2.10:5555.";
            return;
        }
        if (Setup.Pair.IsExpanded && (string.IsNullOrWhiteSpace(Setup.PairAddress.Text) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Setup.Code.Text, "^[0-9]{6}$")))
        {
            Setup.Reveal(string.IsNullOrWhiteSpace(Setup.PairAddress.Text) ? Setup.PairAddress : Setup.Code);
            Setup.Status.Text = "Enter the pairing address and six-digit code, or close pairing to connect directly.";
            return;
        }

        if (Setup.Pair.IsExpanded && Setup.PairAddress.Text.Trim().Equals(Setup.Endpoint.Text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Setup.Reveal(Setup.PairAddress);
            Setup.Status.Text = "Enter the pairing address from the code screen. The connection port above must be different.";
            return;
        }
        Setup.Status.Text = "Connecting to your TV. Accept the debugging prompt on the TV…";
        ConnectEndpointBox.Text = Setup.Endpoint.Text;
        PairEndpointBox.Text = Setup.Pair.IsExpanded ? Setup.PairAddress.Text : "";
        PairCodeBox.Text = Setup.Pair.IsExpanded ? Setup.Code.Text : "";
        TvProfile? profile;
        try { profile = await PairConnectAsync(requireTv: true); }
        finally { PairCodeBox.Clear(); Setup.Code.Clear(); }
        if (profile == null) { Setup.Status.Text = SystemStatus.Text; return; }
        Setup.Pair.IsExpanded = false;
        if (_setupProfile?.Id != profile.Id)
        {
            _setupKeys = _setupKeyName = null;
        }
        _setupProfile = profile;
        _installed = await SetupTvApps().IsPackageInstalledAsync(_setupAdb, profile.AdbSerial, RemoteKeySafety.CompanionPackage);
        Go(SetupStep.Install);
    }

    private async Task<bool> InstallSetupApkAsync()
    {
        var profile = _setupProfile!;
        Setup.Status.Text = "";
        if (HasPendingCompanionRollback(profile))
            throw new InvalidOperationException("Use Devices → APK tools and recovery to resolve the previous installation first.");
        if (!StyledConfirmation.Ask(this, "Install TV companion",
            $"Install {Path.GetFileName(_setupApk)} on {profile.DisplayName} ({profile.AdbSerial})? Existing data will be kept. Android tools may be downloaded to verify the app.", "Install")) return false;
        Setup.Status.Text = "Checking the companion APK…";
        await new AndroidBuildToolsManager().EnsureBuildToolsAsync();
        var package = await new ApkSignatureService(new ProcessRunner()).ReadPackageNameAsync(_setupApk!);
        if (package != RemoteKeySafety.CompanionPackage)
            throw new InvalidOperationException("This APK belongs to another app. Go back and choose the TV companion.");
        Setup.Status.Text = "Installing the TV companion…";
        var tv = SetupTvApps();
        var result = await tv.InstallOrUpdateApkAsync(_setupAdb, profile.AdbSerial, _setupApk!);
        // An older version may still be installed after an unsuccessful update.
        if (!result.Success || !result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries).Contains("Success") ||
            !await tv.IsPackageInstalledAsync(_setupAdb, profile.AdbSerial, package))
            throw new InvalidOperationException($"Installation was not confirmed. Check the APK signer and TV connection. {result.StandardError} {result.StandardOutput}".Trim());
        _installed = true;
        return true;
    }

    private async Task OpenSetupAccessAsync()
    {
        Setup.Status.Text = "Opening TV accessibility settings…";
        var result = await new AdbService(new ProcessRunner()).ShellAsync(_setupAdb, _setupProfile!.AdbSerial,
            "am start -a android.settings.ACCESSIBILITY_SETTINGS");
        if (!result.Success || result.StandardOutput.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Open Settings → Accessibility manually and enable Miracast AutoConnect.");
        if (_step == SetupStep.Verify) ShowStep(_step);
        else Go(SetupStep.Verify);
    }

    private async Task VerifySetupAccessAsync()
    {
        var state = await SetupTvApps().GetAccessibilityStateAsync(_setupAdb, _setupProfile!.AdbSerial);
        if (!RemoteKeySafety.IsDevAccessibilityEnabled(state))
        {
            Setup.Status.Text = "Permission missing. Turn on Miracast AutoConnect under Accessibility on the TV, then check again.";
            return;
        }
        Go(SetupStep.Remote);
    }

    private async Task CaptureSetupButtonAsync()
    {
        int? captured = null;
        Setup.Next.Content = "Preparing capture…";
        Setup.Status.SetBinding(System.Windows.Controls.TextBlock.TextProperty,
            new System.Windows.Data.Binding("Text") { Source = CapturedKeyStatus, Mode = System.Windows.Data.BindingMode.OneWay });
        try
        {
            await CaptureRemoteKeyAsync(null, (code, name) =>
            {
                captured = code;
                _setupKeyName = RemoteLabel(code, name.Replace("KEYCODE_", "").Replace('_', ' '));
            });
        }
        finally
        {
            Setup.Next.Content = "Start capture";
            Setup.Status.Text = CapturedKeyStatus.Text;
            if (captured == null) ShowStepAfterFailedCapture();
        }
        if (captured is not int code) return;
        var current = NeedsFirstButton ? Array.Empty<int>() : RemoteBindings.Parse(_setupProfile!.AndroidTriggerKeyCodes);
        _setupKeys = RemoteBindings.Format(RemoteBindings.Apply(current, code, null));
        try { await PrepareSyncAsync(); }
        finally { if (_step == SetupStep.Remote) ShowStepAfterFailedCapture(); }
    }

    private void ShowStepAfterFailedCapture()
    {
        var feedback = Setup.Status.Text;
        ShowStep(SetupStep.Remote);
        Setup.Status.Text = feedback;
    }

    private async Task PrepareSyncAsync()
    {
        var profile = _setupProfile!;
        Setup.Status.Text = "Looking for a Miracast receiver on your TV…";
        var service = SetupTvApps();
        var apps = await service.GetInstalledPackagesAsync(_setupAdb, profile.AdbSerial);
        var launchers = await service.GetLauncherPackagesAsync(_setupAdb, profile.AdbSerial);
        var names = apps.Where(app => app.IsEnabled &&
                ((!RemoteKeySafety.IsProtectedPackage(app.PackageName) &&
                  (launchers.Count == 0 || launchers.Contains(app.PackageName) || profile.ReceiverPackage == app.PackageName)) ||
                 RemoteKeySafety.KnownMiracastReceiverPackages.Contains(app.PackageName)))
            .OrderByDescending(app => RemoteKeySafety.KnownMiracastReceiverPackages.Contains(app.PackageName))
            .ThenBy(app => app.IsSystemApp).ThenBy(app => app.PackageName)
            .Select(app => app.PackageName).ToArray();
        Setup.Receiver.ItemsSource = names;
        Setup.Receiver.Text = names.FirstOrDefault(name => name == profile.ReceiverPackage)
            ?? RemoteKeySafety.KnownMiracastReceiverPackages.FirstOrDefault(name => names.Contains(name)) ?? "";
        LoadNetworkAddresses();
        Setup.Address.ItemsSource = PcAddressCombo.ItemsSource;
        Setup.Address.SelectedItem = PcAddressCombo.SelectedItem;
        Setup.Port.Text = profile.UdpPort.ToString();
        Setup.NetworkOptions.IsExpanded = ResolvePcAddress(profile) == null ||
            !new NetworkService().IsUdpPortAvailable(profile.UdpPort);
        Go(SetupStep.Sync);
    }

    private async Task DetectSetupReceiverAsync()
    {
        Setup.Status.Text = "Checking the app open on your TV…";
        var result = await new AdbService(new ProcessRunner()).ShellAsync(_setupAdb, _setupProfile!.AdbSerial,
            "dumpsys window | grep mCurrentFocus");
        var match = System.Text.RegularExpressions.Regex.Match(result.StandardOutput,
            @"mCurrentFocus=Window\{[^\r\n}]*?\s(?<app>[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)/");
        var app = match.Groups["app"].Value;
        if (!result.Success || !match.Success || !Setup.Receiver.Items.Contains(app))
        {
            Setup.Status.Text = "No matching app found. Open screen mirroring on the TV and retry, or choose the app from the list.";
            return;
        }
        Setup.Receiver.SelectedItem = app;
        Setup.Status.Text = "Selected the open app. Check that the TV shows its Miracast screen before saving.";
    }

    private async Task SyncSetupAsync()
    {
        var profile = _setupProfile!;
        var receiver = Setup.Receiver.Text.Trim();
        if (receiver.Length == 0 || !Setup.Receiver.Items.Contains(receiver) ||
            receiver == RemoteKeySafety.CompanionPackage || receiver == RemoteKeySafety.LegacyCompanionPackage ||
            receiver == RemoteKeySafety.PlayStorePackage)
        {
            Setup.Reveal(Setup.Receiver);
            Setup.Status.Text = "Choose the installed Miracast receiver app for your TV.";
            return;
        }
        if (!int.TryParse(Setup.Port.Text, out var port) || port is < 1 or > 65535 ||
            _settings.TvProfiles.Any(p => p.Id != profile.Id && p.UdpPort == port) ||
            !new NetworkService().IsUdpPortAvailable(port))
        {
            Setup.NetworkOptions.IsExpanded = true;
            Setup.Reveal(Setup.Port);
            Setup.Status.Text = "Choose a free UDP port from 1 to 65535. Each TV needs its own port.";
            return;
        }
        var selected = Setup.Address.SelectedItem as NetworkAddress;
        string? preferred = selected == AutomaticAddress ? null : selected?.Address;
        var address = ResolvePcAddress(new TvProfile { AdbSerial = profile.AdbSerial, PreferredPcAddress = preferred });
        if (address == null)
        {
            Setup.NetworkOptions.IsExpanded = true;
            Setup.Reveal(Setup.Address);
            Setup.Status.Text = "Choose a PC adapter on the same network as the TV.";
            return;
        }
        if (RemoteBindings.Parse(_setupKeys!).Any(k => k is 3 or 4 or 19 or 20 or 21 or 22 or 23 or 26 or 66) &&
            !StyledConfirmation.Ask(this, "Use a navigation button?",
                "This binding may prevent normal TV navigation or power controls. Choose a spare button if possible.", "Use button", warning: true))
        {
            Setup.Status.Text = "Go back to choose another button.";
            return;
        }
        Setup.Status.Text = "Sending settings to your TV…";
        var result = await SetupTvApps().ConfigureCompanionAsync(_setupAdb, profile.AdbSerial, receiver, address, port, _setupKeys!, TriggerKey.Load(_settingsService.DirectoryPath, Guid.Parse(profile.Id)));
        if (!result.Success) throw new InvalidOperationException(result.StandardError);
        var previous = (profile.ReceiverPackage, profile.UdpPort, profile.AndroidTriggerKeyCodes, profile.PreferredPcAddress, profile.PendingRemoteSetup);
        profile.ReceiverPackage = receiver;
        profile.PendingRemoteSetup = false;
        profile.UdpPort = port;
        profile.AndroidTriggerKeyCodes = _setupKeys!;
        profile.PreferredPcAddress = preferred;
        try { _settingsService.Save(_settings); }
        catch (Exception ex)
        {
            (profile.ReceiverPackage, profile.UdpPort, profile.AndroidTriggerKeyCodes, profile.PreferredPcAddress, profile.PendingRemoteSetup) = previous;
            throw new IOException("TV confirmed the changes. Saving on this PC failed. Retry Sync. " + ex.Message, ex);
        }
        TvProfilesList_SelectionChanged(this, null!);
        AccessibilityStatus.Text = "Accessibility is enabled for Miracast AutoConnect.";
        Go(SetupStep.Receiver);
    }

    private async Task SearchSetupDisplaysAsync()
    {
        Setup.Status.Text = "Looking for verified wireless displays…";
        await DiscoverWindowsTargetsAsync();
        Setup.Displays.ItemsSource = DiscoveredDisplaysBox.ItemsSource;
        if (Setup.Displays.Items.Count == 0)
        {
            Setup.Status.Text = ProjectionDiscoveryStatus.Text;
            return;
        }
        if (_step == SetupStep.Display) ShowStep(_step);
        else Go(SetupStep.Display);
    }
}
