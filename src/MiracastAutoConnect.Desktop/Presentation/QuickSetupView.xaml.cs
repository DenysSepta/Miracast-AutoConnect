using System.Windows;
using System.Windows.Controls;

namespace MiracastAutoConnect.Presentation;

internal enum SetupStep
{
    Tools, Debugging, Connect, Install, Access, Verify, Remote, Sync, Receiver, Search, Display, Listen, Startup, Complete
}

public partial class QuickSetupView : System.Windows.Controls.UserControl
{
    private static readonly string[] Stages = ["PC tools", "Connect TV", "TV app", "Remote", "Projection", "Startup"];
    private FrameworkElement? _validationField;

    public QuickSetupView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ResizeLayout();
        Page.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource == Page && e.ViewportHeightChange != 0 && _validationField is { } field)
                KeepVisible(field);
        };
        Pair.Expanded += (_, _) => PairAddress.BringIntoView();
        NetworkOptions.Expanded += (_, _) => Port.BringIntoView();
        ResizeLayout();
    }

    private void ResizeLayout()
    {
        var shortWindow = ActualHeight is > 0 and < 500;
        Phases.Tag = shortWindow ? 34d : 50d;
        RailTitle.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        Title.FontSize = shortWindow ? 23 : 28;
        Intro.Margin = new Thickness(0, shortWindow ? 5 : 10, 0, shortWindow ? 6 : 20);
        Intro.FontSize = shortWindow ? 13 : 14;
        Intro.LineHeight = shortWindow ? 18 : 22;
        ToolsCard.Padding = shortWindow ? new Thickness(14, 0, 14, 0) : new Thickness(18, 6, 18, 6);
        AdbHelp.Visibility = ApkHelp.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
        AdbRow.Margin = ApkRow.Margin = new Thickness(0, shortWindow ? 8 : 11, 0, shortWindow ? 8 : 11);
        Art.Height = shortWindow ? 0 : ActualHeight < 630 ? 92 : 148;
        Art.Margin = new Thickness(0, 0, 0, shortWindow ? 0 : 14);
    }

    internal void Reveal(FrameworkElement field)
    {
        _validationField = field;
        // Wait until the footer and expanded section have their final height.
        Dispatcher.InvokeAsync(() =>
        {
            if (_validationField != field || !field.IsEnabled || field.Visibility != Visibility.Visible) return;
            field.Focus();
            KeepVisible(field);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void KeepVisible(FrameworkElement field)
    {
        if (field.ActualHeight <= 0 || !Page.IsAncestorOf(field)) return;
        var top = field.TranslatePoint(new System.Windows.Point(), Page).Y;
        var overflow = top + field.ActualHeight + 10 - Page.ViewportHeight;
        if (overflow > 0) Page.ScrollToVerticalOffset(Page.VerticalOffset + overflow);
        else if (top < 0) Page.ScrollToVerticalOffset(Page.VerticalOffset + top - 28);
    }

    internal void ShowToolStatus(TextBlock icon, bool available, string name)
    {
        icon.FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets");
        icon.FontSize = 19;
        icon.Text = available ? "\uE930" : "\uE896";
        icon.Foreground = new System.Windows.Media.SolidColorBrush(available
            ? System.Windows.Media.Color.FromRgb(127, 225, 190)
            : System.Windows.Media.Color.FromRgb(255, 216, 139));
        string description = available ? $"{name} found" : $"{name} required";
        icon.ToolTip = description;
        System.Windows.Automation.AutomationProperties.SetName(icon, description);
    }

    internal void Present(SetupStep step, string title, string intro, string action, string? alternative = null)
    {
        _validationField = null;
        int phase = step switch
        {
            SetupStep.Tools => 0,
            SetupStep.Debugging or SetupStep.Connect => 1,
            SetupStep.Install or SetupStep.Access or SetupStep.Verify => 2,
            SetupStep.Remote or SetupStep.Sync => 3,
            SetupStep.Receiver or SetupStep.Search or SetupStep.Display or SetupStep.Listen => 4,
            SetupStep.Startup => 5,
            _ => Stages.Length
        };
        Phases.ItemsSource = Stages.Select((name, i) => new
        {
            Title = name, Active = i == phase, Done = i < phase,
            Connector = i == Stages.Length - 1 ? Visibility.Collapsed : Visibility.Visible
        }).ToArray();
        Counter.Text = phase == Stages.Length ? "" : $"STEP {(int)step + 1} OF {(int)SetupStep.Complete}";
        Counter.Visibility = phase == Stages.Length ? Visibility.Collapsed : Visibility.Visible;
        Title.Text = title;
        Intro.Text = intro;
        Next.Content = action;
        Alternative.Content = alternative;
        Alternative.Visibility = alternative == null ? Visibility.Collapsed : Visibility.Visible;
        var panel = step switch
        {
            SetupStep.Tools => (FrameworkElement)Tools,
            SetupStep.Connect => Connect,
            SetupStep.Sync => Sync,
            SetupStep.Display => Displays,
            SetupStep.Startup => Startup,
            _ => null
        };
        Fields.Visibility = panel is null ? Visibility.Collapsed : Visibility.Visible;
        foreach (FrameworkElement field in Fields.Children)
            field.Visibility = field == panel ? Visibility.Visible : Visibility.Collapsed;
        Art.Visibility = step is SetupStep.Connect or SetupStep.Sync or SetupStep.Display
            ? Visibility.Collapsed : Visibility.Visible;
        RemoteArt.Visibility = step == SetupStep.Remote ? Visibility.Visible : Visibility.Collapsed;
        PermissionArt.Visibility = step is SetupStep.Access or SetupStep.Verify ? Visibility.Visible : Visibility.Collapsed;
        DevicesArt.Visibility = step is SetupStep.Remote or SetupStep.Access or SetupStep.Verify
            ? Visibility.Collapsed : Visibility.Visible;
        WindowsMark.Visibility = step == SetupStep.Startup ? Visibility.Visible : Visibility.Collapsed;
        SuccessMark.Visibility = step == SetupStep.Complete ? Visibility.Visible : Visibility.Collapsed;
        Signal.Visibility = step is SetupStep.Startup or SetupStep.Complete ? Visibility.Collapsed : Visibility.Visible;
        Skip.Visibility = step == SetupStep.Complete ? Visibility.Hidden : Visibility.Visible;
        Skip.Content = step == SetupStep.Startup ? "Keep preferences" : "Skip quick setup";
        Detail.Text = Status.Text = "";
        Page.ScrollToTop();
    }

    internal void SetBusy(bool busy)
    {
        if (busy) _validationField = null;
        Back.IsEnabled = Skip.IsEnabled = Fields.IsEnabled = Alternative.IsEnabled = Next.IsEnabled = !busy;
        Busy.IsIndeterminate = busy;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
