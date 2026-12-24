using System.Runtime.InteropServices;
using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.Models;

namespace VoiceType.Uno.Services.Audio;

/// <summary>
/// Linux capture provider backed by the PulseAudio compatibility server used by
/// WSLg and by common PipeWire desktop setups.
/// </summary>
public sealed class PulseAudioSourceFactory : IAudioSourceFactory
{
    public IAudioSource Create(CaptureMode mode, int sampleRate) => mode switch
    {
        CaptureMode.Mic => new PulseAudioSource(sampleRate, null),
        CaptureMode.Loopback => new PulseAudioSource(sampleRate, "@DEFAULT_MONITOR@"),
        CaptureMode.Mix => new PulseMixAudioSource(sampleRate),
        _ => throw new InvalidOperationException($"Capture mode '{mode}' is not a live source.")
    };
}

internal sealed class PulseAudioSource : IAudioSource
{
    private readonly int _sampleRate;
    private readonly string? _device;

    public PulseAudioSource(int sampleRate, string? device)
    {
        _sampleRate = sampleRate;
        _device = device;
    }

    public int SourceSampleRate => _sampleRate;

    public void Start(ConcurrentQueueWrapper buffer, ManualResetEventSlim signal, CaptureState state)
    {
        using var stream = new PulseCaptureStream(_sampleRate, _device);
        while (state.IsRunning)
        {
            var samples = stream.Read();
            if (samples.Length == 0)
                continue;

            buffer.Enqueue(samples);
            signal.Set();
        }
    }

    /// <summary>
    /// Intentionally empty: the native stream is created, owned and freed by the capture
    /// thread inside <see cref="Start"/>, which returns only after the capture loop ends.
    /// The owner stops capture by clearing <c>state.IsRunning</c> and joining the thread
    /// (see <c>RecognitionService</c>); the stream is released before that join returns,
    /// bounded by one read period (~64 ms at 16 kHz / 1024 frames).
    /// </summary>
    public void Dispose()
    {
    }
}

internal sealed class PulseMixAudioSource : IAudioSource
{
    private readonly int _sampleRate;

    public PulseMixAudioSource(int sampleRate) => _sampleRate = sampleRate;

    public int SourceSampleRate => _sampleRate;

    public void Start(ConcurrentQueueWrapper buffer, ManualResetEventSlim signal, CaptureState state)
    {
        using var microphone = new PulseCaptureStream(_sampleRate, null);
        using var loopback = new PulseCaptureStream(_sampleRate, "@DEFAULT_MONITOR@");
        MixedCapture.Run(
            [("VoiceType microphone capture", microphone.Read), ("VoiceType loopback capture", loopback.Read)],
            _sampleRate, buffer, signal, state);
    }

    public void Dispose()
    {
    }
}

internal sealed class PulseCaptureStream : IDisposable
{
    private const int PaStreamRecord = 2;
    private const int PaSampleS16Le = 3;
    private const int FramesPerRead = 1024;

    private readonly byte[] _readBuffer = new byte[FramesPerRead * sizeof(short)];
    private nint _handle;

    public PulseCaptureStream(int sampleRate, string? device)
    {
        var sampleSpec = new PaSampleSpec
        {
            Format = PaSampleS16Le,
            Rate = checked((uint)sampleRate),
            Channels = 1
        };

        _handle = pa_simple_new(
            server: null,
            name: "VoiceType.Uno",
            direction: PaStreamRecord,
            device,
            streamName: "VoiceType capture",
            ref sampleSpec,
            channelMap: nint.Zero,
            bufferAttributes: nint.Zero,
            error: out var error);

        if (_handle == nint.Zero)
            throw new InvalidOperationException(
                $"PulseAudio capture stream could not be opened for '{device ?? "default source"}' (error {error}).");
    }

    public float[] Read()
    {
        var result = pa_simple_read(_handle, _readBuffer, (nuint)_readBuffer.Length, out var error);
        if (result < 0)
            throw new InvalidOperationException($"PulseAudio capture read failed (error {error}).");

        var samples = new float[FramesPerRead];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)(_readBuffer[i * 2] | (_readBuffer[i * 2 + 1] << 8));
            samples[i] = value / 32768f;
        }

        return samples;
    }

    public void Dispose()
    {
        if (_handle == nint.Zero)
            return;

        pa_simple_free(_handle);
        _handle = nint.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern nint pa_simple_new(
        string? server,
        string name,
        int direction,
        string? device,
        string streamName,
        ref PaSampleSpec sampleSpec,
        nint channelMap,
        nint bufferAttributes,
        out int error);

    [DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern int pa_simple_read(nint stream, [Out] byte[] data, nuint bytes, out int error);

    [DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern void pa_simple_free(nint stream);
}
