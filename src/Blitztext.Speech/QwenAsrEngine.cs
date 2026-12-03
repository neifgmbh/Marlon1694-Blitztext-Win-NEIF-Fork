namespace Blitztext.Speech;

/// <summary>
/// NEIF-Anpassung: Qwen3-ASR (an audio language model) through transcribe.cpp, on the graphics
/// card via Vulkan. It takes the user's terms as vocabulary and the context as prompt and wrote
/// nearly every technical term right in our measurements. Without a usable Vulkan device it runs
/// on the CPU and says so through the log. On silence it tends to repeat its terms and context,
/// which <see cref="LocalTranscriptionService"/> guards against before and after recognition.
/// </summary>
public sealed class QwenAsrEngine : ISpeechEngine, IHintedSpeechEngine
{
    private readonly string _modelPath;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IntPtr _model;
    private IntPtr _session;
    private bool _onCpu;

    public QwenAsrEngine(string modelPath, Action<string>? log)
    {
        _modelPath = modelPath;
        _log = log;
        TranscribeCppNative.EnsureLoaded(log);

        if (TranscribeCppNative.BackendAvailable(TranscribeCppNative.BackendVulkan))
        {
            var status = Open(TranscribeCppNative.BackendVulkan);
            if (status == TranscribeCppNative.StatusOk)
            {
                WarmUp();
                return;
            }
            if (status != TranscribeCppNative.StatusBackendError) throw LoadFailed(status);
            log?.Invoke($"Qwen GPU: Vulkan could not load the model ({TranscribeCppNative.StatusText(status)}), running on the CPU.");
        }
        else
        {
            log?.Invoke("Qwen GPU: no Vulkan device available, running on the CPU.");
        }
        OpenOnCpu();
    }

    // The first run builds the Vulkan pipelines; until the graphics driver has cached them (the
    // first start of a new version) that took over 20 s in our measurements, later runs 0.2 s.
    // One run on a short silent clip while the model is prepared keeps that out of the first
    // dictation. Its text is thrown away.
    private void WarmUp()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var status = TranscribeCppNative.Run(_session, new float[16_000 * 3], language: null, [], prompt: null, out _);
        if (status != TranscribeCppNative.StatusOk)
        {
            // The constructor fails, so nobody will call Dispose for the loaded model.
            Close();
            throw new InvalidOperationException($"transcribe.cpp: Probelauf fehlgeschlagen: {TranscribeCppNative.StatusText(status)}");
        }
        _log?.Invoke($"Qwen GPU: warm-up run took {watch.Elapsed.TotalSeconds:F1} s.");
    }

    private int Open(int backend)
    {
        var status = TranscribeCppNative.LoadModel(_modelPath, backend, out var model);
        if (status != TranscribeCppNative.StatusOk) return status;
        status = TranscribeCppNative.CreateSession(model, out var session);
        if (status != TranscribeCppNative.StatusOk)
        {
            TranscribeCppNative.FreeModel(model);
            return status;
        }
        _model = model;
        _session = session;
        _onCpu = backend == TranscribeCppNative.BackendCpu;
        _log?.Invoke($"Qwen: model on {TranscribeCppNative.ModelBackend(model)} {TranscribeCppNative.ModelDeviceDescription(model)}".TrimEnd());
        return status;
    }

    private void OpenOnCpu()
    {
        var status = Open(TranscribeCppNative.BackendCpu);
        if (status != TranscribeCppNative.StatusOk) throw LoadFailed(status);
    }

    private static InvalidOperationException LoadFailed(int status) =>
        new($"transcribe.cpp konnte das Modell nicht laden: {TranscribeCppNative.StatusText(status)}");

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) =>
        TranscribeAsync(samples, hints: null, cancellationToken);

    public async Task<string> TranscribeAsync(float[] samples, SpeechHints? hints, CancellationToken cancellationToken)
    {
        if (samples.Length == 0) return "";
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => Run(samples, hints ?? SpeechHints.None), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Inside the gate only: a session runs one transcription at a time.
    private string Run(float[] samples, SpeechHints hints)
    {
        var language = string.IsNullOrWhiteSpace(hints.Language) || hints.Language.Trim() == "auto" ? null : hints.Language.Trim();
        var terms = TranscribeCppNative.ModelSupports(_model, TranscribeCppNative.FeatureVocabulary)
            ? hints.DistinctTerms()
            : [];
        var context = TranscribeCppNative.ModelSupports(_model, TranscribeCppNative.FeatureContextPrompt)
            ? hints.Context.Trim()
            : "";

        var status = TranscribeCppNative.Run(_session, samples, language, terms, context, out var text);
        if (status == TranscribeCppNative.StatusBackendError && !_onCpu)
        {
            // The C API documents a backend error as recoverable: reload on the CPU and retry once.
            _log?.Invoke($"Qwen GPU: {TranscribeCppNative.StatusText(status)} during recognition, reloading on the CPU.");
            Close();
            OpenOnCpu();
            status = TranscribeCppNative.Run(_session, samples, language, terms, context, out text);
        }
        if (status != TranscribeCppNative.StatusOk)
        {
            throw new LocalTranscriptionException($"Qwen3-ASR konnte nicht erkennen: {TranscribeCppNative.StatusText(status)}");
        }
        return text.Trim();
    }

    private void Close()
    {
        TranscribeCppNative.FreeSession(_session);
        _session = IntPtr.Zero;
        TranscribeCppNative.FreeModel(_model);
        _model = IntPtr.Zero;
    }

    public void Dispose()
    {
        // Waits for a running transcription: the native session must not be freed under it.
        _gate.Wait();
        try
        {
            Close();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
