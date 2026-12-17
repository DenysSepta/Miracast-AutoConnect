using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;

namespace MiracastAutoConnect.Services;

public sealed class TrayIconService : IDisposable
{
    private const int BalloonRestoreTimeoutMs = 12000;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _trayGlyph;
    private readonly System.Windows.Forms.Timer _balloonTimer;
    private readonly Dispatcher _dispatcher;
    private readonly Action _onOpen;
    private readonly Action _onExit;
    private bool _shortcutVisible;
    private bool _notificationsEnabled;
    private bool _temporaryNotificationIcon;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayIconService(Action onOpen, Action onExit, bool visible, bool notificationsEnabled)
    {
        _onOpen = onOpen ?? throw new ArgumentNullException(nameof(onOpen));
        _onExit = onExit ?? throw new ArgumentNullException(nameof(onExit));
        _dispatcher = Dispatcher.CurrentDispatcher;
        _shortcutVisible = visible;
        _notificationsEnabled = notificationsEnabled;
        _menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new Padding(5, 4, 5, 4)
        };
        UpdateMenuTheme();
        _menu.Opening += (_, _) => UpdateMenuTheme();
        _menu.Closed += (_, _) => UpdateIconVisibility();
        _menu.Items.Add("Open Miracast AutoConnect", null, (_, _) => QueueShellAction(_onOpen));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Exit", null, (_, _) => QueueShellAction(_onExit));
        _trayGlyph = CreateTrayGlyph();
        _balloonTimer = new System.Windows.Forms.Timer { Interval = BalloonRestoreTimeoutMs };
        _balloonTimer.Tick += (_, _) => ClearTemporaryNotification();

        _icon = new NotifyIcon
        {
            Icon = _trayGlyph,
            Text = "Miracast AutoConnect",
            ContextMenuStrip = _menu,
            Visible = _shortcutVisible
        };
        _icon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
                QueueShellAction(_onOpen);
        };
        _icon.BalloonTipClicked += (_, _) => ClearTemporaryNotification();
        _icon.BalloonTipClosed += (_, _) => ClearTemporaryNotification();
    }

    private void QueueShellAction(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        // Let the WinForms menu dismiss before WPF owns focus, or Exit disposes
        // the menu. Passive notifications never bring the app forward.
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_disposed)
                action();
        }));
    }

    public void SetVisible(bool visible)
    {
        if (_disposed) return;
        _shortcutVisible = visible;
        UpdateIconVisibility();
    }

    public void SetStatus(string status)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(status)) status = "Miracast AutoConnect";
        _icon.Text = status.Length > 63 ? status[..63] : status;
    }

    public void SetNotificationsEnabled(bool enabled)
    {
        if (_disposed) return;
        _notificationsEnabled = enabled;
        if (!enabled)
            ClearTemporaryNotification();
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed || !_notificationsEnabled || string.IsNullOrWhiteSpace(message))
            return;

        if (!_shortcutVisible)
        {
            // Shell balloons need a registered icon. Use the actual glyph
            // briefly, never a permanent transparent second tray icon.
            _temporaryNotificationIcon = true;
            _balloonTimer.Stop();
            _balloonTimer.Start();
            UpdateIconVisibility();
        }

        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = message;
            _icon.ShowBalloonTip(3500);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            ClearTemporaryNotification();
        }
    }

    private void ClearTemporaryNotification()
    {
        if (_disposed) return;
        _balloonTimer.Stop();
        _temporaryNotificationIcon = false;
        UpdateIconVisibility();
    }

    private void UpdateIconVisibility()
    {
        if (!_disposed)
            _icon.Visible = _shortcutVisible || _temporaryNotificationIcon || _menu.Visible;
    }

    private void UpdateMenuTheme()
    {
        if (SystemInformation.HighContrast)
        {
            _menu.RenderMode = ToolStripRenderMode.System;
            _menu.BackColor = SystemColors.Menu;
            _menu.ForeColor = SystemColors.MenuText;
        }
        else
        {
            _menu.Renderer = new DarkTrayRenderer();
            _menu.BackColor = DarkTrayColors.Surface;
            _menu.ForeColor = Color.FromArgb(243, 246, 252);
        }
    }

    private sealed class DarkTrayRenderer : ToolStripProfessionalRenderer
    {
        public DarkTrayRenderer() : base(new DarkTrayColors()) => RoundedEdges = false;

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs args)
        {
            args.TextColor = args.Item.Enabled ? Color.FromArgb(243, 246, 252) : Color.FromArgb(154, 167, 186);
            base.OnRenderItemText(args);
        }
    }

    private sealed class DarkTrayColors : ProfessionalColorTable
    {
        public static readonly Color Surface = Color.FromArgb(26, 32, 43);
        private static readonly Color Selection = Color.FromArgb(48, 70, 101);
        private static readonly Color Edge = Color.FromArgb(102, 120, 148);

        public override Color ToolStripDropDownBackground => Surface;
        public override Color MenuBorder => Edge;
        public override Color MenuItemBorder => Edge;
        public override Color MenuItemSelected => Selection;
        public override Color MenuItemSelectedGradientBegin => Selection;
        public override Color MenuItemSelectedGradientEnd => Selection;
        public override Color SeparatorDark => Edge;
        public override Color SeparatorLight => Surface;
    }

    private static Icon CreateTrayGlyph()
    {
        try
        {
            using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var canvas = Graphics.FromImage(bitmap);
            canvas.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var screen = new Pen(Color.FromArgb(229, 239, 255), 3f);
            using var signal = new Pen(Color.FromArgb(114, 167, 255), 3f);
            using var dot = new SolidBrush(signal.Color);
            canvas.DrawLines(screen, new PointF[] { new(4, 16), new(4, 5), new(28, 5), new(28, 24), new(19, 24) });
            canvas.DrawArc(signal, -10, 12, 31, 31, 270, 90);
            canvas.DrawArc(signal, -3, 19, 17, 17, 270, 90);
            canvas.FillEllipse(dot, 3.5f, 27, 4, 4);
            var handle = bitmap.GetHicon();
            try
            {
                using var borrowed = Icon.FromHandle(handle);
                return (Icon)borrowed.Clone();
            }
            finally
            {
                if (handle != IntPtr.Zero) _ = DestroyIcon(handle);
            }
        }
        catch
        {
            return (Icon)SystemIcons.Application.Clone();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _balloonTimer.Stop();
        _balloonTimer.Dispose();
        _icon.ContextMenuStrip = null;
        _menu.Close();
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _trayGlyph.Dispose();
    }
}
