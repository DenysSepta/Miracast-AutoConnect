<#
.SYNOPSIS
    Inspect current Windows display topology without applying changes.
.DESCRIPTION
    Counts active paths and Miracast base connectors. Raw adapter, target
    or monitor IDs are never printed. Exact-name discovery aliases must
    all agree with a single active Miracast device container. A match is diagnostic,
    not proof that disconnecting only this target is safe. -ValidateRemoval tests a candidate without applying it.
#>
[CmdletBinding()]
param([ValidateNotNullOrEmpty()][string]$TargetName = 'YOUR TV NAME', [switch]$SelfTest, [switch]$ValidateRemoval, [switch]$ApplyForReconnect, [string]$ExpectedDeviceId = '', [string]$ExpectedSocket = '')

$ErrorActionPreference = 'Stop'
if ($ApplyForReconnect -and ($SelfTest -or $ValidateRemoval -or [string]::IsNullOrWhiteSpace($ExpectedDeviceId) -or [string]::IsNullOrWhiteSpace($ExpectedSocket))) {
    throw 'Targeted release requires exact previously observed device identity and socket.'
}
function Resolve-ContainerMatch([guid]$MonitorContainer, [object[]]$Aliases) {
    if ($MonitorContainer -eq [guid]::Empty -or $Aliases.Count -eq 0) { return 'Missing identity' }
    foreach ($alias in $Aliases) {
        $ids = @($alias.ContainerId, $alias.AepContainerId | Where-Object { $_ -is [guid] -and $_ -ne [guid]::Empty } | Select-Object -Unique)
        if ($ids.Count -eq 0) { return 'Alias lacks container identity' }
        if ($ids.Count -ne 1 -or $ids[0] -ne $MonitorContainer) { return 'Conflicting container identity' }
    }
    return 'Matched one physical target'
}

if ($SelfTest) {
    $one = [guid]'5b590d2c-129d-4c48-b6f3-633107733c32'
    $two = [guid]'dc493b0e-befe-4d61-9a15-f82bfb333860'
    $empty = [guid]::Empty
    function AliasIds($a,$b) { [pscustomobject]@{ ContainerId = $a; AepContainerId = $b } }
    function Check($label, $wanted, $actual) {
        if ($actual -cne $wanted) { throw "$label expected '$wanted' got '$actual'" }
        "PASS: $label"
    }
    $a = AliasIds $one $empty
    $b = AliasIds $empty $one
    Check 'duplicate aliases with one physical container' 'Matched one physical target' (Resolve-ContainerMatch $one @($a,$b))
    Check 'same container in both properties' 'Matched one physical target' (Resolve-ContainerMatch $one @((AliasIds $one $one)))
    Check 'duplicate aliases with conflicting containers' 'Conflicting container identity' (Resolve-ContainerMatch $one @($a,(AliasIds $empty $two)))
    Check 'one alias has conflicting IDs' 'Conflicting container identity' (Resolve-ContainerMatch $one @((AliasIds $one $two)))
    Check 'one alias lacks any ID' 'Alias lacks container identity' (Resolve-ContainerMatch $one @($a,(AliasIds $empty $empty)))
    Check 'monitor lacks ID' 'Missing identity' (Resolve-ContainerMatch $empty @($a))
    Check 'no exact-name aliases' 'Missing identity' (Resolve-ContainerMatch $one @())
}
# The self-test below exercises synthetic buffers only and returns before
# any Windows paths, sockets, monitor queries or display changes are possible.
if (!$SelfTest -and [Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Windows is required.'
}

$source = @"
using System;
using System.Runtime.InteropServices;

public static class MiracastCcdReadOnly {
    const uint ActivePaths = 2;  // QDC_ONLY_ACTIVE_PATHS
    const int InsufficientBuffer = 122;
    const int Miracast = 15;  // DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST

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

    // DisplayConfig flags are fixed here and cannot be supplied by a caller.
    const uint ValidateFlags = 0x20 | 0x40; // SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_VALIDATE
    [DllImport("user32.dll")]
    static extern int SetDisplayConfig(uint paths, IntPtr pathArray, uint modes, IntPtr modeArray, uint flags);

    internal sealed class Snapshot {
        public byte[] Paths, Modes;
        public string Key {
            get {
                using (var h = System.Security.Cryptography.SHA256.Create()) {
                    return Convert.ToBase64String(h.ComputeHash(Paths)) + "/" + Convert.ToBase64String(h.ComputeHash(Modes));
                }
            }
        }
    }

    static Snapshot Capture(IntPtr paths,int pathBytes,IntPtr modes,int modeBytes) {
        var result=new Snapshot { Paths=new byte[pathBytes], Modes=new byte[modeBytes] };
        Marshal.Copy(paths,result.Paths,0,pathBytes); Marshal.Copy(modes,result.Modes,0,modeBytes);
        return result;
    }

    static IntPtr ZeroMemory(int bytes) {
        IntPtr p=Marshal.AllocHGlobal(bytes);
        Marshal.Copy(new byte[bytes],0,p,bytes); return p;
    }

    static string PathKey(byte[] paths,int off) {
        return String.Format("{0:X8}:{1:X8}:{2}",BitConverter.ToUInt32(paths,off+24),BitConverter.ToUInt32(paths,off+20),BitConverter.ToUInt32(paths,off+28));
    }

    static void CheckMode(byte[] paths,int off,byte[] modes,uint kind) {
        uint idx=BitConverter.ToUInt32(paths,off+12);
        // Only QDC_ONLY_ACTIVE_PATHS is used, without virtual-mode awareness.
        if (idx>=modes.Length/64) throw new InvalidOperationException("Invalid display mode index.");
        int m=(int)idx*64;
        if (BitConverter.ToUInt32(modes,m)!=kind || BitConverter.ToUInt32(modes,m+4)!=BitConverter.ToUInt32(paths,off+8) ||
            BitConverter.ToUInt64(modes,m+8)!=BitConverter.ToUInt64(paths,off))
            throw new InvalidOperationException("Mode record does not match preserved path endpoint.");
    }

    static byte[] Candidate(Snapshot s,string key) {
        if (s.Paths.Length%72!=0 || s.Modes.Length%64!=0 || s.Paths.Length<144 ||
            String.IsNullOrEmpty(key)) throw new InvalidOperationException("Cannot safely construct remaining paths.");
        var kept=new byte[s.Paths.Length-72]; int write=0,removed=0;
        for(int i=0;i<s.Paths.Length;i+=72) {
            uint flags=BitConverter.ToUInt32(s.Paths,i+68);
            // PATH_ACTIVE and SUPPORT_VIRTUAL_MODE are documented; the latter
            // does not change mode index layout unless query flags opt into it.
            if ((flags&1)==0 || (flags&~9U)!=0) throw new InvalidOperationException("Unclear active path flags.");
            if (PathKey(s.Paths,i)==key) { removed++; continue; }
            CheckMode(s.Paths,i,s.Modes,1); CheckMode(s.Paths,i+20,s.Modes,2);
            if(write+72>kept.Length) throw new InvalidOperationException("Confirmed path missing from candidate.");
            Buffer.BlockCopy(s.Paths,i,kept,write,72); write+=72;
        }
        if(removed!=1 || write!=kept.Length) throw new InvalidOperationException("Expected exactly one removed path.");
        return kept;
    }

    public sealed class ValidationResult {
        public bool Called {get;set;}
        public int? Win32Status {get;set;}
        public int PreservedPaths {get;set;}
        public bool? TopologyUnchanged {get;set;}
        public string Status {get;set;}
    }

    public static ValidationResult ValidateRemoval(string confirmedPath, string fingerprint) {
        // Requery before constructing and again immediately before validation.
        var fresh=Probe("");
        var output=new ValidationResult();
        if (fresh.Topology.Key!=fingerprint || fresh.MiracastPathKey!=confirmedPath ||
            fresh.MiracastBasePathCount!=1 || fresh.MiracastMonitorPathCount!=1 ||
            fresh.NameErrorCount!=0 || fresh.BaseTypeErrorCount!=0) {
            output.Status="Topology or target changed before validation; not called";
            return output;
        }
        byte[] kept;
        try { kept=Candidate(fresh.Topology,confirmedPath); }
        catch(InvalidOperationException ex) { output.Status=ex.Message; return output; }
        if (Probe("").Topology.Key!=fingerprint) { output.Status="Topology changed before validation; not called"; return output; }
        IntPtr p=ZeroMemory(kept.Length), m=IntPtr.Zero;
        try {
            m=ZeroMemory(fresh.Topology.Modes.Length);
            Marshal.Copy(kept,0,p,kept.Length);
            // Preserve all supplied modes and original reference indexes. A rejected
            // candidate stays rejected; no fallback optimizes or changes modes.
            Marshal.Copy(fresh.Topology.Modes,0,m,fresh.Topology.Modes.Length);
            output.Called=true; output.PreservedPaths=kept.Length/72;
            output.Win32Status=SetDisplayConfig((uint)output.PreservedPaths,p,(uint)fresh.Topology.Modes.Length/64,m,ValidateFlags);
        } finally { Marshal.FreeHGlobal(p); if(m!=IntPtr.Zero) Marshal.FreeHGlobal(m); }
        try { output.TopologyUnchanged=Probe("").Topology.Key==fingerprint; } catch(InvalidOperationException) {}
        output.Status="Validation only; nothing applied"; return output;
    }

    const uint ApplyFlags = 0x20 | 0x80; // SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY
    static readonly object ApplyGate = new object();
    static readonly System.Collections.Generic.HashSet<string> AppliedSockets =
        new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
    [StructLayout(LayoutKind.Sequential)] struct WindowRect { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public WindowRect Monitor,Work; public int Flags; }
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out WindowRect rect);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    public static bool EnvironmentAllowsRelease() {
        int state;
        if(SHQueryUserNotificationState(out state)!=0 || state!=5) return false;
        IntPtr window=GetForegroundWindow();
        if(window==IntPtr.Zero) return false;
        if(window==GetDesktopWindow() || window==GetShellWindow()) return true;
        IntPtr monitor=MonitorFromWindow(window,0);
        WindowRect w;
        var info=new MonitorInfo { Size=Marshal.SizeOf(typeof(MonitorInfo)) };
        if(monitor==IntPtr.Zero || !GetMonitorInfo(monitor,ref info) || !GetWindowRect(window,out w)) return false;
        return !(w.Left<=info.Monitor.Left && w.Top<=info.Monitor.Top &&
                 w.Right>=info.Monitor.Right && w.Bottom>=info.Monitor.Bottom);
    }
    static bool ClaimSocket(string identity) {
        lock(ApplyGate) {
            return AppliedSockets.Count<64 && AppliedSockets.Add(identity);
        }
    }
    public sealed class ApplyResult {
        public bool Called {get;set;}
        public int? Win32Status {get;set;}
        public bool? PreservedPathsAndModes {get;set;}
        public int PreservedPathCount {get;set;}
        public bool? TargetPathAbsent {get;set;}
        public bool? TopologyUnchangedAfterFailure {get;set;}
        public string Status {get;set;}
    }

    static string Canonical(byte[] paths,byte[] modes) {
        var records = new System.Collections.Generic.List<string>();
        for(int p=0;p<paths.Length;p+=72) {
            CheckMode(paths,p,modes,1); CheckMode(paths,p+20,modes,2);
            var record=new byte[200];
            Buffer.BlockCopy(paths,p,record,0,72);
            Array.Clear(record,12,4); Array.Clear(record,32,4);
            Buffer.BlockCopy(modes,(int)BitConverter.ToUInt32(paths,p+12)*64,record,72,64);
            Buffer.BlockCopy(modes,(int)BitConverter.ToUInt32(paths,p+32)*64,record,136,64);
            records.Add(Convert.ToBase64String(record));
        }
        records.Sort(StringComparer.Ordinal);
        return String.Join("|",records);
    }

    public static ApplyResult ApplyOneShot(bool explicitlyRequested,string confirmedPath,string fingerprint,string expectedSocket,Func<bool> socketAndGameGuard) {
        var result=new ApplyResult();
        if (!explicitlyRequested || String.IsNullOrEmpty(expectedSocket) || socketAndGameGuard==null) {result.Status="Explicit live opt-in missing";return result;}
        var current=Probe("");
        if (current.Topology.Key!=fingerprint || current.MiracastPathKey!=confirmedPath ||
            current.MiracastBasePathCount!=1 || current.MiracastMonitorPathCount!=1 ||
            current.NameErrorCount!=0 || current.BaseTypeErrorCount!=0) {
            result.Status="Topology or target changed; nothing applied";return result;
        }
        byte[] kept=Candidate(current.Topology,confirmedPath);
        string expected=Canonical(kept,current.Topology.Modes);
        result.PreservedPathCount=kept.Length/72;
        IntPtr paths=ZeroMemory(kept.Length),modes=IntPtr.Zero;
        try {
            modes=ZeroMemory(current.Topology.Modes.Length);
            Marshal.Copy(kept,0,paths,kept.Length);
            Marshal.Copy(current.Topology.Modes,0,modes,current.Topology.Modes.Length);
            int valid=SetDisplayConfig((uint)result.PreservedPathCount,paths,(uint)current.Topology.Modes.Length/64,modes,ValidateFlags);
            if(valid!=0){result.Status="Candidate validation failed: "+valid;return result;}
            if(!socketAndGameGuard()){result.Status="Game or projection socket changed; nothing applied";return result;}
            if(Probe("").Topology.Key!=fingerprint){result.Status="Final topology fingerprint changed; nothing applied";return result;}
            if(!ClaimSocket(expectedSocket)){result.Status="Apply already attempted for this socket or listener budget exhausted";return result;}
            result.Called=true;
            result.Win32Status=SetDisplayConfig((uint)result.PreservedPathCount,paths,(uint)current.Topology.Modes.Length/64,modes,ApplyFlags);
        } finally { Marshal.FreeHGlobal(paths); if(modes!=IntPtr.Zero) Marshal.FreeHGlobal(modes); }
        var stop=System.Diagnostics.Stopwatch.StartNew();
        do {
            try {
                var post=Probe("");
                if(result.Win32Status!=0){result.TopologyUnchangedAfterFailure=post.Topology.Key==fingerprint;break;}
                bool found=false;
                for(int pos=0;pos<post.Topology.Paths.Length;pos+=72) if(PathKey(post.Topology.Paths,pos)==confirmedPath)found=true;
                result.TargetPathAbsent=!found;
                result.PreservedPathsAndModes=Canonical(post.Topology.Paths,post.Topology.Modes)==expected;
                if(result.TargetPathAbsent==true && result.PreservedPathsAndModes==true)break;
            } catch(InvalidOperationException) {}
            System.Threading.Thread.Sleep(300);
        } while (stop.ElapsedMilliseconds<2500);
        result.Status="One apply was attempted; no retry or reconnection performed";
        return result;
    }

    public static string[] PostApplySelfTest() {
        var p=new byte[72]; var m=new byte[128];
        Put(p,32,1); Put(p,68,1); Put(m,0,1); Put(m,64,2); m[127]=17;
        var q=(byte[])p.Clone(); Put(q,12,1); Put(q,32,0);
        var n=new byte[128]; Buffer.BlockCopy(m,0,n,64,64); Buffer.BlockCopy(m,64,n,0,64);
        if(Canonical(p,m)!=Canonical(q,n))throw new InvalidOperationException("Reordered identical modes did not match.");
        n[63]=19;
        if(Canonical(p,m)==Canonical(q,n))throw new InvalidOperationException("Changed preserved mode not detected.");
        if(ApplyOneShot(false,"","","",null).Called)throw new InvalidOperationException("Apply bypassed opt-in.");
        if(!ClaimSocket("first") || ClaimSocket("first") || !ClaimSocket("second"))
            throw new InvalidOperationException("Per-socket one-shot guard failed.");
        return new[] {"PASS: reordered mode table normalization","PASS: changed survivor mode bytes detected","PASS: apply blocked without opt-in","PASS: socket cannot be applied twice"};
    }

    static void Put(byte[] b,int at,uint v) { Buffer.BlockCopy(BitConverter.GetBytes(v),0,b,at,4); }
    static bool Denied(Snapshot s,string key) { try { Candidate(s,key);return false; } catch(InvalidOperationException) { return true; } }
    public static string[] CandidateTest() {
        var s=new Snapshot {Paths=new byte[216],Modes=new byte[384]};
        for(int i=0;i<3;i++) {
            int p=i*72,m=i*128; uint id=(uint)i+1;
            Put(s.Paths,p+8,id);Put(s.Paths,p+12,(uint)i*2);Put(s.Paths,p+28,id);Put(s.Paths,p+32,(uint)i*2+1);Put(s.Paths,p+68,1);
            Put(s.Modes,m,1);Put(s.Modes,m+4,id);Put(s.Modes,m+64,2);Put(s.Modes,m+68,id);s.Modes[m+63]=(byte)(60+i);
        }
        string saved=Convert.ToBase64String(s.Modes), key=PathKey(s.Paths,72);
        var bytes=Candidate(s,key);
        for(int i=0;i<72;i++) if(bytes[i]!=s.Paths[i]||bytes[i+72]!=s.Paths[i+144])throw new InvalidOperationException("Preserved path bytes changed.");
        if(saved!=Convert.ToBase64String(s.Modes))throw new InvalidOperationException("Mode bytes changed.");
        if(!Denied(s,"missing"))throw new InvalidOperationException("Accepted missing target.");
        Put(s.Paths,32,UInt32.MaxValue);if(!Denied(s,key))throw new InvalidOperationException("Accepted invalid mode index.");Put(s.Paths,32,1);
        Put(s.Paths,28,2);if(!Denied(s,key))throw new InvalidOperationException("Accepted duplicate target.");
        if(!Denied(new Snapshot { Paths=new byte[72],Modes=s.Modes },key))throw new InvalidOperationException("Accepted zero remaining paths.");
        return new[] {"PASS: exact survivor paths and mode records/references preserved","PASS: absent path rejected","PASS: invalid index rejected","PASS: duplicate target rejected","PASS: last-path removal rejected"};
    }

    public sealed class Result {
        internal Snapshot Topology;
        public string TopologyFingerprint { get {return Topology.Key;} }
        public int ActivePathCount { get; set; }
        public int MiracastBasePathCount { get; set; }
        public int ExactNameCount { get; set; }
        public int NonMatchingPathCount { get; set; }
        public int UnnamedMiracastPathCount { get; set; }
        public int MiracastMonitorPathCount { get; set; }
        public int BaseTypeErrorCount { get; set; }
        public int NameErrorCount { get; set; }
        public bool IdentityConfirmed { get; set; }
        public string AdapterLuid { get; set; }
        public uint? TargetId { get; set; }
        public string MonitorDevicePath { get; set; }
        public string MiracastPathKey { get; set; }
        public string Status { get; set; }
    }

    static InfoHeader Header(int type, Type packetType, Target target) {
        return new InfoHeader { type = type, size = (uint)Marshal.SizeOf(packetType), adapter = target.adapter, id = target.id };
    }

    public static Result Probe(string wanted) {
        int pathSize = Marshal.SizeOf(typeof(Path)), modeSize = Marshal.SizeOf(typeof(ModeInfo));
        if (pathSize != 72 || modeSize != 64 || Marshal.SizeOf(typeof(TargetName)) != 420 || Marshal.SizeOf(typeof(BaseType)) != 24)
            throw new NotSupportedException("Unexpected DISPLAYCONFIG interop structure size.");

        for (int attempt = 0; attempt < 3; attempt++) {
            uint paths, modes;
            int err = GetDisplayConfigBufferSizes(ActivePaths, out paths, out modes);
            if (err != 0) throw new InvalidOperationException("GetDisplayConfigBufferSizes failed: " + err);
            if (paths > 256 || modes > 1024) throw new InvalidOperationException("Unexpected display topology size.");
            IntPtr pathBuffer = ZeroMemory((int)Math.Max(paths, 1) * pathSize);
            IntPtr modeBuffer = IntPtr.Zero;
            try {
                modeBuffer = ZeroMemory((int)Math.Max(modes, 1) * modeSize);
                err = QueryDisplayConfig(ActivePaths, ref paths, pathBuffer, ref modes, modeBuffer, IntPtr.Zero);
                if (err == InsufficientBuffer) continue;
                if (err != 0) throw new InvalidOperationException("QueryDisplayConfig failed: " + err);
                var result = new Result { ActivePathCount = (int)paths, Topology = Capture(pathBuffer,(int)paths*72,modeBuffer,(int)modes*64) };
                Target match = default(Target);
                string monitorPath = null;
                bool matchHasMiracastBase = false;
                for (int i = 0; i < paths; i++) {
                    var path = (Path)Marshal.PtrToStructure(IntPtr.Add(pathBuffer, i * pathSize), typeof(Path));
                    if ((path.flags & 1) == 0) throw new InvalidOperationException("Unexpected inactive path in active query.");
                    var baseType = new BaseType { header = Header(6, typeof(BaseType), path.target) };
                    int baseError = GetBaseType(ref baseType);
                    if (baseError != 0) result.BaseTypeErrorCount++;
                    bool isMiracast = baseError == 0 && baseType.baseConnector == Miracast;
                    if (isMiracast) result.MiracastBasePathCount++;

                    var name = new TargetName { header = Header(2, typeof(TargetName), path.target) };
                    int nameError = GetTargetName(ref name);
                    if (nameError != 0) { result.NameErrorCount++; continue; }
                    if (isMiracast && String.IsNullOrWhiteSpace(name.friendly)) result.UnnamedMiracastPathCount++;
                    if (isMiracast && !String.IsNullOrWhiteSpace(name.path)) {
                        result.MiracastMonitorPathCount++;
                        result.MonitorDevicePath = name.path;
                        result.MiracastPathKey = String.Format("{0:X8}:{1:X8}:{2}", unchecked((uint)path.target.adapter.high), path.target.adapter.low, path.target.id);
                    }
                    if (!String.Equals(name.friendly, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    result.ExactNameCount++;
                    match = path.target;
                    monitorPath = name.path;
                    matchHasMiracastBase = isMiracast;
                }
                result.NonMatchingPathCount = result.ActivePathCount - result.ExactNameCount;
                if (result.BaseTypeErrorCount != 0 || result.NameErrorCount != 0) result.Status = "Topology incomplete";
                else if (result.ExactNameCount != 1) result.Status = "Exact target absent or ambiguous";
                else if (!matchHasMiracastBase) result.Status = "Exact name does not have a Miracast base connector";
                else {
                    result.IdentityConfirmed = true;
                    result.Status = "One exact active Miracast target identified";
                    result.AdapterLuid = String.Format("{0:X8}:{1:X8}", unchecked((uint)match.adapter.high), match.adapter.low);
                    result.TargetId = match.id;
                    result.MonitorDevicePath = monitorPath;
                }
                return result;
            } finally {
                Marshal.FreeHGlobal(pathBuffer);
                if (modeBuffer != IntPtr.Zero) Marshal.FreeHGlobal(modeBuffer);
            }
        }
        throw new InvalidOperationException("Display topology was changing; retry when it is steady.");
    }
}
"@

if (-not ('MiracastCcdReadOnly' -as [type])) {
    Add-Type -TypeDefinition $source
}
if ($SelfTest) { [MiracastCcdReadOnly]::CandidateTest(); [MiracastCcdReadOnly]::PostApplySelfTest(); return }
function Get-Established7236 {
    Get-NetTCPConnection -ErrorAction Stop | Where-Object { $_.LocalPort -eq 7236 -and $_.State -eq 'Established' } | ForEach-Object {
        '{0}|{1}|{2}|{3}|{4}|{5:o}' -f $_.LocalAddress, $_.LocalPort, $_.RemoteAddress, $_.RemotePort, $_.OwningProcess, $_.CreationTime
    }
}
function Test-GameActive { @(Get-Process dota2,cs2,csgo -ErrorAction SilentlyContinue).Count -gt 0 }
$socket = @()
if ($ApplyForReconnect) {
    if ((Test-GameActive) -or ![MiracastCcdReadOnly]::EnvironmentAllowsRelease()) { return [pscustomobject]@{ ApplyCalled = $false; ApplyStatus = 'Game, fullscreen, presentation or busy/unknown Windows state; no targeted stop' } }
    $socket = @(Get-Established7236)
    if ($socket.Count -ne 1 -or $socket[0] -cne $ExpectedSocket) { return [pscustomobject]@{ ApplyCalled = $false; ApplyStatus = 'Previously observed socket no longer matches' } }
    $parts = $ExpectedSocket -split '\|'
    $created = [datetime]::MinValue
    if ($parts.Count -ne 6 -or ![datetime]::TryParseExact($parts[5], 'o', [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::RoundtripKind, [ref]$created) -or $created -eq [datetime]::MinValue) {
        return [pscustomobject]@{ ApplyCalled = $false; ApplyStatus = 'Socket creation identity is unavailable' }
    }
}
$before = [MiracastCcdReadOnly]::Probe($TargetName)
$output = [ordered]@{
    ActivePaths = $before.ActivePathCount
    MiracastBasePaths = $before.MiracastBasePathCount
    MiracastMonitorPaths = $before.MiracastMonitorPathCount
    UnnamedMiracastPaths = $before.UnnamedMiracastPathCount
    ExactCcdNames = $before.ExactNameCount
    NonMatchingCcdNames = $before.NonMatchingPathCount
    BaseTypeErrors = $before.BaseTypeErrorCount
    NameErrors = $before.NameErrorCount
    ExactWinRTAliases = 0
    ContainerMatchedAliases = 0
    IdentityConfirmed = $false
    ValidationRequested = [bool]$ValidateRemoval
    ValidationCalled = $false
    ValidationWin32Status = $null
    ValidationPreservedPaths = $null
    ValidationTopologyUnchanged = $null
    ValidationStatus = $null
    ApplyRequested = [bool]$ApplyForReconnect
    ApplyCalled = $false
    ApplyIndeterminate = $false
    ApplyWin32Status = $null
    ApplyPreservedPathCount = $null
    ApplyPreservedPathsAndModes = $null
    ApplyTargetPathAbsent = $null
    ApplyTopologyUnchangedAfterFailure = $null
    OldTcpSocketGone = $null
    ObservedReleaseWithinSeconds = $null
    ApplyStatus = $null
    Status = 'Topology incomplete, absent or ambiguous'
}
if ($before.BaseTypeErrorCount -ne 0 -or $before.NameErrorCount -ne 0 -or
    $before.MiracastBasePathCount -ne 1 -or $before.MiracastMonitorPathCount -ne 1 -or
    !$before.MonitorDevicePath) { [pscustomobject]$output; return }

function Read-WinRt($Operation, [type]$ResultType) {
    $task = $asTask.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    if (!$task.Wait(8000)) { throw 'Read-only device lookup timed out' }
    $task.Result
}
function Read-Container($Device, [string]$Property) {
    $value = [guid]::Empty
    $pair = @($Device.Properties | Where-Object { $_.Key -eq $Property } | Select-Object -First 1)
    if ($pair.Count -eq 1) { [void][guid]::TryParse([string]$pair[0].Value, [ref]$value) }
    return $value
}

try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $infoType = [Windows.Devices.Enumeration.DeviceInformation, Windows.Devices.Enumeration, ContentType=WindowsRuntime]
    $collectionType = [Windows.Devices.Enumeration.DeviceInformationCollection, Windows.Devices.Enumeration, ContentType=WindowsRuntime]
    $null = [Windows.UI.ViewManagement.ProjectionManager, Windows.UI.ViewManagement, ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    $props = [string[]]@('System.Devices.ContainerId', 'System.Devices.Aep.ContainerId')
    $monitor = Read-WinRt ($infoType::CreateFromIdAsync($before.MonitorDevicePath, $props)) $infoType
    if (!$monitor) { $output.Status = 'Miracast monitor interface could not be resolved'; [pscustomobject]$output; return }
    $monitorContainer = Read-Container $monitor 'System.Devices.ContainerId'
    $selector = [Windows.UI.ViewManagement.ProjectionManager]::GetDeviceSelector()
    $devices = Read-WinRt ($infoType::FindAllAsync($selector, $props)) $collectionType
    $exactDevices = @($devices | Where-Object { $_.Name -eq $TargetName })
    if ($ApplyForReconnect -and @($exactDevices | Where-Object { $_.Id -ceq $ExpectedDeviceId }).Count -ne 1) {
        $output.ApplyStatus = 'Previously observed exact WinRT ID is absent or ambiguous'
        [pscustomobject]$output; return
    }
    $aliases = @($exactDevices | ForEach-Object {
        [pscustomobject]@{
            ContainerId = Read-Container $_ 'System.Devices.ContainerId'
            AepContainerId = Read-Container $_ 'System.Devices.Aep.ContainerId'
        }
    })
    $output.ExactWinRTAliases = $aliases.Count
    if ($monitorContainer -ne [guid]::Empty) {
        $output.ContainerMatchedAliases = @($aliases | Where-Object {
            $_.ContainerId -eq $monitorContainer -or $_.AepContainerId -eq $monitorContainer
        }).Count
    }
    $output.Status = Resolve-ContainerMatch $monitorContainer $aliases
    if ($output.Status -eq 'Matched one physical target') {
        $after = [MiracastCcdReadOnly]::Probe($TargetName)
        if ($after.BaseTypeErrorCount -eq 0 -and $after.NameErrorCount -eq 0 -and
            $after.ActivePathCount -eq $before.ActivePathCount -and $after.MiracastBasePathCount -eq 1 -and
            $after.MiracastMonitorPathCount -eq 1 -and $after.MonitorDevicePath -ceq $before.MonitorDevicePath -and
            $after.MiracastPathKey -ceq $before.MiracastPathKey -and
            $after.TopologyFingerprint -ceq $before.TopologyFingerprint) {
            $output.IdentityConfirmed = $true
            if ($ApplyForReconnect) {
                try {
                    $timer = [Diagnostics.Stopwatch]::StartNew()
                    $a = [MiracastCcdReadOnly]::ApplyOneShot($true, $after.MiracastPathKey, $after.TopologyFingerprint, $ExpectedSocket, [Func[bool]] {
                        if ((Test-GameActive) -or ![MiracastCcdReadOnly]::EnvironmentAllowsRelease()) { return $false }
                        $now = @(Get-Established7236)
                        return ($now.Count -eq 1 -and $now[0] -ceq $socket[0])
                    })
                    $output.ApplyCalled = $a.Called
                    $output.ApplyWin32Status = $a.Win32Status
                    $output.ApplyPreservedPathCount = $a.PreservedPathCount
                    $output.ApplyPreservedPathsAndModes = $a.PreservedPathsAndModes
                    $output.ApplyTargetPathAbsent = $a.TargetPathAbsent
                    $output.ApplyTopologyUnchangedAfterFailure = $a.TopologyUnchangedAfterFailure
                    $output.ApplyStatus = $a.Status
                    if ($a.Called) {
                        do {
                            $now = @(Get-Established7236)
                            $gone = !($now -ccontains $socket[0])
                            $output.OldTcpSocketGone = $gone
                            if ($gone) { $output.ObservedReleaseWithinSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2); break }
                            Start-Sleep -Milliseconds 400
                        } while ($timer.Elapsed.TotalSeconds -lt 12)
                    }
                } catch { $output.ApplyIndeterminate = $true; $output.ApplyStatus = "One-shot path stopped (HRESULT $($_.Exception.GetBaseException().HResult)); do not retry." }
            }
            if ($ValidateRemoval) {
                try {
                    $v = [MiracastCcdReadOnly]::ValidateRemoval($after.MiracastPathKey, $after.TopologyFingerprint)
                    $output.ValidationCalled = $v.Called
                    $output.ValidationWin32Status = $v.Win32Status
                    $output.ValidationPreservedPaths = $v.PreservedPaths
                    $output.ValidationTopologyUnchanged = $v.TopologyUnchanged
                    $output.ValidationStatus = $v.Status
                } catch { $output.ValidationStatus = "Validation preparation error (HRESULT $($_.Exception.GetBaseException().HResult))" }
            }
        }
        else { $output.Status = 'Active topology changed during lookup' }
    }
} catch {
    $output.Status = "Read-only identity lookup failed (HRESULT $($_.Exception.GetBaseException().HResult))"
}
[pscustomobject]$output
