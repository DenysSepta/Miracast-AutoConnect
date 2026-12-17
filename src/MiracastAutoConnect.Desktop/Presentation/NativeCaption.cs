using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MiracastAutoConnect.Presentation;

internal static class NativeCaption
{
    private const int UseImmersiveDarkMode = 20;
    private const int CaptionColor = 35;
    private const int TextColor = 36;
    private const uint DefaultColor = 0xffffffff;

    internal static void Attach(Window window)
    {
        void Apply()
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                return;

            var highContrast = SystemParameters.HighContrast;
            SetColor(handle, UseImmersiveDarkMode, highContrast ? 0u : 1u);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                return;

            // COLORREF is 0x00BBGGRR. Leave the border, caption buttons and
            // all non-client hit testing under Windows control.
            SetColor(handle, CaptionColor, highContrast ? DefaultColor : ColorRef(16, 19, 26));
            SetColor(handle, TextColor, highContrast ? DefaultColor : window.IsActive
                ? ColorRef(237, 243, 250) : ColorRef(184, 197, 211));
        }

        void SystemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SystemParameters.HighContrast)) return;
            if (window.Dispatcher.CheckAccess()) Apply();
            else if (!window.Dispatcher.HasShutdownStarted) window.Dispatcher.BeginInvoke((Action)Apply);
        }

        window.SourceInitialized += (_, _) => Apply();
        window.Activated += (_, _) => Apply();
        window.Deactivated += (_, _) => Apply();
        SystemParameters.StaticPropertyChanged += SystemChanged;
        window.Closed += (_, _) => SystemParameters.StaticPropertyChanged -= SystemChanged;
    }

    private static uint ColorRef(byte r, byte g, byte b) => r | ((uint)g << 8) | ((uint)b << 16);

    private static void SetColor(IntPtr handle, int attribute, uint value)
    {
        // A DWM rejection is ordinary on unsupported configurations: keep
        // the operating system caption rather than replacing it with custom chrome.
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(uint));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);
}
