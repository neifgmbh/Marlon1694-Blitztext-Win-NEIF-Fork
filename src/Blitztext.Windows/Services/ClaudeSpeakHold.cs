namespace Blitztext.Windows.Services;

// NEIF-Anpassung: a recording pauses running speech output of Claude Code ("claude-speak").

/// <summary>
/// Holds speech output of "claude-speak" while Blitztext records: it sets the named event
/// <see cref="SignalName"/>, which claude-speak polls and pauses its playback for. Released, the
/// speech goes on where it stopped – nothing said is lost, and nothing is picked up by the microphone.
/// Ending the processes instead (the first version) dropped answers the user had not heard yet.
///
/// The dictation with the shortcut and the codeword mode hold it independently; the event stays
/// set while either holds it, so one ending does not let speech run into the other.
/// </summary>
public static class ClaudeSpeakHold
{
    public const string SignalName = @"Local\ClaudeSpeakHold";

    /// <summary>Holder name of the dictation with the shortcut.</summary>
    public const string Dictation = "dictation";

    /// <summary>Holder name of the codeword mode.</summary>
    public const string Codeword = "codeword";

    // Manual reset: stays set for the whole recording, however often claude-speak looks.
    private static readonly EventWaitHandle Signal = new(false, EventResetMode.ManualReset, SignalName);
    private static readonly HashSet<string> Holders = [];
    private static readonly object Lock = new();

    /// <summary>Holds the output for the dictation with the shortcut.</summary>
    public static void Hold() => Hold(Dictation);

    /// <summary>Releases the hold of the dictation with the shortcut.</summary>
    public static void Release() => Release(Dictation);

    public static void Hold(string holder)
    {
        lock (Lock)
        {
            if (!Holders.Add(holder)) return;
            if (Holders.Count == 1) Signal.Set();
        }
        Log.Info($"Holding claude-speak output for the recording ({holder})");
    }

    public static void Release(string holder)
    {
        lock (Lock)
        {
            if (!Holders.Remove(holder)) return;
            if (Holders.Count == 0) Signal.Reset();
        }
        Log.Info($"Released claude-speak output after the recording ({holder})");
    }

    /// <summary>True while the output is held, by Blitztext or anyone else who sets the event.</summary>
    public static bool IsHeld => Signal.WaitOne(0);
}
