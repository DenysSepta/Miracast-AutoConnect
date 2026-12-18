using MiracastAutoConnect.Services;

static void Check(string title, string output, int status, bool expectSuccess, int exit = 0, bool timeout = false)
{
    var result = TvAppService.RequireCompanionAck(new ProcessResult(exit, output, "", timeout), status);
    if (result.Success != expectSuccess) throw new InvalidOperationException(title);
    Console.WriteLine($"PASS {title}");
}

Check("explicit configuration ACK", "Broadcasting: Intent {}\r\nBroadcast completed: result=43\r\n", 43, true);
Check("legacy configuration rejected", "Broadcast completed: result=41", 43, false);
Check("explicit capture ACK", "Broadcast completed: result=42\n", 42, true);
Check("default/old result is not proof", "Broadcast completed: result=0", 43, false);
Check("wrong operation cannot acknowledge", "Broadcast completed: result=42", 43, false);
Check("ACK is not a prefix match", "Broadcast completed: result=430", 43, false);
Check("duplicate completion is ambiguous", "Broadcast completed: result=43\nBroadcast completed: result=0", 43, false);
Check("ADB failure is not acknowledged", "Broadcast completed: result=43", 43, false, 1);
Check("timeout is not acknowledged", "Broadcast completed: result=43", 43, false, 0, true);
var booting = TvAppService.RequireCompanionAck(new ProcessResult(1, "",
    "java.lang.IllegalStateException: Cannot broadcast before boot completed", false), 43);
if (booting.Success || !booting.StandardError.Contains("Android is still starting.", StringComparison.Ordinal))
    throw new InvalidOperationException("Booting TV should show a retry instruction.");
Console.WriteLine("PASS booting TV reports retry guidance, not a bad APK or successful configuration");
