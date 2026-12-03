using NAudio.Dsp;

namespace Blitztext.Speech;

/// <summary>
/// NEIF-Anpassung: resamples a running mono stream to 16 kHz piece by piece (WDL resampler from
/// NAudio), without the edges that converting each piece on its own would leave.
/// </summary>
public sealed class StreamResampler
{
    private readonly WdlResampler? _resampler;
    private float[] _output = new float[4096];

    public StreamResampler(int fromRate)
    {
        if (fromRate <= 0) throw new ArgumentOutOfRangeException(nameof(fromRate), fromRate, "Abtastrate muss positiv sein.");
        FromRate = fromRate;
        if (fromRate == AudioClip.SampleRate) return;
        _resampler = new WdlResampler();
        _resampler.SetMode(true, 2, false);
        _resampler.SetFilterParms();
        _resampler.SetFeedMode(true);
        _resampler.SetRates(fromRate, AudioClip.SampleRate);
    }

    public int FromRate { get; }

    /// <summary>The 16 kHz samples for the next <paramref name="input"/>; may hold back a few for the filter.</summary>
    public float[] Process(float[] input)
    {
        if (_resampler is null || input.Length == 0) return input;
        var needed = (int)((long)input.Length * AudioClip.SampleRate / FromRate) + 64;
        if (_output.Length < needed) _output = new float[needed * 2];
        var count = _resampler.ResamplePrepare(input.Length, 1, out var inBuffer, out var inOffset);
        Array.Copy(input, 0, inBuffer, inOffset, Math.Min(count, input.Length));
        var produced = _resampler.ResampleOut(_output, 0, Math.Min(count, input.Length), _output.Length, 1);
        return _output.AsSpan(0, produced).ToArray();
    }
}
