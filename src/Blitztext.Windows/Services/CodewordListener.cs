using System.Collections.Concurrent;
using System.Diagnostics;
using Blitztext.Core.Codeword;
using Blitztext.Speech;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: codeword mode. With the setting on, the microphone stays open and Blitztext
// listens locally for "Computer <session>"; what follows up to "Over" goes to that Claude Code
// session. Only the enrolled voice counts.

/// <summary>What the listener needs from the app.</summary>
public sealed record CodewordListenerSetup
{
    public required string MicrophoneDeviceId { get; init; }
    public required string VadModelPath { get; init; }
    public required string SpeakerModelPath { get; init; }
    public required VoiceProfile Voice { get; init; }
    public required double VoiceThreshold { get; init; }
    /// <summary>After claude-speak finished, own speech records without codeword for this long.</summary>
    public required TimeSpan FollowUpWindow { get; init; }
    public required ClaudeInjectClient Inject { get; init; }
    /// <summary>Recognizes speech with the selected model; empty when no text was heard.</summary>
    public required Func<float[], bool, string?, string> Transcribe { get; init; }
    /// <summary>True while a dictation with the shortcut records; the listener then pauses.</summary>
    public required Func<bool> IsDictating { get; init; }
}

/// <summary>
/// Runs the codeword mode: its own shared-mode microphone stream, a worker thread that feeds
/// <see cref="CodewordPipeline"/>, tones, the hold of claude-speak and the delivery through
/// claude-inject. A dictation with the shortcut wins: while it records, the listener drops its
/// audio and a running codeword recording is thrown away.
/// </summary>
public sealed class CodewordListener : IDisposable, ICodewordHost
{
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(5);
    private const int MaxQueuedChunks = 600;

    private readonly CodewordListenerSetup _setup;
    private readonly CodewordPipeline _pipeline;
    private readonly BlockingCollection<float[]> _queue = new(new ConcurrentQueue<float[]>());
    private readonly Thread _worker;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _captureLock = new();
    private SharedCapture? _capture;
    private bool _paused;
    private int _droppedChunks;
    private bool _disposed;

    private CodewordListener(CodewordListenerSetup setup, CodewordPipeline pipeline)
    {
        _setup = setup;
        _pipeline = pipeline;
        _worker = new Thread(Work) { IsBackground = true, Name = "Blitztext codeword" };
    }

    /// <summary>Text for the settings: what the listener does right now.</summary>
    public string Status { get; private set; } = "Startet …";

    /// <summary>Raised on the worker or capture thread when <see cref="Status"/> changes.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Raised on the worker thread with what the recording pill should show.</summary>
    public event Action<CodewordIndicatorState>? Indicated;

    public void Indicate(CodewordIndicatorState state) => Indicated?.Invoke(state);

    public SpeakStatus? ReadSpeakStatus() => ClaudeSpeakState.Read();

    public void InterruptSpeech(string session) => ClaudeSpeakState.RequestInterrupt(session);

    public DateTime UtcNow => DateTime.UtcNow;

    // Live speech for the pill, written on the worker thread, read by the pill's timer.
    private volatile bool _speechOngoing;
    private float _level;
    // 0 = no verdict yet, 1 = own voice, 2 = other voice.
    private int _lastVerdict;

    public void Activity(bool speechOngoing, float level)
    {
        // A new stretch of speech has no verdict yet.
        if (speechOngoing && !_speechOngoing) Volatile.Write(ref _lastVerdict, 0);
        _speechOngoing = speechOngoing;
        Volatile.Write(ref _level, speechOngoing ? level : level * 0.3F);
    }

    public void SegmentJudged(bool ownVoice) => Volatile.Write(ref _lastVerdict, ownVoice ? 1 : 2);

    /// <summary>Input level 0…1 for the pill's bars (damped outside speech).</summary>
    public float Level => Volatile.Read(ref _level);

    /// <summary>Colour of the pill's bars.</summary>
    public CodewordVoiceTone VoiceTone => CodewordVoice.Tone(_speechOngoing, Volatile.Read(ref _lastVerdict) switch { 1 => true, 2 => false, _ => null });

    /// <summary>Loads the models and opens the microphone; throws with a message for the user when it cannot.</summary>
    public static CodewordListener Start(CodewordListenerSetup setup)
    {
        var embedder = new SpeakerEmbedder(setup.SpeakerModelPath);
        SpeechSegmenter? segmenter = null;
        CodewordPipeline pipeline;
        var host = new HostRelay();
        try
        {
            // At most 4 s per segment: a video that talks without pauses would otherwise give
            // segments of many seconds, decided only at their end (see VoiceRegions).
            segmenter = new SpeechSegmenter(setup.VadModelPath, maxSpeechSeconds: 4F);
            pipeline = new CodewordPipeline(segmenter, embedder, new CodewordPipelineOptions
            {
                VoiceEmbedding = setup.Voice.Embedding,
                VoiceThreshold = VoiceMatch.ValidThreshold(setup.VoiceThreshold),
                FollowUpWindow = setup.FollowUpWindow,
            }, host);
        }
        catch
        {
            segmenter?.Dispose();
            embedder.Dispose();
            throw;
        }
        // From here the listener owns the pipeline, and the pipeline the models.
        var listener = new CodewordListener(setup, pipeline);
        host.Target = listener;
        listener._worker.Start();
        try
        {
            listener.OpenCapture();
        }
        catch
        {
            listener.Dispose();
            throw;
        }
        Log.Info($"Codeword: listening (voice threshold {VoiceMatch.ValidThreshold(setup.VoiceThreshold):F2}, voice enrolled {setup.Voice.CreatedUtc:yyyy-MM-dd} from {setup.Voice.SpeechSeconds:F0} s).");
        return listener;
    }

    private void OpenCapture()
    {
        lock (_captureLock)
        {
            if (_disposed) return;
            _capture?.Dispose();
            _capture = null;
            _capture = SharedCapture.Start(_setup.MicrophoneDeviceId, Enqueue, OnCaptureStopped);
            Log.Info($"Codeword: microphone open: {_capture.DeviceName}");
            SetStatus("Lauscht auf „Computer …“.");
        }
    }

    private void Enqueue(float[] samples)
    {
        if (_queue.Count >= MaxQueuedChunks)
        {
            // Recognition fell far behind (e.g. a long model load): old audio is useless by now.
            if (_droppedChunks++ % 100 == 0) Log.Error($"Codeword: listener is behind, dropping audio ({_queue.Count} chunks queued).");
            return;
        }
        Add(samples);
    }

    private void Add(float[] samples)
    {
        try
        {
            _queue.Add(samples);
        }
        catch (InvalidOperationException) when (_queue.IsAddingCompleted)
        {
            // The listener is stopping; audio after that is not wanted.
        }
    }

    private void OnCaptureStopped(Exception? error)
    {
        if (error is null || _disposed) return;
        Log.Error($"Codeword: microphone stream failed: {error.GetType().Name}: {error.Message}. Retrying in {RestartDelay.TotalSeconds:F0} s.");
        SetStatus("Mikrofon ausgefallen, neuer Versuch …");
        Add([]);
        _ = Task.Delay(RestartDelay, _stop.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            try
            {
                OpenCapture();
            }
            catch (Exception ex)
            {
                Log.Error($"Codeword: microphone could not be opened again: {ex.GetType().Name}: {ex.Message}");
                SetStatus("Mikrofon nicht verfügbar: " + ex.Message);
                OnCaptureStopped(ex);
            }
        }, TaskScheduler.Default);
    }

    private void Work()
    {
        foreach (var samples in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (samples.Length == 0)
                {
                    // The stream broke off: what was heard does not continue.
                    _pipeline.Interrupt("the microphone stream broke off");
                    continue;
                }
                if (_setup.IsDictating())
                {
                    if (!_paused)
                    {
                        _paused = true;
                        _pipeline.Interrupt("a dictation with the shortcut started");
                        SetStatus("Pausiert während des Diktats.");
                    }
                    continue;
                }
                if (_paused)
                {
                    _paused = false;
                    SetStatus("Lauscht auf „Computer …“.");
                }
                _pipeline.Feed(samples);
            }
            catch (Exception ex)
            {
                // Any failure must end a running recording audibly instead of leaving it hanging.
                Log.Error($"Codeword: {ex.GetType().Name}: {ex.Message}");
                try
                {
                    _pipeline.Interrupt("of an error");
                }
                catch (Exception inner)
                {
                    Log.Error($"Codeword: resetting after the error failed too: {inner.GetType().Name}: {inner.Message}");
                }
                ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
                CodewordTones.Play(CodewordTone.Error);
                Indicate(CodewordIndicator.Error("Fehler, verworfen"));
                SetStatus("Fehler: " + ex.Message);
            }
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    // MARK: - ICodewordHost (worker thread)

    public string Transcribe(float[] samples, bool isDictation, string? session) => _setup.Transcribe(samples, isDictation, session);

    public CodewordSessions Sessions() => ClaudeSessionDirectory.Read();

    public string? TriggerBlockedReason()
    {
        // Own speech output must not start a recording: while claude-speak plays (process running
        // and not held), the codeword is not looked for.
        var processes = Process.GetProcessesByName("claude-speak");
        var speaking = processes.Length > 0;
        foreach (var process in processes) process.Dispose();
        return speaking && !ClaudeSpeakHold.IsHeld ? "claude-speak is speaking" : null;
    }

    void ICodewordHost.Log(string message) => Log.Info(message);

    void ICodewordHost.LogError(string message) => Log.Error(message);

    public void Started(string session, bool toneAlreadyPlayed)
    {
        ClaudeSpeakHold.Hold(ClaudeSpeakHold.Codeword);
        if (!toneAlreadyPlayed) CodewordTones.Play(CodewordTone.Started);
        SetStatus($"Aufnahme für {session} – „Over“ sendet, „Abbrechen“ verwirft.");
    }

    public void Starting(string session)
    {
        ClaudeSpeakHold.Hold(ClaudeSpeakHold.Codeword);
        CodewordTones.Play(CodewordTone.Started);
    }

    public void StartWithdrawn(string session)
    {
        ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
        SetStatus($"Kein Diktat für {session}: die Stimme war am Ende doch nicht deine.");
    }

    public void Send(string session, string text)
    {
        ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
        try
        {
            var result = _setup.Inject.Send(session, text);
            Log.Info($"Codeword: claude-inject for session {session} exited with code {result.ExitCode}{(result.Error.Length > 0 ? ": " + result.Error.Trim() : "")}");
            if (result.Succeeded)
            {
                CodewordTones.Play(CodewordTone.Sent);
                Indicate(CodewordIndicator.Sent(session));
                SetStatus($"An {session} gesendet. Lauscht auf „Computer …“.");
                return;
            }
            Log.Error($"Codeword: delivery to session {session} failed (exit code {result.ExitCode}).");
            SetStatus($"Zustellung an {session} fehlgeschlagen (Code {result.ExitCode}).");
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            Log.Error($"Codeword: delivery to session {session} failed: {ex.GetType().Name}: {ex.Message}");
            SetStatus($"Zustellung an {session} fehlgeschlagen: {ex.Message}");
        }
        CodewordTones.Play(CodewordTone.Error);
        Indicate(CodewordIndicator.Error("Zustellung fehlgeschlagen"));
    }

    public void Cancelled(string session, CodewordCancelReason reason)
    {
        ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
        // Thrown away for a dictation with the shortcut: no tone into that recording.
        if (reason != CodewordCancelReason.Aborted) CodewordTones.Play(CodewordTone.Cancelled);
        Indicate(CodewordIndicator.Cancelled(reason));
        SetStatus(reason switch
        {
            CodewordCancelReason.Timeout => $"Aufnahme für {session} nach 2 Minuten Stille verworfen.",
            CodewordCancelReason.Empty => $"Aufnahme für {session} war leer, nichts gesendet.",
            CodewordCancelReason.Aborted => $"Aufnahme für {session} verworfen.",
            _ => $"Aufnahme für {session} abgebrochen.",
        });
    }

    public void Rejected(string message)
    {
        Log.Error("Codeword: " + message);
        CodewordTones.Play(CodewordTone.Error);
        Indicate(CodewordIndicator.Error("Keine Ziel-Session"));
        SetStatus(message);
    }

    public void Failed(string message)
    {
        Log.Error("Codeword: " + message);
        ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
        CodewordTones.Play(CodewordTone.Error);
        Indicate(CodewordIndicator.Error("Fehler, verworfen"));
        SetStatus(message);
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed) return;
            _disposed = true;
            _capture?.Dispose();
            _capture = null;
        }
        _stop.Cancel();
        _queue.CompleteAdding();
        if (!_worker.Join(TimeSpan.FromSeconds(10))) Log.Error("Codeword: the listener did not stop within 10 s.");
        else _pipeline.Dispose();
        ClaudeSpeakHold.Release(ClaudeSpeakHold.Codeword);
        _stop.Dispose();
        Log.Info("Codeword: stopped listening.");
    }

    /// <summary>Lets the pipeline be built before the listener that hosts it.</summary>
    private sealed class HostRelay : ICodewordHost
    {
        public CodewordListener? Target { get; set; }
        private ICodewordHost T => Target ?? throw new InvalidOperationException("Codeword listener not ready.");
        public string Transcribe(float[] samples, bool isDictation, string? session) => T.Transcribe(samples, isDictation, session);
        public CodewordSessions Sessions() => T.Sessions();
        public string? TriggerBlockedReason() => T.TriggerBlockedReason();
        public void Log(string message) => T.Log(message);
        public void LogError(string message) => T.LogError(message);
        public void Started(string session, bool toneAlreadyPlayed) => T.Started(session, toneAlreadyPlayed);
        public void Starting(string session) => T.Starting(session);
        public void StartWithdrawn(string session) => T.StartWithdrawn(session);
        public void Send(string session, string text) => T.Send(session, text);
        public void Cancelled(string session, CodewordCancelReason reason) => T.Cancelled(session, reason);
        public void Rejected(string message) => T.Rejected(message);
        public void Failed(string message) => T.Failed(message);
        public void Indicate(CodewordIndicatorState state) => T.Indicate(state);
        public SpeakStatus? ReadSpeakStatus() => T.ReadSpeakStatus();
        public void InterruptSpeech(string session) => T.InterruptSpeech(session);
        public DateTime UtcNow => T.UtcNow;
        public void Activity(bool speechOngoing, float level) => T.Activity(speechOngoing, level);
        public void SegmentJudged(bool ownVoice) => T.SegmentJudged(ownVoice);
    }
}
