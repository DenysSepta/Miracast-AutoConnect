using MiracastAutoConnect.Services;

const string start = "Received recognized trigger 'CONNECT_MIRACAST' from 192.0.2.1.";
const string search = "Searching for the selected wireless display.";
const string found = "Projection device found: Name='Test TV'.";
const string sent = "StartProjectingAsync completed without a WinRT exception.";
const string connected = "Miracast session detected after requesting projection to 'Test TV'.";
const string summary = "Projection attempt for 'Test TV' was not confirmed.";
const string waiting = "Fresh trigger from the configured TV; waiting up to about a minute for Windows to release the previous session.";
const string fast = "Checking the previous connection for fast reconnect.";
const string id = "smoke-test-only";
static ListenerStatusEventArgs Parse(string line, string key = id) =>
    ListenerStatusEventArgs.Parse(key, "[2026-12-17 17:00:00.001] " + line) ?? throw new Exception(line);
static void Check(bool success, string label)
{
    if (!success) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}
if (args is ["--demo"] or ["--demo-reconnect"])
{
    var demo = new WindowsConnectionToast();
    var controller = new ConnectionProgress(demo, (_, _) => Environment.ExitCode = 1);
    controller.Report("Miracast · Test TV (demo)", Parse(start));
    foreach (var line in args[0] == "--demo-reconnect" ? new[] { waiting, search, found, sent, connected } : new[] { search, found, sent, connected })
    {
        var update = Parse(line);
        controller.Report("Miracast · Test TV (demo)", update);
        if (demo.LastError != null) { Console.Error.WriteLine(demo.LastError); Environment.ExitCode = 1; return; }
        Console.WriteLine(update.Stage + " " + demo.LastResult);
        if (update.Stage != ConnectionStage.Connected) Thread.Sleep(2600);
    }
    return;
}

var sink = new TestSink();
var balloons = new List<string>();
var progress = new ConnectionProgress(sink, (title, _) => balloons.Add(title));
void Send(string line, string key = id) => progress.Report("TV & <room>", Parse(line, key));
Send(start);
Check(sink.Frames.Count == 0, "wait for the listener to distinguish reconnect from ordinary search");
Send(search);
Send(search);
Send(found);
Send(sent);
Send(connected);
Check(sink.Frames.Select(f => f.Value).SequenceEqual(["0.25", "0.5", "0.75", "1"]), "four confirmed milestones and one start");
Check(sink.Frames.Select(f => f.Sequence).SequenceEqual(new uint[] {1,2,3,4}), "monotonic sequence");
Check(sink.Frames.Take(3).All(f => !f.Final) && sink.Frames.Last().Final, "only detected session completes");
Check(balloons.Count == 0, "tray balloons suppressed when native progress works");
Check(sink.Frames.All(f => !f.Resuming) && sink.Frames.Last().Step == "4 of 4", "ordinary progress unchanged");
Check(ListenerStatusEventArgs.Parse(id, "Ignored unknown UDP payload from Miracast session detected") == null, "untrusted suffix is not a session");
Check(ListenerStatusEventArgs.Parse(id, "Projection request/session succeeded for 'TV'.") == null, "summary does not create second success");
Send(start);
Send(waiting);
Check(sink.Frames.Last() is {Sequence:1, Value:"indeterminate", Step:"1 of 5"}, "old-session wait opens the reconnect banner");
Send(search);
Check(sink.Frames.Last() is {Sequence:2,Value:"0.4",Resuming:true,Step:"2 of 5"}, "search brings the native banner back after waiting");
Send(found);
Send("StartProjectingAsync reported: timeout. Checking for a newly established session anyway.");
Check(!sink.Frames.Last().Final, "request exception alone does not end confirmation");
Send(connected);
Check(sink.Frames.TakeLast(5).Select(f => f.Step).SequenceEqual(["1 of 5","2 of 5","3 of 5","4 of 5","5 of 5"]) &&
    sink.Frames.Last() is { Final:true, Error:false, Value:"1" }, "five reconnect steps after an actual session is detected");
Send(start);
Send(fast);
int beforeRelease = sink.Frames.Count;
Send("Targeted TV display release succeeded; other display paths and modes were verified unchanged.");
Check(sink.Frames.Count == beforeRelease && sink.Frames.Last() is {Sequence:1,Step:"1 of 5"}, "fast reconnect shows one disconnect step");
Send(search);
Send(found);
Send(sent);
Send(connected);
Check(sink.Frames.TakeLast(5).Select(f => f.Value).SequenceEqual(["indeterminate","0.4","0.6","0.8","1"]) &&
    sink.Frames.TakeLast(5).Count(f => f.Resuming) == 1, "fast reconnect returns to search and completes");
Send(start);
Send(fast);
Send(waiting);
Send(search);
Check(sink.Frames.Last() is { Sequence:2, Resuming:true }, "fast reconnect fallback does not repeat the first step");
Send(found);
Send("Projection request for 'TV' was issued, but a new session was not confirmed within 20 seconds.");
Check(sink.Frames.Last() is {Final:true, Error:true}, "timeout ends progress");
int count = sink.Frames.Count;
Send(summary);
Check(sink.Frames.Count == count, "generic failure summary is deduplicated");
foreach (var failure in new[] {
    "More than one wireless display matches the configured target", "No exact wireless display match",
    "A Miracast session is already established", "Reconnect deferred retry cancelled (timeout)",
    "Another Miracast AutoConnect listener is already processing", "WinRT initialization failed",
    "Cannot determine Windows projection status", "Targeted release may have changed the display state",
    "An existing projection did not match", "Windows projection state could not be rechecked",
    "Windows started a projection", summary })
{
    Send(start);
    Send(failure);
    Check(sink.Frames.Last() is {Final:true, Error:true,Sequence:1}, failure);
}
Send(start);
Send(search);
Send(start, "second");
Send(search, "second");
Send(found);
progress.Cancel(id);
Send(connected);
Check(sink.Removed.SequenceEqual([id]) && sink.Frames.Last().Sequence == 2, "stopped listener cannot show late success");
progress.Clear();
Check(sink.Removed.SequenceEqual([id,"second"]), "disabling notifications clears pending TVs");
sink.Available = false;
Send(start);
Send(search);
Send(found);
Send(connected);
Check(balloons.Count == 2, "unavailable native API uses start and finish balloons only");
Check(WindowsConnectionToast.Tag(id) != WindowsConnectionToast.Tag("second") && WindowsConnectionToast.Tag(id).Length == 16,
    "TVs have distinct bounded notification tags");
var content = WindowsConnectionToast.Content(sink.Frames[0]);
Check(content.GetElementsByTagName("text")[0].InnerText == "TV & <room>" &&
    content.GetElementsByTagName("progress").Length == 1, "escaped TV name and native progress element");
Check(WindowsConnectionToast.Content(sink.Frames.First(f => f.Error)).GetElementsByTagName("progress").Length == 0,
    "failure removes the progress bar");

sealed class TestSink : IConnectionToast
{
    internal readonly List<ConnectionFrame> Frames = new();
    internal readonly List<string> Removed = new();
    internal bool Available = true;
    public bool Show(string key, ConnectionFrame frame) { Frames.Add(frame); return Available; }
    public void Remove(string key) => Removed.Add(key);
}
