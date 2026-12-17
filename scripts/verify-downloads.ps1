# Verify both published downloads against SHA256SUMS.txt before extracting anything.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Directory).Path
$sums = Get-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt')
$zipName = 'MiracastAutoConnect-win-x64.zip'
$apkName = 'MiracastAutoConnect.apk'
foreach ($name in $zipName, $apkName) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $root $name) -Algorithm SHA256).Hash
    if ($sums -notcontains "$hash  $name") { throw "SHA-256 mismatch for $name" }
    if ($name -eq $apkName) { $apkHash = $hash }
    Write-Output "Verified SHA-256 for $name"
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $root $zipName))
try {
    $files = @('LICENSE', 'README.md', 'MiracastAutoConnect.exe', "companion/$apkName",
        'scripts/windows/miracast_connect.ps1', 'scripts/windows/miracast_targeted_release.ps1')
    if ($archive.Entries.Count -ne $files.Count) { throw 'Unexpected files in ZIP' }
    foreach ($name in $files) {
        $entry = $archive.GetEntry("MiracastAutoConnect/$name")
        if (!$entry -or !$entry.Length) { throw "Missing or empty file in ZIP: $name" }
        $stream = $entry.Open()
        try {
            $inside = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
            if ($name -eq "companion/$apkName" -and $inside -ne $apkHash) { throw 'Bundled APK differs from standalone APK' }
        } finally { $stream.Dispose() }
    }
    Write-Output 'Verified archive layout and matching Android packages'
} finally { $archive.Dispose() }
