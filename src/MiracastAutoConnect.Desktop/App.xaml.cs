using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Windows;
using System.Windows.Threading;
using WpfApplication = System.Windows.Application;
using MiracastAutoConnect.Models;
using MiracastAutoConnect.Services;

namespace MiracastAutoConnect;

public partial class App : WpfApplication
{
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint TokenQuery = 0x0008;
    private static string InstanceMutexName => @"Local\DenysSepta.MiracastAutoConnect" + DesktopProfile.Current.Suffix;
    private static string WindowTitle => DesktopProfile.Current.Name is { } name
        ? $"Miracast AutoConnect — {name}" : "Miracast AutoConnect";
    private static readonly object ErrorLogLock = new();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? className, string windowTitle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr windowHandle, int command);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    private TrayIconService? _tray;
    private ConnectionProgress? _connectionProgress;
    private MainWindow? _mainWindow;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWait;
    private WindowState _lastNonMinimizedState = WindowState.Normal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var background = e.Args.LastOrDefault() == "--background";
        var skipDiscovery = e.Args.LastOrDefault() == "--skip-discovery";
        // Resolve before creating the mutex: an ordinary launch should restore
        // the signed-in tray instance instead of starting a second listener.
        if (!DesktopProfile.Select(skipDiscovery || background ? e.Args[..^1] : e.Args,
            background ? null : LoginStartup.PreferredProfile))
        {
            System.Windows.MessageBox.Show("Use --profile followed by a name with letters, digits, hyphens or underscores.",
                "Invalid profile", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(2);
            return;
        }

        // Keep unexpected UI and background-task failures diagnosable instead
        // of silently losing the details needed for support.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User?.Value;
        var activationName = userSid is null ? null : InstanceMutexName + ".Activate." + userSid;

        // Keep the original session-local mutex so old and new builds still
        // agree about single-instance ownership. The reopen event is also
        // session-local and namespaced by the interactive user's SID.
        _instanceMutex = new Mutex(initiallyOwned: true, name: InstanceMutexName, createdNew: out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            if (!background) ActivateExistingInstance(activationName, userSid);
            Shutdown();
            return;
        }

        if (activationName is not null)
        {
            try
            {
                // Create before WPF startup: an early launcher can signal the
                // event even before the window is ready to process it.
                _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activationName);
                _activationWait = ThreadPool.RegisterWaitForSingleObject(_activationEvent, (_, _) =>
                {
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ShowMainWindow));
                }, null, Timeout.Infinite, executeOnlyOnce: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _activationEvent?.Dispose();
                _activationEvent = null;
                _ = WriteErrorLog("Could not register the reopen event", ex);
            }
        }

        var settingsService = new SettingsService();
        var settings = settingsService.Load();
        _mainWindow = new MainWindow(settings, settingsService) { Title = WindowTitle, SkipStartupDiscovery = skipDiscovery };
        Presentation.NativeCaption.Attach(_mainWindow);
        _mainWindow.StateChanged += (_, _) =>
        {
            if (_mainWindow.WindowState != WindowState.Minimized)
                _lastNonMinimizedState = _mainWindow.WindowState;
        };
        _tray = new TrayIconService(
            onOpen: () => Dispatcher.Invoke(ShowMainWindow),
            onExit: () => Dispatcher.Invoke(ExitApplication),
            visible: settings.ShowTrayIcon,
            notificationsEnabled: settings.EnableNotifications);
        _mainWindow.TrayRequested += (_, _) => HideToTray();
        _mainWindow.ExitRequested += (_, _) => ExitApplication();
        _mainWindow.SettingsChanged += (_, _) => ApplySettings();
        _mainWindow.TrayStatusRequested += status => _tray?.SetStatus(status);
        _connectionProgress = new ConnectionProgress(new WindowsConnectionToast(), _tray.ShowBalloon);
        _mainWindow.ConnectionChanged += (name, update) =>
        {
            if (_mainWindow.Settings.EnableNotifications) _connectionProgress.Report(name, update);
        };
        _mainWindow.ConnectionCancelled += _connectionProgress.Cancel;
        _mainWindow.NotificationRequested += (title, message) =>
        {
            if (_mainWindow.Settings.EnableNotifications)
                _tray?.ShowBalloon(title, message);
        };
        if (background && settingsService.LastLoadWarning == null &&
            settings.TvProfiles.Any(p => !string.IsNullOrWhiteSpace(p.WindowsProjectionDeviceName)))
        {
            // No Show/Hide flash or ADB setup at sign-in. Keep the dispatcher,
            // tray, notifications and listener callbacks alive without a window.
            _mainWindow.StartInBackground();
        }
        else _mainWindow.Show();

        if (!string.IsNullOrWhiteSpace(settingsService.LastLoadWarning))
        {
            System.Windows.MessageBox.Show(
                settingsService.LastLoadWarning,
                "Miracast AutoConnect — settings recovery",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static void ActivateExistingInstance(string? activationName, string? userSid)
    {
        if (activationName is not null)
        {
            // The original may hold the mutex but not yet have entered
            // startup far enough to register its reopen event.
            for (var attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(activationName, out var activation))
                    {
                        using (activation)
                        {
                            if (TryFindLegacyWindow(userSid, out _, out var ownerProcessId))
                                _ = AllowSetForegroundWindow(ownerProcessId);
                            if (activation.Set())
                                return;
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    _ = WriteErrorLog("Could not open the reopen event", ex);
                    break;
                }
                Thread.Sleep(50);
            }
        }

        // Compatibility only: versions predating the event cannot restore
        // themselves through WPF. Limit this Win32 fallback to our named
        // executable, same Windows account and same interactive session.
        if (TryFindLegacyWindow(userSid, out var window, out _))
        {
            ShowWindowAsync(window, IsIconic(window) ? SwRestore : SwShow);
            SetForegroundWindow(window);
        }
    }

    private static bool TryFindLegacyWindow(string? userSid, out IntPtr window, out uint processId)
    {
        window = IntPtr.Zero;
        processId = 0;
        if (userSid is null)
            return false;

        var candidate = FindWindow(null, WindowTitle);
        if (candidate == IntPtr.Zero || GetWindowThreadProcessId(candidate, out var ownerPid) == 0 ||
            ownerPid == 0 || ownerPid == (uint)Environment.ProcessId)
            return false;

        try
        {
            using var owner = Process.GetProcessById((int)ownerPid);
            using var current = Process.GetCurrentProcess();
            if (owner.SessionId != current.SessionId ||
                !string.Equals(owner.ProcessName, "MiracastAutoConnect", StringComparison.OrdinalIgnoreCase) ||
                !OpenProcessToken(owner.Handle, TokenQuery, out var token))
                return false;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (!string.Equals(identity.User?.Value, userSid, StringComparison.Ordinal))
                    return false;
            }

            // Do not act on a recycled HWND when the old instance exits.
            if (GetWindowThreadProcessId(candidate, out var confirmedPid) == 0 || confirmedPid != ownerPid)
                return false;
            window = candidate;
            processId = ownerPid;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = WriteErrorLog("WPF dispatcher exception", e.Exception);
        e.Handled = true;
        try
        {
            System.Windows.MessageBox.Show(
                $"An unexpected error occurred. The application recorded diagnostic details here:\n{logPath}\n\n" +
                "The current operation may not have completed. Check the TV and listener status before retrying.\n\n" +
                e.Exception.Message,
                "Miracast AutoConnect — unexpected error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception
            ?? new Exception($"Non-Exception object was thrown: {e.ExceptionObject}");
        _ = WriteErrorLog("AppDomain unhandled exception (process may terminate)", exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _ = WriteErrorLog("Unobserved background task exception", e.Exception);
        e.SetObserved();
    }

    private static string WriteErrorLog(string source, Exception exception)
    {
        var directory = Path.Combine(DesktopProfile.Current.DirectoryPath, "logs");
        var path = Path.Combine(directory, "application-errors.log");
        try
        {
            lock (ErrorLogLock)
            {
                Directory.CreateDirectory(directory);

                // Keep diagnostics bounded so a long-running background app
                // cannot grow its error log indefinitely.
                const long maxLogBytes = 2 * 1024 * 1024;
                if (File.Exists(path) && new FileInfo(path).Length >= maxLogBytes)
                {
                    var previousPath = path + ".previous";
                    try
                    {
                        if (File.Exists(previousPath)) File.Delete(previousPath);
                        File.Move(path, previousPath);
                    }
                    catch
                    {
                        // If rotation is blocked (e.g. by antivirus), preserve
                        // the current log rather than failing error reporting.
                    }
                }

                var entry = new StringBuilder()
                    .AppendLine($"[{DateTimeOffset.Now:O}] {source}")
                    .AppendLine(exception.ToString())
                    .AppendLine(new string('-', 80))
                    .ToString();
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
        }
        catch { }
        return path;
    }

    private void ExitApplication()
    {
        if (_mainWindow is not null && !_mainWindow.TryAllowCloseForShutdown())
            return;
        Shutdown();
    }

    private void ApplySettings()
    {
        if (_mainWindow is null || _tray is null) return;
        _tray.SetVisible(_mainWindow.Settings.ShowTrayIcon);
        _tray.SetNotificationsEnabled(_mainWindow.Settings.EnableNotifications);
        if (!_mainWindow.Settings.EnableNotifications) _connectionProgress?.Clear();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = _lastNonMinimizedState;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.RefreshAfterTray();
            _mainWindow.Show();
        }
        _mainWindow.Activate();
    }

    private void HideToTray()
    {
        if (_mainWindow is null) return;
        _mainWindow.Hide();
        if (_mainWindow.Settings.EnableNotifications)
            _tray?.ShowBalloon("Miracast AutoConnect", "The application is running in the background.");
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Do not let the normal close-to-tray preference block Windows logoff,
        // restart, or shutdown. The OS session is ending, so listeners must stop.
        _mainWindow?.AllowCloseForShutdown();
        _mainWindow?.StopAllListeners();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationWait?.Unregister(null);
        _activationWait = null;
        _activationEvent?.Dispose();
        _activationEvent = null;
        _mainWindow?.StopAllListeners();
        _connectionProgress?.Clear();
        _tray?.Dispose();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
        base.OnExit(e);
    }
}
