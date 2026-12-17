namespace MiracastAutoConnect.Services;

public enum ConnectionStage { None, Searching, Waiting, Connecting, Confirming, Connected, Failed, Requested }

public sealed record ListenerStatusEventArgs(string ProfileId, string Title, string Message, bool ShouldNotify,
    ConnectionStage Stage = ConnectionStage.None)
{
    internal static ListenerStatusEventArgs? Parse(string id, string line)
    {
        // Match the message prefix, never a substring in a TV name, UDP payload or exception.
        if (line.StartsWith('[') && line.IndexOf("] ", StringComparison.Ordinal) is int end && end > 0)
            line = line[(end + 2)..];
        bool Is(string prefix) => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        ListenerStatusEventArgs Failed(string title, string help) => new(id, title, help, true, ConnectionStage.Failed);

        if (Is("Received recognized trigger"))
            return new(id, "Connection requested", "Checking the current connection.", false, ConnectionStage.Requested);
        if (Is("Searching for the selected wireless display"))
            return new(id, "Finding your TV", "Windows is looking for the wireless display.", true, ConnectionStage.Searching);
        if (Is("Fresh trigger from the configured TV") || Is("Targeted TV display release succeeded") ||
            Is("Checking the previous connection for fast reconnect"))
            return new(id, "Waiting for disconnection", "Waiting for the previous session to end. Keep Miracast open on the TV.", true, ConnectionStage.Waiting);
        if (Is("Projection device found"))
            return new(id, "Connecting", "TV found. Accept the connection on your TV if prompted.", false, ConnectionStage.Connecting);
        if (Is("StartProjectingAsync completed") || Is("StartProjectingAsync reported"))
            return new(id, "Checking the connection", "Waiting for Windows to confirm screen sharing.", false, ConnectionStage.Confirming);
        if (Is("Miracast session detected"))
            return new(id, "Connected", "Windows confirmed a Miracast session.", true, ConnectionStage.Connected);
        if (Is("A Miracast session is already established") || Is("Windows started a projection") ||
            Is("An existing projection did not match") || Is("Reconnect deferred retry cancelled"))
            return Failed("Previous session still active", "Check the wireless display in Win + K, then try again.");
        if (Is("More than one wireless display matches"))
            return Failed("Multiple TVs have this name", "Give the TVs distinct names, then select Find displays.");
        if (Is("No exact wireless display match") || Is("ProjectionManager did not discover"))
            return Failed("TV not found", "Open Miracast on the TV and check its name in Projection.");
        if (Is("Another Miracast AutoConnect listener is already processing"))
            return Failed("Another connection is in progress", "Wait for the other TV, then try again.");
        if (Is("WinRT initialization failed") || Is("Cannot determine Windows projection status") ||
            Is("Windows projection state could not be rechecked") || Is("Targeted release may have changed"))
            return Failed("Could not check the display", "Check the current display in Win + K before trying again.");
        if (Is("Projection request for ") && line.Contains("was not confirmed", StringComparison.OrdinalIgnoreCase))
            return Failed("Connection not confirmed", "Check the TV for a prompt. Keep Miracast open and try again.");
        // The script also writes a generic failure summary. The specific failure above already ended the attempt.
        if (Is("Projection attempt for ") && line.EndsWith("was not confirmed.", StringComparison.OrdinalIgnoreCase))
            return Failed("Connection not confirmed", "Check the TV and try again.");
        if (Is("Failed to bind UDP") || Is("Could not create firewall rule") || Is("Listener stopped:"))
            return new(id, "Miracast listener error", line, true);
        if (Is("Listening on UDP"))
            return new(id, "Miracast listener ready", line, false);
        return null;
    }
}

internal sealed record ConnectionFrame(string Display, string Status, string Detail, string Value, string Step,
    uint Sequence, bool Final, bool Error, bool Resuming)
{
    internal static ConnectionFrame Create(ListenerStatusEventArgs update, string display, uint sequence, bool reconnect)
    {
        var (value, step) = update.Stage switch
        {
            ConnectionStage.Waiting => ("indeterminate", "1 of 5"),
            ConnectionStage.Searching => reconnect ? ("0.4", "2 of 5") : ("0.25", "1 of 4"),
            ConnectionStage.Connecting => reconnect ? ("0.6", "3 of 5") : ("0.5", "2 of 4"),
            ConnectionStage.Confirming => reconnect ? ("0.8", "4 of 5") : ("0.75", "3 of 4"),
            ConnectionStage.Connected => ("1", reconnect ? "5 of 5" : "4 of 4"),
            ConnectionStage.Failed => ("0", "Stopped"),
            _ => throw new ArgumentOutOfRangeException(nameof(update))
        };
        return new(display, update.Title, update.Message, value, step, sequence,
            update.Stage is ConnectionStage.Connected or ConnectionStage.Failed, update.Stage == ConnectionStage.Failed,
            reconnect && update.Stage == ConnectionStage.Searching);
    }
}

internal interface IConnectionToast
{
    bool Show(string id, ConnectionFrame frame);
    void Remove(string id);
}

// Called on the WPF dispatcher. One live notification per TV, regardless of which TV is selected.
internal sealed class ConnectionProgress(IConnectionToast toast, Action<string, string> fallback)
{
    private readonly Dictionary<string, (ConnectionStage Stage, uint Seq, bool Native, bool Reconnect)> _active = new();

    internal void Report(string display, ListenerStatusEventArgs update)
    {
        var id = update.ProfileId;
        if (update.Stage == ConnectionStage.None)
        {
            if (update.ShouldNotify) { Cancel(id); fallback(update.Title, update.Message); }
            return;
        }
        // The listener's next event tells us whether step one is waiting or searching.
        if (update.Stage == ConnectionStage.Requested)
        {
            Cancel(id);
            _active[id] = (update.Stage, 0, false, false);
            return;
        }
        var known = _active.TryGetValue(id, out var previous);
        if (!known && update.Stage is not (ConnectionStage.Searching or ConnectionStage.Waiting)) return;
        if (previous.Stage == update.Stage) return;
        var started = previous.Seq != 0;
        var reconnect = previous.Reconnect || update.Stage == ConnectionStage.Waiting;
        var frame = ConnectionFrame.Create(update, display, previous.Seq + 1, reconnect);
        var native = (!started || previous.Native) && toast.Show(id, frame);
        if (!native)
        {
            if (previous.Native) toast.Remove(id);
            if (!started || frame.Final)
                fallback($"{frame.Status} · {display}", frame.Detail);
        }
        if (frame.Final) _active.Remove(id);
        else _active[id] = (update.Stage, frame.Sequence, native, reconnect);
    }

    internal void Cancel(string id)
    {
        if (_active.Remove(id, out var state) && state.Native) toast.Remove(id);
    }

    internal void Clear()
    {
        foreach (var id in _active.Keys.ToArray()) Cancel(id);
    }
}
