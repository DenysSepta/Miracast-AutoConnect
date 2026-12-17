$ErrorActionPreference = 'Stop'
$listener = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\windows\miracast_connect.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($listener, [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { throw ($errors | Out-String) }
foreach ($name in 'Wait-MiracastSessionRelease', 'Test-ProfileTriggerSource', 'Get-ObservedProjectionSocket', 'Resolve-UniqueProjectionTarget') {
    $def = $ast.Find({ param($x) $x -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $x.Name -eq $name }, $true)
    if (-not $def) { throw "Missing helper: $name" }
    # Import only the pure helpers. No listeners, firewall, WinRT, or device calls.
    . ([scriptblock]::Create($def.Extent.Text))
}
function Assert-Equal($label, $expected, $actual) {
    if ($expected -cne $actual) { throw "$label expected $expected but saw $actual" }
    Write-Output "PASS: $label"
}
function Get-MockedRelease($sequence, $polls) {
    $state = [pscustomobject]@{ Index = 0 }
    $result = Wait-MiracastSessionRelease 'owned' {
        $items = $sequence[$state.Index]
        $state.Index++
        if ($items -contains 'THROW') { throw 'socket query failed' }
        $items
    } {} $polls
    return $result
}
Assert-Equal 'same configured IPv4' $true (Test-ProfileTriggerSource '192.168.10.10' '192.168.10.10')
Assert-Equal 'different source' $false (Test-ProfileTriggerSource '192.168.10.10' '192.168.10.11')
Assert-Equal 'standalone mode' $false (Test-ProfileTriggerSource '' '192.168.10.10')
Assert-Equal 'non-IPv4 hint ignored' $false (Test-ProfileTriggerSource 'fe80::1' 'fe80::1')
Assert-Equal 'natural release requires two quiet observations' 'released' (Get-MockedRelease @(@('owned'), @(), @()) 3)
Assert-Equal 'single quiet poll then session returns' 'timeout' (Get-MockedRelease @(@('owned'), @(), @('owned')) 3)
Assert-Equal 'stale socket never released' 'timeout' (Get-MockedRelease @(@('owned'), @('owned'), @('owned')) 3)
Assert-Equal 'different socket appears after quiet poll' 'changed' (Get-MockedRelease @(@(), @('different'), @()) 3)
Assert-Equal 'multiple sessions fail closed' 'changed' (Get-MockedRelease @(@('owned','different'), @()) 2)
Assert-Equal 'socket query failure fails closed' 'unknown' (Get-MockedRelease @(@('THROW'), @()) 2)
Assert-Equal 'one new socket after an exact-TV attempt can be observed despite a WinRT error' 'observed' (Get-ObservedProjectionSocket $true $true 'tv-id' @() @('observed'))
Assert-Equal 'pre-existing socket never counts as a new session' $null (Get-ObservedProjectionSocket $true $true 'tv-id' @('preexisting') @('observed'))
Assert-Equal 'ambiguous device name never records a session' $null (Get-ObservedProjectionSocket $true $false 'tv-id' @() @('observed'))
Assert-Equal 'multiple new sockets never record a session' $null (Get-ObservedProjectionSocket $true $true 'tv-id' @() @('first','second'))
$clock = [pscustomobject]@{ Elapsed = 0; Poll = 0 }
Assert-Equal 'release around 45 seconds remains eligible' 'released' (Wait-MiracastSessionRelease 'owned' {
    $clock.Poll++
    if ($clock.Poll -lt 4) { 'owned' }
} {
    if ($clock.Poll -lt 4) { $clock.Elapsed += 15000 } else { $clock.Elapsed += 1000 }
} 10 60000 { $clock.Elapsed })
$clock = [pscustomobject]@{ Elapsed = 0; Poll = 0 }
Assert-Equal 'slow TCP query cannot authorize a retry after the deadline' 'timeout' (Wait-MiracastSessionRelease 'owned' {
    $clock.Poll++
    if ($clock.Poll -eq 2) { $clock.Elapsed = 61000 }
} {
    $clock.Elapsed += 500
} 10 60000 { $clock.Elapsed })


$tvA = [pscustomobject]@{ Name = 'Example TV'; Id = 'tv-a' }
$tvB = [pscustomobject]@{ Name = 'example tv'; Id = 'tv-b' }
$similar = [pscustomobject]@{ Name = 'Guest example TV'; Id = 'guest-tv' }
Assert-Equal 'no devices is not found' 'not-found' (Resolve-UniqueProjectionTarget @() 'Example TV').Status
Assert-Equal 'one exact name is preferred to similar name' 'tv-a' (Resolve-UniqueProjectionTarget @($similar, $tvA) 'example tv').Device.Id
Assert-Equal 'duplicate exact names fail closed' 'ambiguous' (Resolve-UniqueProjectionTarget @($tvA, $tvB) 'Example TV').Status
Assert-Equal 'partial-only match does not connect' 'not-found' (Resolve-UniqueProjectionTarget @($similar) 'Example TV').Status
Assert-Equal 'same-named wrong identity cannot satisfy a known retry' 'not-found' (Resolve-UniqueProjectionTarget @($tvB) 'Example TV' 'tv-a').Status
Assert-Equal 'verified retry ID is pinned' 'tv-a' (Resolve-UniqueProjectionTarget @($tvB, $tvA) 'Example TV' 'tv-a').Device.Id
