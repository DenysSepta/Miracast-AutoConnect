# Feed recorded guest datagrams into the Windows 5.1 validator without starting projection.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$listener = Join-Path $PSScriptRoot '../../scripts/windows/miracast_connect.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($listener, [ref]$null, [ref]$errors)
if ($errors.Count) { throw 'Cannot parse the listener' }
$auth = $ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $n.Name -eq 'Test-AuthenticatedTrigger'}, $true)
if (!$auth) { throw 'Missing validator' }
. ([scriptblock]::Create($auth.Extent.Text))
$key = '000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f'
$cache = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$bursts = 0
try {
    foreach ($file in 'before-sync.txt','after-boot.txt','packets.txt') {
        $path = Join-Path $Directory $file
        $expected = if ($file -eq 'packets.txt') { 6 } else { 3 }
        $lines = @(Get-Content -LiteralPath $path)
        if ($lines.Count -ne $expected) { throw "Unexpected number of datagrams in $file" }
        for ($i=0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -cnotmatch '\A48761 (MAC1\|([0-9]{10})\|[a-f0-9]{32}\|[a-f0-9]{64})\z') {
                throw "Unexpected payload in $file"
            }
            $data = [Text.Encoding]::ASCII.GetBytes($Matches[1])
            # Use capture time for deterministic offline verification, including stale requests.
            $stamp = [long]$Matches[2]
            if ((Test-AuthenticatedTrigger $data ('0' * 64) $stamp $cache) -or
                (Test-AuthenticatedTrigger $data $key ($stamp + 61) $cache)) {
                throw "Wrong key or expired packet accepted in $file"
            }
            $accepted = Test-AuthenticatedTrigger $data $key $stamp $cache
            if ($accepted -ne ($i % 3 -eq 0)) { throw "Unexpected verdict for $file at $i" }
            if ($accepted) { $bursts++ }
        }
        Write-Output "PASS $file first packet per burst accepted, duplicates rejected"
    }
    if ($bursts -ne 4) { throw 'Expected four independent button presses' }
    Write-Output 'PASS Windows verified 4 signed requests, rejected 8 duplicates and rejected each stale or wrong-key packet'
} finally { [IO.File]::Delete($cache) }
