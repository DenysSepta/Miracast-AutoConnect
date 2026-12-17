using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace MiracastAutoConnect.Services;

internal sealed class WindowsConnectionToast : IConnectionToast
{
    internal const string AppId = "DenysSepta.MiracastAutoConnect";
    internal const string Group = "Projection";
    private ToastNotifier? _notifier;
    internal string? LastError { get; private set; }
    internal string? LastResult { get; private set; }

    internal static string Tag(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..16];

    private static ToastNotifier CreateNotifier()
    {
        // Per-user identity for an unpackaged desktop app. No COM activation,
        // startup command or change to the user's notification preferences.
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        if (key.GetValue("DisplayName") == null)
            key.SetValue("DisplayName", "Miracast AutoConnect");
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    internal static XmlDocument Content(ConnectionFrame frame)
    {
        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
            new XElement("text", frame.Display), new XElement("text", "{detail}"));
        if (!frame.Error)
            binding.Add(new XElement("progress", new XAttribute("value", "{value}"),
                new XAttribute("valueStringOverride", "{step}"), new XAttribute("status", "{status}")));
        else
            binding.Elements("text").First().Value = frame.Status + " · " + frame.Display;
        var xml = new XmlDocument();
        xml.LoadXml(new XElement("toast", new XAttribute("duration", frame.Final ? "short" : "long"),
            new XElement("visual", binding), new XElement("audio", new XAttribute("silent", "true")))
            .ToString(SaveOptions.DisableFormatting));
        return xml;
    }

    public bool Show(string id, ConnectionFrame frame)
    {
        try
        {
            var notifier = _notifier ??= CreateNotifier();
            // Windows applies its notification policy on Show. Reading Setting before
            // the first notification of a new sender can throw ERROR_NOT_FOUND.
            var data = new NotificationData { SequenceNumber = frame.Sequence };
            data.Values["detail"] = frame.Detail;
            data.Values["status"] = frame.Status;
            data.Values["value"] = frame.Value;
            data.Values["step"] = frame.Step;
            var tag = Tag(id);
            if (frame.Sequence > 1 && !frame.Error)
            {
                var result = notifier.Update(data, tag, Group);
                LastResult = result.ToString();
                if (result == NotificationUpdateResult.NotificationNotFound)
                    return true; // Respect a user dismissing the banner.
                if (result == NotificationUpdateResult.Succeeded && !frame.Resuming)
                    return true;
                if (result == NotificationUpdateResult.Failed)
                {
                    LastError = result.ToString();
                    return false;
                }
            }

            // Update alone cannot bring back a timed-out banner. Show the search
            // after the old session ends, keeping just one entry for this TV.
            var toast = new ToastNotification(Content(frame))
            {
                Tag = tag, Group = Group, Data = data,
                ExpirationTime = DateTimeOffset.Now.AddMinutes(frame.Final ? 1 : 3)
            };
            notifier.Show(toast);
            LastResult = "Shown";
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"0x{ex.HResult:X8} {ex}";
            return false;
        }
    }

    public void Remove(string id)
    {
        try { ToastNotificationManager.History.Remove(Tag(id), Group, AppId); }
        catch (Exception ex) { LastError = ex.Message; }
    }
}
