using System.Globalization;
using System.Text;
using SherpaOnnx;

namespace Blitztext.Speech;

// NEIF-Anpassung: guards against text invented on silence. Models that take a prompt (Qwen3-ASR,
// Whisper on the graphics card) tend to write out their terms and context, or a made-up URL, when
// a recording holds no speech. Silero VAD checks for speech before recognition, and
// HintEchoGuard drops a transcript that only repeats the prompt.

/// <summary>
/// NEIF-Anpassung: Silero VAD through sherpa-onnx on the CPU. Tells how many seconds of a
/// recording are speech; a few milliseconds of work for a dictation.
/// </summary>
public sealed class SileroSpeechDetector : IDisposable
{
    private const int SampleRate = 16_000;
    // One window of the model; sherpa-onnx feeds it 512 samples at a time.
    private const int WindowSize = 512;

    /// <summary>Less speech than this and the recording counts as silent.</summary>
    public const double MinimumSpeechSeconds = 0.25;

    private readonly VoiceActivityDetector _detector;
    private readonly object _lock = new();
    private bool _disposed;

    public SileroSpeechDetector(string modelPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException($"Silero VAD fehlt: {modelPath}", modelPath);
        var config = new VadModelConfig();
        config.SileroVad.Model = modelPath;
        // Silero's own defaults, except that a long dictation stays one segment for a while.
        config.SileroVad.Threshold = 0.5F;
        config.SileroVad.MinSilenceDuration = 0.5F;
        config.SileroVad.MinSpeechDuration = (float)MinimumSpeechSeconds;
        config.SileroVad.MaxSpeechDuration = 30F;
        config.SileroVad.WindowSize = WindowSize;
        config.SampleRate = SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        config.Debug = 0;
        // The detector keeps the samples of its segments; room for the longest segment and more.
        _detector = new VoiceActivityDetector(config, bufferSizeInSeconds: 60);
    }

    /// <summary>Seconds of speech in 16 kHz mono <paramref name="samples"/>.</summary>
    public double SpeechSeconds(float[] samples)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _detector.Reset();
            long speechSamples = 0;
            var chunk = new float[WindowSize * 32];
            for (var start = 0; start < samples.Length; start += chunk.Length)
            {
                var length = Math.Min(chunk.Length, samples.Length - start);
                if (length != chunk.Length) chunk = new float[length];
                Array.Copy(samples, start, chunk, 0, length);
                _detector.AcceptWaveform(chunk);
                speechSamples += TakeSegments();
            }
            _detector.Flush();
            speechSamples += TakeSegments();
            _detector.Reset();
            return speechSamples / (double)SampleRate;
        }
    }

    private long TakeSegments()
    {
        long samples = 0;
        while (!_detector.IsEmpty())
        {
            samples += _detector.Front().Samples.Length;
            _detector.Pop();
        }
        return samples;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _detector.Dispose();
        }
    }
}

/// <summary>
/// NEIF-Anpassung: recognizes a transcript that is essentially the prompt read back, i.e. the
/// user's term list or context text, which Qwen3-ASR writes on silence or noise. A dictation that
/// merely uses some of the terms keeps its own words around them and passes.
/// </summary>
public static class HintEchoGuard
{
    /// <summary>A copied run must be at least this many words to count as read from the prompt.</summary>
    public const int MinimumRunWords = 3;

    /// <summary>Share of the transcript's words that come from copied runs or terms.</summary>
    public const double EchoShare = 0.8;

    /// <summary>A transcript made only of terms needs this many different ones to count as a list.</summary>
    public const int MinimumListedTerms = 4;

    /// <summary>
    /// NEIF-Anpassung: a run copied from the conversation needs this many words. A short answer reuses
    /// the conversation's words naturally ("Das Over kommt nicht an."); a read-out sentence of the
    /// assistant is much longer.
    /// </summary>
    public const int MinimumConversationRunWords = 6;

    /// <summary>
    /// True when the words of <paramref name="text"/> come almost all from the prompt: either as
    /// runs of at least <see cref="MinimumRunWords"/> words in the order of the term list or the
    /// context, or as a bare list of at least <see cref="MinimumListedTerms"/> terms.
    /// </summary>
    public static bool IsEcho(string text, SpeechHints? hints)
    {
        if (hints is null) return false;
        var words = Words(text);
        if (words.Count == 0) return false;

        var terms = hints.DistinctTerms();
        var termWords = terms.SelectMany(Words).ToList();
        var contextWords = Words(hints.Context);
        var conversationWords = Words(hints.Conversation);
        if (termWords.Count == 0 && contextWords.Count == 0 && conversationWords.Count == 0) return false;

        var copied = CopiedWords(words, [termWords, contextWords], MinimumRunWords);
        if (copied >= MinimumRunWords && copied >= words.Count * EchoShare) return true;

        var fromConversation = CopiedWords(words, [conversationWords], MinimumConversationRunWords);
        if (fromConversation >= MinimumConversationRunWords && fromConversation >= words.Count * EchoShare) return true;

        // A list in another order: nearly every word is a term, and there are several terms.
        var termSet = new HashSet<string>(termWords, StringComparer.Ordinal);
        var fromTerms = words.Count(termSet.Contains);
        if (fromTerms < words.Count * EchoShare) return false;
        var listed = terms.Count(term => ContainsRun(words, Words(term)));
        return listed >= MinimumListedTerms;
    }

    // Counts the transcript's words covered by runs of at least minimumRun words that also
    // appear, in the same order, in one of the sources. Greedy, longest run first at each word.
    private static int CopiedWords(List<string> words, List<string>[] sources, int minimumRun)
    {
        var covered = 0;
        var index = 0;
        while (index < words.Count)
        {
            var longest = 0;
            foreach (var source in sources)
            {
                for (var start = 0; start < source.Count; start++)
                {
                    var length = 0;
                    while (index + length < words.Count && start + length < source.Count
                        && words[index + length] == source[start + length])
                    {
                        length++;
                    }
                    longest = Math.Max(longest, length);
                }
            }
            if (longest >= minimumRun)
            {
                covered += longest;
                index += longest;
            }
            else
            {
                index++;
            }
        }
        return covered;
    }

    private static bool ContainsRun(List<string> words, List<string> run)
    {
        if (run.Count == 0) return false;
        for (var start = 0; start + run.Count <= words.Count; start++)
        {
            var match = true;
            for (var i = 0; i < run.Count && match; i++) match = words[start + i] == run[i];
            if (match) return true;
        }
        return false;
    }

    /// <summary>Lower-case words: letters and digits, everything else separates.</summary>
    public static List<string> Words(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) return words;
        var current = new StringBuilder();
        foreach (var character in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(char.ToLower(character, CultureInfo.InvariantCulture));
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }
}
