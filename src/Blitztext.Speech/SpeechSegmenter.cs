using SherpaOnnx;

namespace Blitztext.Speech;

/// <summary>NEIF-Anpassung: one stretch of speech in a stream, with its place in stream samples.</summary>
public sealed record SpeechPiece(long StartSample, float[] Samples)
{
    public double Start => StartSample / (double)AudioClip.SampleRate;
    public double End => (StartSample + Samples.Length) / (double)AudioClip.SampleRate;
    public double Seconds => Samples.Length / (double)AudioClip.SampleRate;
}

/// <summary>
/// NEIF-Anpassung: cuts a running 16 kHz mono stream into speech segments with Silero VAD
/// (sherpa-onnx, CPU). A segment ends after <c>minSilenceSeconds</c> without speech, or after
/// <c>maxSpeechSeconds</c>. Feeding it costs well under a millisecond per 100 ms of audio.
/// Not thread-safe.
/// </summary>
public sealed class SpeechSegmenter : IDisposable
{
    private const int WindowSize = 512;
    private readonly VadModelConfig _config;
    private readonly float _bufferSeconds;
    private VoiceActivityDetector _detector;
    // Stream sample where the detector's own count (reset with it) starts.
    private long _base;
    // The last audio of the stream, so segments can reach a little further than the detector cuts them.
    private readonly float[] _history;
    private readonly int _preRoll;
    private readonly int _postRoll;
    private bool _disposed;

    /// <param name="bufferSeconds">Audio the detector keeps; it grows by itself, but says so on the console.</param>
    /// <param name="preRollSeconds">Audio before the detected start that belongs to a segment: Silero starts
    /// late on soft onsets ("Abbrechen" came out as "brechen" without it).</param>
    /// <param name="postRollSeconds">Audio after the detected end that belongs to a segment.</param>
    public SpeechSegmenter(string modelPath, float minSilenceSeconds = 0.5F, float maxSpeechSeconds = 20F, float bufferSeconds = 60F,
        double preRollSeconds = 0.3, double postRollSeconds = 0.15)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException($"Silero VAD fehlt: {modelPath}", modelPath);
        var config = new VadModelConfig();
        config.SileroVad.Model = modelPath;
        config.SileroVad.Threshold = 0.5F;
        config.SileroVad.MinSilenceDuration = minSilenceSeconds;
        config.SileroVad.MinSpeechDuration = (float)SileroSpeechDetector.MinimumSpeechSeconds;
        config.SileroVad.MaxSpeechDuration = maxSpeechSeconds;
        config.SileroVad.WindowSize = WindowSize;
        config.SampleRate = AudioClip.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        config.Debug = 0;
        _config = config;
        _bufferSeconds = Math.Max(bufferSeconds, maxSpeechSeconds + 10);
        _detector = new VoiceActivityDetector(config, _bufferSeconds);
        _preRoll = (int)(preRollSeconds * AudioClip.SampleRate);
        _postRoll = (int)(postRollSeconds * AudioClip.SampleRate);
        _history = new float[(int)((maxSpeechSeconds + 5) * AudioClip.SampleRate) + _preRoll + _postRoll];
    }

    /// <summary>Samples fed so far, across resets: the stream's clock.</summary>
    public long Position { get; private set; }

    public double PositionSeconds => Position / (double)AudioClip.SampleRate;

    /// <summary>True while speech goes on that has not ended as a segment yet.</summary>
    public bool SpeechOngoing => _detector.IsSpeechDetected();

    /// <summary>Feeds samples and returns the segments that ended with them.</summary>
    public IReadOnlyList<SpeechPiece> Accept(float[] samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length == 0) return [];
        _detector.AcceptWaveform(samples);
        Remember(samples);
        return Take();
    }

    /// <summary>Ends a segment still open, e.g. at the end of a file.</summary>
    public IReadOnlyList<SpeechPiece> Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _detector.Flush();
        return Take();
    }

    /// <summary>Forgets open speech; the clock goes on.</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // A new detector rather than its Reset: segment starts then surely count from here.
        _detector.Dispose();
        _detector = new VoiceActivityDetector(_config, _bufferSeconds);
        _base = Position;
    }

    private List<SpeechPiece> Take()
    {
        var pieces = new List<SpeechPiece>();
        while (!_detector.IsEmpty())
        {
            var segment = _detector.Front();
            // Flush can hand out an empty segment at the end of sherpa-onnx's buffer; it holds no speech.
            if (segment.Samples.Length > 0) pieces.Add(Widened(_base + segment.Start, segment.Samples));
            _detector.Pop();
        }
        return pieces;
    }

    private void Remember(float[] samples)
    {
        foreach (var sample in samples)
        {
            _history[Position % _history.Length] = sample;
            Position++;
        }
    }

    // The segment with pre- and post-roll from the history, as far as it reaches; else as detected.
    private SpeechPiece Widened(long start, float[] samples)
    {
        var from = Math.Max(Math.Max(start - _preRoll, _base), Position - _history.Length);
        var to = Math.Min(start + samples.Length + _postRoll, Position);
        if (from > start || to < start + samples.Length) return new SpeechPiece(start, samples);
        var widened = new float[to - from];
        for (var i = 0; i < widened.Length; i++) widened[i] = _history[(from + i) % _history.Length];
        return new SpeechPiece(from, widened);
    }

    /// <summary>The last <paramref name="count"/> samples of the stream (fewer when the stream or its memory is shorter).</summary>
    public float[] Recent(int count)
    {
        count = (int)Math.Min(Math.Min(count, Position), _history.Length);
        var recent = new float[count];
        for (var i = 0; i < count; i++) recent[i] = _history[(Position - count + i) % _history.Length];
        return recent;
    }
    /// <summary>Only the speech of <paramref name="samples"/>, pauses and noise removed.</summary>
    public static float[] SpeechOnly(float[] samples, string modelPath)
    {
        using var segmenter = new SpeechSegmenter(modelPath, minSilenceSeconds: 0.3F, maxSpeechSeconds: 20F,
            bufferSeconds: samples.Length / (float)AudioClip.SampleRate + 10, preRollSeconds: 0, postRollSeconds: 0);
        var speech = new List<float>(samples.Length);
        const int chunk = WindowSize * 32;
        for (var start = 0; start < samples.Length; start += chunk)
        {
            var length = Math.Min(chunk, samples.Length - start);
            foreach (var piece in segmenter.Accept(samples.AsSpan(start, length).ToArray())) speech.AddRange(piece.Samples);
        }
        foreach (var piece in segmenter.Flush()) speech.AddRange(piece.Samples);
        return speech.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detector.Dispose();
    }
}
