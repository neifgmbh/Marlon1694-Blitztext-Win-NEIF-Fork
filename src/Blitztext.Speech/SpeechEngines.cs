using System.Text;
using Blitztext.Core.Text;
using SherpaOnnx;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace Blitztext.Speech;

/// <summary>A loaded speech model: 16 kHz mono samples in, text out.</summary>
public interface ISpeechEngine : IDisposable
{
    Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken);
}

/// <summary>
/// Parakeet TDT 0.6B v3 through sherpa-onnx on the CPU: fast, 25 European languages, detects
/// the language itself. Long recordings are cut at quiet moments into pieces of at most half a
/// minute, the length the model handles best.
/// </summary>
public sealed class ParakeetEngine : ISpeechEngine
{
    private const int SampleRate = 16_000;
    private const int MaxChunkSeconds = 30;
    private readonly OfflineRecognizer _recognizer;
    private readonly object _lock = new();

    public ParakeetEngine(ModelStore store)
    {
        var model = LocalModelCatalog.Parakeet;
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = SampleRate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = store.PathOf(model, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = store.PathOf(model, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = store.PathOf(model, "joiner.int8.onnx");
        config.ModelConfig.Tokens = store.PathOf(model, "tokens.txt");
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        _recognizer = new OfflineRecognizer(config);
    }

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) => Task.Run(() =>
    {
        var parts = new List<string>();
        foreach (var (start, length) in AudioChunker.Chunks(samples, SampleRate, MaxChunkSeconds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = new float[length];
            Array.Copy(samples, start, chunk, 0, length);
            string text;
            lock (_lock)
            {
                using var stream = _recognizer.CreateStream();
                stream.AcceptWaveform(SampleRate, chunk);
                _recognizer.Decode(stream);
                text = stream.Result.Text;
            }
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text.Trim());
        }
        return string.Join(' ', parts);
    }, cancellationToken);

    public void Dispose() => _recognizer.Dispose();
}

/// <summary>
/// OpenAI Whisper through whisper.cpp. No fixed language: Whisper follows a given language
/// strictly and turns English speech into German, so it detects the language per dictation.
/// Text Whisper is known to invent on silence is dropped.
/// </summary>
public sealed class WhisperEngine : ISpeechEngine, IHintedSpeechEngine
{
    // NEIF-Anpassung: the native library is loaded once per process, by the first factory.
    private static readonly object RuntimeLock = new();
    private static bool _runtimeChosen;

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor? _processor;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // NEIF-Anpassung: GPU engine with a prompt from the user's terms.
    private readonly bool _useGpu;
    private readonly Action<string>? _log;
    private WhisperProcessor? _promptedProcessor;
    private string? _promptedKey;

    public WhisperEngine(string modelPath) : this(modelPath, useGpu: false, log: null)
    {
    }

    /// <summary>
    /// NEIF-Anpassung: <paramref name="useGpu"/> runs the model through the Vulkan runtime of
    /// whisper.cpp, which works with the normal graphics driver (no CUDA toolkit). Without a
    /// usable Vulkan runtime it runs on the CPU and says so through <paramref name="log"/>.
    /// </summary>
    public WhisperEngine(string modelPath, bool useGpu, Action<string>? log)
    {
        _useGpu = useGpu;
        _log = log;
        ChooseRuntime(useGpu, log);

        var nativeLines = new List<string>();
        using (useGpu ? LogProvider.AddLogger((_, message) => { lock (nativeLines) nativeLines.Add(message?.Trim() ?? ""); }) : null)
        {
            // Flash attention cut the GPU latency by a fifth in our measurements.
            _factory = useGpu
                ? WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true, UseFlashAttention = true })
                : WhisperFactory.FromPath(modelPath);
        }
        if (useGpu)
        {
            // NEIF-Anpassung: the GPU engine builds its processor per prompt, see ProcessorFor.
            ReportGpu(nativeLines, log);
            return;
        }

        _processor = _factory.CreateBuilder()
            .WithLanguage("auto")
            .WithThreads(Math.Clamp(Environment.ProcessorCount - 1, 1, 8))
            .Build();
    }


    // NEIF-Anpassung: Vulkan first only when a GPU model is the first Whisper model of this run.
    // A CPU model keeps the plain CPU runtime as upstream; a GPU model loaded after it runs on
    // the CPU until Blitztext restarts, which the log says.
    private static void ChooseRuntime(bool useGpu, Action<string>? log)
    {
        lock (RuntimeLock)
        {
            if (!_runtimeChosen)
            {
                RuntimeOptions.RuntimeLibraryOrder = useGpu
                    ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]
                    : [RuntimeLibrary.Cpu];
                _runtimeChosen = true;
            }
            else if (useGpu && RuntimeOptions.LoadedLibrary is { } loaded && loaded != RuntimeLibrary.Vulkan)
            {
                log?.Invoke($"Whisper GPU: in this run whisper.cpp is already loaded with the {loaded} runtime; the GPU model runs on the CPU until Blitztext restarts.");
            }
        }
    }

    private static void ReportGpu(List<string> nativeLines, Action<string>? log)
    {
        if (log is null) return;
        var loaded = RuntimeOptions.LoadedLibrary;
        if (loaded != RuntimeLibrary.Vulkan)
        {
            log($"Whisper GPU: Vulkan runtime not available (loaded: {loaded?.ToString() ?? "none"}), running on the CPU.");
            return;
        }
        // whisper.cpp names the devices it found; used for the log only, never for a decision.
        string[] lines;
        lock (nativeLines) lines = nativeLines.ToArray();
        var devices = lines.Where(l => l.StartsWith("ggml_vulkan: ", StringComparison.Ordinal)).ToList();
        log(devices.Count > 0
            ? "Whisper GPU: Vulkan runtime loaded. " + string.Join(" ", devices)
            : "Whisper GPU: Vulkan runtime loaded, but whisper.cpp reported no Vulkan device; it runs on the CPU.");
    }

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) =>
        TranscribeAsync(samples, hints: null, cancellationToken);

    /// <summary>NEIF-Anpassung: with hints, the GPU engine uses their prompt and language.</summary>
    public async Task<string> TranscribeAsync(float[] samples, SpeechHints? hints, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var processor = ProcessorFor(hints);
            var text = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples, cancellationToken))
            {
                text.Append(segment.Text);
            }
            var result = text.ToString().Trim();
            if (HallucinationFilter.IsInvented(result, HallucinationFilter.VoicedSeconds(samples)))
            {
                return "";
            }
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // NEIF-Anpassung: a prompt is fixed per processor, so a changed prompt builds a new one.
    // Called inside the gate only.
    private WhisperProcessor ProcessorFor(SpeechHints? hints)
    {
        if (!_useGpu) return _processor!;
        hints ??= SpeechHints.None;
        var prompt = hints.WhisperPrompt();
        var language = string.IsNullOrWhiteSpace(hints.Language) ? "auto" : hints.Language.Trim();
        var key = language + "\n" + prompt;
        if (_promptedProcessor is not null && _promptedKey == key) return _promptedProcessor;

        _promptedProcessor?.Dispose();
        _promptedProcessor = null;
        var builder = _factory.CreateBuilder()
            .WithLanguage(language)
            .WithThreads(Math.Clamp(Environment.ProcessorCount - 1, 1, 8));
        if (prompt.Length > 0) builder = builder.WithPrompt(prompt);
        _promptedProcessor = builder.Build();
        _promptedKey = key;
        _log?.Invoke($"Whisper GPU: prompt with {hints.Terms.Count} terms, {prompt.Length} characters, language {language}.");
        return _promptedProcessor;
    }

    public void Dispose()
    {
        _promptedProcessor?.Dispose();
        _processor?.Dispose();
        _factory.Dispose();
        _gate.Dispose();
    }
}

/// <summary>NEIF-Anpassung: an engine that can use <see cref="SpeechHints"/>.</summary>
public interface IHintedSpeechEngine
{
    Task<string> TranscribeAsync(float[] samples, SpeechHints? hints, CancellationToken cancellationToken);
}

/// <summary>Cuts long audio at the quietest moment near each limit, so no word is split.</summary>
public static class AudioChunker
{
    public static IEnumerable<(int Start, int Length)> Chunks(float[] samples, int sampleRate, int maxSeconds)
    {
        var max = maxSeconds * sampleRate;
        var start = 0;
        while (samples.Length - start > max)
        {
            // Look for the quietest 100 ms window in the last third of the allowed length.
            var window = sampleRate / 10;
            var searchFrom = start + max * 2 / 3;
            var searchTo = start + max - window;
            var bestCut = start + max;
            var bestEnergy = double.MaxValue;
            for (var position = searchFrom; position <= searchTo; position += window / 2)
            {
                double energy = 0;
                for (var i = position; i < position + window; i++) energy += samples[i] * samples[i];
                if (energy < bestEnergy)
                {
                    bestEnergy = energy;
                    bestCut = position + window / 2;
                }
            }
            yield return (start, bestCut - start);
            start = bestCut;
        }
        if (samples.Length - start > 0) yield return (start, samples.Length - start);
    }
}
