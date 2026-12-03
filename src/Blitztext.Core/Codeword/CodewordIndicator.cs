namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: what the recording pill shows in the codeword mode. Only the display model
// lives here (testable); the pill window draws it like the cancel gesture: a bar that fills up,
// then a colour flash.

public enum CodewordIndicatorKind
{
    /// <summary>Nothing to show.</summary>
    Hidden,
    /// <summary>A recording runs for a session.</summary>
    Recording,
    /// <summary>A closing word came: the bar fills up during the silence that confirms it.</summary>
    Closing,
    /// <summary>Delivered: a short green flash, then gone.</summary>
    Sent,
    /// <summary>Thrown away (closing word, time limit): a short red flash, then gone.</summary>
    Cancelled,
    /// <summary>Something went wrong: red with a short text, a little longer.</summary>
    Error,
    /// <summary>The follow-up window is open: a bar counts down the time left to answer without the codeword.</summary>
    Listening,
}

/// <param name="Text">Short text for the pill, e.g. "Diktat → V7".</param>
/// <param name="Countdown">For <see cref="CodewordIndicatorKind.Closing"/>: how long the bar takes to fill.</param>
/// <param name="HideAfter">Gone after this long; null stays until the next state.</param>
/// <param name="CloseSends">For <see cref="CodewordIndicatorKind.Closing"/>: true for "Over", false for "Abbrechen".</param>
/// <param name="CountdownStart">Where the bar starts (0…1); it moves to 1 when filling (<see cref="CodewordIndicatorKind.Closing"/>), to 0 when counting down (<see cref="CodewordIndicatorKind.Listening"/>).</param>
public sealed record CodewordIndicatorState(
    CodewordIndicatorKind Kind,
    string Text,
    TimeSpan? Countdown = null,
    TimeSpan? HideAfter = null,
    bool CloseSends = true,
    double CountdownStart = 0)
{
    public static readonly CodewordIndicatorState Hidden = new(CodewordIndicatorKind.Hidden, "");
}

/// <summary>The pill's state for each event of the codeword mode.</summary>
public static class CodewordIndicator
{
    public static readonly TimeSpan FlashTime = TimeSpan.FromMilliseconds(1200);
    public static readonly TimeSpan ErrorTime = TimeSpan.FromMilliseconds(2500);

    public static CodewordIndicatorState Recording(string session) =>
        new(CodewordIndicatorKind.Recording, $"Diktat → {session}");

    /// <summary>The closing word came; <paramref name="remaining"/> of the confirming silence is left.</summary>
    public static CodewordIndicatorState Closing(string session, ClosingWord word, TimeSpan remaining) =>
        new(CodewordIndicatorKind.Closing,
            word == ClosingWord.Cancel ? $"{session} verwerfen …" : $"An {session} …",
            remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining,
            CloseSends: word != ClosingWord.Cancel);

    public static CodewordIndicatorState Sent(string session) =>
        new(CodewordIndicatorKind.Sent, $"An {session} gesendet", HideAfter: FlashTime);

    /// <summary>Thrown away; null when the pill should just go (a dictation with the shortcut took over).</summary>
    public static CodewordIndicatorState Cancelled(CodewordCancelReason reason) => reason switch
    {
        CodewordCancelReason.Aborted => CodewordIndicatorState.Hidden,
        CodewordCancelReason.Timeout => new(CodewordIndicatorKind.Cancelled, "Zeitlimit, verworfen", HideAfter: FlashTime),
        CodewordCancelReason.Empty => new(CodewordIndicatorKind.Cancelled, "Leer, nichts gesendet", HideAfter: FlashTime),
        _ => new(CodewordIndicatorKind.Cancelled, "Abgebrochen", HideAfter: FlashTime),
    };

    /// <summary>The follow-up window: <paramref name="remaining"/> of <paramref name="window"/> left.</summary>
    public static CodewordIndicatorState Listening(string session, TimeSpan remaining, TimeSpan window) =>
        new(CodewordIndicatorKind.Listening, $"{session} hört zu", remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining,
            CountdownStart: window > TimeSpan.Zero ? Math.Clamp(remaining / window, 0, 1) : 0);

    public static CodewordIndicatorState Error(string shortText) =>
        new(CodewordIndicatorKind.Error, shortText, HideAfter: ErrorTime);

    /// <summary>
    /// While recording: the bar while a closing word waits for its silence and no speech goes on,
    /// else the plain recording state (speech after the closing word resets the bar at once).
    /// </summary>
    public static CodewordIndicatorState WhileRecording(string session, ClosingWord pending, TimeSpan? remaining, bool speechOngoing) =>
        pending != ClosingWord.None && remaining is { } left && !speechOngoing
            ? Closing(session, pending, left)
            : Recording(session);
}

/// <summary>NEIF-Anpassung: colour of the live speech bars on the pill while listening or recording.</summary>
public enum CodewordVoiceTone
{
    /// <summary>Nothing heard lately: dim.</summary>
    Quiet,
    /// <summary>Speech is going on and not yet checked: light grey (it may well be a video).</summary>
    Speaking,
    /// <summary>The last segment was the user's: lilac.</summary>
    Own,
    /// <summary>The last segment was another voice and was ignored: grey.</summary>
    Other,
}

public static class CodewordVoice
{
    /// <summary>The bars' colour: the last verdict (live check or segment), unchecked speech light grey.</summary>
    public static CodewordVoiceTone Tone(bool speechOngoing, bool? lastSegmentOwn) =>
        lastSegmentOwn is null && speechOngoing ? CodewordVoiceTone.Speaking
        : lastSegmentOwn switch
        {
            true => CodewordVoiceTone.Own,
            false => CodewordVoiceTone.Other,
            null => CodewordVoiceTone.Quiet,
        };

    /// <summary>Input level 0…1 for the bars from 16 kHz samples, about -50 to 0 dBFS (as the dictation's pill).</summary>
    public static float Level(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (var sample in samples) sum += sample * sample;
        var rms = Math.Sqrt(sum / samples.Length);
        var decibels = rms > 0 ? 20 * Math.Log10(rms) : -160;
        return (float)Math.Clamp((decibels + 50) / 50, 0, 1);
    }
}