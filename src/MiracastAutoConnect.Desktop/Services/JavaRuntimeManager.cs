using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MiracastAutoConnect.Services;

/// <summary>
/// Supplies a private Java 17+ runtime for Google's apksigner when the PC
/// does not already have a compatible Java installation. No global PATH or
/// JAVA_HOME setting is modified.
/// </summary>
public sealed class JavaRuntimeManager
{
    private const string RuntimeDownloadUrl =
        "https://api.adoptium.net/v3/binary/latest/17/ga/windows/x64/jre/hotspot/normal/eclipse";
    private const long MaxArchiveBytes = 180_000_000;
    private static readonly SemaphoreSlim ProvisioningLock = new(1, 1);

    private readonly string _runtimeDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DenysSepta", "MiracastAutoConnect", "runtime", "temurin-17");

    public async Task<string> EnsureJavaAsync(CancellationToken cancellationToken = default)
    {
        await ProvisioningLock.WaitAsync(cancellationToken);
        try
        {
            var configuredHome = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!string.IsNullOrWhiteSpace(configuredHome))
            {
                var configuredJava = Path.Combine(configuredHome, "bin", "java.exe");
                if (await IsJava17OrNewerAsync(configuredJava, cancellationToken))
                    return configuredHome;
            }

            var pathJava = FindJavaOnPath();
            if (pathJava is not null && await IsJava17OrNewerAsync(pathJava, cancellationToken))
            {
                var javaDirectory = Path.GetDirectoryName(pathJava)!;
                return Path.GetFileName(javaDirectory).Equals("bin", StringComparison.OrdinalIgnoreCase)
                    ? Directory.GetParent(javaDirectory)!.FullName
                    : javaDirectory;
            }

            var managedJava = Path.Combine(_runtimeDirectory, "bin", "java.exe");
            if (await IsJava17OrNewerAsync(managedJava, cancellationToken))
                return _runtimeDirectory;

            await DownloadAndInstallAsync(cancellationToken);
            if (!await IsJava17OrNewerAsync(managedJava, cancellationToken))
                throw new InvalidOperationException("The downloaded Java runtime failed its version check.");
            return _runtimeDirectory;
        }
        finally
        {
            ProvisioningLock.Release();
        }
    }

    private static string? FindJavaOnPath()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), "java.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<bool> IsJava17OrNewerAsync(string javaPath, CancellationToken ct)
    {
        if (!File.Exists(javaPath)) return false;
        try
        {
            var result = await new ProcessRunner().RunAsync(
                javaPath, ["-version"], TimeSpan.FromSeconds(15), ct);
            if (!result.Success) return false;
            var output = result.StandardOutput + Environment.NewLine + result.StandardError;
            var match = Regex.Match(output, @"(?:version\s+[""]|openjdk\s+)(?<major>\d+)", RegexOptions.IgnoreCase);
            return match.Success && int.TryParse(match.Groups["major"].Value, out var major) && major >= 17;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadAndInstallAsync(CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(_runtimeDirectory)!;
        Directory.CreateDirectory(parent);
        var archivePath = Path.Combine(parent, "temurin-jre-17.download.zip");
        var staging = Path.Combine(parent, "temurin-jre-17.staging");

        using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        using var response = await client.GetAsync(
            RuntimeDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
            throw new InvalidDataException("The Java runtime archive is larger than the allowed 180 MB.");

        try
        {
            await using (var output = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > MaxArchiveBytes)
                        throw new InvalidDataException("The Java runtime download exceeded the allowed size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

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
                    if (expandedBytes > 500_000_000)
                        throw new InvalidDataException("The expanded Java runtime archive is larger than 500 MB.");

                    var destination = Path.GetFullPath(Path.Combine(stagingRoot, entry.FullName));
                    if (!destination.Equals(stagingRoot, StringComparison.OrdinalIgnoreCase) &&
                        !destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The Java runtime archive contains an unsafe path.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            var javaPath = Directory.EnumerateFiles(staging, "java.exe", SearchOption.AllDirectories)
                .FirstOrDefault(path => path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase));
            if (javaPath is null)
                throw new InvalidDataException("The downloaded Java archive does not contain bin\\java.exe.");

            var sourceHome = Directory.GetParent(Path.GetDirectoryName(javaPath)!)!.FullName;
            var replacement = _runtimeDirectory + ".new";
            if (Directory.Exists(replacement)) Directory.Delete(replacement, recursive: true);
            CopyDirectory(sourceHome, replacement);

            var replacementJava = Path.Combine(replacement, "bin", "java.exe");
            if (!await IsJava17OrNewerAsync(replacementJava, ct))
                throw new InvalidDataException("The extracted Java runtime failed its version check.");

            // Keep the previous runtime until the new copy is verified and in
            // place. A failed replacement must not strand apksigner without Java.
            var backup = _runtimeDirectory + ".previous";
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            var movedExisting = false;
            if (Directory.Exists(_runtimeDirectory))
            {
                Directory.Move(_runtimeDirectory, backup);
                movedExisting = true;
            }

            try
            {
                Directory.Move(replacement, _runtimeDirectory);
                if (!await IsJava17OrNewerAsync(
                        Path.Combine(_runtimeDirectory, "bin", "java.exe"), ct))
                    throw new InvalidDataException("Installed Java runtime failed its post-install version check.");

                if (movedExisting)
                {
                    try { Directory.Delete(backup, recursive: true); } catch { }
                }
            }
            catch
            {
                if (Directory.Exists(_runtimeDirectory))
                    Directory.Delete(_runtimeDirectory, recursive: true);
                if (movedExisting && Directory.Exists(backup))
                    Directory.Move(backup, _runtimeDirectory);
                throw;
            }
        }
        finally
        {
            try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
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
