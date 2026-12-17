$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$files = @('scripts/windows/miracast_connect.ps1', 'scripts/windows/miracast_targeted_release.ps1')
foreach ($rel in $files) {
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root $rel), [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { throw ($errors | Out-String) }
    if ($rel -like '*miracast_connect.ps1') { $listener = $ast }
}
$def = $listener.Find({ param($x) $x -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $x.Name -eq 'Invoke-FastReconnectRelease' }, $true)
if (!$def) { throw 'Fast reconnect helper router is missing' }
. ([scriptblock]::Create($def.Extent.Text))
function Assert($label, $wanted, $actual) {
    if ($wanted -cne $actual) { throw "$label expected '$wanted' got '$actual'" }
    "PASS: $label"
}
$success = { param($id,$socket)
    if ($id -ne 'known-id' -or $socket -ne 'socket-fingerprint') { throw 'Identity must be forwarded exactly' }
    $state.Calls++
    [pscustomobject]@{ ApplyCalled=$true; ApplyWin32Status=0; ApplyTargetPathAbsent=$true; ApplyPreservedPathsAndModes=$true }
}
$state = [pscustomobject]@{ Calls=0 }
Assert 'feature off by default at router' 'fallback' (Invoke-FastReconnectRelease $false $true 'known-id' 'socket-fingerprint' $success)
Assert 'unknown source blocked' 'fallback' (Invoke-FastReconnectRelease $true $false 'known-id' 'socket-fingerprint' $success)
Assert 'missing Windows identity blocked' 'fallback' (Invoke-FastReconnectRelease $true $true '' 'socket-fingerprint' $success)
Assert 'missing prior socket blocked' 'fallback' (Invoke-FastReconnectRelease $true $true 'known-id' '' $success)
Assert 'blocked branch never calls helper' '0' $state.Calls
Assert 'verified targeted release' 'released' (Invoke-FastReconnectRelease $true $true 'known-id' 'socket-fingerprint' $success)
Assert 'only one helper invocation per trigger' '1' $state.Calls
Assert 'eligibility or game guard refusal falls back' 'fallback' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { [pscustomobject]@{ ApplyCalled=$false } })
Assert 'verified unchanged Win32 rejection falls back' 'fallback' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { [pscustomobject]@{ ApplyCalled=$true; ApplyWin32Status=87; ApplyTopologyUnchangedAfterFailure=$true } })
Assert 'unknown failed-apply topology aborts retry' 'unsafe' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { [pscustomobject]@{ ApplyCalled=$true; ApplyWin32Status=87 } })
Assert 'unverified survivor mode aborts retry' 'unsafe' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { [pscustomobject]@{ ApplyCalled=$true; ApplyWin32Status=0; ApplyTargetPathAbsent=$true; ApplyPreservedPathsAndModes=$false } })
Assert 'exception after possible apply aborts retry' 'unsafe' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { throw 'mock interrupted result' })
Assert 'explicit indeterminate data aborts retry' 'unsafe' (Invoke-FastReconnectRelease $true $true 'id' 'socket' { [pscustomobject]@{ ApplyCalled=$false; ApplyIndeterminate=$true } })
