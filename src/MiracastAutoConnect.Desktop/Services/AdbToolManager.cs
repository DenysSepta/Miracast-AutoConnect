using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

public sealed class AdbToolManager
{
    private static readonly SemaphoreSlim ProvisioningLock = new(1, 1);
    private const string PlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    private readonly string _installDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DenysSepta", "MiracastAutoConnect", "platform-tools");

    public string? FindAdb()
    {
        var candidates = new List<string>();
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Path.Combine(p.Trim('"'), "adb.exe")));

        foreach (var variable in new[] { "ANDROID_SDK_ROOT", "ANDROID_HOME" })
        {
            var sdk = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(sdk))
                candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
        candidates.Add(Path.Combine(_installDirectory, "adb.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<bool> IsUsableAdbAsync(string adbPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await new ProcessRunner().RunAsync(
                adbPath, ["version"], TimeSpan.FromSeconds(10), cancellationToken);
            if (!result.Success ||
                !result.StandardOutput.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase))
                return false;

            // Wireless-debugging pairing (adb pair) requires modern Platform-
            // Tools. A very old but executable adb should not silently block
            // the app's primary Android 11+ connection workflow.
            var versionMatch = Regex.Match(
                result.StandardOutput, @"^Version\s+(?<version>\d+\.\d+\.\d+)",
                RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return versionMatch.Success &&
                   Version.TryParse(versionMatch.Groups["version"].Value, out var version) &&
                   version >= new Version(30, 0, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> EnsureAdbAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await ProvisioningLock.WaitAsync(cancellationToken);
        try
        {
        // Another UI action may have completed provisioning while this call
        // waited for the lock, so always re-check after acquiring it. A file
        // existing on PATH is not enough: verify that it can actually execute.
        var existing = FindAdb();
        if (existing is not null && await IsUsableAdbAsync(existing, cancellationToken))
            return existing;

        // Prefer our private managed copy when a stale/broken ADB earlier on
        // PATH shadows it. This avoids changing the user's global SDK or PATH.
        var managedAdb = Path.Combine(_installDirectory, "adb.exe");
        if (File.Exists(managedAdb) &&
            !string.Equals(existing, managedAdb, StringComparison.OrdinalIgnoreCase) &&
            await IsUsableAdbAsync(managedAdb, cancellationToken))
            return managedAdb;

        progress?.Report(existing is null
            ? "Downloading official Android Platform-Tools from Google…"
            : "The existing ADB executable is not usable. Installing a private copy of Google's Platform-Tools…");
        using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        using var response = await client.GetAsync(PlatformToolsUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        const long maxArchiveBytes = 100_000_000;
        if (response.Content.Headers.ContentLength is > maxArchiveBytes)
            throw new InvalidDataException("Platform-Tools archive is unexpectedly large.");

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DenysSepta", "MiracastAutoConnect");
        Directory.CreateDirectory(root);
        var archivePath = Path.Combine(root, "platform-tools.download.zip");
        var staging = Path.Combine(root, "platform-tools.staging");
        try
        {
            await using (var output = File.Create(archivePath))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > maxArchiveBytes)
                        throw new InvalidDataException("Platform-Tools archive exceeded the allowed download size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            progress?.Report("Extracting Platform-Tools…");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            var stagingRoot = Path.GetFullPath(staging);
            var prefix = stagingRoot + Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in archive.Entries)
                {
                    var destination = Path.GetFullPath(Path.Combine(stagingRoot, entry.FullName));
                    if (!destination.Equals(stagingRoot, StringComparison.OrdinalIgnoreCase) &&
                        !destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The Platform-Tools archive contains an unsafe path.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            var extractedAdb = Path.Combine(staging, "platform-tools", "adb.exe");
            if (!File.Exists(extractedAdb))
                throw new InvalidDataException("The downloaded archive does not contain adb.exe.");

            Directory.CreateDirectory(Path.GetDirectoryName(_installDirectory)!);
            var extractedTools = Path.Combine(staging, "platform-tools");
            var backup = _installDirectory + ".previous";
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);

            var movedExisting = false;
            if (Directory.Exists(_installDirectory))
            {
                Directory.Move(_installDirectory, backup);
                movedExisting = true;
            }

            try
            {
                Directory.Move(extractedTools, _installDirectory);
                var installedAdb = Path.Combine(_installDirectory, "adb.exe");
                if (!File.Exists(installedAdb))
                    throw new InvalidDataException("ADB disappeared during installation.");
                if (!await IsUsableAdbAsync(installedAdb, cancellationToken))
                    throw new InvalidDataException(
                        "The downloaded Google Platform-Tools executable failed its version/startup check. The previous installation will be restored.");

                if (movedExisting)
                {
                    try { Directory.Delete(backup, recursive: true); } catch { }
                }
                progress?.Report("Google ADB Platform-Tools are ready.");
                return installedAdb;
            }
            catch
            {
                if (Directory.Exists(_installDirectory))
                    Directory.Delete(_installDirectory, recursive: true);
                if (movedExisting && Directory.Exists(backup))
                    Directory.Move(backup, _installDirectory);
                throw;
            }
        }
        finally
        {
            try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
        }
        finally
        {
            ProvisioningLock.Release();
        }
    }
}
