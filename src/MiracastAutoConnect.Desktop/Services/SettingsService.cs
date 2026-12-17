using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiracastAutoConnect.Models;

namespace MiracastAutoConnect.Services;

internal sealed class DesktopProfile
{
    public static DesktopProfile Current { get; private set; } = new(null);
    public string? Name { get; }
    public string Suffix => Name == null ? "" : ".Profile." + Name;
    public string Arguments => Name == null ? "" : " --profile " + Name;
    public string DirectoryPath { get; }

    private DesktopProfile(string? name)
    {
        Name = name;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DenysSepta", "MiracastAutoConnect");
        DirectoryPath = name == null ? root : Path.Combine(root, "profiles", "profile-" + name);
    }

    internal static bool Select(string[] args)
    {
        if (args.Length == 0) { Current = new(null); return true; }
        if (args is not ["--profile", var name] ||
            !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,47}\z"))
            return false;
        Current = new(name.ToLowerInvariant());
        return true;
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _directory;

    public SettingsService() : this(DesktopProfile.Current.DirectoryPath) { }

    internal SettingsService(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private string BackupPath => SettingsPath + ".bak";

    public string? LastLoadWarning { get; private set; }

    public AppSettings Load()
    {
        if (!File.Exists(SettingsPath))
        {
            if (!File.Exists(BackupPath))
                return new AppSettings();

            try
            {
                var recovered = ReadSettings(BackupPath);
                try
                {
                    File.Copy(BackupPath, SettingsPath, overwrite: true);
                    LastLoadWarning = "The main settings file was missing. The last known-good backup was restored.";
                }
                catch (Exception restoreError)
                {
                    LastLoadWarning =
                        $"The main settings file was missing. Settings were loaded from the backup, but the main file could not be recreated: {restoreError.Message}";
                }
                return recovered;
            }
            catch (Exception backupError)
            {
                LastLoadWarning = $"The main settings file is missing and its backup is unreadable: {backupError.Message}";
                return new AppSettings();
            }
        }

        try
        {
            return ReadSettings(SettingsPath);
        }
        catch (Exception primaryError)
        {
            if (File.Exists(BackupPath))
            {
                try
                {
                    var recovered = ReadSettings(BackupPath);
                    var corruptPath = SettingsPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    try
                    {
                        File.Move(SettingsPath, corruptPath, overwrite: false);
                    }
                    catch (Exception moveError)
                    {
                        LastLoadWarning =
                            $"The main settings file is damaged. Backup data was loaded, but the damaged file could not be moved: {moveError.Message}";
                        return recovered;
                    }

                    try
                    {
                        File.Copy(BackupPath, SettingsPath, overwrite: true);
                        LastLoadWarning =
                            $"The main settings file was damaged and preserved at {corruptPath}. The last known-good backup was restored. Details: {primaryError.Message}";
                    }
                    catch (Exception restoreError)
                    {
                        LastLoadWarning =
                            $"The main settings file was damaged and preserved at {corruptPath}. Settings were loaded from backup, but the main file could not be recreated: {restoreError.Message}";
                    }
                    return recovered;
                }
                catch (Exception backupError)
                {
                    LastLoadWarning =
                        $"Both the main settings file and its backup are unreadable. Main file: {primaryError.Message} Backup: {backupError.Message}";
                }
            }
            else
            {
                LastLoadWarning =
                    $"The settings file could not be read and no backup exists. The damaged file will be preserved. Details: {primaryError.Message}";
            }

            try
            {
                var corruptPath = SettingsPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(SettingsPath, corruptPath, overwrite: false);
                LastLoadWarning += Environment.NewLine + $"Preserved damaged settings at: {corruptPath}";
            }
            catch (Exception moveError)
            {
                LastLoadWarning += Environment.NewLine + $"Could not move the damaged file: {moveError.Message}";
            }

            return new AppSettings();
        }
    }

    private static AppSettings ReadSettings(string path)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
        if (settings is not { SchemaVersion: 1 })
            throw new InvalidDataException("The settings file is empty or uses an unsupported schema version.");

        settings.TvProfiles ??= [];
        settings.TvProfiles = settings.TvProfiles.Where(profile => profile is not null).ToList();
        if (settings.DefaultUdpPort is < 1 or > 65535)
            settings.DefaultUdpPort = 8888;

        var profileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Repair malformed or duplicated profile identifiers before they are
        // used as process-map keys and log-file names. Do not silently rewrite
        // duplicate saved UDP ports: the companion on the TV may still be
        // configured with the old value, so the UI must ask the user to change
        // the port and explicitly synchronize the companion.
        foreach (var profile in settings.TvProfiles)
        {
            if (!Guid.TryParse(profile.Id, out _) || !profileIds.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid().ToString("N");
                while (!profileIds.Add(profile.Id))
                    profile.Id = Guid.NewGuid().ToString("N");
            }

            if (string.IsNullOrWhiteSpace(profile.DisplayName))
                profile.DisplayName = "Android TV";
            else
                profile.DisplayName = profile.DisplayName.Trim();

            profile.AdbSerial ??= "";
            if (profile.UdpPort is < 1 or > 65535)
                profile.UdpPort = settings.DefaultUdpPort;

            if (!System.Text.RegularExpressions.Regex.IsMatch(
                    profile.AndroidTriggerKeyCodes ?? "",
                    @"^\d{1,5}(,\d{1,5})*$") ||
                (profile.AndroidTriggerKeyCodes ?? "").Split(',').Any(value =>
                    !int.TryParse(value, out var code) || code is < 0 or > 65535))
                profile.AndroidTriggerKeyCodes = "193,194";

            var receiverPackage = profile.ReceiverPackage;
            if (!string.IsNullOrWhiteSpace(receiverPackage) &&
                !System.Text.RegularExpressions.Regex.IsMatch(
                    receiverPackage,
                    @"^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$"))
                profile.ReceiverPackage = null;

            if (!string.IsNullOrWhiteSpace(profile.PreferredPcAddress) &&
                (!System.Net.IPAddress.TryParse(profile.PreferredPcAddress, out var address) ||
                 address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
                profile.PreferredPcAddress = null;

            if (!Guid.TryParse(profile.PendingCompanionRollbackId, out var rollbackId))
                profile.PendingCompanionRollbackId = null;
            else
                profile.PendingCompanionRollbackId = rollbackId.ToString("N");
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(_directory);
        var temporary = SettingsPath + ".tmp";
        var backupTemporary = BackupPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));

            if (File.Exists(SettingsPath))
            {
                // Never replace a known-good backup with a damaged primary file
                // after a recovery attempt or interrupted write.
                var currentSettingsAreValid = true;
                try { _ = ReadSettings(SettingsPath); }
                catch { currentSettingsAreValid = false; }

                if (currentSettingsAreValid)
                {
                    File.Copy(SettingsPath, backupTemporary, overwrite: true);
                    File.Move(backupTemporary, BackupPath, overwrite: true);
                }
            }

            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            try { if (File.Exists(backupTemporary)) File.Delete(backupTemporary); } catch { }
        }
    }
}
