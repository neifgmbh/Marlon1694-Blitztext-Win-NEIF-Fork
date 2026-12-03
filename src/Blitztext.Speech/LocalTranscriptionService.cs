using Blitztext.Core.Text;

namespace Blitztext.Speech;

public sealed class LocalTranscriptionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Runs the selected local model. Loads it once and keeps it ready; a second dictation during
/// a slow load waits for that load instead of starting another one.
/// </summary>
public sealed class LocalTranscriptionService(ModelStore store) : IDisposable
{
    /// <summary>The model heard nothing it could write down, e.g. noise or a short tap of the shortcut.</summary>
    public const string NoTextMessage = "Das lokale Modell hat keinen Text erkannt.";

    public const string SlowPreparationMessage =
        "Sprachmodell wird vorbereitet. Beim ersten Mal dauert das einen Moment, bitte Blitztext nicht beenden.";

    private readonly object _lock = new();
    private ISpeechEngine? _engine;
    private string? _engineModelId;
    private Task<ISpeechEngine>? _loadTask;
    private string? _loadTaskModelId;
    // NEIF-Anpassung: the speech check, loaded on first use.
    private SileroSpeechDetector? _speechDetector;
    private bool _speechCheckMissingLogged;

    public ModelStore Store => store;

    /// <summary>NEIF-Anpassung: receives engine notes such as a GPU fallback; never dictated text.</summary>
    public Action<string>? Log { get; set; }

    public bool IsReady(string modelId)
    {
        lock (_lock) return _engine is not null && _engineModelId == modelId;
    }

    public Task PrepareAsync(string modelId) => EngineAsync(modelId);

    /// <summary>Unloads the model, e.g. before it is deleted.</summary>
    public void Unload()
    {
        lock (_lock)
        {
            _engine?.Dispose();
            _engine = null;
            _engineModelId = null;
            // NEIF-Anpassung
            _speechDetector?.Dispose();
            _speechDetector = null;
        }
    }

    /// <summary>
    /// Transcribes and calls <paramref name="onSlowPreparation"/> once if the model is still not
    /// ready after <paramref name="slowAfter"/>, so a first load does not look like a hang.
    /// </summary>
    public async Task<string> TranscribeAsync(
        float[] samples,
        string modelId,
        Action? onSlowPreparation = null,
        TimeSpan? slowAfter = null,
        CancellationToken cancellationToken = default,
        SpeechHints? hints = null,
        bool keepRecording = true)
    {
        // NEIF-Anpassung: optional copy of the audio (written before anything can discard it) and of the result,
        // as test data for comparing and adapting speech models on real dictations. The codeword mode's
        // checks of single speech segments are not dictations and pass keepRecording: false.
        var keepPath = keepRecording && KeepRecordingsDirectory is { } dir
            ? Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{modelId}.wav")
            : null;
        if (keepPath != null) SaveRecording(samples, keepPath);
        try
        {
            var text = await TranscribeCoreAsync(samples, modelId, onSlowPreparation, slowAfter, cancellationToken, hints);
            if (keepPath != null) SaveTranscript(keepPath, text);
            return text;
        }
        catch (Exception ex) when (keepPath != null)
        {
            SaveTranscript(keepPath, $"(kein Text: {ex.GetType().Name}: {ex.Message})");
            throw;
        }
    }

    /// <summary>NEIF-Anpassung: folder that keeps every dictation as a 16 kHz mono WAV plus its transcript; null keeps nothing.</summary>
    public string? KeepRecordingsDirectory { get; set; }

    // NEIF-Anpassung
    private void SaveTranscript(string wavPath, string text)
    {
        var path = Path.ChangeExtension(wavPath, ".txt");
        try
        {
            File.WriteAllText(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only test data: the dictation itself goes on, the failure is logged.
            Log?.Invoke($"Could not keep the transcript as {path}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // NEIF-Anpassung
    private void SaveRecording(float[] samples, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);
            const int rate = 16_000;
            var dataBytes = samples.Length * 2;
            writer.Write("RIFF"u8); writer.Write(36 + dataBytes); writer.Write("WAVE"u8);
            writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
            writer.Write("data"u8); writer.Write(dataBytes);
            foreach (var s in samples) writer.Write((short)Math.Clamp(s * 32767f, -32768f, 32767f));
            Log?.Invoke($"Kept the recording as {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a diagnostic copy: the dictation itself goes on, the failure is logged.
            Log?.Invoke($"Could not keep the recording as {path}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<string> TranscribeCoreAsync(
        float[] samples,
        string modelId,
        Action? onSlowPreparation,
        TimeSpan? slowAfter,
        CancellationToken cancellationToken,
        SpeechHints? hints)
    {
        using var watcherCancel = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            await Task.Delay(slowAfter ?? TimeSpan.FromSeconds(8), watcherCancel.Token);
            if (!IsReady(modelId)) onSlowPreparation?.Invoke();
        }, watcherCancel.Token);

        try
        {
            var engine = await EngineAsync(modelId);
            // NEIF-Anpassung: no speech, no recognition; a model with a prompt would invent text.
            if (!await ContainsSpeechAsync(samples, cancellationToken)) throw new LocalTranscriptionException(NoTextMessage);
            // NEIF-Anpassung: engines that take a prompt get the user's terms and context.
            var text = engine is IHintedSpeechEngine hinted
                ? await hinted.TranscribeAsync(samples, hints, cancellationToken)
                : await engine.TranscribeAsync(samples, cancellationToken);
            text = HallucinationFilter.RemovingTrailingCredits(text);
            // NEIF-Anpassung: a transcript that only reads back the prompt is not dictation.
            if (engine is IHintedSpeechEngine && HintEchoGuard.IsEcho(text, hints))
            {
                Log?.Invoke($"Speech check: the transcript ({HintEchoGuard.Words(text).Count} words) only repeats the terms or context of the prompt, discarded.");
                throw new LocalTranscriptionException(NoTextMessage);
            }
            if (text.Length == 0) throw new LocalTranscriptionException(NoTextMessage);
            return text;
        }
        finally
        {
            watcherCancel.Cancel();
            try { await watcher; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// NEIF-Anpassung: Silero VAD decides whether the recording holds speech. Without the VAD
    /// installed the check is skipped and logged once; models that need it list it as a
    /// companion, so they never get here without it.
    /// </summary>
    private async Task<bool> ContainsSpeechAsync(float[] samples, CancellationToken cancellationToken)
    {
        var vad = LocalModelCatalog.SileroVad;
        SileroSpeechDetector detector;
        lock (_lock)
        {
            if (_speechDetector is null)
            {
                if (!store.IsInstalled(vad))
                {
                    if (!_speechCheckMissingLogged) Log?.Invoke("Speech check: Silero VAD is not installed, recordings go to the model unchecked.");
                    _speechCheckMissingLogged = true;
                    return true;
                }
                try
                {
                    _speechDetector = new SileroSpeechDetector(store.PathOf(vad, vad.Files[0].Name));
                }
                catch (Exception ex)
                {
                    throw new LocalTranscriptionException($"Die Sprachprüfung (Silero VAD) konnte nicht geladen werden: {ex.Message}", ex);
                }
            }
            detector = _speechDetector;
        }
        var seconds = await Task.Run(() => detector.SpeechSeconds(samples), cancellationToken);
        if (seconds >= SileroSpeechDetector.MinimumSpeechSeconds) return true;
        Log?.Invoke($"Speech check: Silero VAD found {seconds:F2} s of speech in {samples.Length / 16_000.0:F1} s of audio, nothing transcribed.");
        return false;
    }

    private Task<ISpeechEngine> EngineAsync(string modelId)
    {
        lock (_lock)
        {
            if (_engine is not null && _engineModelId == modelId) return Task.FromResult(_engine);
            if (_loadTask is not null && _loadTaskModelId == modelId) return _loadTask;

            var model = LocalModelCatalog.Find(modelId);
            if (model is null || !store.IsInstalled(model))
            {
                throw new LocalTranscriptionException(
                    $"Lokales Sprachmodell fehlt: {model?.DisplayName ?? modelId}. Bitte in den Einstellungen laden.");
            }

            var task = Task.Run(() => Load(model));
            _loadTask = task;
            _loadTaskModelId = modelId;
            return Finish(task, modelId);
        }
    }

    private async Task<ISpeechEngine> Finish(Task<ISpeechEngine> task, string modelId)
    {
        try
        {
            var engine = await task;
            lock (_lock)
            {
                if (_engine is not null && !ReferenceEquals(_engine, engine)) _engine.Dispose();
                _engine = engine;
                _engineModelId = modelId;
                return engine;
            }
        }
        finally
        {
            lock (_lock)
            {
                if (_loadTaskModelId == modelId)
                {
                    _loadTask = null;
                    _loadTaskModelId = null;
                }
            }
        }
    }

    private ISpeechEngine Load(LocalModelInfo model)
    {
        try
        {
            return model.Engine switch
            {
                SpeechEngineKind.Parakeet => new ParakeetEngine(store),
                // NEIF-Anpassung
                SpeechEngineKind.WhisperGpu => new WhisperEngine(store.PathOf(model, model.Files[0].Name), useGpu: true, Log),
                SpeechEngineKind.QwenAsrGpu => new QwenAsrEngine(store.PathOf(model, model.Files[0].Name), Log),
                SpeechEngineKind.SileroVad or SpeechEngineKind.SpeakerEmbedding => throw new LocalTranscriptionException($"{model.DisplayName} ist kein Diktiermodell."),
                _ => new WhisperEngine(store.PathOf(model, model.Files[0].Name)),
            };
        }
        catch (Exception ex) when (ex is not LocalTranscriptionException)
        {
            throw new LocalTranscriptionException($"{model.DisplayName} konnte nicht geladen werden: {ex.Message}", ex);
        }
    }

    public void Dispose() => Unload();
}
