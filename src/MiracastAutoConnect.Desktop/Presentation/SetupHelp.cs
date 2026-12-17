using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;

namespace MiracastAutoConnect.Presentation;

public static class SetupHelp
{
    public static ICommand PlatformTools { get; } = new OpenDocumentation(
        "https://developer.android.com/tools/releases/platform-tools");

    public static ICommand DeveloperOptions { get; } = new OpenDocumentation(
        "https://developer.android.com/studio/debug/dev-options");

    private sealed class OpenDocumentation(string url) : ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public void Execute(object? parameter)
        {
            try { using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                System.Windows.MessageBox.Show($"Open this link in your browser:\n{url}",
                    "Official Android documentation", System.Windows.MessageBoxButton.OK);
            }
        }
    }
}
