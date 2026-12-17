using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SystemColors = System.Windows.SystemColors;
using Orientation = System.Windows.Controls.Orientation;

namespace MiracastAutoConnect.Presentation;

internal static class StyledConfirmation
{
    internal static bool Ask(
        Window owner, string title, string description, string acceptLabel, string cancelLabel = "Cancel",
        bool warning = false)
    {
        var highContrast = SystemParameters.HighContrast;
        var dialog = new Window
        {
            Owner = owner, Title = title, Width = 475, MaxWidth = 600, MaxHeight = SystemParameters.WorkArea.Height * .85,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = highContrast ? SystemColors.WindowBrush : (Brush)owner.FindResource("WindowBrush"),
            Foreground = highContrast ? SystemColors.WindowTextBrush : (Brush)owner.FindResource("PrimaryTextBrush")
        };
        NativeCaption.Attach(dialog);

        var root = new DockPanel { Margin = new Thickness(24), LastChildFill = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        var cancel = new Button { Content = cancelLabel, IsCancel = true, IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var accept = new Button { Content = acceptLabel, MinWidth = 96, Margin = new Thickness(0) };
        if (highContrast)
        {
            cancel.Style = null;
            accept.Style = null;
        }
        else accept.Style = (Style)owner.FindResource("PrimaryButton");
        accept.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        root.Children.Add(actions);

        var content = new StackPanel();
        var heading = new TextBlock
        {
            Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold,
            Foreground = highContrast ? SystemColors.WindowTextBrush : warning
                ? new SolidColorBrush(Color.FromRgb(255, 216, 139)) : dialog.Foreground,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        if (warning)
        {
            var row = new DockPanel();
            row.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M10,1 L19,18 H1 Z M10,7 V11 M10,14 V14.4"),
                Stroke = heading.Foreground, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 10, 0)
            });
            row.Children.Add(heading);
            content.Children.Add(row);
        }
        else content.Children.Add(heading);
        content.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 19 });
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = root;
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }
}
