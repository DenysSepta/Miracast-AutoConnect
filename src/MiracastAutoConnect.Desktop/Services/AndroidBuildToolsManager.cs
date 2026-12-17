using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace MiracastAutoConnect.Services;

/// <summary>
/// Provisions Google's Android SDK Build-Tools locally when APK inspection is needed.
/// The user's global Android SDK installation is never modified.
/// </summary>
public sealed class AndroidBuildToolsManager
{
    private const string BuildToolsVersion = "36.0.0";
    private const string BuildToolsUrl = "https://dl.google.com/android/repository/build-tools_r36-windows.zip";
    private const long MaxArchiveBytes = 250_000_000;
    private const long MaxExpandedBytes = 800_000_000;
    private static readonly SemaphoreSlim ProvisioningLock = new(1, 1);

    private readonly string _sdkRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DenysSepta", "MiracastAutoConnect", "android-sdk");

    private string InstallDirectory => Path.Combine(_sdkRoot, "build-tools", BuildToolsVersion);

    public async Task<string> EnsureBuildToolsAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await ProvisioningLock.WaitAsync(cancellationToken);
        try
        {
        if (HasRequiredTools(InstallDirectory))
            return InstallDirectory;

        var existingSdk = FindExistingBuildTools();
        if (existingSdk is not null)
            return existingSdk;

        Directory.CreateDirectory(_sdkRoot);
        progress?.Report("Downloading official Android SDK Build-Tools from Google (one-time setup)…");
        using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        using var response = await client.GetAsync(
            BuildToolsUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
            throw new InvalidDataException("Google Build-Tools archive is larger than the allowed 250 MB.");

        var root = Path.Combine(_sdkRoot, "provisioning");
        var archivePath = Path.Combine(root, "build-tools.download.zip");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(root);

        try
        {
            await using (var output = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxArchiveBytes)
                        throw new InvalidDataException("Google Build-Tools archive exceeded the allowed download size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            progress?.Report("Extracting Android SDK Build-Tools…");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            var stagingRoot = Path.GetFullPath(staging);
            var prefix = stagingRoot + Path.DirectorySeparatorChar;

            long expandedBytes = 0;
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in archive.Entries)
                {
                    expandedBytes += entry.Length;
                    if (expandedBytes > MaxExpandedBytes)
                        throw new InvalidDataException("Expanded Android SDK Build-Tools archive exceeded the allowed 800 MB.");

                    var destination = Path.GetFullPath(Path.Combine(stagingRoot, entry.FullName));
                    if (!destination.Equals(stagingRoot, StringComparison.OrdinalIgnoreCase) &&
                        !destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The Build-Tools archive contains an unsafe path.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            var packageDirectory = Directory.EnumerateFiles(staging, "apksigner.bat", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName)
                .FirstOrDefault(path => path is not null && File.Exists(Path.Combine(path, "aapt.exe")));

            if (packageDirectory is null)
                throw new InvalidDataException(
                    "The downloaded Google Build-Tools archive did not contain both apksigner.bat and aapt.exe.");

            progress?.Report("Installing Android SDK Build-Tools locally…");
            var installParent = Path.GetDirectoryName(InstallDirectory)!;
            Directory.CreateDirectory(installParent);
            var replacement = InstallDirectory + ".new";
            if (Directory.Exists(replacement)) Directory.Delete(replacement, recursive: true);
            CopyDirectory(packageDirectory, replacement);

            if (!HasRequiredTools(replacement))
                throw new InvalidDataException("Android SDK Build-Tools validation failed after extraction.");

            // Replace an incomplete installation transactionally. If the
            // final move or post-install validation fails, restore the previous
            // directory instead of leaving the user without working tools.
            var backup = InstallDirectory + ".previous";
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            var movedExisting = false;
            if (Directory.Exists(InstallDirectory))
            {
                Directory.Move(InstallDirectory, backup);
                movedExisting = true;
            }

            try
            {
                Directory.Move(replacement, InstallDirectory);
                if (!HasRequiredTools(InstallDirectory))
                    throw new InvalidDataException("Installed Android SDK Build-Tools failed post-install validation.");
                if (movedExisting)
                {
                    try { Directory.Delete(backup, recursive: true); } catch { }
                }
            }
            catch
            {
                if (Directory.Exists(InstallDirectory))
                    Directory.Delete(InstallDirectory, recursive: true);
                if (movedExisting && Directory.Exists(backup))
                    Directory.Move(backup, InstallDirectory);
                throw;
            }

            progress?.Report("Android SDK Build-Tools are ready.");
            return InstallDirectory;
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

    private static bool HasRequiredTools(string directory) =>
        File.Exists(Path.Combine(directory, "aapt.exe")) &&
        (File.Exists(Path.Combine(directory, "apksigner.bat")) ||
         File.Exists(Path.Combine(directory, "apksigner.exe")));

    private string? FindExistingBuildTools()
    {
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
            _sdkRoot
        }.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            var directory = Path.Combine(root!, "build-tools");
            if (!Directory.Exists(directory)) continue;
            foreach (var version in Directory.EnumerateDirectories(directory)
                         .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase))
                if (HasRequiredTools(version)) return version;
        }

        return null;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}
