# Run in PowerShell 7 on Windows. The supplied APK must already be signed.
param([Parameter(Mandatory)][string]$Apk)
$ErrorActionPreference = 'Stop'
$apkPath = (Resolve-Path -LiteralPath $Apk).Path
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $out = Join-Path $PWD 'artifacts/release'
    $stage = Join-Path $PWD ('artifacts/stage-' + [guid]::NewGuid().ToString('N'))
    $publish = Join-Path $stage 'publish'
    $bundle = Join-Path $stage 'MiracastAutoConnect'
    New-Item -ItemType Directory -Force $out, "$bundle/companion", "$bundle/scripts/windows" | Out-Null
    dotnet publish src/MiracastAutoConnect.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $publish
    if ($LASTEXITCODE) { throw 'Windows build failed' }
    Copy-Item "$publish/MiracastAutoConnect.exe" $bundle
    foreach ($file in 'miracast_connect.ps1','miracast_targeted_release.ps1') {
        Copy-Item "$publish/scripts/windows/$file" "$bundle/scripts/windows"
    }
    Copy-Item -LiteralPath $apkPath -Destination "$bundle/companion/MiracastAutoConnect.apk"
    Copy-Item LICENSE,README.md $bundle
    $zip = 'MiracastAutoConnect-win-x64.zip'
    $android = 'MiracastAutoConnect.apk'
    Copy-Item -LiteralPath $apkPath -Destination "$out/$android" -Force
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle, "$stage/$zip", [IO.Compression.CompressionLevel]::Optimal, $true)
    Copy-Item "$stage/$zip" $out -Force
    $hashes = foreach ($asset in $zip, $android) {
        $hash = (Get-FileHash "$out/$asset" -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $asset"
    }
    $hashes | Set-Content "$out/SHA256SUMS.txt" -Encoding ascii
    $hashes
} finally { Pop-Location }
