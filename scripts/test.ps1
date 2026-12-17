# Run on Windows with .NET 8, Python 3 and Windows PowerShell 5.1 installed.
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    python tests/MiracastAutoConnect.AndroidAccessibilitySmoke.py
    if ($LASTEXITCODE) { throw 'Android metadata test failed' }
    foreach ($test in Get-ChildItem tests -Filter '*.ps1' -File) {
        powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $test.FullName
        if ($LASTEXITCODE) { throw $test.Name }
    }
    foreach ($test in Get-ChildItem tests -Directory -Filter 'MiracastAutoConnect.*Smoke') {
        dotnet run --project $test.FullName --configuration Release
        if ($LASTEXITCODE) { throw $test.Name }
    }
} finally { Pop-Location }
