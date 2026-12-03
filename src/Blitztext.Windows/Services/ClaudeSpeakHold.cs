namespace Blitztext.Windows.Services;

// NEIF-Anpassung: a recording pauses running speech output of Claude Code ("claude-speak").

/// <summary>
/// Holds speech output of "claude-speak" while Blitztext records: it sets the named event
/// <see cref="SignalName"/>, which claude-speak polls and pauses its playback for. Released, the
/// speech goes on where it stopped – nothing said is lost, and nothing is picked up by the microphone.
/// Ending the processes instead (the first version) dropped answers the user had not heard yet.
/// </summary>
public static class ClaudeSpeakHold
{
    public const string SignalName = @"Local\ClaudeSpeakHold";

    // Manual reset: stays set for the whole recording, however often claude-speak looks.
    private static readonly EventWaitHandle Signal = new(false, EventResetMode.ManualReset, SignalName);
    private static bool _held;

    public static void Hold()
    {
        if (_held) return;
        _held = true;
        Signal.Set();
        Log.Info("Holding claude-speak output for the recording");
    }

    public static void Release()
    {
        if (!_held) return;
        _held = false;
        Signal.Reset();
        Log.Info("Released claude-speak output after the recording");
    }
}
