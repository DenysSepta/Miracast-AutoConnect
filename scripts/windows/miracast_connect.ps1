<#
.SYNOPSIS
    Listen for a UDP trigger and request wireless projection via Windows ProjectionManager.

.DESCRIPTION
    Requires Windows PowerShell 5.1 (powershell.exe) in the logged-in user's interactive session.
    Does not open the Win+K flyout and does not use UI automation.
    Log: miracast_connect.log beside this script.
#>
[CmdletBinding()]
param(
    [ValidateRange(1,65535)]
    [int]$Port = 8888,
    [string]$BindAddress = '0.0.0.0',
    [string]$TargetDeviceName = 'YOUR TV NAME',
    [string]$LogPath = '',
    [string]$ExpectedTriggerIPv4 = '',
    [ValidateRange(1,120)]
    [int]$SearchTimeoutSec = 20,
    [switch]$TestNow,
    [switch]$Diag,
    [switch]$DiscoverOnly,
    [switch]$Install,
    [switch]$EnsureFirewallRule,
    [switch]$SkipFirewallSetup,
    [switch]$EnableFastReconnect
)

$CooldownSeconds = 3
$TaskName = 'MiracastAutoConnect'
$LogFile = if ([string]::IsNullOrWhiteSpace($LogPath)) {
    Join-Path $PSScriptRoot 'miracast_connect.log'
} else {
    [System.IO.Path]::GetFullPath($LogPath)
}
$LogDirectory = Split-Path -Parent $LogFile
if (-not (Test-Path -LiteralPath $LogDirectory)) {
    New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
}

function Write-Log([string]$Message, [string]$Color = 'Gray') {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'), $Message
    try {
        if ((Test-Path -LiteralPath $LogFile) -and ((Get-Item -LiteralPath $LogFile).Length -gt 1MB)) {
            Remove-Item -LiteralPath $LogFile -Force
        }
        Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8
    } catch {}
    Write-Host $line -ForegroundColor $Color
}

function Set-FirewallRule {
    $ruleName = "MiracastAutoConnect UDP $Port"
    try {
        $existing = Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue |
            Where-Object { $_.Direction -eq 'Inbound' } |
            Select-Object -First 1
        if ($existing) {
            Set-NetFirewallRule -DisplayName $ruleName -Enabled True -Direction Inbound -Action Allow -Profile Private -ErrorAction Stop | Out-Null
            $existing | Get-NetFirewallPortFilter |
                Set-NetFirewallPortFilter -Protocol UDP -LocalPort $Port -ErrorAction Stop | Out-Null
            $existing | Get-NetFirewallAddressFilter |
                Set-NetFirewallAddressFilter -RemoteAddress LocalSubnet -ErrorAction Stop | Out-Null
            Write-Log "Verified/enabled local-subnet firewall rule: $ruleName" Green
            return $true
        }

        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol UDP -LocalPort $Port -Action Allow -Profile Private -RemoteAddress LocalSubnet -ErrorAction Stop | Out-Null
        Write-Log "Created local-subnet firewall rule: $ruleName" Green
        return $true
    } catch {
        Write-Log "Could not create firewall rule. Administrator approval is required. $($_.Exception.Message)" Yellow
        return $false
    }
}

function Initialize-ProjectionRuntime {
    if ($PSVersionTable.PSEdition -ne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5) {
        throw 'Use Windows PowerShell 5.1 (powershell.exe), not PowerShell 7 (pwsh.exe).'
    }
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Devices.Enumeration.DeviceInformation,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
    $null = [Windows.Devices.Enumeration.DeviceInformationCollection,Windows.Devices.Enumeration,ContentType=WindowsRuntime]
    $null = [Windows.UI.ViewManagement.ProjectionManager,Windows.UI.ViewManagement,ContentType=WindowsRuntime]

    $script:WinRtExtensions = [System.WindowsRuntimeSystemExtensions]
    $script:AsTaskGeneric = $script:WinRtExtensions.GetMethods() |
        Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } |
        Select-Object -First 1
    $script:AsTaskAction = $script:WinRtExtensions.GetMethods() |
        Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' } |
        Select-Object -First 1
    if (-not $script:AsTaskGeneric -or -not $script:AsTaskAction) {
        throw 'Could not resolve WinRT AsTask overloads.'
    }
}

function Wait-WinRtOperation($Operation, [Type]$ResultType) {
    $task = $script:AsTaskGeneric.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    $task.GetAwaiter().GetResult()
}
function Wait-WinRtAction($Operation) {
    $task = $script:AsTaskAction.Invoke($null, @($Operation))
    $task.GetAwaiter().GetResult()
}
function Test-MiracastSession {
    return [bool](Get-NetTCPConnection -LocalPort 7236 -State Established -ErrorAction SilentlyContinue | Select-Object -First 1)
}
# A TCP tuple is not a Windows target ID or a disconnect handle. Use it only
# to keep a deferred request from following a different session.
function Get-ProjectionSocketSnapshot {
    $rows = @(Get-NetTCPConnection -ErrorAction Stop | Where-Object {
        $_.LocalPort -eq 7236 -and $_.State -eq 'Established'
    })
    foreach ($row in $rows) {
        '{0}|{1}|{2}|{3}|{4}|{5:o}' -f $row.LocalAddress, $row.LocalPort, $row.RemoteAddress, $row.RemotePort, $row.OwningProcess, $row.CreationTime
    }
}

function Invoke-FastReconnectRelease(
    [bool]$Enabled, [bool]$ProfileSourceMatches, [string]$DeviceId, [string]$Socket,
    [scriptblock]$ReleaseHelper
) {
    if (!$Enabled -or !$ProfileSourceMatches -or [string]::IsNullOrWhiteSpace($DeviceId) -or
        [string]::IsNullOrWhiteSpace($Socket) -or !$ReleaseHelper) { return 'fallback' }
    try { $result = @(& $ReleaseHelper $DeviceId $Socket) }
    catch { return 'unsafe' }
    if ($result.Count -ne 1 -or $null -eq $result[0] -or
        !$result[0].PSObject.Properties['ApplyCalled'] -or $result[0].ApplyIndeterminate) { return 'unsafe' }
    $r = $result[0]
    if (!$r.ApplyCalled) { return 'fallback' }
    if ($null -eq $r.ApplyWin32Status) { return 'unsafe' }
    if ($r.ApplyWin32Status -ne 0) {
        if ($r.ApplyTopologyUnchangedAfterFailure -eq $true) { return 'fallback' }
        return 'unsafe'
    }
    if ($r.ApplyTargetPathAbsent -ne $true -or $r.ApplyPreservedPathsAndModes -ne $true) { return 'unsafe' }
    return 'released'
}

function Wait-MiracastSessionRelease(
    [string]$OwnedSocket, [scriptblock]$ReadSockets, [scriptblock]$Delay,
    [int]$MaxPolls = 61, [int]$TimeoutMilliseconds = 60000, [scriptblock]$ElapsedMilliseconds
) {
    # Poll count alone is not a wall-clock budget: a TCP provider query can
    # take longer than the delay, especially while Wi-Fi Direct is tearing down.
    if (-not $ElapsedMilliseconds) {
        $waitStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
        $ElapsedMilliseconds = { $waitStopwatch.ElapsedMilliseconds }
    }
    $quiet = 0
    for ($poll = 0; $poll -lt $MaxPolls -and (& $ElapsedMilliseconds) -lt $TimeoutMilliseconds; $poll++) {
        try { $sockets = @(& $ReadSockets) } catch { return 'unknown' }
        if ((& $ElapsedMilliseconds) -ge $TimeoutMilliseconds) { return 'timeout' }
        if ($sockets.Count -eq 0) {
            $quiet++
            if ($quiet -ge 2) { return 'released' }
        } elseif ($sockets.Count -eq 1 -and $sockets[0] -ceq $OwnedSocket) {
            $quiet = 0
        } else {
            return 'changed'
        }
        if ($poll + 1 -lt $MaxPolls) { & $Delay }
    }
    return 'timeout'
}

function Test-ProfileTriggerSource([string]$ExpectedAddress, [string]$SourceAddress) {
    $address = $null
    return (-not [string]::IsNullOrWhiteSpace($ExpectedAddress) -and
        [Net.IPAddress]::TryParse($ExpectedAddress, [ref]$address) -and
        $address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork -and
        $address.ToString() -ceq $SourceAddress)
}

function Get-ObservedProjectionSocket([bool]$MatchesProfile, [bool]$ExactTarget, [string]$DeviceId, [string[]]$BeforeStart, [string[]]$AfterStart) {
    # Some TVs still establish projection after WinRT returns an error.
    # This observable transition is only a hint for waiting; never use it
    # to disconnect any Windows display.
    if ($MatchesProfile -and $ExactTarget -and -not [string]::IsNullOrWhiteSpace($DeviceId) -and
        $BeforeStart.Count -eq 0 -and $AfterStart.Count -eq 1) {
        return $AfterStart[0]
    }
    return $null
}

$script:ObservedProjectionSocket = $null
$script:ObservedProjectionDeviceId = $null

function Get-ActiveProjectionRoutes {
    if (-not ('MiracastDiscoveryCcd' -as [type])) {
        Add-Type -ErrorAction Stop -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class MiracastDiscoveryCcd {
    const uint ActivePaths = 2;  // QDC_ONLY_ACTIVE_PATHS
    const int InsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    struct Luid { public uint low; public int high; }

    [StructLayout(LayoutKind.Sequential)]
    struct InfoHeader { public int type; public uint size; public Luid adapter; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetName {
        public InfoHeader header;
        public uint flags;
        public int outputTechnology;
        public ushort manufacturer, product;
        public uint connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string path;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BaseType { public InfoHeader header; public int baseConnector; }

    [StructLayout(LayoutKind.Sequential)]
    struct Source { public Luid adapter; public uint id, modeIndex, status; }

    [StructLayout(LayoutKind.Sequential)]
    struct Target {
        public Luid adapter;
        public uint id, modeIndex;
        public int outputTechnology, rotation, scaling;
        public uint refreshNumerator, refreshDenominator;
        public int scanlineOrdering, available;
        public uint status;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Path { public Source source; public Target target; public uint flags; }

    // Only the allocation stride is needed; mode data is not read or exposed.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct ModeInfo { [FieldOffset(0)] public uint type; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, IntPtr pathArray, ref uint modes, IntPtr modeArray, IntPtr topology);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int GetTargetName(ref TargetName info);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int GetBaseType(ref BaseType info);

    static InfoHeader Header(int type, Type packetType, Target target) {
        return new InfoHeader { type = type, size = (uint)Marshal.SizeOf(packetType), adapter = target.adapter, id = target.id };
    }

    public sealed class Route {
        public string Id { get; set; }
        public int? BaseType { get; set; }
    }

    public static Route[] ReadRoutes() {
        int pathSize = Marshal.SizeOf(typeof(Path)), modeSize = Marshal.SizeOf(typeof(ModeInfo));
        if (pathSize != 72 || modeSize != 64 || Marshal.SizeOf(typeof(TargetName)) != 420 || Marshal.SizeOf(typeof(BaseType)) != 24)
            throw new NotSupportedException("Unexpected DISPLAYCONFIG interop structure size.");
        for (int attempt = 0; attempt < 3; attempt++) {
            uint paths, modes;
            int err = GetDisplayConfigBufferSizes(ActivePaths, out paths, out modes);
            if (err == InsufficientBuffer) continue;
            if (err != 0 || paths > 256 || modes > 1024) throw new InvalidOperationException("Display topology size unavailable: " + err);
            IntPtr pathBuffer = IntPtr.Zero, modeBuffer = IntPtr.Zero;
            try {
                pathBuffer = Marshal.AllocHGlobal((int)Math.Max(paths, 1) * pathSize);
                modeBuffer = Marshal.AllocHGlobal((int)Math.Max(modes, 1) * modeSize);
                err = QueryDisplayConfig(ActivePaths, ref paths, pathBuffer, ref modes, modeBuffer, IntPtr.Zero);
                if (err == InsufficientBuffer) continue;
                if (err != 0) throw new InvalidOperationException("QueryDisplayConfig failed: " + err);
                var routes = new System.Collections.Generic.List<Route>();
                for (int i = 0; i < paths; i++) {
                    var path = (Path)Marshal.PtrToStructure(IntPtr.Add(pathBuffer, i * pathSize), typeof(Path));
                    if ((path.flags & 1) == 0) continue;
                    var name = new TargetName { header = Header(2, typeof(TargetName), path.target) };
                    if (GetTargetName(ref name) != 0 || String.IsNullOrWhiteSpace(name.path)) continue;
                    var baseType = new BaseType { header = Header(6, typeof(BaseType), path.target) };
                    int? connector = GetBaseType(ref baseType) == 0 ? (int?)baseType.baseConnector : null;
                    routes.Add(new Route { Id = name.path, BaseType = connector });
                }
                return routes.ToArray();
            } finally {
                if (pathBuffer != IntPtr.Zero) Marshal.FreeHGlobal(pathBuffer);
                if (modeBuffer != IntPtr.Zero) Marshal.FreeHGlobal(modeBuffer);
            }
        }
        throw new InvalidOperationException("Display topology changed repeatedly.");
    }
}
'@
    }
    [MiracastDiscoveryCcd]::ReadRoutes()
}

function Get-MiracastCandidateStatus($Device, [object[]]$ActiveRoutes) {
    if ([string]::IsNullOrWhiteSpace($Device.Id)) { return 'unverified' }
    $routes = @($ActiveRoutes | Where-Object { [string]::Equals($_.Id, $Device.Id, [StringComparison]::OrdinalIgnoreCase) })
    # Explicit wire connectors only. Do not treat virtual/unknown as wired.
    $wiredTypes = @(-2147483648, 0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 16, 18)
    if (@($routes | Where-Object { $null -ne $_.BaseType -and $_.BaseType -in $wiredTypes }).Count -gt 0) {
        return 'wired'
    }
    if ($routes.Count -gt 0) {
        if (@($routes | Where-Object { $_.BaseType -ne 15 }).Count -eq 0) { return 'verified' }
        return 'unverified'
    }
    # This property is optional; Wi-Fi Direct alone does not establish Miracast capability.
    $key = 'System.Devices.WiFiDirect.MiracastVersion'
    $properties = $Device.Properties
    $version = $null
    if ($properties -is [System.Collections.IDictionary]) {
        $version = $properties[$key]
    } else {
        # Windows PowerShell 5.1 exposes WinRT's IMapView as enumerable
        # key/value pairs; string indexing can silently lose the value.
        foreach ($entry in $properties) {
            if ($entry.Key -ceq $key) {
                $version = $entry.Value
                break
            }
        }
    }
    if ($version -is [uint32] -and $version -gt 0) { return 'verified' }
    return 'unverified'
}

function Get-ProjectionDiscovery {
    $selector = [Windows.UI.ViewManagement.ProjectionManager]::GetDeviceSelector()
    [string[]]$properties = @('System.Devices.WiFiDirect.MiracastVersion')
    $devices = @(Wait-WinRtOperation ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync($selector, $properties)) ([Windows.Devices.Enumeration.DeviceInformationCollection]))
    try { $routes = @(Get-ActiveProjectionRoutes) }
    catch {
        # CCD may be unavailable outside the console session. Never infer from names or IDs.
        $routes = @()
    }
    $verified = @()
    $wired = 0
    $unverified = 0
    foreach ($device in $devices) {
        switch (Get-MiracastCandidateStatus $device $routes) {
            'verified' { $verified += $device }
            'wired' { $wired++ }
            default { $unverified++ }
        }
    }
    [pscustomobject]@{ Verified = $verified; Wired = $wired; Unverified = $unverified }
}

function Get-ProjectionDevices {
    (Get-ProjectionDiscovery).Verified
}

# Projection already affects the entire Windows session. Never use a partial
# or first-of-many name match, even for an older saved profile.
function Resolve-UniqueProjectionTarget($Devices, [string]$DeviceName, [string]$RetryDeviceId) {
    $matches = if (-not [string]::IsNullOrWhiteSpace($RetryDeviceId)) {
        @($Devices | Where-Object { $_.Id -ceq $RetryDeviceId })
    } elseif (-not [string]::IsNullOrWhiteSpace($DeviceName)) {
        @($Devices | Where-Object { [string]::Equals($_.Name, $DeviceName, [StringComparison]::OrdinalIgnoreCase) })
    }
    $matches = @($matches | Where-Object { $null -ne $_ })
    if ($matches.Count -eq 1) {
        return [pscustomobject]@{ Status = 'exact'; Device = $matches[0] }
    }
    if ($matches.Count -gt 1) {
        return [pscustomobject]@{ Status = 'ambiguous'; Device = $null }
    }
    return [pscustomobject]@{ Status = 'not-found'; Device = $null }
}

function Invoke-TargetedConnect([string]$DeviceName, [string]$TriggerSource = '') {
    $script:ReportedTargetResolutionFailure = $false
    # All per-TV listeners run in separate PowerShell processes, but Windows
    # projection is session-wide. Serialize requests so two profiles cannot
    # race to project different TVs at the same time.
    $projectionMutex = New-Object System.Threading.Mutex($false, 'Local\DenysSepta.MiracastAutoConnect.Projection')
    $mutexHeld = $false
    try {
        try {
            $mutexHeld = $projectionMutex.WaitOne(0)
        } catch [System.Threading.AbandonedMutexException] {
            # The previous listener exited while owning the mutex. Ownership
            # is transferred to this process when WaitOne throws this exception.
            $mutexHeld = $true
        }

        if (-not $mutexHeld) {
            Write-Log 'Another Miracast AutoConnect listener is already processing a projection request. Windows projection is session-wide; wait and retry.' Yellow
            return $false
        }

        try { Initialize-ProjectionRuntime }
        catch {
            Write-Log "WinRT initialization failed: $($_.Exception.GetBaseException().Message)" Red
            return $false
        }

        $isProfileSource = Test-ProfileTriggerSource $ExpectedTriggerIPv4 $TriggerSource
        $retryDeviceId = $null
        if ($isProfileSource) {
            try { $sockets = @(Get-ProjectionSocketSnapshot) }
            catch {
                Write-Log "Cannot determine Windows projection status for this profile. No display was changed." Yellow
                return $false
            }
            if ($sockets.Count -gt 0) {
                if ($sockets.Count -ne 1 -or -not $script:ObservedProjectionDeviceId -or
                    $sockets[0] -cne $script:ObservedProjectionSocket) {
                    Write-Log "An existing projection did not match the session observed after this listener's previous attempt; no display was changed." Yellow
                    return $false
                }
                $retryDeviceId = $script:ObservedProjectionDeviceId
                # The profile source, previous unique socket and exact device ID
                # were matched above. Only a fresh UDP trigger reaches this
                # branch; -TestNow supplies no source. The mutex stays held during
                # targeted release, independent socket verification and reconnect.
                $fast = 'fallback'
                $helper = Join-Path $PSScriptRoot 'miracast_targeted_release.ps1'
                if ($EnableFastReconnect -and (Test-Path -LiteralPath $helper -PathType Leaf)) {
                    Write-Log 'Checking the previous connection for fast reconnect.' Cyan
                    $fast = Invoke-FastReconnectRelease $true $isProfileSource $retryDeviceId $script:ObservedProjectionSocket {
                        param($id, $socket)
                        & $helper -TargetName $DeviceName -ExpectedDeviceId $id -ExpectedSocket $socket -ApplyForReconnect
                    }
                }
                if ($fast -eq 'unsafe') {
                    Write-Log "Targeted release may have changed the display state and safe preservation could not be verified. No reconnect was attempted." Yellow
                    return $false
                }
                if ($fast -eq 'released') {
                    Write-Log "Targeted TV display release succeeded; other display paths and modes were verified unchanged. Waiting for Windows transport to be idle before reconnecting." Cyan
                } else {
                    Write-Log "Fresh trigger from the configured TV; waiting up to about a minute for Windows to release the previous session without disconnecting any display." Cyan
                }
                $release = Wait-MiracastSessionRelease $script:ObservedProjectionSocket { Get-ProjectionSocketSnapshot } { Start-Sleep -Seconds 1 }
                if ($release -ne 'released') {
                    Write-Log "Reconnect deferred retry cancelled ($release). No new projection was started. If Windows remains connected, disconnect the wireless display manually and trigger again." Yellow
                    return $false
                }
            }
        } elseif (Test-MiracastSession) {
            Write-Log "A Miracast session is already established on local TCP port 7236. Windows does not expose a reliable target identity here, so this listener cannot confirm that '$DeviceName' is the active TV. Disconnect the current wireless display before connecting another TV." Yellow
            return $false
        }
        $script:ObservedProjectionSocket = $null
        $script:ObservedProjectionDeviceId = $null

        Write-Log 'Searching for the selected wireless display.' Cyan
        $deadline = (Get-Date).AddSeconds([Math]::Max(1, $SearchTimeoutSec))
        $tv = $null
        $attempt = 0
        while ((Get-Date) -lt $deadline -and -not $tv) {
            $attempt++
            try {
                $devices = Get-ProjectionDevices
                $target = Resolve-UniqueProjectionTarget $devices $DeviceName $retryDeviceId
                if ($target.Status -eq 'ambiguous') {
                    $script:ReportedTargetResolutionFailure = $true
                    Write-Log "More than one wireless display matches the configured target '$DeviceName'. No connection was started. Give the displays distinct names and find the TV in Projection again." Yellow
                    return $false
                }
                $tv = $target.Device
                $ownershipCandidate = $target.Status -eq 'exact' -and -not $retryDeviceId
            } catch {
                Write-Log "Device discovery attempt $attempt failed: $($_.Exception.GetBaseException().Message)" DarkYellow
            }
            if (-not $tv) { Start-Sleep -Seconds 1 }
        }

        if (-not $tv) {
            $script:ReportedTargetResolutionFailure = $true
            Write-Log "No exact wireless display match for '$DeviceName'. No connection was started. Wake the TV and verify its name with Find displays." Yellow
            return $false
        }
        Write-Log "Projection device found: Name='$($tv.Name)'." Green

        if ($isProfileSource) {
            try { $beforeStart = @(Get-ProjectionSocketSnapshot) } catch {
                Write-Log "Windows projection state could not be rechecked before reconnect; no display was changed." Yellow
                return $false
            }
            if ($beforeStart.Count -gt 0) {
                Write-Log "Windows started a projection while discovering the display; no display was changed." Yellow
                return $false
            }
        }
        try {
            Wait-WinRtAction ([Windows.UI.ViewManagement.ProjectionManager]::StartProjectingAsync(0, 0, $tv))
            Write-Log 'StartProjectingAsync completed without a WinRT exception.' Cyan
        } catch {
            Write-Log "StartProjectingAsync reported: $($_.Exception.GetBaseException().Message). Checking for a newly established session anyway." Yellow
        }

        for ($i = 0; $i -lt 20; $i++) {
            if (Test-MiracastSession) {
                if ($isProfileSource -and ($retryDeviceId -or $ownershipCandidate)) {
                    try {
                        $confirmed = @(Get-ProjectionSocketSnapshot)
                        $observed = Get-ObservedProjectionSocket $isProfileSource $true $tv.Id $beforeStart $confirmed
                        if ($observed) {
                            $script:ObservedProjectionSocket = $observed
                            $script:ObservedProjectionDeviceId = $tv.Id
                        }
                    } catch {}
                }
                Write-Log "Miracast session detected after requesting projection to '$DeviceName'." Green
                return $true
            }
            Start-Sleep -Seconds 1
        }
        Write-Log "Projection request for '$DeviceName' was issued, but a new session was not confirmed within 20 seconds." Yellow
        return $false
    } finally {
        if ($mutexHeld) {
            try { $projectionMutex.ReleaseMutex() } catch {}
        }
        $projectionMutex.Dispose()
    }
}
if ($EnsureFirewallRule) {
    if (Set-FirewallRule) { exit 0 } else { exit 5 }
}

if ($Install) {
    throw 'Use the desktop app to pair your TV and start the listener at sign-in.'
}

if ($DiscoverOnly) {
    try {
        Initialize-ProjectionRuntime
        $result = Get-ProjectionDiscovery
        $objects = @($result.Verified | ForEach-Object { [pscustomobject]@{ Name = $_.Name; Id = $_.Id } })
        $json = ConvertTo-Json -InputObject $objects -Compress
        Write-Output ('MIRACAST_VERIFIED_TARGETS_B64=' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)))
        Write-Output ('MIRACAST_TARGET_COUNTS={0},{1},{2}' -f $objects.Count, $result.Wired, $result.Unverified)
        exit 0
    } catch {
        Write-Log "Wireless display discovery failed: $($_.Exception.GetBaseException().Message)" Red
        exit 1
    }
}

if ($Diag) {
    try {
        Initialize-ProjectionRuntime
        $devices = Get-ProjectionDevices
        Write-Log "ProjectionManager returned $(@($devices | Where-Object { $_ }).Count) verified wireless display(s)." Cyan
        foreach ($device in $devices) { Write-Log "Device: Name='$($device.Name)' Id='$($device.Id)'." Gray }
    } catch {
        Write-Log "Diagnostic failed: $($_.Exception.GetBaseException().Message)" Red
        exit 1
    }
    exit 0
}

if ($TestNow) {
    if ($TargetDeviceName -eq 'YOUR TV NAME') {
        throw 'Pass -TargetDeviceName with the display name Windows shows for your TV.'
    }
    $ok = Invoke-TargetedConnect $TargetDeviceName
    Write-Log "TestNow result: $ok"
    if ($ok) { exit 0 } else { exit 3 }
}

function Test-AuthenticatedTrigger {
    param([byte[]]$Packet, [string]$Secret, [long]$Seconds, [string]$ReplayFile)
    if ($Packet.Length -ne 113 -or $Secret -cnotmatch '\A[0-9a-f]{64}\z') { return $false }
    $message = [Text.Encoding]::ASCII.GetString($Packet)
    if ($message -cnotmatch '\AMAC1\|([0-9]{10})\|([0-9a-f]{32})\|([0-9a-f]{64})\z') { return $false }
    $stamp = [long]$Matches[1]
    $nonce = $Matches[2]
    $tag = $Matches[3]
    if ([Math]::Abs($Seconds - $stamp) -gt 60) { return $false }

    $mac = [Security.Cryptography.HMACSHA256]::new()
    try {
        $mac.Key = [byte[]]$(for ($i=0; $i -lt 64; $i+=2) { [Convert]::ToByte($Secret.Substring($i,2),16) })
        $expected = $mac.ComputeHash($Packet, 0, 48)
        # Compare every byte, including when the first one differs (PowerShell 5.1).
        $diff = 0
        for ($i=0; $i -lt 32; $i++) {
            $diff = $diff -bor ($expected[$i] -bxor [Convert]::ToByte($tag.Substring(2*$i,2),16))
        }
        if ($diff -ne 0) { return $false }
    } finally { $mac.Dispose() }

    # Persist only nonces and expiry times so replay protection survives tray restarts.
    $entries = [Collections.Generic.List[string]]::new()
    if ([IO.File]::Exists($ReplayFile)) {
        foreach ($row in [IO.File]::ReadAllLines($ReplayFile)) {
            if ($row -cnotmatch '\A([0-9]{10}) ([0-9a-f]{32})\z') { return $false }
            if ([long]$Matches[1] -lt $Seconds) { continue }
            if ($Matches[2] -ceq $nonce) { return $false }
            $entries.Add($row)
        }
    }
    if ($entries.Count -ge 256) { return $false }
    $entries.Add("$($stamp + 60) $nonce")
    $tmp = "$ReplayFile.$([guid]::NewGuid().ToString('N'))"
    try {
        [IO.File]::WriteAllLines($tmp, $entries)
        if ([IO.File]::Exists($ReplayFile)) { [IO.File]::Replace($tmp, $ReplayFile, "$tmp.bak") }
        else { [IO.File]::Move($tmp, $ReplayFile) }
    } finally {
        [IO.File]::Delete($tmp)
        [IO.File]::Delete("$tmp.bak")
    }
    return $true
}

$triggerKey = $env:MAC_TRIGGER_KEY
$env:MAC_TRIGGER_KEY = $null
if (!$triggerKey -or $triggerKey -cnotmatch '\A[0-9a-f]{64}\z') {
    throw 'No pairing key. Start the listener from Miracast AutoConnect.'
}
if (-not $SkipFirewallSetup) { [void](Set-FirewallRule) }
try {
    $UdpClient = New-Object System.Net.Sockets.UdpClient($Port)
} catch {
    Write-Log "Failed to bind UDP $Port (possibly already running): $($_.Exception.Message)" Red
    exit 1
}

Write-Log "Listening on UDP $Port for authenticated triggers. Preferred PC IPv4: '$BindAddress'. Target device: '$TargetDeviceName'. No Win+K/UI automation." Green
$lastTrigger = [DateTime]::MinValue

try {
    while ($true) {
        $remote = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $bytes = $UdpClient.Receive([ref]$remote)
        if (!(Test-AuthenticatedTrigger $bytes $triggerKey ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) "$LogFile.seen")) {
            continue
        }
        $now = Get-Date

        if (($now - $lastTrigger).TotalSeconds -lt $CooldownSeconds) {
            Write-Log "Cooldown: ignored trigger from $($remote.Address)." DarkGray
        } else {
            $lastTrigger = $now
            Write-Log "Received recognized trigger 'MAC1' from $($remote.Address)." Cyan
            $ok = Invoke-TargetedConnect $TargetDeviceName $remote.Address.ToString()
            if ($ok) { Write-Log "Projection request/session succeeded for '$TargetDeviceName'." Green }
            elseif (-not $script:ReportedTargetResolutionFailure) { Write-Log "Projection attempt for '$TargetDeviceName' was not confirmed." Yellow }
            $lastTrigger = Get-Date
        }
    }
} catch {
    Write-Log "Listener stopped: $($_.Exception.Message)" Red
} finally {
    if ($UdpClient) { $UdpClient.Dispose() }
}
