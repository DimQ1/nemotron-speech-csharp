using System.Numerics;

namespace SpeakerEmbedBench;

/// <summary>Window of <see cref="KaldiFbank"/>: 3D-Speaker uses Povey, WeSpeaker Hamming.</summary>
public enum LegacyFbankWindow
{
    /// <summary>Kaldi "povey" window: Hann raised to the power 0.85 (3D-Speaker CAM++).</summary>
    Povey,
    /// <summary>Hamming window (WeSpeaker).</summary>
    Hamming,
}

/// <summary>
/// Kaldi-compatible 80-bin log-mel filterbank, the front end of the CAM++ / ResNet speaker-embedding models: 25 ms / 10 ms
/// frames, DC offset removed, pre-emphasis 0.97, 512-point FFT of the power spectrum, 80 Kaldi-mel triangles 20 Hz to 8 kHz,
/// <c>ln(max(x, eps))</c>, snip-edges, no dither, then per-utterance mean removal (CMN). A port of kaldi-native-fbank's defaults
/// (parity with the Python reference: features within 2e-3, embeddings within 1e-5, cosine 1.0, measured by the speaker-id spike).
/// Not thread-safe (scratch buffers); one instance per thread.
/// </summary>
public sealed class LegacyKaldiFbank
{
    /// <summary>Mel bins per frame.</summary>
    public const int Bins = 80;

    /// <summary>Samples per analysis frame (25 ms at 16 kHz).</summary>
    public const int FrameSamples = 400;

    /// <summary>Samples between frame starts (10 ms).</summary>
    public const int ShiftSamples = 160;

    private const int Fft = 512;
    private const float Eps = 1.1920929e-07f;

    private readonly float[] _window = new float[FrameSamples];
    private readonly float[][] _mel = new float[Bins][];   // sparse: [bin] -> weights over FFT bins starting at _melStart[bin]
    private readonly int[] _melStart = new int[Bins];
    private readonly float _scale;
    private readonly Complex[] _twiddle = new Complex[Fft / 2];
    private readonly Complex[] _buffer = new Complex[Fft];
    private readonly float[] _frame = new float[FrameSamples];
    private readonly float[] _power = new float[Fft / 2];

    /// <param name="window">Window function.</param>
    /// <param name="sampleScale">Multiplier of the input samples: 1 for [-1, 1] floats (3D-Speaker), 32768 for WeSpeaker's int16 range.</param>
    public LegacyKaldiFbank(LegacyFbankWindow window, float sampleScale)
    {
        _scale = sampleScale;
        for (int i = 0; i < FrameSamples; i++)
        {
            double a = 2 * Math.PI * i / (FrameSamples - 1);
            _window[i] = window == LegacyFbankWindow.Hamming
                ? (float)(0.54 - 0.46 * Math.Cos(a))
                : (float)Math.Pow(0.5 - 0.5 * Math.Cos(a), 0.85);
        }
        for (int k = 0; k < Fft / 2; k++)
            _twiddle[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / Fft);

        static double MelOf(double f) => 1127.0 * Math.Log(1.0 + f / 700.0);
        double melLow = MelOf(20.0), melHigh = MelOf(8000.0), delta = (melHigh - melLow) / (Bins + 1), binWidth = 16000.0 / Fft;
        for (int b = 0; b < Bins; b++)
        {
            double left = melLow + b * delta, center = left + delta, right = left + 2 * delta;
            var w = new float[Fft / 2];
            int first = -1, last = -1;
            for (int i = 0; i < Fft / 2; i++)
            {
                double m = MelOf(binWidth * i);
                if (m > left && m < right)
                {
                    w[i] = (float)(m <= center ? (m - left) / (center - left) : (right - m) / (right - center));
                    if (first < 0) first = i;
                    last = i;
                }
            }
            _melStart[b] = first < 0 ? 0 : first;
            _mel[b] = first < 0 ? [] : w[first..(last + 1)];
        }
    }

    /// <summary>Frames of <paramref name="sampleCount"/> samples (snip-edges: no padding).</summary>
    public static int FrameCount(int sampleCount) =>
        sampleCount < FrameSamples ? 0 : 1 + (sampleCount - FrameSamples) / ShiftSamples;

    /// <summary>Features of a whole utterance, row-major <c>frames x 80</c>, mean removed per bin.</summary>
    public float[] Compute(ReadOnlySpan<float> samples)
    {
        int n = FrameCount(samples.Length);
        var feats = new float[n * Bins];
        for (int t = 0; t < n; t++)
        {
            var frame = _frame;
            var src = samples.Slice(t * ShiftSamples, FrameSamples);
            double mean = 0;
            for (int i = 0; i < FrameSamples; i++)
            {
                frame[i] = src[i] * _scale;
                mean += frame[i];
            }
            mean /= FrameSamples;
            for (int i = 0; i < FrameSamples; i++) frame[i] -= (float)mean;
            for (int i = FrameSamples - 1; i > 0; i--) frame[i] -= 0.97f * frame[i - 1];
            frame[0] -= 0.97f * frame[0];

            for (int i = 0; i < Fft; i++) _buffer[i] = i < FrameSamples ? frame[i] * _window[i] : Complex.Zero;
            FftInPlace(_buffer);
            for (int i = 0; i < Fft / 2; i++)
                _power[i] = (float)(_buffer[i].Real * _buffer[i].Real + _buffer[i].Imaginary * _buffer[i].Imaginary);

            int row = t * Bins;
            for (int b = 0; b < Bins; b++)
            {
                float s = 0;
                var w = _mel[b];
                int o = _melStart[b];
                for (int k = 0; k < w.Length; k++) s += w[k] * _power[o + k];
                feats[row + b] = MathF.Log(MathF.Max(s, Eps));
            }
        }

        if (n > 0)
        {
            for (int b = 0; b < Bins; b++)
            {
                double m = 0;
                for (int t = 0; t < n; t++) m += feats[t * Bins + b];
                m /= n;
                for (int t = 0; t < n; t++) feats[t * Bins + b] -= (float)m;
            }
        }
        return feats;
    }

    private void FftInPlace(Complex[] a)
    {
        int n = a.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len / 2, step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int k = 0; k < half; k++)
                {
                    var u = a[i + k];
                    var v = a[i + k + half] * _twiddle[k * step];
                    a[i + k] = u + v;
                    a[i + k + half] = u - v;
                }
            }
        }
    }
}
