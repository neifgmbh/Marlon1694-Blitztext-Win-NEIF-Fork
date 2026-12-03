using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: short signal tones of the codeword mode on the default sound output.

public enum CodewordTone
{
    /// <summary>The codeword was understood, the recording runs: one short, high, bright blip pair.</summary>
    Started,
    /// <summary>The dictation went to the session: three rising notes.</summary>
    Sent,
    /// <summary>The recording was thrown away (closing word or timeout): two falling notes.</summary>
    Cancelled,
    /// <summary>Something went wrong (no target session, delivery failed): low, rough and long, falling.</summary>
    Error,
}

/// <summary>Plays the tones of <see cref="CodewordTone"/>, short and at moderate volume. Start (short, high)
/// and error (long, low, falling) must not be mistaken for each other: in the first live test they were.</summary>
public static class CodewordTones
{
    private const float Volume = 0.18F;

    public static void Play(CodewordTone tone)
    {
        var notes = tone switch
        {
            CodewordTone.Started => new[] { (1318.0, 0.05), (0, 0.02), (1760.0, 0.07) },
            CodewordTone.Sent => [(660.0, 0.07), (0, 0.02), (880.0, 0.07), (0, 0.02), (1175.0, 0.14)],
            CodewordTone.Cancelled => [(660.0, 0.1), (0, 0.03), (440.0, 0.16)],
            _ => [(330.0, 0.22), (262.0, 0.22), (196.0, 0.36)],
        };
        // Playback runs on its own; the caller (the listener thread) does not wait for it.
        _ = Task.Run(() => PlayNotes(notes, tone));
    }

    private static float[] Render((double Frequency, double Seconds)[] notes, bool square, int sampleRate)
    {
        var all = new List<float>();
        foreach (var (frequency, seconds) in notes)
        {
            var count = (int)(seconds * sampleRate);
            // 8 ms fade in and out, so no note clicks.
            var fade = Math.Min(count / 2, sampleRate * 8 / 1000);
            for (var i = 0; i < count; i++)
            {
                if (frequency == 0)
                {
                    all.Add(0);
                    continue;
                }
                var phase = 2 * Math.PI * frequency * i / sampleRate;
                // The error tone gets odd harmonics, so it sounds rough next to the clean ones.
                var value = square ? Math.Sin(phase) + Math.Sin(3 * phase) / 3 + Math.Sin(5 * phase) / 5 : Math.Sin(phase);
                var envelope = Math.Min(1.0, Math.Min(i, count - 1 - i) / (double)Math.Max(1, fade));
                all.Add((float)(value * envelope * Volume));
            }
        }
        all.AddRange(new float[sampleRate / 20]);
        return all.ToArray();
    }

    private static void PlayNotes((double Frequency, double Seconds)[] notes, CodewordTone tone)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            // The shared-mode mix format always plays without conversion.
            var mix = device.AudioClient.MixFormat;
            var samples = Render(notes, tone == CodewordTone.Error, mix.SampleRate);
            using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
            using var done = new ManualResetEventSlim(false);
            Exception? failure = null;
            output.PlaybackStopped += (_, e) =>
            {
                failure = e.Exception;
                done.Set();
            };
            output.Init(new SamplesProvider(samples, mix.SampleRate, mix.Channels));
            output.Play();
            if (!done.Wait(TimeSpan.FromSeconds(3))) Log.Error($"Codeword: tone {tone} did not finish playing in time.");
            if (failure is not null) Log.Error($"Codeword: tone {tone} failed: {failure.GetType().Name}: {failure.Message}");
        }
        catch (Exception ex)
        {
            Log.Error($"Codeword: could not play tone {tone}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Mono samples, copied to every channel.</summary>
    private sealed class SamplesProvider(float[] samples, int sampleRate, int channels) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            var frames = Math.Min(count / channels, samples.Length - _position);
            for (var frame = 0; frame < frames; frame++)
            {
                for (var channel = 0; channel < channels; channel++) buffer[offset + frame * channels + channel] = samples[_position + frame];
            }
            _position += frames;
            return frames * channels;
        }
    }
}
