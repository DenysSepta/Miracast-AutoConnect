namespace MiracastAutoConnect.Models;

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public bool ShowTrayIcon { get; set; } = true;
    public bool EnableNotifications { get; set; } = true;
    public bool AutoStartListeners { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public int DefaultUdpPort { get; set; } = 8888;
    public List<TvProfile> TvProfiles { get; set; } = [];
}

public sealed class TvProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = "Android TV";
    public string AdbSerial { get; set; } = "";
    public string? ReceiverPackage { get; set; }
    public string? ReceiverActivity { get; set; }
    public string AndroidTriggerKeyCodes { get; set; } = "193,194";
    // A verified TV can be saved before the wizard has captured its first button.
    // Existing profiles without this flag retain their configured buttons.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingRemoteSetup { get; set; }
    public int UdpPort { get; set; } = 8888;
    public string? PreferredPcAddress { get; set; }
    public string? WindowsProjectionDeviceName { get; set; }
    public bool EnableFastReconnect { get; set; }
    public int? LearnedLinuxKeyCode { get; set; }
    public string? LearnedKeyName { get; set; }
    public string? DetectedKeyHandlerPackage { get; set; }
    public bool OriginalKeyHandlerDisabledByManager { get; set; }
    public string? PendingCompanionRollbackId { get; set; }
}
