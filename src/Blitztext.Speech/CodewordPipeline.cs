using Blitztext.Core.Codeword;

namespace Blitztext.Speech;

// NEIF-Anpassung: the codeword mode on a running microphone stream. Speech segments (Silero VAD)
// pass the voice filter first, which costs about 0.1 s of CPU for a few seconds of speech; only
// the user's own segments reach speech recognition. While idle only their first seconds are
// recognized, enough to see whether they start with "Computer".

/// <summary>What the codeword pipeline needs from the app, and what it tells it.</summary>
public interface ICodewordHost
{
    /// <summary>
    /// Recognizes 16 kHz mono speech; empty when the model heard no text. <paramref name="isDictation"/>
    /// is true for the final text of a recording, false for the checks of single segments. <paramref name="session"/> is
    /// the session a running recording goes to (null otherwise): its conversation helps the recognition (NEIF-Anpassung).
    /// </summary>
    string Transcribe(float[] samples, bool isDictation, string? session);

    /// <summary>The running sessions and the target session activated by hand, read fresh for each codeword.</summary>
    CodewordSessions Sessions();

    /// <summary>Why the codeword may not start a recording right now (e.g. speech output is playing); null when it may.</summary>
    string? TriggerBlockedReason();

    void Log(string message);

    /// <summary>A failure that the pipeline works around (it says how), but that must show in the log.</summary>
    void LogError(string message);

    /// <summary>A recording for <paramref name="session"/> began; <paramref name="toneAlreadyPlayed"/> after <see cref="Starting"/>.</summary>
    void Started(string session, bool toneAlreadyPlayed);

    /// <summary>
    /// Conversation: the user's voice was confirmed while still speaking; the recording for
    /// <paramref name="session"/> follows at the segment's end. Time for the start tone.
    /// </summary>
    void Starting(string session);

    /// <summary>After <see cref="Starting"/>, the finished segment did not start a recording after all.</summary>
    void StartWithdrawn(string session);

    /// <summary>The recording is complete; deliver <paramref name="text"/> to <paramref name="session"/>.</summary>
    void Send(string session, string text);

    /// <summary>The recording ended without sending.</summary>
    void Cancelled(string session, CodewordCancelReason reason);

    /// <summary>The codeword came but cannot start a recording: no session to send to.</summary>
    void Rejected(string message);

    /// <summary>Something failed; a running recording was thrown away.</summary>
    void Failed(string message);

    /// <summary>While recording: what the recording pill should show (recording, or the closing bar).</summary>
    void Indicate(CodewordIndicatorState state);

    /// <summary>The last state claude-speak reported (speak-state.json), read fresh; null when there is none.</summary>
    SpeakStatus? ReadSpeakStatus();

    /// <summary>Asks claude-speak to stop speaking (barge-in).</summary>
    void InterruptSpeech(string session);

    DateTime UtcNow { get; }

    /// <summary>For every fed chunk: whether speech goes on (voice activity detector) and the input level 0…1.</summary>
    void Activity(bool speechOngoing, float level);

    /// <summary>A finished segment was judged the user's voice (true) or another voice (false).</summary>
    void SegmentJudged(bool ownVoice);
}

/// <summary>
/// The names of the running Claude Code sessions (e.g. "V7") and the running session the user
/// activated as target; <paramref name="ActiveTarget"/> is null when none is set or it does not run.
/// </summary>
/// <param name="ActiveTargetNote">For the log: what the activation says, e.g. that its session does not run.</param>
public sealed record CodewordSessions(IReadOnlyList<string> Running, string? ActiveTarget, string ActiveTargetNote);

/// <summary>Settings of the pipeline.</summary>
public sealed record CodewordPipelineOptions
{
    /// <summary>The enrolled voice.</summary>
    public required float[] VoiceEmbedding { get; init; }

    /// <summary>Similarity a segment of 1.2 s or more needs to count as the user, see <see cref="VoiceMatch"/>.</summary>
    public double VoiceThreshold { get; init; } = VoiceMatch.DefaultThreshold;

    public CodewordTimings Timings { get; init; } = new();

    /// <summary>While idle, only this much of a segment is recognized to look for the codeword.</summary>
    public double CodewordCheckSeconds { get; init; } = 3.0;

    /// <summary>Silence put between the user's segments for the joint recognition at the end, and before and after it.</summary>
    public double JoinGapSeconds { get; init; } = 0.3;

    /// <summary>After claude-speak finished, own speech records without codeword for this long; zero turns it off.</summary>
    public TimeSpan FollowUpWindow { get; init; } = TimeSpan.FromSeconds(Conversation.DefaultFollowUpSeconds);

    /// <summary>Silence put before and after a single segment for its recognition.</summary>
    public double SegmentPaddingSeconds { get; init; } = 0.3;
}

/// <summary>
/// NEIF-Anpassung: drives <see cref="CodewordStateMachine"/> from a 16 kHz mono stream. Call
/// <see cref="Feed"/> from one thread only; it blocks during recognition, the caller buffers.
/// </summary>
public sealed class CodewordPipeline : IDisposable
{
    private readonly SpeechSegmenter _segmenter;
    private readonly SpeakerEmbedder _embedder;
    private readonly CodewordPipelineOptions _options;
    private readonly ICodewordHost _host;
    private readonly CodewordStateMachine _machine;
    // The user's speech of the running recording, for the joint recognition at the end.
    private readonly List<float[]> _recordedSpeech = [];
    // The last segment counted only for its closing word, so the joint recognition ends without it.
    private bool _closingWordFromUnsureVoice;
    // What the pill was last told while recording, and how many segments were taken by then.
    private (CodewordIndicatorKind Kind, int Segments)? _indicated;
    private int _segmentsTaken;
    // Conversation: speak-state.json older than this was used by a recording already; the open window; read errors.
    private DateTime _consumedUntilUtc = DateTime.MinValue;
    private ConversationOpening? _window;
    private double _lastConversationCheck = double.MinValue;
    private string? _speakStateError;
    private bool _startedWithCodeword = true;
    // Live speech: last VAD state, provisional recording display in the follow-up window and the
    // window time spent speaking (not counted against it), for the report of claude-speak it belongs to.
    private bool _speaking;
    private long _speechOnset;
    private long _lastLiveCheck;
    // Verdict of the last live check on the speech going on; null before the first.
    private bool? _liveOwn;
    // The session the start tone was played for at a live confirmation, until its recording starts.
    private string? _earlyStart;
    private double _earlyStartSimilarity;
    private long _earlyStartSample;
    private double? _previousLiveSimilarity;
    private readonly ClosingClock _closingClock;
    private DateTime? _provisionalSince;
    private bool _restoreWindowIndicator;
    private TimeSpan _windowBonus;
    private DateTime? _bonusFor;

    public CodewordPipeline(SpeechSegmenter segmenter, SpeakerEmbedder embedder, CodewordPipelineOptions options, ICodewordHost host)
    {
        if (options.VoiceEmbedding.Length != embedder.Dimension)
        {
            throw new InvalidOperationException(
                $"Die eingelernte Stimme passt nicht zum Modell ({options.VoiceEmbedding.Length} statt {embedder.Dimension} Werte). Bitte die Stimme neu einlernen.");
        }
        _segmenter = segmenter;
        _embedder = embedder;
        _options = options;
        _host = host;
        _machine = new CodewordStateMachine(options.Timings);
        _closingClock = new ClosingClock(TimeSpan.FromSeconds(options.Timings.ClosingSilenceSeconds));
    }

    public CodewordPhase Phase => _machine.Phase;

    /// <summary>Feeds the next samples of the stream.</summary>
    public void Feed(float[] samples)
    {
        var pieces = _segmenter.Accept(samples);
        var speaking = _segmenter.SpeechOngoing;
        _host.Activity(speaking, CodewordVoice.Level(samples));
        if (speaking && !_speaking)
        {
            _speechOnset = _segmenter.Position;
            _lastLiveCheck = _segmenter.Position;
            _liveOwn = null;
            _previousLiveSimilarity = null;
        }
        _speaking = speaking;
        if (speaking) CheckVoiceLive();
        foreach (var piece in pieces)
        {
            EndProvisional();
            Handle(piece);
        }
        if (!speaking) EndProvisional();
        if (_earlyStart is { } announcedFor && _provisionalSince is null && _machine.Phase == CodewordPhase.Idle)
        {
            // The live check heard the user, the segment as a whole did not start a recording.
            _earlyStart = null;
            _host.Log($"Codeword: no recording for {announcedFor} after all (the finished segment was not taken).");
            _host.StartWithdrawn(announcedFor);
        }
        UpdateClosingClock();
        IndicateWhileRecording();
        // The closing silence also passes on the clock: after a recognition the queued audio is
        // fed in a burst, and the stream's second would be over before the bar on the pill could
        // show it. So "Over" and "Abbrechen" wait a real second after they were recognized.
        if (_machine.PendingClosingWord == ClosingWord.None || ClosingClockRemaining() <= TimeSpan.Zero)
        {
            Dispatch(_machine.OnTick(_segmenter.PositionSeconds, OwnSpeechOngoing));
        }
        WatchConversation();
    }

    /// <summary>End of a file: closes the last segment and lets the closing silence pass.</summary>
    public void FlushForTest(double trailingSilenceSeconds)
    {
        foreach (var piece in _segmenter.Flush()) Handle(piece);
        var silence = new float[AudioClip.SampleRate / 10];
        for (var t = 0.0; t < trailingSilenceSeconds; t += 0.1) Feed(silence);
    }

    /// <summary>Stops listening for now (e.g. a dictation with the shortcut); a running recording is thrown away.</summary>
    public void Interrupt(string reason)
    {
        if (_machine.Phase == CodewordPhase.Recording) _host.Log($"Codeword: recording ends unsent, {reason}.");
        if (_earlyStart is { } announced)
        {
            _earlyStart = null;
            _host.StartWithdrawn(announced);
        }
        _provisionalSince = null;
        Dispatch(_machine.Abort());
        _recordedSpeech.Clear();
        _segmenter.Reset();
    }

    private void Handle(SpeechPiece piece)
    {
        double similarity;
        try
        {
            similarity = VoiceMatch.Cosine(_options.VoiceEmbedding, _embedder.Embed(piece.Samples));
        }
        catch (InvalidOperationException ex)
        {
            // Too short for an embedding: it cannot be shown to be the user, so it is not.
            _host.Log($"Codeword: segment {piece.Start:F1}-{piece.End:F1} s skipped, no voice check possible: {ex.Message}");
            return;
        }
        var required = Required(piece.Seconds);
        if (_earlyStart is not null && _machine.Phase == CodewordPhase.Idle && similarity < required && piece.End > _earlyStartSample / (double)AudioClip.SampleRate)
        {
            // The live check heard the user in this segment already (barge-in, follow-up), the segment
            // as a whole fails – the speech output's echo or a video mixed in. The live verdict holds:
            // from just before the confirming window on, the segment is the user's.
            var from = Math.Clamp((int)(_earlyStartSample - piece.StartSample), 0, piece.Samples.Length);
            _host.Log($"Codeword: segment {piece.Start:F1}-{piece.End:F1} s ({similarity:F2} as a whole) taken from {(piece.StartSample + from) / (double)AudioClip.SampleRate:F1} s on, as the live check heard the user ({_earlyStartSimilarity:F2}).");
            if (from >= AudioClip.SampleRate / 4) Judged(new SpeechPiece(piece.StartSample, piece.Samples[..from]), false, similarity, required);
            if (_earlyStart is not null) Judged(new SpeechPiece(piece.StartSample + from, piece.Samples[from..]), true, _earlyStartSimilarity, required);
            return;
        }
        // Long segments are checked window by window both ways: one that fails as a whole may hold
        // the user's words, one that passes may hold another voice (speech output, a video) without
        // a pause before or after him.
        if (piece.Seconds >= VoiceRegions.MinSplitSeconds && similarity >= VoiceRegions.MixedFloor
            && SplitByVoice(piece, similarity, similarity >= required) is { } parts)
        {
            foreach (var (part, partOwn, partSimilarity) in parts) Judged(part, partOwn, partSimilarity, Required(part.Seconds));
            return;
        }
        Judged(piece, similarity >= required, similarity, required);
    }

    // Speech going on that may be the user's: a video talking on in the background must not hold
    // back the closing word, so speech the live check found to be another voice does not count.
    private bool OwnSpeechOngoing => _segmenter.SpeechOngoing && _liveOwn != false;

    // Starts the clock for a closing word when it is recognized (and again while the user speaks on
    // without a new segment yet); see Feed.
    private void UpdateClosingClock()
    {
        var pending = _machine.PendingClosingWord;
        _closingClock.Update(_machine.Phase == CodewordPhase.Recording && pending != ClosingWord.None ? (_segmentsTaken, pending) : null,
            OwnSpeechOngoing, _host.UtcNow);
    }

    private TimeSpan ClosingClockRemaining() => _closingClock.Remaining(_host.UtcNow);

    private double Required(double seconds) => _machine.Phase == CodewordPhase.Recording
        ? VoiceMatch.RequiredWhileRecording(_options.VoiceThreshold, seconds)
        : VoiceMatch.RequiredSimilarity(_options.VoiceThreshold, seconds);

    // A long segment checked window by window (see VoiceRegions): its own stretches as parts of
    // their own, the rest as another voice. Null when the segment is of one voice: no own window,
    // or (when it passed as a whole) no stretch of another voice of at least MinOtherSeconds.
    private List<(SpeechPiece Part, bool Own, double Similarity)>? SplitByVoice(SpeechPiece piece, double wholeSimilarity, bool wholeOwn)
    {
        var windowSamples = (int)(VoiceRegions.WindowSeconds * AudioClip.SampleRate);
        var windows = new List<(double Start, double End, double Similarity)>();
        foreach (var offset in VoiceRegions.WindowStarts(piece.Seconds))
        {
            var from = (int)(offset * AudioClip.SampleRate);
            var length = Math.Min(windowSamples, piece.Samples.Length - from);
            try
            {
                var similarity = VoiceMatch.Cosine(_options.VoiceEmbedding, _embedder.Embed(piece.Samples.AsSpan(from, length).ToArray()));
                windows.Add((piece.Start + offset, piece.Start + offset + length / (double)AudioClip.SampleRate, similarity));
            }
            catch (InvalidOperationException)
            {
                // A window too short for an embedding is left out; the others decide.
            }
        }
        var regions = VoiceRegions.Split(piece.Start, piece.End, windows, Required(VoiceRegions.WindowSeconds));
        if (!regions.Any(r => r.Own)) return null;
        if (wholeOwn && !regions.Any(r => !r.Own && r.End - r.Start >= VoiceRegions.MinOtherSeconds)) return null;
        _host.Log($"Codeword: segment {piece.Start:F1}-{piece.End:F1} s ({wholeSimilarity:F2} as a whole) split by voice: "
            + string.Join(", ", regions.Select(r => $"{r.Start:F1}-{r.End:F1} {(r.Own ? "own" : "other")} {r.Similarity:F2}")) + ".");
        return regions
            .Select(r =>
            {
                var from = (int)Math.Round((r.Start - piece.Start) * AudioClip.SampleRate);
                var to = Math.Min(piece.Samples.Length, (int)Math.Round((r.End - piece.Start) * AudioClip.SampleRate));
                return (Part: new SpeechPiece(piece.StartSample + from, piece.Samples[from..to]), r.Own, r.Similarity);
            })
            .Where(p => p.Part.Samples.Length >= AudioClip.SampleRate / 4)
            .ToList();
    }

    private void Judged(SpeechPiece piece, bool own, double similarity, double required)
    {
        var recording = _machine.Phase == CodewordPhase.Recording;
        _host.Log($"Codeword: segment {piece.Start:F1}-{piece.End:F1} s ({piece.Seconds:F1} s), voice similarity {similarity:F2} (needs {required:F2}): {(own ? "own voice" : "other voice")}, phase {_machine.Phase}.");

        _host.SegmentJudged(own);
        if (recording) HandleRecording(piece, similarity);
        else HandleIdle(piece, own);
    }

    // Tells the pill when the recording state or the closing bar changes; a new segment restarts the bar.
    private void IndicateWhileRecording()
    {
        if (_machine.Phase != CodewordPhase.Recording)
        {
            _indicated = null;
            return;
        }
        var now = _segmenter.PositionSeconds;
        var state = CodewordIndicator.WhileRecording(_machine.Session!, _machine.PendingClosingWord,
            _machine.PendingClosingWord == ClosingWord.None ? null : ClosingClockRemaining(), OwnSpeechOngoing);
        var key = (state.Kind, _segmentsTaken);
        if (_indicated == key) return;
        _indicated = key;
        _host.Indicate(state);
    }

    private void HandleIdle(SpeechPiece piece, bool own)
    {
        if (!own) return;
        // Conversation first: while claude-speak speaks (barge-in) or just after (follow-up),
        // the user's speech needs no codeword; the speech output itself is another voice.
        if (CurrentOpening(out _) is { } opening)
        {
            HandleConversation(piece, opening);
            return;
        }
        if (_host.TriggerBlockedReason() is { } blocked)
        {
            _host.Log($"Codeword: not checked, {blocked}.");
            return;
        }
        var checkSamples = (int)(_options.CodewordCheckSeconds * AudioClip.SampleRate);
        // A little longer than the check is recognized whole right away.
        var whole = piece.Samples.Length <= checkSamples * 1.2;
        if (!TryTranscribe(whole ? piece.Samples : piece.Samples[..checkSamples], isDictation: false, out var text)) return;
        if (!CodewordParser.StartsWithCodeword(text))
        {
            // Only a close first word is logged (for tuning), never other dictation.
            var nearMiss = CodewordParser.DescribeNearMiss(text);
            _host.Log($"Codeword: none in this segment ({HintEchoGuard.Words(text).Count} words recognized{(nearMiss is null ? "" : "; " + nearMiss)}).");
            return;
        }
        if (!whole && !TryTranscribe(piece.Samples, isDictation: false, out text)) return;

        var sessions = _host.Sessions();
        _host.Log($"Codeword: running sessions: {(sessions.Running.Count == 0 ? "none" : string.Join(", ", sessions.Running))}; target: {sessions.ActiveTargetNote}.");
        var action = _machine.OnIdleSegment(piece.Start, piece.End, text, sessions.Running, sessions.ActiveTarget);
        if (action is CodewordAction.Started) BeginRecording(piece, withCodeword: true);
        Dispatch(action);
    }

    private void HandleConversation(SpeechPiece piece, ConversationOpening opening)
    {
        if (!TryTranscribe(piece.Samples, isDictation: false, out var text)) return;
        if (CodewordParser.StartsWithCodeword(text))
        {
            // The codeword names its own target, also during a conversation.
            var sessions = _host.Sessions();
            var named = _machine.OnIdleSegment(piece.Start, piece.End, text, sessions.Running, sessions.ActiveTarget);
            if (named is CodewordAction.Started) BeginRecording(piece, withCodeword: true);
            Dispatch(named);
            return;
        }
        if (HintEchoGuard.Words(text).Count == 0)
        {
            _host.Log($"Codeword: own voice during the conversation with {opening.Session}, but no words recognized; no recording.");
            return;
        }
        if (opening.Kind == ConversationKind.BargeIn && _earlyStart != opening.Session)
        {
            _host.Log($"Codeword: barge-in, own voice while {opening.Session} speaks: interrupting the speech output.");
            _host.InterruptSpeech(opening.Session);
        }
        var reason = opening.Kind == ConversationKind.BargeIn ? CodewordTargetReason.BargeIn : CodewordTargetReason.FollowUp;
        var detail = opening.Kind == ConversationKind.BargeIn
            ? $"talked into the speech output of {opening.Session}, no codeword"
            : $"answer within the follow-up window of {opening.Session} ({opening.Remaining.TotalSeconds:F0} s left), no codeword";
        var started = _machine.StartWithoutCodeword(piece.Start, piece.End, opening.Session, text, reason, detail);
        BeginRecording(piece, withCodeword: false);
        Dispatch(started);
    }

    private void BeginRecording(SpeechPiece piece, bool withCodeword)
    {
        _startedWithCodeword = withCodeword;
        _recordedSpeech.Add(piece.Samples);
        _closingWordFromUnsureVoice = false;
        // speak-state.json from before this recording opens no further window.
        _consumedUntilUtc = _host.UtcNow;
        _window = null;
    }

    // While speech goes on (recording, or the follow-up window open): every StepSeconds the last
    // WindowSeconds are checked for the user's voice, so the pill reacts before the segment ends.
    // In the follow-up window the pill switches to the recording only once a window is the user's;
    // until then the bars twitch grey and the countdown stays.
    private void CheckVoiceLive()
    {
        var watching = _machine.Phase == CodewordPhase.Recording || _window is { Kind: ConversationKind.FollowUp or ConversationKind.BargeIn };
        if (!watching) return;
        var step = (long)(VoiceRegions.StepSeconds * AudioClip.SampleRate);
        var spoken = _segmenter.Position - _speechOnset;
        if (_segmenter.Position - _lastLiveCheck < step || spoken < AudioClip.SampleRate) return;
        _lastLiveCheck = _segmenter.Position;
        var length = (int)Math.Min(spoken + (long)(0.3 * AudioClip.SampleRate), (long)(VoiceRegions.WindowSeconds * AudioClip.SampleRate));
        double similarity;
        try
        {
            similarity = VoiceMatch.Cosine(_options.VoiceEmbedding, _embedder.Embed(_segmenter.Recent(length)));
        }
        catch (InvalidOperationException)
        {
            // Too little audio for a check yet; the next step tries again.
            return;
        }
        var seconds = length / (double)AudioClip.SampleRate;
        var bargeIn = _machine.Phase == CodewordPhase.Idle && _window is { Kind: ConversationKind.BargeIn };
        var own = bargeIn
            ? Conversation.IsBargeIn(similarity, _previousLiveSimilarity)
            : similarity >= (_machine.Phase == CodewordPhase.Recording
                ? VoiceMatch.RequiredWhileRecording(_options.VoiceThreshold, seconds)
                : VoiceMatch.RequiredSimilarity(_options.VoiceThreshold, seconds));
        _previousLiveSimilarity = similarity;
        _liveOwn = own;
        _host.SegmentJudged(own);
        if (own && _machine.Phase == CodewordPhase.Idle && _window is { Kind: ConversationKind.FollowUp or ConversationKind.BargeIn } window && _provisionalSince is null)
        {
            // The user's voice is confirmed: the start tone and the pill now, not at the segment's
            // end – a late tone sounded like "only now it begins" although the speech was being
            // recorded already. The recording itself starts with the segment's end.
            _provisionalSince = _host.UtcNow;
            _earlyStart = window.Session;
            _earlyStartSimilarity = similarity;
            // The recording reaches back to just before the window that heard the user (pre-roll).
            _earlyStartSample = _segmenter.Position - length - (long)(0.3 * AudioClip.SampleRate);
            if (window.Kind == ConversationKind.BargeIn)
            {
                _host.Log($"Codeword: barge-in, own voice while {window.Session} speaks (live similarity {similarity:F2}): interrupting the speech output.");
                _host.InterruptSpeech(window.Session);
            }
            else
            {
                _host.Log($"Codeword: own voice heard in the follow-up window of {window.Session} (live similarity {similarity:F2}), shown as recording.");
            }
            _host.Starting(window.Session);
            _host.Indicate(CodewordIndicator.Recording(window.Session));
        }
    }

    // Provisional speech in the follow-up window ended: its time does not count against the window,
    // and when no recording started (another voice, too short) the pill shows the window again.
    private void EndProvisional()
    {
        if (_provisionalSince is not { } since) return;
        _provisionalSince = null;
        _windowBonus += _host.UtcNow - since;
        if (_machine.Phase != CodewordPhase.Idle) return;
        _restoreWindowIndicator = true;
    }

    // The conversation state now; readable is false when speak-state.json could not be read.
    private ConversationOpening? CurrentOpening(out bool readable)
    {
        SpeakStatus? status;
        try
        {
            status = _host.ReadSpeakStatus();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Logged once per kind of failure; the codeword keeps working without the conversation.
            var message = $"{ex.GetType().Name}: {ex.Message}";
            if (message != _speakStateError) _host.LogError($"Codeword: speak-state.json not readable ({message}); conversation without codeword is off until it is.");
            _speakStateError = message;
            readable = false;
            return null;
        }
        _speakStateError = null;
        readable = true;
        if (status?.UpdatedUtc != _bonusFor)
        {
            // A new report of claude-speak opens a new window without the old pauses.
            _bonusFor = status?.UpdatedUtc;
            _windowBonus = TimeSpan.Zero;
        }
        // Time spent speaking (also the speech going on now) does not count against the window.
        var paused = _windowBonus + (_provisionalSince is { } since ? _host.UtcNow - since : TimeSpan.Zero);
        return Conversation.Evaluate(status, _host.UtcNow, _options.FollowUpWindow + paused, _consumedUntilUtc);
    }

    // While idle, twice a second: opens and closes the follow-up window in the log and on the pill.
    private void WatchConversation()
    {
        if (_machine.Phase != CodewordPhase.Idle)
        {
            _restoreWindowIndicator = false;
            return;
        }
        // While speech is being checked the pill shows the recording, not the window's clock.
        if (_provisionalSince is not null) return;
        var now = _segmenter.PositionSeconds;
        if (!_restoreWindowIndicator && now - _lastConversationCheck < 0.5) return;
        _lastConversationCheck = now;
        var opening = CurrentOpening(out var readable);
        if (!readable) return;
        var previous = _window;
        _window = opening;
        if (_restoreWindowIndicator)
        {
            _restoreWindowIndicator = false;
            // Back from the provisional recording: the window with the time it had left, or nothing.
            if (opening is { Kind: ConversationKind.FollowUp } back)
            {
                _host.Log($"Codeword: no recording from that speech; follow-up window of {back.Session} goes on ({back.Remaining.TotalSeconds:F0} s left).");
                _host.Indicate(CodewordIndicator.Listening(back.Session, back.Remaining, _options.FollowUpWindow));
                return;
            }
            _host.Indicate(CodewordIndicatorState.Hidden);
        }
        if (opening is not null && (previous is null || previous.Kind != opening.Kind || previous.StatusUpdatedUtc != opening.StatusUpdatedUtc || previous.Session != opening.Session))
        {
            if (opening.Kind == ConversationKind.BargeIn)
            {
                _host.Log($"Codeword: {opening.Session} speaks; own voice will interrupt it (barge-in).");
                _host.Indicate(CodewordIndicatorState.Hidden);
            }
            else
            {
                _host.Log($"Codeword: follow-up window open for {opening.Session} ({opening.Remaining.TotalSeconds:F0} s), own voice records without codeword.");
                _host.Indicate(CodewordIndicator.Listening(opening.Session, opening.Remaining, _options.FollowUpWindow));
            }
        }
        else if (opening is null && previous is not null)
        {
            _host.Log($"Codeword: conversation window for {previous.Session} closed.");
            if (previous.Kind == ConversationKind.FollowUp) _host.Indicate(CodewordIndicatorState.Hidden);
        }
    }

    private void HandleRecording(SpeechPiece piece, double similarity)
    {
        // Every segment that may hold the closing word is recognized, see VoiceMatch.
        string? text = null;
        if (VoiceMatch.NeedsRecognitionWhileRecording(similarity) && !TryTranscribe(piece.Samples, isDictation: false, out text)) return;
        var use = VoiceMatch.ForRecording(similarity, piece.Seconds, _options.VoiceThreshold, text);
        var closing = CodewordParser.SplitClosingWord(text).Word;
        // Only the closing word itself or a close last word is logged (for tuning), never other dictation.
        var closingNote = text is null ? "not recognized"
            : closing != ClosingWord.None ? $"closing word recognized: yes ({closing}, heard \"{LastWord(text)}\")"
            : $"closing word recognized: no{(CodewordParser.DescribeClosingNearMiss(text) is { } near ? "; " + near : "")}";
        _host.Log($"Codeword: segment {piece.Start:F1}-{piece.End:F1} s: {closingNote}, use: {use}.");
        switch (use)
        {
            case RecordingSegmentUse.Whole:
                _recordedSpeech.Add(piece.Samples);
                _closingWordFromUnsureVoice = false;
                Dispatch(_machine.OnRecordingSegment(piece.Start, piece.End, true, text));
                break;
            case RecordingSegmentUse.ClosingWordOnly:
                // The words before it may be someone else's: only the end counts, not its audio either.
                _closingWordFromUnsureVoice = true;
                Dispatch(_machine.OnRecordingSegment(piece.Start, piece.End, true, closing == ClosingWord.Send ? "Over" : "Abbrechen"));
                break;
            default:
                Dispatch(_machine.OnRecordingSegment(piece.Start, piece.End, false, null));
                break;
        }
    }
    private bool TryTranscribe(float[] samples, bool isDictation, out string text)
    {
        try
        {
            // A short segment cut close by the voice activity detector is checked for speech once
            // more before recognition; silence around it lets that check see it as speech too.
            text = _host.Transcribe(isDictation ? samples : Padded(samples), isDictation, _machine.Phase == CodewordPhase.Recording ? _machine.Session : null);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            text = "";
            var running = _machine.Phase == CodewordPhase.Recording;
            if (running)
            {
                // Sending a dictation with a hole in it could change its meaning: throw it all away.
                _machine.Abort();
                _recordedSpeech.Clear();
            }
            _host.Failed($"Spracherkennung fehlgeschlagen{(running ? ", Aufnahme verworfen" : "")}: {ex.Message}");
            return false;
        }
    }

    private static string LastWord(string text) =>
        HintEchoGuard.Words(text) is { Count: > 0 } words ? words[^1] : "";

    private float[] Padded(float[] samples)
    {
        var pad = (int)(_options.SegmentPaddingSeconds * AudioClip.SampleRate);
        var padded = new float[samples.Length + 2 * pad];
        Array.Copy(samples, 0, padded, pad, samples.Length);
        return padded;
    }

    private void Dispatch(CodewordAction action)
    {
        switch (action)
        {
            case CodewordAction.Started started:
                var announced = _earlyStart == started.Session;
                _earlyStart = null;
                _host.Log($"Codeword: recognized, recording for session {started.Session} (reason: {started.Reason}; {started.Detail}); "
                    + $"closing word in this first segment: {(_machine.PendingClosingWord == ClosingWord.None ? "no" : $"yes ({_machine.PendingClosingWord}), waiting for silence")}.");
                _host.Started(started.Session, toneAlreadyPlayed: announced);
                break;
            case CodewordAction.NoTarget noTarget:
                _host.Rejected($"Codewort erkannt, aber keine Ziel-Session: {noTarget.Detail}.");
                break;
            case CodewordAction.SegmentTaken taken:
                _segmentsTaken++;
                _host.Log($"Codeword: segment taken into the recording{(taken.PendingClosingWord == ClosingWord.None ? "" : $", ends with closing word ({taken.PendingClosingWord}), waiting for silence")}.");
                break;
            case CodewordAction.SegmentDropped:
                _host.Log("Codeword: segment of another voice left out of the recording.");
                break;
            case CodewordAction.Send send:
                SendRecording(send);
                break;
            case CodewordAction.Cancelled cancelled:
                _recordedSpeech.Clear();
                _host.Log($"Codeword: recording for session {cancelled.Session} ended without sending: {cancelled.Reason}.");
                _host.Cancelled(cancelled.Session, cancelled.Reason);
                break;
        }
    }

    private void SendRecording(CodewordAction.Send send)
    {
        var gap = new float[(int)(_options.JoinGapSeconds * AudioClip.SampleRate)];
        var joined = new List<float>(gap);
        foreach (var speech in _recordedSpeech)
        {
            joined.AddRange(speech);
            joined.AddRange(gap);
        }
        _recordedSpeech.Clear();

        string? joint;
        try
        {
            joint = _host.Transcribe(joined.ToArray(), isDictation: true, send.Session);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The segment texts are complete already; the joint recognition only polishes them.
            _host.LogError($"Codeword: joint recognition failed ({ex.GetType().Name}: {ex.Message}), sending the text of the single segments.");
            joint = null;
        }
        var (text, fromJoint) = CodewordStateMachine.ChooseText(send.Session, joint, send.Text, jointHasClosingWord: !_closingWordFromUnsureVoice,
            startedWithCodeword: _startedWithCodeword);
        _closingWordFromUnsureVoice = false;
        _host.Log($"Codeword: \"Over\" recognized, sending {HintEchoGuard.Words(text).Count} words to session {send.Session} (text from {(fromJoint ? "the joint recognition" : "the single segments")}).");
        _host.Send(send.Session, text);
    }

    /// <summary>Disposes the segmenter and the embedder it was given.</summary>
    public void Dispose()
    {
        _segmenter.Dispose();
        _embedder.Dispose();
    }
}
