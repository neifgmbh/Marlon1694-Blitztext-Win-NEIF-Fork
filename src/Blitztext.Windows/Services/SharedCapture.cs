using System.Runtime.InteropServices;
using Blitztext.Speech;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Blitztext.Windows.Services;

/// <summary>
/// NEIF-Anpassung: a second, independent capture stream of the microphone in WASAPI shared mode,
/// for the codeword mode and voice enrollment. Windows mixes shared streams, so the dictation's
/// own stream (<see cref="Microphone"/>) keeps working unchanged next to it. Delivers 16 kHz mono
/// on the capture thread; the receiver must return quickly.
/// </summary>
public sealed class SharedCapture : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private readonly StreamResampler _resampler;
    private readonly WaveFormat _format;
    private readonly Action<float[]> _onSamples;
    private int _stopped;

    private SharedCapture(MMDevice device, Action<float[]> onSamples, Action<Exception?> onStopped)
    {
        _device = device;
        DeviceName = device.FriendlyName;
        _onSamples = onSamples;
        _capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 100)
        {
            ShareMode = AudioClientShareMode.Shared,
        };
        _format = _capture.WaveFormat;
        _resampler = new StreamResampler(_format.SampleRate);
        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) =>
        {
            Interlocked.Exchange(ref _stopped, 1);
            onStopped(e.Exception);
        };
    }

    public string DeviceName { get; }

    /// <summary>
    /// Opens the microphone (<paramref name="deviceId"/>, or the Windows default when empty) and
    /// starts capturing. <paramref name="onStopped"/> gets the error when the device fails, null
    /// when stopped on purpose. Throws when the device cannot be opened.
    /// </summary>
    public static SharedCapture Start(string? deviceId, Action<float[]> onSamples, Action<Exception?> onStopped)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = PickDevice(enumerator, deviceId)
            ?? throw new InvalidOperationException("Kein Mikrofon gefunden. Bitte ein Mikrofon anschließen oder in Windows aktivieren.");
        var capture = new SharedCapture(device, onSamples, onStopped);
        try
        {
            capture._capture.StartRecording();
        }
        catch
        {
            capture.Dispose();
            throw;
        }
        return capture;
    }

    private static MMDevice? PickDevice(MMDeviceEnumerator enumerator, string? deviceId)
    {
        if (!string.IsNullOrEmpty(deviceId))
        {
            try
            {
                var device = enumerator.GetDevice(deviceId);
                if (device.State == DeviceState.Active) return device;
                device.Dispose();
                Log.Info("Codeword: the chosen microphone is not active, using the Windows default.");
            }
            catch (COMException ex)
            {
                // Same fallback as the dictation: an unplugged microphone gives way to the default.
                Log.Info($"Codeword: the chosen microphone is not available ({ex.Message}), using the Windows default.");
            }
        }
        return enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
            : null;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        var mono = Microphone.ToMono(e.Buffer.AsSpan(0, e.BytesRecorded), _format);
        var samples = _resampler.Process(mono);
        if (samples.Length > 0) _onSamples(samples);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            try
            {
                _capture.StopRecording();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                Log.Info($"Codeword: stopping the microphone stream: {ex.GetType().Name}: {ex.Message}");
            }
        }
        _capture.Dispose();
        _device.Dispose();
    }
}
