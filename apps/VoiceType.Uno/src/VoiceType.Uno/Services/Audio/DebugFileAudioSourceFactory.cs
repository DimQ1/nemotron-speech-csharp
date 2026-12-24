#if DEBUG || VOICE_TYPE_TESTS
using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.Models;

namespace VoiceType.Uno.Services.Audio;

/// <summary>
/// DEBUG test hook: with <c>VOICETYPE_FILE_AUDIO=&lt;16 kHz mono PCM16 wav&gt;</c> every capture mode plays that file into the
/// recognizer at real time (looped) instead of opening a device: no microphone, no loopback, nothing audible. Lets a live
/// recording be exercised end to end (recognizer, translation, History) on a machine where capture must not run.
/// Once the variable is set no device is ever opened: when the file is missing or unreadable, no recording starts and the
/// error names the path.
/// </summary>
internal sealed class DebugFileAudioSourceFactory : IAudioSourceFactory
{
    private readonly float[]? _samples;
    private readonly string _path;
    private readonly Exception? _problem;

    private DebugFileAudioSourceFactory(string path)
    {
        _path = path;
        try
        {
            _samples = ReadWav(path);
            if (_samples.Length == 0)
                _problem = new InvalidDataException("it holds no sound");
        }
        catch (Exception ex)
        {
            _problem = ex;
        }
    }

    public const string EnvVar = "VOICETYPE_FILE_AUDIO";

    /// <summary>Returns <paramref name="inner"/> only when the variable is not set.</summary>
    public static IAudioSourceFactory Wrap(IAudioSourceFactory inner) => Wrap(inner, Environment.GetEnvironmentVariable(EnvVar));

    internal static IAudioSourceFactory Wrap(IAudioSourceFactory inner, string? path) =>
        string.IsNullOrEmpty(path) ? inner : new DebugFileAudioSourceFactory(path);

    public IAudioSource Create(CaptureMode mode, int sampleRate) =>
        _problem is null
            ? new FileSource(_samples!)
            : throw new InvalidOperationException($"{EnvVar}: the test audio \"{_path}\" cannot be used: {_problem.Message}", _problem);

    private static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            var length = BitConverter.ToInt32(bytes, pos + 4);
            if (id == "data")
            {
                var result = new float[Math.Min(length, bytes.Length - pos - 8) / 2];
                for (var i = 0; i < result.Length; i++)
                    result[i] = BitConverter.ToInt16(bytes, pos + 8 + i * 2) / 32768f;
                return result;
            }

            pos += 8 + length;
        }

        throw new InvalidDataException($"{path} has no data chunk");
    }

    private sealed class FileSource(float[] samples) : IAudioSource
    {
        public int SourceSampleRate => 16000;

        public void Start(ConcurrentQueueWrapper buffer, ManualResetEventSlim signal, CaptureState state)
        {
            const int batch = 1600; // 100 ms
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long sent = 0;
            while (state.IsRunning)
            {
                var position = (int)(sent % samples.Length);
                var count = Math.Min(batch, samples.Length - position);
                buffer.Enqueue(samples.AsSpan(position, count).ToArray());
                signal.Set();
                sent += count;
                var due = TimeSpan.FromSeconds(sent / 16000.0) - clock.Elapsed;
                if (due > TimeSpan.Zero)
                    state.Wait((int)due.TotalMilliseconds);
            }
        }

        public void Dispose()
        {
        }
    }
}
#endif
