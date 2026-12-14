using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.AudioStorage;
using SpeechLib.Diarization;

namespace VoiceType.Uno.Voices;

/// <summary>
/// <see cref="IVoiceAudioReader"/> over a stored recording (<see cref="RecordingAudioStream"/>, Opus or WAV). A recording at 16 kHz is read
/// by seeking to each piece; another rate is resampled in one pass. Nothing is copied to disk.
/// </summary>
public sealed class RecordingVoiceAudio : IVoiceAudioReader
{
    private const int Rate = DiarizationConfig.SampleRate;
    private readonly RecordingAudioStream _stream;
    private float[]? _resampled;

    public RecordingVoiceAudio(string audioPath) => _stream = RecordingAudioStream.Open(audioPath, Rate);

    public double DurationSeconds => _stream.Length / (double)_stream.SampleRate;

    public float[] Read(IReadOnlyList<SpeechRange> pieces)
    {
        if (_stream.SampleRate != Rate)
            return ReadResampled(pieces);
        var result = new List<float>();
        foreach (var p in pieces)
        {
            var from = Math.Max(0, (long)Math.Round(p.Start * Rate));
            var count = (int)Math.Round(p.Length * Rate);
            if (count <= 0 || from >= _stream.Length)
                continue;
            count = (int)Math.Min(count, _stream.Length - from);
            _stream.Seek(from);
            var buffer = new float[count];
            var read = 0;
            while (read < count)
            {
                var n = _stream.Read(buffer.AsSpan(read));
                if (n <= 0)
                    break;
                read += n;
            }
            result.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        return [.. result];
    }

    private float[] ReadResampled(IReadOnlyList<SpeechRange> pieces)
    {
        if (_resampled is null)
        {
            _stream.Seek(0);
            var resampler = new StreamingResampler(_stream.SampleRate, Rate);
            var all = new List<float>((int)(_stream.Length * Rate / Math.Max(1, _stream.SampleRate)));
            var block = new float[_stream.SampleRate * 5];
            var output = new float[resampler.MaxOutputCount(block.Length)];
            int n;
            while ((n = _stream.Read(block)) > 0)
            {
                var produced = resampler.Process(block.AsSpan(0, n), output);
                all.AddRange(output.AsSpan(0, produced).ToArray());
            }
            var tail = resampler.Flush(output);
            all.AddRange(output.AsSpan(0, tail).ToArray());
            _resampled = [.. all];
        }
        var result = new List<float>();
        foreach (var p in pieces)
        {
            var from = Math.Max(0, (long)Math.Round(p.Start * Rate));
            var to = Math.Min(_resampled.Length, (long)Math.Round(p.End * Rate));
            if (to > from)
                result.AddRange(_resampled.AsSpan((int)from, (int)(to - from)).ToArray());
        }
        return [.. result];
    }

    public void Dispose() => _stream.Dispose();
}
