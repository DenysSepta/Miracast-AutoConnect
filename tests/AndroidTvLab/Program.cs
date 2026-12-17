using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Presentation;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

// Real WPF wizard logic and production ADB services. No App.OnStartup, Show,
// discovery on the LAN, Windows projection, tray, firewall, registry or listener.
public partial class MainWindow
{
    private const string Device = "emulator-5672";
    private static readonly string? Fresh = Environment.GetEnvironmentVariable("TV_LAB_FRESH");

    [STAThread]
    public static int Main()
    {
        if (Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET") != "tcp:127.0.0.1:15041" ||
            Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT") != "15041" ||
            Environment.GetEnvironmentVariable("ANDROID_SERIAL") != Device) return 2;
        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var root = Path.Combine(Path.GetTempPath(), "AndroidTVLab-" + Guid.NewGuid().ToString("N"));
        var model = new MainWindow(new AppSettings { DefaultUdpPort = 48761 }, new SettingsService(root));
        var loop = new DispatcherFrame();
        var task = model.Exercise();
        task.GetAwaiter().OnCompleted(() => loop.Continue = false);
        Dispatcher.PushFrame(loop);
        try
        {
            task.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var name in new[] { "settings.json", "settings.json.bak" }) File.Delete(Path.Combine(root, name));
                Directory.Delete(root);
            }
        }
    }

    private static void Check(bool success, string title)
    {
        if (!success) throw new InvalidOperationException(title);
        Console.WriteLine("PASS " + title);
    }

    private void Snapshot(string suffix = "")
    {
        if (Fresh == null) return;
        var root = (System.Windows.Controls.Grid)Content;
        const int width = 938, height = 620;
        var size = new System.Windows.Size(width, height);
        for (int i = 0; i < 3; i++)
        {
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Fresh, $"{(int)_step:00}-{_step}{suffix}.png"));
        png.Save(file);
    }

    private async Task Step(SetupStep step, bool alternative = false, string suffix = "")
    {
        var button = alternative ? Setup.Alternative : Setup.Next;
        if (!button.IsEnabled || button.Visibility != Visibility.Visible || Setup.Visibility != Visibility.Visible)
            throw new InvalidOperationException($"Missing action on {_step}");
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        while (_setupBusy) await Task.Delay(35);
        Snapshot(Setup.Visibility == Visibility.Visible ? suffix : "-workspace");
        if (_step != step) throw new InvalidOperationException($"Expected {step}, got {_step}. {Setup.Status.Text}");
        Console.WriteLine("PASS Quick setup -> " + step);
    }

    private async Task Capture(string pattern, SetupStep expected)
    {
        var task = Step(expected);
        while (!task.IsCompleted && !CapturedKeyStatus.Text.StartsWith("Ready.")) await Task.Delay(45);
        if (task.IsCompleted) await task;
        Check(!task.IsCompleted, "Ready reached for " + pattern);
        Console.WriteLine("INPUT " + pattern);
        Console.Out.Flush();
        Snapshot("-ready");
        bool preview = false;
        while (!task.IsCompleted)
        {
            if (!preview && Setup.Title.Text.EndsWith(" detected") && !Setup.Status.Text.Contains("KEYCODE_"))
            {
                preview = true;
                Snapshot("-detected");
            }
            await Task.Delay(50);
        }
        await task;
        if (pattern != "none") Check(preview, "Live preview before timeout for " + pattern);
    }

    private async Task Exercise()
    {
        var runner = new ProcessRunner();
        var adb = new AdbService(runner);
        var path = await new AdbToolManager().EnsureAdbAsync();
        var identity = await adb.ShellAsync(path, Device, "getprop ro.boot.qemu.avd_name");
        Check(identity.Success && identity.StandardOutput.Trim() == "Miracast_DEV_TV36", "Private emulator identity");
        Window_Loaded(this, new RoutedEventArgs());
        Check(_settings.TvProfiles.Count == 0 && _step == SetupStep.Tools && Setup.Visibility == Visibility.Visible,
            "Empty Windows profile opens setup");
        Snapshot();
        await Step(SetupStep.Debugging);
        if (Fresh != null)
        {
            await Step(SetupStep.Connect);
            Check(Setup.Endpoint.Items.Contains(Device), "Private ADB discovery lists the TV");
            Setup.Endpoint.SelectedItem = Device;
            Check(Setup.Endpoint.Text == Device && !Setup.Pair.IsExpanded, "Selected only the isolated emulator");
        }
        else
        {
            Go(SetupStep.Connect);
            Setup.Endpoint.Text = Device;
        }
        await Step(SetupStep.Install);
        Check(_installed == (Fresh == null) && _setupProfile?.AdbSerial == Device, "Correct installation state over real ADB");
        Check(_settingsService.Load().TvProfiles.Single().PendingRemoteSetup && AndroidKeyCodesBox.Text == "",
            "Pending profile has no user-selected buttons");
        await Step(SetupStep.Access);
        if (Fresh != null)
        {
            Check(_installed, "Wizard installed the companion");
            await Step(SetupStep.Verify);
            await Step(SetupStep.Verify, suffix: "-off");
            Check(Setup.Status.Text.StartsWith("Permission missing"), "Disabled access blocks capture");
            Console.WriteLine("INPUT grant");
            Console.Out.Flush();
            var until = DateTime.UtcNow.AddMinutes(4);
            while (!File.Exists(Path.Combine(Fresh, "granted")) && DateTime.UtcNow < until) await Task.Delay(200);
            await Step(SetupStep.Remote);
            await Capture("f5", SetupStep.Sync);
        }
        else
        {
            await Step(SetupStep.Remote, true);
            await Capture("none", SetupStep.Remote);
            Check(Setup.Status.Text.StartsWith("No button press"), "Idle capture does not reuse an old event");
            await Capture("mixed", SetupStep.Remote);
            Check(Setup.Status.Text.StartsWith("Detected different buttons"), "Mixed directions rejected");
            await Capture("right-twice", SetupStep.Sync);
        }
        var expected = Fresh == null ? "22" : "135";
        Check(_setupKeys == expected && _setupProfile!.AndroidTriggerKeyCodes != expected, "Unsaved key from real capture");
        Check(ResolvePcAddress(_setupProfile) == "127.0.0.1" && Setup.Port.Text == "48761", "Guest-only UDP target");
        if (Fresh != null)
        {
            Console.WriteLine("Receiver choices: " + Setup.Receiver.Items.Count);
            await Step(SetupStep.Sync, suffix: "-empty");
            await Step(SetupStep.Sync, true, "-settings");
            Check(Setup.Receiver.Text.Length == 0 && Setup.Status.Text.StartsWith("No matching"),
                "TV Settings cannot be bound as a receiver");
            var launch = await adb.ShellAsync(path, Device, "am start -W -n dev.miracast.lab/.Receiver");
            Check(launch.Success, "User opens the test receiver on the TV");
            await Step(SetupStep.Sync, true, "-detected");
            Check(Setup.KeySummary.Text == "F5" && Setup.Receiver.Text == "dev.miracast.lab",
                "Detect open app selects the correct package alongside F5");
            await adb.ShellAsync(path, Device, "input keyevent 3");
        }
        else Setup.Receiver.SelectedItem = "dev.miracast.lab";
        Check(Setup.Receiver.Text == "dev.miracast.lab", "Selected lab receiver from installed apps");
        Snapshot("-selected");
        await Step(SetupStep.Receiver);
        var saved = _settingsService.Load().TvProfiles.Single();
        Check(saved.AndroidTriggerKeyCodes == expected && !saved.PendingRemoteSetup, "Windows saved actual Android acknowledgement");
        await Step(SetupStep.Search);
        await Step(SetupStep.Display);
        Setup.Displays.SelectedIndex = 0;
        Snapshot("-selected");
        await Step(SetupStep.Listen);
        await Step(SetupStep.Startup);
        Setup.Login.IsChecked = true;
        await Step(SetupStep.Complete);
        Check(Setup.Intro.Text.Contains(SetupButtonNames) && Setup.Intro.Text.Contains("Living room"),
            "Finish screen identifies the shortcut and target display");
        Check(LoginStartup.Enabled() && _settingsService.Load().TvProfiles.Single().WindowsProjectionDeviceName == "Living room",
            "Simulated sign-in preference and display saved");
        await Step(SetupStep.Complete);
        Check(Workspace.Visibility == Visibility.Visible && SectionNavigation.SelectedIndex == 1, "Projection opens after setup");
        Check(!IsVisible && new System.Windows.Interop.WindowInteropHelper(this).Handle == IntPtr.Zero,
            "No Windows window handle, display and listener simulated");
    }
}
