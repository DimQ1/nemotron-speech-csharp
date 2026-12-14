using System.Numerics;

namespace SpeakerIdBench;

/// <summary>
/// Kaldi-compatible log-mel filterbank as used by WeSpeaker (hamming window, int16-range samples) and 3D-Speaker
/// (povey window, [-1, 1] samples): 25 ms / 10 ms frames, DC offset removed, pre-emphasis 0.97, 512-point FFT,
/// power spectrum, 80 Kaldi-mel triangles 20 Hz..8 kHz, ln(max(x, eps)), snip_edges, dither 0.
/// Port of kaldi-native-fbank defaults; parity with the Python reference is checked by the `parity` command.
/// </summary>
public sealed class KaldiFbank
{
    private const int Frame = 400, Shift = 160, Fft = 512, Bins = 80;
    private readonly float[] _window = new float[Frame];
    private readonly float[][] _mel = new float[Bins][];   // sparse: [bin] -> weights over fft bins 0..255
    private readonly int[] _melStart = new int[Bins];
    private readonly float _scale;
    private readonly Complex[] _tw = new Complex[Fft / 2];
    private const float Eps = 1.1920929e-07f;

    public KaldiFbank(bool hamming, float sampleScale)
    {
        _scale = sampleScale;
        for (int i = 0; i < Frame; i++)
        {
            double a = 2 * Math.PI * i / (Frame - 1);
            _window[i] = hamming ? (float)(0.54 - 0.46 * Math.Cos(a)) : (float)Math.Pow(0.5 - 0.5 * Math.Cos(a), 0.85);
        }
        for (int k = 0; k < Fft / 2; k++) _tw[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / Fft);
        static double MelOf(double f) => 1127.0 * Math.Log(1.0 + f / 700.0);
        double melLow = MelOf(20.0), melHigh = MelOf(8000.0), delta = (melHigh - melLow) / (Bins + 1), binW = 16000.0 / Fft;
        for (int b = 0; b < Bins; b++)
        {
            double left = melLow + b * delta, center = left + delta, right = left + 2 * delta;
            var w = new float[Fft / 2];
            int first = -1, last = -1;
            for (int i = 0; i < Fft / 2; i++)
            {
                double m = MelOf(binW * i);
                if (m > left && m < right)
                {
                    w[i] = (float)(m <= center ? (m - left) / (center - left) : (right - m) / (right - center));
                    if (first < 0) first = i; last = i;
                }
            }
            _melStart[b] = first < 0 ? 0 : first;
            _mel[b] = first < 0 ? [] : w[first..(last + 1)];
        }
    }

    /// <summary>Features [frames, 80] of a whole utterance, per-utterance mean removed (CMN).</summary>
    public float[][] Compute(ReadOnlySpan<float> samples)
    {
        int n = samples.Length < Frame ? 0 : 1 + (samples.Length - Frame) / Shift;
        var feats = new float[n][];
        var buf = new Complex[Fft];
        var frame = new float[Frame];
        var power = new float[Fft / 2];
        for (int t = 0; t < n; t++)
        {
            for (int i = 0; i < Frame; i++) frame[i] = samples[t * Shift + i] * _scale;
            double mean = 0; for (int i = 0; i < Frame; i++) mean += frame[i]; mean /= Frame;
            for (int i = 0; i < Frame; i++) frame[i] -= (float)mean;
            for (int i = Frame - 1; i > 0; i--) frame[i] -= 0.97f * frame[i - 1];
            frame[0] -= 0.97f * frame[0];
            for (int i = 0; i < Fft; i++) buf[i] = i < Frame ? frame[i] * _window[i] : Complex.Zero;
            FftInPlace(buf);
            for (int i = 0; i < Fft / 2; i++) power[i] = (float)(buf[i].Real * buf[i].Real + buf[i].Imaginary * buf[i].Imaginary);
            var f = new float[Bins];
            for (int b = 0; b < Bins; b++)
            {
                float s = 0; var w = _mel[b]; int o = _melStart[b];
                for (int k = 0; k < w.Length; k++) s += w[k] * power[o + k];
                f[b] = MathF.Log(MathF.Max(s, Eps));
            }
            feats[t] = f;
        }
        if (n > 0)
        {
            for (int b = 0; b < Bins; b++)
            {
                double m = 0; for (int t = 0; t < n; t++) m += feats[t][b]; m /= n;
                for (int t = 0; t < n; t++) feats[t][b] -= (float)m;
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
                for (int k = 0; k < half; k++)
                {
                    var u = a[i + k]; var v = a[i + k + half] * _tw[k * step];
                    a[i + k] = u + v; a[i + k + half] = u - v;
                }
        }
    }
}
