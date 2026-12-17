using MiracastAutoConnect.Services;
static void Check(bool good,string name) { if(!good) throw new Exception(name); Console.WriteLine("PASS "+name); }
const string marker="MIRACAST_CAPTURE_test";
const string start="I/MiracastAutoConnect(123): MIRACAST_CAPTURE_test\n";
const string key="I/MiracastAutoConnect(123): REMOTE_KEY keyCode=193 keyName=KEYCODE_BUTTON_6 action=0 repeat=0\n";
const string app="I/ActivityTaskManager(321): START u0 {cmp=com.example.viewer/.Main}\n";
const string play="I/ActivityTaskManager(321): START u0 {dat=market://details?id=com.netflix.ninja cmp=com.android.vending/.Main}\n";
if (args is ["--logcat-fixture"])
{
    Console.Write(start + key + key);
    Console.Out.Flush();
    await Task.Delay(TimeSpan.FromSeconds(15));
    return;
}

// A live logcat stream normally ends by timeout. The preview and final parse
// must both see the output written by the same process before it was stopped.
var host = Environment.ProcessPath!;
string[] fixtureArgs = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? [typeof(Preview).Assembly.Location, "--logcat-fixture"] : ["--logcat-fixture"];
var streamPreview = new Preview();
var stream = new ProcessRunner().RunAsync(host, fixtureArgs, TimeSpan.FromSeconds(3),
    onOutputLine: RemoteKeySafety.PreviewFirstKey(marker, streamPreview));
await Task.WhenAny(stream, streamPreview.First.Task);
Check(streamPreview.First.Task.IsCompletedSuccessfully && !stream.IsCompleted, "live preview precedes timeout");
var output = await stream;
Check(output.TimedOut && RemoteKeySafety.Observe(output.StandardOutput, marker).Code == 193,
    "timed-out logcat retains both key presses");
Check(!RemoteKeySafety.Observe(key,marker).CaptureMarkerFound,"missing marker rejected");
Check(RemoteKeySafety.Observe(key+start+app,marker).Code is null,"older key excluded");
Check(RemoteKeySafety.Observe(start+app,marker).LaunchedPackage is null,"launch without key is not attributable");
Check(RemoteKeySafety.Observe(start+key+app,marker).LaunchedPackage=="com.example.viewer","explicit start after key retained as observation");
Check(RemoteKeySafety.Observe(start+key+app.Replace("START u0 {cmp=","Displayed "),marker).LaunchedPackage is null,"displayed app is not a launch");
Check(RemoteKeySafety.Observe(start+key+key+app,marker).LaunchedPackage is null,"multiple keys cannot nominate an app");
const string right="I/MiracastAutoConnect(123): REMOTE_KEY keyCode=22 keyName=KEYCODE_DPAD_RIGHT action=0 repeat=0\r\n";
var up=right.Replace("action=0","action=1");
var held=right.Replace("repeat=0","repeat=1");
var left=right.Replace("22","21").Replace("RIGHT","LEFT");
var repeated=RemoteKeySafety.Observe(start+right+up+right+up+app,marker);
Check(repeated is {Code:22, KeyName:"KEYCODE_DPAD_RIGHT", DifferentKeys:false, LaunchedPackage:null},"two complete right presses yield one binding and no app");
Check(RemoteKeySafety.Observe(start+right+held+up,marker).Code==22,"held key preserves initial down");
Check(RemoteKeySafety.Observe(start+held+up,marker) is {Code:null, DifferentKeys:false},"repeat and release alone do not bind");
Check(RemoteKeySafety.Observe(start+left+right+app,marker) is {Code:null, DifferentKeys:true, LaunchedPackage:null},"different arrows reported separately from timeout");
Check(RemoteKeySafety.Observe(start+right+left+right,marker).DifferentKeys,"return to first code stays ambiguous");
Check(RemoteKeySafety.Observe(start+right+right+play,marker) is {Code:22, OpenedPlayStore:true, LaunchedPackage:null},"repeated code never nominates Play");
var preview=new Preview();
var receive=RemoteKeySafety.PreviewFirstKey(marker,preview);
foreach(var line in (left+start+held+up+right+right+left).Split('\n')) receive(line.TrimEnd('\r'));
Check(preview.Names.SequenceEqual(new[]{"KEYCODE_DPAD_RIGHT"}),"preview reports only first fresh down");
var redirect=RemoteKeySafety.Observe(start+key+play,marker);
Check(redirect.Code==193 && redirect.OpenedPlayStore && redirect.PlayStoreTarget=="com.netflix.ninja" && redirect.LaunchedPackage is null,"Play redirect yields evidence, never a candidate");
var oemRedirect=RemoteKeySafety.Observe(start+play,marker);
Check(oemRedirect.Code is null && oemRedirect.LaunchedPackage is null && oemRedirect.PlayStoreTarget=="com.netflix.ninja","OEM Netflix redirect without KeyEvent is not a binding");
Check(RemoteKeySafety.DisplayApp("com.netflix.ninja")=="Netflix (com.netflix.ninja)","verified Netflix title is readable");
Check(RemoteKeySafety.DisplayApp("com.example.viewer")=="com.example.viewer","unknown app label is never guessed");
foreach(var package in new[] {"com.android.vending","com.example.miracast_opener","io.github.denyssepta.miracastautoconnect","com.xiaomi.mitv.smartshare","com.android.providers.example","com.another.receiver"})
Check(!RemoteKeySafety.IsEligibleUserApp(new(package,false),"com.another.receiver"),"protected "+package);
Check(!RemoteKeySafety.IsEligibleUserApp(new("com.example.oem",true)),"OEM not eligible");
Check(!RemoteKeySafety.IsEligibleUserApp(new("com.example.user",false,false)),"disabled app not eligible");
Check(RemoteKeySafety.IsEligibleUserApp(new("com.example.user",false)),"user-installed enabled app eligible");
Check(RemoteKeySafety.IsAdbDisconnected("adb.exe: device offline"),"offline distinct from no key");
Check(RemoteBindings.Apply([193,194],195,null).SequenceEqual(new[]{193,194,195}),"append preserves bindings");
Check(RemoteBindings.Apply([193,194],194,null).SequenceEqual(new[]{193,194}),"adding same binding is idempotent");
Check(RemoteBindings.Apply([193,194],195,193).SequenceEqual(new[]{195,194}),"replace affects selected key only");

sealed class Preview : IProgress<string>
{
    public List<string> Names { get; } = new();
    public TaskCompletionSource<string> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Report(string name)
    {
        Names.Add(name);
        First.TrySetResult(name);
    }
}
