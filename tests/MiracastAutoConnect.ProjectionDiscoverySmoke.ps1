# Pure tests: do not launch the script, enumerate local displays, or call any native API.
[CmdletBinding()]
param([string]$ListenerPath)

$ErrorActionPreference = 'Stop'
if (-not $ListenerPath) {
    $ListenerPath = Join-Path $PSScriptRoot '../scripts/windows/miracast_connect.ps1'
}
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ListenerPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($name in @('Get-MiracastCandidateStatus', 'Resolve-UniqueProjectionTarget')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if (-not $function) { throw "Required function '$name' was not found." }
    . ([scriptblock]::Create($function.Extent.Text))
}

$property = 'System.Devices.WiFiDirect.MiracastVersion'
function Device([string]$Id, $Version = $null, [string]$Name = 'Example TV') {
    $metadata = @{}
    if ($null -ne $Version) { $metadata[$property] = $Version }
    [pscustomobject]@{ Id = $Id; Name = $Name; Properties = $metadata }
}
function Route([string]$Id, $Connector) {
    [pscustomobject]@{ Id = $Id; BaseType = $Connector }
}
function Verify([string]$Title, [string]$Expected, $Item, [object[]]$Routes = @()) {
    $actual = Get-MiracastCandidateStatus $Item $Routes
    if ($actual -cne $Expected) { throw "$Title expected '$Expected', got '$actual'." }
    Write-Output "PASS $Title"
}
$internal = '\\?\DISPLAY#MOCK_PANEL#123'
$hdmi = '\\?\DISPLAY#MOCK_MONITOR#456'
Verify 'internal monitor exact path (case-insensitive)' 'wired' (Device $internal) @((Route $internal.ToLowerInvariant() (-2147483648)))
Verify 'HDMI exact path overrides positive capability' 'wired' (Device $hdmi ([uint32]1)) @((Route $hdmi 5))
Verify 'indirect wired output exact path' 'wired' (Device $hdmi) @((Route $hdmi 16))
Verify 'same prefix not an identity match' 'unverified' (Device "$hdmi#alias") @((Route $hdmi 5))
Verify 'exact active CCD base Miracast' 'verified' (Device $hdmi) @((Route $hdmi 15))
Verify 'conflicting wired and Miracast routes' 'wired' (Device $hdmi) @((Route $hdmi 15), (Route $hdmi 5))
Verify 'conflicting unknown and Miracast routes' 'unverified' (Device $hdmi) @((Route $hdmi 15), (Route $hdmi $null))
Verify 'indirect virtual route remains unverified' 'unverified' (Device $hdmi) @((Route $hdmi 17))
Verify 'unknown connector overrides optional capability' 'unverified' (Device $hdmi ([uint32]1)) @((Route $hdmi $null))
Verify 'visible inactive receiver with typed positive metadata' 'verified' (Device 'mock-receiver' ([uint32]1))
# Mirror Windows PowerShell 5.1's WinRT enumerable, not a string-keyed dictionary.
$winRtPairs = New-Object 'System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,object]]'
$winRtPairs.Add([System.Collections.Generic.KeyValuePair[string,object]]::new('System.Devices.Aep.IsPresent', $true))
$winRtPairs.Add([System.Collections.Generic.KeyValuePair[string,object]]::new($property, [uint32]1))
$winRtDevice = [pscustomobject]@{ Id = 'mock-winrt-receiver'; Name = 'Example TV'; Properties = $winRtPairs }
Verify 'WinRT enumerable preserves UInt32 Miracast version' 'verified' $winRtDevice
Verify 'exact HDMI is wired despite WinRT capability' 'wired' $winRtDevice @((Route $winRtDevice.Id 5))
$winRtPairs[1] = [System.Collections.Generic.KeyValuePair[string,object]]::new($property, '1')
Verify 'WinRT enumerable string version is not trusted' 'unverified' $winRtDevice
Verify 'unsupported metadata type' 'unverified' (Device 'mock-receiver' '1')
Verify 'zero Miracast version' 'unverified' (Device 'mock-receiver' ([uint32]0))
Verify 'friendly name alone never proves wireless' 'unverified' (Device 'mock-receiver')
Verify 'missing exact ID cannot be verified' 'unverified' (Device '' ([uint32]1))

# The live resolver must not auto-select two same-name devices even if both are wireless.
$duplicates = @((Device 'mock-one' ([uint32]1)), (Device 'mock-two' ([uint32]1)))
if ((Resolve-UniqueProjectionTarget $duplicates 'Example TV' '').Status -ne 'ambiguous') {
    throw 'Distinct same-name verified receivers must not be arbitrarily selected.'
}
Write-Output 'PASS no auto-selection of ambiguous verified receivers'
