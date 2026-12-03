using System.Text.Json;
using System.Text.Json.Serialization;
using SherpaOnnx;

namespace Blitztext.Speech;

// NEIF-Anpassung: voice filter of the codeword mode. A speaker embedding of the user, taken once
// from about half a minute of speech, is compared with each speech segment the listener hears.

/// <summary>
/// NEIF-Anpassung: speaker embeddings through sherpa-onnx on the CPU (model
/// <see cref="LocalModelCatalog.SpeakerEmbedding"/>). One call at a time.
/// </summary>
public sealed class SpeakerEmbedder : IDisposable
{
    private const int SampleRate = 16_000;
    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly object _lock = new();
    private bool _disposed;

    public SpeakerEmbedder(string modelPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException($"Modell für den Stimmfilter fehlt: {modelPath}", modelPath);
        var config = new SpeakerEmbeddingExtractorConfig
        {
            Model = modelPath,
            NumThreads = 2,
            Provider = "cpu",
            Debug = 0,
        };
        _extractor = new SpeakerEmbeddingExtractor(config);
    }

    public int Dimension => _extractor.Dim;

    /// <summary>The embedding of 16 kHz mono <paramref name="samples"/>; throws when they are too short for one.</summary>
    public float[] Embed(float[] samples)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var stream = _extractor.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            stream.InputFinished();
            if (!_extractor.IsReady(stream))
            {
                throw new InvalidOperationException($"Zu wenig Audio für den Stimmfilter ({samples.Length / (double)SampleRate:F2} s).");
            }
            return _extractor.Compute(stream);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _extractor.Dispose();
        }
    }
}

/// <summary>NEIF-Anpassung: the enrolled voice, stored as JSON next to the settings.</summary>
/// <param name="ModelId">The catalog id of the model that made <see cref="Embedding"/>; another model's embeddings do not compare.</param>
/// <param name="SpeechSeconds">Seconds of speech the embedding was taken from.</param>
public sealed record VoiceProfile(string ModelId, float[] Embedding, double SpeechSeconds, DateTime CreatedUtc)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Options));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The stored profile; null when there is none. Throws when the file is unreadable.</summary>
    public static VoiceProfile? Load(string path)
    {
        if (!File.Exists(path)) return null;
        VoiceProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize<VoiceProfile>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Die eingelernte Stimme ({path}) ist nicht lesbar: {ex.Message}", ex);
        }
        if (profile is null || string.IsNullOrWhiteSpace(profile.ModelId) || profile.Embedding is not { Length: > 0 })
        {
            throw new InvalidDataException($"Die eingelernte Stimme ({path}) ist unvollständig.");
        }
        return profile;
    }
}

/// <summary>NEIF-Anpassung: makes a <see cref="VoiceProfile"/> from a recording of the user.</summary>
public static class VoiceEnrollment
{
    /// <summary>How long the user is asked to speak.</summary>
    public static readonly TimeSpan RecordingLength = TimeSpan.FromSeconds(30);

    /// <summary>Less speech than this in the recording and the profile would be unreliable.</summary>
    public const double MinimumSpeechSeconds = 15;

    /// <summary>
    /// Keeps only the speech of <paramref name="recording"/> (Silero VAD) and takes one embedding
    /// of it. Throws with a message for the user when there is too little speech.
    /// </summary>
    public static VoiceProfile CreateProfile(float[] recording, string vadModelPath, SpeakerEmbedder embedder)
    {
        var speech = SpeechSegmenter.SpeechOnly(recording, vadModelPath);
        var seconds = speech.Length / (double)AudioClip.SampleRate;
        if (seconds < MinimumSpeechSeconds)
        {
            throw new InvalidOperationException(
                $"Zu wenig Sprache erkannt ({seconds:F0} s, mindestens {MinimumSpeechSeconds:F0} s nötig). Bitte nochmal und möglichst durchgehend sprechen.");
        }
        return new VoiceProfile(LocalModelCatalog.SpeakerEmbedding.Id, embedder.Embed(speech), seconds, DateTime.UtcNow);
    }
}
