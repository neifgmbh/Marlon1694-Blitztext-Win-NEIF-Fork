namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: voice filter of the codeword mode, the decision part (no model here).

/// <summary>
/// Decides whether a speech segment is the enrolled user's voice, from the cosine similarity of
/// two speaker embeddings. Short segments give noisier embeddings, so below
/// <see cref="ShortSegmentSeconds"/> the bar is lowered by <see cref="ShortSegmentAllowance"/>.
///
/// Measured with ERes2Net (VoxCeleb), 30 s of the user's dictations enrolled, against nine other
/// dictations of the user (one with a YouTube video as loud as the voice behind it) and 18
/// synthetic voices (9 Qwen-TTS, 9 Kyutai): the user's speech segments as the listener cuts them
/// (1.9 to 6.5 s) scored 0.54 to 0.80, 1 s pieces mostly 0.4 to 0.67 (down to 0.19 with the video).
/// The other voices scored at most 0.24 on whole sentences and 0.32 on 1 s pieces. Two synthetic
/// voices compared with each other came up to 0.48, though: voices can be closer than these
/// numbers suggest, so the default sits in the middle of the gap, and "Streng" is for rooms full
/// of similar voices.
///
/// While a recording runs, the bar is lower by <see cref="RecordingAllowance"/>: right after the
/// codeword the user is known to be speaking, so a segment is far more likely theirs than while
/// idle, and a rejected sentence silently goes missing from the dictation. The lower bar (0.35 by
/// default) still lies above the other voices' whole sentences (at most 0.24) and holds the user's
/// sentences with a loud video behind them (from 0.29 on 1.5 s pieces, mostly above 0.35). In the
/// first live test two of the user's own segments failed the idle bar during a recording (0.33 and
/// 0.23), one of them his "Over".
///
/// A closing word ("Over", about half a second) is too short for a reliable embedding: the user's
/// own 0.6 s pieces went down to 0.02. So while recording every segment reaching
/// <see cref="ClosingWordMinimumSimilarity"/> is recognized; when it ends with a closing word that
/// ends the recording, and its other words count only when the segment passed the voice check
/// (see <see cref="ForRecording"/>). The nine Kyutai voices' "Over" stayed below that (at most 0.07).
/// </summary>
public static class VoiceMatch
{
    /// <summary>Default for the setting: segments of 1.2 s and more need this similarity.</summary>
    public const double DefaultThreshold = 0.45;

    public const double MinThreshold = 0.2;
    public const double MaxThreshold = 0.9;

    /// <summary>Segments shorter than this (e.g. a lone "Over") get the lower bar.</summary>
    public const double ShortSegmentSeconds = 1.2;

    /// <summary>How much lower the bar is for short segments.</summary>
    public const double ShortSegmentAllowance = 0.10;

    /// <summary>A segment is checked for a closing word from this similarity on, see the class comment.</summary>
    public const double ClosingWordMinimumSimilarity = 0.10;

    /// <summary>How much lower the bar is while a recording runs, see the class comment.</summary>
    public const double RecordingAllowance = 0.10;

    /// <summary>Cosine similarity of two embeddings of the same length; 0 when either is all zeros.</summary>
    public static double Cosine(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != b.Count) throw new ArgumentException($"Embeddings differ in length: {a.Count} and {b.Count}.");
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        return normA == 0 || normB == 0 ? 0 : dot / Math.Sqrt(normA * normB);
    }

    /// <summary>The similarity a segment of <paramref name="seconds"/> needs.</summary>
    public static double RequiredSimilarity(double threshold, double seconds) =>
        seconds < ShortSegmentSeconds ? threshold - ShortSegmentAllowance : threshold;

    /// <summary>True when a segment of <paramref name="seconds"/> with this similarity is the user.</summary>
    public static bool IsOwnVoice(double similarity, double seconds, double threshold) =>
        similarity >= RequiredSimilarity(threshold, seconds);

    /// <summary>The similarity a segment of <paramref name="seconds"/> needs while a recording runs.</summary>
    public static double RequiredWhileRecording(double threshold, double seconds) =>
        RequiredSimilarity(threshold - RecordingAllowance, seconds);

    /// <summary>While recording: whether a segment must be recognized before <see cref="ForRecording"/> can decide.</summary>
    public static bool NeedsRecognitionWhileRecording(double similarity) => similarity >= ClosingWordMinimumSimilarity;

    /// <summary>
    /// While recording: how a segment counts, from its similarity and (when recognized) its text.
    /// <see cref="RecordingSegmentUse.Whole"/> for the user's voice; <see cref="RecordingSegmentUse.ClosingWordOnly"/>
    /// when the voice check failed but the text ends with a closing word: only the end counts.
    /// </summary>
    public static RecordingSegmentUse ForRecording(double similarity, double seconds, double threshold, string? text)
    {
        if (similarity >= RequiredWhileRecording(threshold, seconds)) return RecordingSegmentUse.Whole;
        if (!NeedsRecognitionWhileRecording(similarity)) return RecordingSegmentUse.Drop;
        return CodewordParser.SplitClosingWord(text).Word == ClosingWord.None ? RecordingSegmentUse.Drop : RecordingSegmentUse.ClosingWordOnly;
    }

    /// <summary>The configured threshold, or the default when it is outside the usable range.</summary>
    public static double ValidThreshold(double configured) =>
        configured is >= MinThreshold and <= MaxThreshold ? configured : DefaultThreshold;
}

/// <summary>How a segment counts in a running recording, see <see cref="VoiceMatch.ForRecording"/>.</summary>
public enum RecordingSegmentUse
{
    /// <summary>Another voice: left out.</summary>
    Drop,
    /// <summary>The user's voice: the whole text is dictation.</summary>
    Whole,
    /// <summary>Voice unsure, but it ends with a closing word: only that counts, the words before it are left out.</summary>
    ClosingWordOnly,
}
/// <summary>A stretch of a speech segment and whether it is the user's voice.</summary>
public sealed record VoiceRegion(double Start, double End, bool Own, double Similarity);

/// <summary>
/// NEIF-Anpassung: splits a long speech segment where the voice changes. A video that talks without
/// pauses gives segments of many seconds; when the user speaks before or after it inside the same
/// segment, the segment as a whole scores low and his words would be lost. Windows of
/// <see cref="WindowSeconds"/> every <see cref="StepSeconds"/> are checked one by one instead.
///
/// Measured with the user's enrolled voice (1.5 s windows): alone 0.33 or more in 90 % (median
/// 0.57); another voice alone at most 0.27. Talking at the same time, the mix fell to a median of
/// 0.18 (other voice as loud), 0.23 (half as loud) and 0.30 (a quarter as loud): the voice cannot
/// be told apart then, so only stretches where the user speaks on his own are recovered.
/// </summary>
public static class VoiceRegions
{
    public const double WindowSeconds = 1.5;
    public const double StepSeconds = 0.5;

    /// <summary>Only segments at least this long are split.</summary>
    public const double MinSplitSeconds = 2.5;

    /// <summary>
    /// A whole segment below this similarity is not looked at window by window: another voice
    /// alone scored a median of 0.12 on 6 s, a mix with the user mostly more. Saves the CPU while a
    /// video plays.
    /// </summary>
    public const double MixedFloor = 0.15;

    /// <summary>A segment that passes as a whole is only split off a stretch of another voice at least this long.</summary>
    public const double MinOtherSeconds = 1.0;

    /// <summary>Own stretches are widened by this much on both sides, so no word is cut at their edge.</summary>
    public const double Margin = 0.25;

    /// <summary>Start offsets (seconds from the segment start) of the windows for a segment this long.</summary>
    public static IReadOnlyList<double> WindowStarts(double seconds)
    {
        var starts = new List<double>();
        if (seconds < WindowSeconds) return starts;
        for (var start = 0.0; start + WindowSeconds <= seconds + 1e-9; start += StepSeconds) starts.Add(start);
        // The end of the segment gets a window of its own.
        if (seconds - (starts[^1] + WindowSeconds) > 1e-9) starts.Add(seconds - WindowSeconds);
        return starts;
    }

    /// <summary>
    /// The segment from <paramref name="start"/> to <paramref name="end"/> as alternating stretches:
    /// own where windows reach <paramref name="required"/> (widened by <see cref="Margin"/>), other
    /// elsewhere. Without an own window the result is one stretch of another voice.
    /// </summary>
    public static IReadOnlyList<VoiceRegion> Split(double start, double end, IReadOnlyList<(double Start, double End, double Similarity)> windows, double required)
    {
        var own = windows.Where(w => w.Similarity >= required)
            .Select(w => (Start: Math.Max(start, w.Start - Margin), End: Math.Min(end, w.End + Margin), w.Similarity))
            .OrderBy(w => w.Start)
            .ToList();
        var merged = new List<(double Start, double End, double Similarity)>();
        foreach (var window in own)
        {
            if (merged.Count > 0 && window.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, window.End), Math.Max(merged[^1].Similarity, window.Similarity));
            }
            else
            {
                merged.Add(window);
            }
        }
        var regions = new List<VoiceRegion>();
        var at = start;
        foreach (var region in merged)
        {
            if (region.Start > at) regions.Add(new VoiceRegion(at, region.Start, false, MaxOther(windows, at, region.Start, required)));
            regions.Add(new VoiceRegion(region.Start, region.End, true, region.Similarity));
            at = region.End;
        }
        if (end > at) regions.Add(new VoiceRegion(at, end, false, MaxOther(windows, at, end, required)));
        return regions;
    }

    private static double MaxOther(IReadOnlyList<(double Start, double End, double Similarity)> windows, double from, double to, double required) =>
        windows.Where(w => w.Similarity < required && w.End > from && w.Start < to).Select(w => w.Similarity).DefaultIfEmpty(0).Max();
}