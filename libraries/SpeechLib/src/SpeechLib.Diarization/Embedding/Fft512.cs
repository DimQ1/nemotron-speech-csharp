namespace SpeechLib.Diarization;

/// <summary>
/// Power spectrum of a real 512-sample frame with one 256-point complex FFT (the even samples are the real part, the odd ones the
/// imaginary part, then the two spectra are separated): float arithmetic on flat arrays, no allocation per call. Replaces the
/// double-precision 512-point complex FFT of the first <see cref="KaldiFbank"/> (measured in
/// <c>docs/research/asr/voice-library-phase2-embedder.md</c>). Not thread-safe (scratch buffers).
/// </summary>
internal sealed class Fft512
{
    /// <summary>Samples per frame.</summary>
    public const int Size = 512;

    /// <summary>Power bins produced: 0 Hz to Nyquist inclusive.</summary>
    public const int Bins = Size / 2 + 1;

    private const int Half = Size / 2;

    private readonly float[] _re = new float[Half];
    private readonly float[] _im = new float[Half];
    private readonly float[] _twCos = new float[Half / 2];   // exp(-2 pi i k / 256)
    private readonly float[] _twSin = new float[Half / 2];
    private readonly float[] _splitCos = new float[Half + 1]; // exp(-2 pi i k / 512)
    private readonly float[] _splitSin = new float[Half + 1];
    private readonly int[] _reverse = new int[Half];

    public Fft512()
    {
        for (int k = 0; k < Half / 2; k++)
        {
            _twCos[k] = (float)Math.Cos(-2 * Math.PI * k / Half);
            _twSin[k] = (float)Math.Sin(-2 * Math.PI * k / Half);
        }
        for (int k = 0; k <= Half; k++)
        {
            _splitCos[k] = (float)Math.Cos(-2 * Math.PI * k / Size);
            _splitSin[k] = (float)Math.Sin(-2 * Math.PI * k / Size);
        }
        int bits = 8;
        for (int i = 0; i < Half; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _reverse[i] = r;
        }
    }

    /// <summary>Writes <c>|X[k]|^2</c> for <c>k = 0..256</c> of the 512-point DFT of <paramref name="frame"/> into <paramref name="power"/>.</summary>
    public void Power(ReadOnlySpan<float> frame, Span<float> power)
    {
        var re = _re;
        var im = _im;
        for (int i = 0; i < Half; i++)
        {
            int r = _reverse[i];
            re[r] = frame[2 * i];
            im[r] = frame[2 * i + 1];
        }

        for (int len = 2; len <= Half; len <<= 1)
        {
            int half = len >> 1, step = Half / len;
            for (int i = 0; i < Half; i += len)
            {
                for (int k = 0; k < half; k++)
                {
                    float wr = _twCos[k * step], wi = _twSin[k * step];
                    int a = i + k, b = a + half;
                    float tr = re[b] * wr - im[b] * wi;
                    float ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }

        for (int k = 0; k <= Half; k++)
        {
            int j = k & (Half - 1), m = (Half - k) & (Half - 1);
            float zr = re[j], zi = im[j], cr = re[m], ci = -im[m];     // Z[k] and conj(Z[N/2 - k])
            float er = 0.5f * (zr + cr), ei = 0.5f * (zi + ci);          // even-sample spectrum
            float dr = 0.5f * (zr - cr), di = 0.5f * (zi - ci);          // (Z - conj) / 2 = i * O
            float or = di, oi = -dr;                                     // O = (Z - conj) / (2i)
            float wr = _splitCos[k], wi = _splitSin[k];
            float xr = er + or * wr - oi * wi;
            float xi = ei + or * wi + oi * wr;
            power[k] = xr * xr + xi * xi;
        }
    }
}
