namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: the codeword mode as a state machine on stream time, without audio or models,
// so every decision can be tested. The listener feeds it the transcripts of speech segments and
// the passing time; it answers with what to do.

public enum CodewordPhase
{
    /// <summary>Waiting for "Computer &lt;session&gt;".</summary>
    Idle,
    /// <summary>A dictation for a session runs until its closing word.</summary>
    Recording,
}

/// <summary>Why a recording ended without being sent.</summary>
public enum CodewordCancelReason
{
    /// <summary>"Abbrechen", "Abbruch" or "Cancel" as the last word.</summary>
    ClosingWord,
    /// <summary>No speech of the user for <see cref="CodewordTimings.SilenceTimeoutSeconds"/>.</summary>
    Timeout,
    /// <summary>Ended from outside, e.g. by a dictation with the shortcut.</summary>
    Aborted,
    /// <summary>"Over" came, but nothing was dictated before it.</summary>
    Empty,
}

/// <summary>What the state machine asks for.</summary>
public abstract record CodewordAction
{
    private CodewordAction() { }

    public static readonly CodewordAction None = new Nothing();

    public sealed record Nothing : CodewordAction;

    /// <summary>The segment did not start with the codeword.</summary>
    public sealed record NoCodeword(int Words) : CodewordAction;

    /// <summary>The codeword came, but there is no session to send to; <see cref="Detail"/> says why.</summary>
    public sealed record NoTarget(string Detail) : CodewordAction;

    /// <summary>A recording for <see cref="Session"/> began; <see cref="Detail"/> says why this session.</summary>
    public sealed record Started(string Session, CodewordTargetReason Reason, string Detail) : CodewordAction;

    /// <summary>A segment of the user was taken into the recording.</summary>
    public sealed record SegmentTaken(ClosingWord PendingClosingWord) : CodewordAction;

    /// <summary>A segment of another voice was left out of the recording.</summary>
    public sealed record SegmentDropped : CodewordAction;

    /// <summary>"Over" with enough silence after it: <see cref="Text"/> goes to the session.</summary>
    /// <param name="Text">The dictation without codeword, session name and closing word, joined from the segments.</param>
    public sealed record Send(string Session, string Text) : CodewordAction;

    /// <summary>The recording ended without sending.</summary>
    public sealed record Cancelled(string Session, CodewordCancelReason Reason) : CodewordAction;
}

/// <summary>Times of the codeword mode, in seconds.</summary>
public sealed record CodewordTimings
{
    /// <summary>Silence after the closing word before it counts: it must be the last word.</summary>
    public double ClosingSilenceSeconds { get; init; } = 1.0;

    /// <summary>A recording without speech of the user for this long is thrown away.</summary>
    public double SilenceTimeoutSeconds { get; init; } = 120;
}

/// <summary>
/// Idle until a segment of the user starts with "Computer" (a session name after it is optional); then every segment of
/// the user joins the recording, other voices are left out. A pause never ends the recording:
/// only a closing word as the last word of a segment, followed by
/// <see cref="CodewordTimings.ClosingSilenceSeconds"/> without speech, or the silence timeout.
/// Not thread-safe; the listener calls it from one thread.
/// </summary>
public sealed class CodewordStateMachine(CodewordTimings timings)
{
    private readonly List<(double Start, double End, string Text)> _segments = [];
    private (ClosingWord Word, double At)? _pendingClosing;
    private double _lastOwnSpeech;

    public CodewordStateMachine() : this(new CodewordTimings())
    {
    }

    public CodewordPhase Phase { get; private set; } = CodewordPhase.Idle;

    /// <summary>The session of the running recording; null while idle.</summary>
    public string? Session { get; private set; }

    /// <summary>The closing word waiting for its silence, if any.</summary>
    public ClosingWord PendingClosingWord => _pendingClosing?.Word ?? ClosingWord.None;

    /// <summary>How much of the confirming silence after a pending closing word is left at <paramref name="now"/>; null without one.</summary>
    public TimeSpan? ClosingRemaining(double now) => _pendingClosing is { } pending
        ? TimeSpan.FromSeconds(Math.Max(0, timings.ClosingSilenceSeconds - (now - pending.At)))
        : null;


    /// <summary>
    /// Idle: the transcript of a segment of the user. Starts a recording when it begins with the
    /// codeword and a target session can be chosen (see <see cref="CodewordParser.ChooseTarget"/>);
    /// the rest of the segment is already dictation. <paramref name="running"/> are the names of
    /// the running sessions, <paramref name="activeTarget"/> the running target session activated by hand.
    /// </summary>
    public CodewordAction OnIdleSegment(double start, double end, string text, IReadOnlyList<string> running, string? activeTarget)
    {
        if (Phase != CodewordPhase.Idle) throw new InvalidOperationException("A recording is running.");
        var target = CodewordParser.ChooseTarget(text, running, activeTarget);
        if (target is null) return new CodewordAction.NoCodeword(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (target.Session is null) return new CodewordAction.NoTarget(target.Detail);

        Phase = CodewordPhase.Recording;
        Session = target.Session;
        _segments.Clear();
        _lastOwnSpeech = end;
        _segments.Add((start, end, target.Text));
        _pendingClosing = PendingFor(target.Text, end);
        return new CodewordAction.Started(target.Session, target.Reason, target.Detail);
    }

    /// <summary>
    /// Idle: starts a recording for <paramref name="session"/> without the codeword (conversation:
    /// barge-in or follow-up); the whole segment is already dictation.
    /// </summary>
    public CodewordAction.Started StartWithoutCodeword(double start, double end, string session, string text, CodewordTargetReason reason, string detail)
    {
        if (Phase != CodewordPhase.Idle) throw new InvalidOperationException("A recording is running.");
        Phase = CodewordPhase.Recording;
        Session = session;
        _segments.Clear();
        _lastOwnSpeech = end;
        _segments.Add((start, end, text));
        _pendingClosing = PendingFor(text, end);
        return new CodewordAction.Started(session, reason, detail);
    }

    /// <summary>
    /// Recording: a finished segment. <paramref name="ownVoice"/> from the voice filter; for
    /// another voice the text is not needed (and should not be recognized at all).
    /// </summary>
    public CodewordAction OnRecordingSegment(double start, double end, bool ownVoice, string? text)
    {
        if (Phase != CodewordPhase.Recording) throw new InvalidOperationException("No recording is running.");
        // Another voice neither adds text nor takes back a closing word of the user.
        if (!ownVoice) return new CodewordAction.SegmentDropped();
        _lastOwnSpeech = end;
        var segmentText = text ?? "";
        _segments.Add((start, end, segmentText));
        // A new segment of the user decides anew: a closing word before it was not the last word.
        _pendingClosing = PendingFor(segmentText, end);
        return new CodewordAction.SegmentTaken(PendingClosingWord);
    }

    /// <summary>
    /// The stream reached <paramref name="now"/>. <paramref name="speechOngoing"/> is true while
    /// the voice activity detector hears speech that has not ended as a segment yet.
    /// </summary>
    public CodewordAction OnTick(double now, bool speechOngoing)
    {
        if (Phase != CodewordPhase.Recording) return CodewordAction.None;
        if (_pendingClosing is { } pending && !speechOngoing && now - pending.At >= timings.ClosingSilenceSeconds)
        {
            return pending.Word == ClosingWord.Send ? Finish() : End(CodewordCancelReason.ClosingWord);
        }
        if (now - _lastOwnSpeech >= timings.SilenceTimeoutSeconds) return End(CodewordCancelReason.Timeout);
        return CodewordAction.None;
    }

    /// <summary>Ends a running recording without sending; nothing happens while idle.</summary>
    public CodewordAction Abort() => Phase == CodewordPhase.Recording ? End(CodewordCancelReason.Aborted) : CodewordAction.None;

    private static (ClosingWord, double)? PendingFor(string text, double end)
    {
        var (word, _) = CodewordParser.SplitClosingWord(text);
        return word == ClosingWord.None ? null : (word, end);
    }

    private CodewordAction Finish()
    {
        var session = Session!;
        var parts = _segments.Select(s => s.Text).ToList();
        parts[^1] = CodewordParser.SplitClosingWord(parts[^1]).Before;
        var text = JoinText(parts);
        if (text.Length == 0) return End(CodewordCancelReason.Empty);
        Reset();
        return new CodewordAction.Send(session, text);
    }

    private CodewordAction.Cancelled End(CodewordCancelReason reason)
    {
        var session = Session!;
        Reset();
        return new CodewordAction.Cancelled(session, reason);
    }

    private void Reset()
    {
        Phase = CodewordPhase.Idle;
        Session = null;
        _segments.Clear();
        _pendingClosing = null;
    }

    /// <summary>Segment texts joined with single spaces, empty ones left out.</summary>
    public static string JoinText(IEnumerable<string> parts) =>
        string.Join(' ', parts.Select(p => p.Trim()).Where(p => p.Length > 0));

    /// <summary>
    /// The text to send: from one transcription of all the user's segments when it starts with
    /// the codeword for <paramref name="session"/> and ends with "Over" (its context makes
    /// sentences across pauses come out whole), else the text joined from the segments. The first
    /// letter is capitalized: after "Computer V7," the recognizer often goes on in lower case.
    /// <paramref name="jointHasClosingWord"/> is false when the "Over" came in a segment whose audio
    /// was left out (voice unsure); the joint transcript then ends without it. <paramref name="startedWithCodeword"/>
    /// is false for a recording of the conversation, whose joint transcript has no codeword.
    /// </summary>
    public static (string Text, bool FromJointTranscript) ChooseText(string session, string? jointTranscript, string segmentText, bool jointHasClosingWord = true, bool startedWithCodeword = true)
    {
        if (!string.IsNullOrWhiteSpace(jointTranscript) && jointTranscript.Contains(' ')
            && CodewordParser.StartsWithCodeword(jointTranscript) == startedWithCodeword)
        {
            // Codeword, then the same target as at the start (by name, or none for the activated target);
            // a recording of the conversation (barge-in, follow-up) has no codeword at all.
            var spoken = startedWithCodeword ? CodewordParser.ChooseTarget(jointTranscript, [session], activeTarget: session)!.Text : jointTranscript;
            var (word, before) = CodewordParser.SplitClosingWord(spoken);
            var usable = jointHasClosingWord ? word == ClosingWord.Send : word == ClosingWord.None;
            var text = jointHasClosingWord ? before : spoken;
            var sameStart = segmentText.Length > 0 && FirstWord(text) == FirstWord(segmentText);
            if (usable && text.Trim().Length > 0 && sameStart) return (CapitalizeFirst(text.Trim()), true);
        }
        return (CapitalizeFirst(segmentText), false);
    }

    // Compares the first word, so the joint transcript is only taken when it starts where the
    // segments do (it might keep a session name the segments left out, or the other way round).
    private static string FirstWord(string text) =>
        text.TrimStart().Split(' ', 2)[0].Trim(',', '.', ';', ':', '!', '?').ToLowerInvariant();

    private static string CapitalizeFirst(string text) =>
        text.Length > 0 && char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;
}
