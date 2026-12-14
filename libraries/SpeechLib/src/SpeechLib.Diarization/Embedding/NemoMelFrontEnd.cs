namespace SpeechLib.Diarization;

/// <summary>
/// NVIDIA NeMo log-mel front end of TitaNet (<c>AudioToMelSpectrogramPreprocessor</c> of <c>titanet-large.yaml</c> /
/// <c>titanet-small.yaml</c>, eval mode, dither off): pre-emphasis 0.97, a centred STFT (512-point FFT, symmetric Hann of 400 samples
/// centred in the 512, hop 160, 256 zeros of constant padding on both ends), power spectrum, 80 Slaney-scale, Slaney-normalised mel
/// filters (librosa <c>htk=False, norm="slaney"</c>, 0 to 8000 Hz), <c>ln(mel + 2^-24)</c>, <c>floor(samples / 160)</c> frames, then
/// per-bin normalisation <c>(x - mean) / (std + 1e-5)</c> with the unbiased standard deviation over the frames.
/// The output is channels-first (<c>[80, T]</c>), the layout of the graph.
/// </summary>
/// <remarks>
/// The Nemotron / Parakeet mel code (<c>NemotronStreamingMel</c>, <c>WhisperMel</c>) was not reused: it is a streaming front end with another
/// bin count, window, normalisation and padding. Only the idea of the Slaney filters is shared. The recipe was verified against NVIDIA's
/// own <c>FilterbankFeatures</c> by the TitaNet research (features within 3e-4, embedding cosine 0.9999999); the C# port is checked against
/// the saved librosa filter matrix and Python reference embeddings (<c>Unit_NemoMelTests</c>, <c>E2E_TitaNetEmbedderTests</c>).
/// Not thread-safe (scratch buffers); one instance per thread.
/// </remarks>
public sealed class NemoMelFrontEnd
{
    /// <summary>Mel bins per frame.</summary>
    public const int Bins = 80;

    /// <summary>Samples between frame starts (10 ms).</summary>
    public const int ShiftSamples = 160;

    private const int Fft = Fft512.Size;
    private const int Pad = Fft / 2;
    private const int WindowSamples = 400;
    private const float PreEmphasis = 0.97f;
    private const float LogGuard = 5.9604645e-08f; // 2^-24

    private readonly float[] _window = new float[Fft];
    private readonly float[][] _mel = new float[Bins][];   // sparse: weights over the FFT bins starting at _melStart[bin]
    private readonly int[] _melStart = new int[Bins];
    private readonly Fft512 _fft = new();
    private readonly float[] _frame = new float[Fft];
    private readonly float[] _power = new float[Fft512.Bins];
    private float[] _padded = [];

    public NemoMelFrontEnd()
    {
        // torch.hann_window(400, periodic=False), centred in the 512-point frame.
        int lead = (Fft - WindowSamples) / 2;
        for (int i = 0; i < WindowSamples; i++)
            _window[lead + i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSamples - 1)));

        var filters = SlaneyFilterbank(Bins, Fft, 16000, 0, 8000);
        for (int b = 0; b < Bins; b++)
        {
            int first = -1, last = -1;
            for (int k = 0; k < Fft512.Bins; k++)
            {
                if (filters[b, k] == 0f) continue;
                if (first < 0) first = k;
                last = k;
            }
            _melStart[b] = first < 0 ? 0 : first;
            _mel[b] = first < 0 ? [] : Enumerable.Range(first, last - first + 1).Select(k => filters[b, k]).ToArray();
        }
    }

    /// <summary>Frames for <paramref name="sampleCount"/> samples: <c>floor(samples / 160)</c> (the centred STFT's last frame is dropped, as NeMo does).</summary>
    public static int FrameCount(int sampleCount) => sampleCount / ShiftSamples;

    /// <summary>
    /// <c>librosa.filters.mel(sr, n_fft, n_mels, fmin, fmax, htk=False, norm="slaney")</c>, <c>[n_mels, n_fft / 2 + 1]</c>.
    /// Computed in double and rounded to float like the saved matrix.
    /// </summary>
    public static float[,] SlaneyFilterbank(int mels, int nFft, int sampleRate, double fMin, double fMax)
    {
        const double minLogHz = 1000.0, minLogMel = minLogHz / (200.0 / 3);
        double logStep = Math.Log(6.4) / 27.0;
        static double ToMel(double hz, double minLogHz, double minLogMel, double logStep) =>
            hz >= minLogHz ? minLogMel + Math.Log(hz / minLogHz) / logStep : hz / (200.0 / 3);
        static double ToHz(double mel, double minLogHz, double minLogMel, double logStep) =>
            mel >= minLogMel ? minLogHz * Math.Exp(logStep * (mel - minLogMel)) : mel * (200.0 / 3);

        int bins = nFft / 2 + 1;
        double melLow = ToMel(fMin, minLogHz, minLogMel, logStep), melHigh = ToMel(fMax, minLogHz, minLogMel, logStep);
        var hz = new double[mels + 2];
        for (int i = 0; i < hz.Length; i++)
            hz[i] = ToHz(melLow + (melHigh - melLow) * i / (mels + 1), minLogHz, minLogMel, logStep);

        var weights = new float[mels, bins];
        for (int m = 0; m < mels; m++)
        {
            double fdiffLow = hz[m + 1] - hz[m], fdiffHigh = hz[m + 2] - hz[m + 1];
            double enorm = 2.0 / (hz[m + 2] - hz[m]);
            for (int k = 0; k < bins; k++)
            {
                double f = (double)k * sampleRate / nFft;
                double lower = -(hz[m] - f) / fdiffLow;
                double upper = (hz[m + 2] - f) / fdiffHigh;
                weights[m, k] = (float)(Math.Max(0, Math.Min(lower, upper)) * enorm);
            }
        }
        return weights;
    }

    /// <summary>Features of one utterance, channels-first <c>[80, frames]</c> (bin-major), normalised; <paramref name="frames"/> is 0 when there are fewer than two frames.</summary>
    public float[] Compute(ReadOnlySpan<float> samples, out int frames)
    {
        int n = FrameCount(samples.Length);
        frames = n >= 2 ? n : 0;
        if (frames == 0)
            return [];

        // Pre-emphasis, then 256 zeros on both ends (constant padding of the centred STFT).
        int total = samples.Length + 2 * Pad;
        if (_padded.Length < total)
            _padded = new float[total];
        var padded = _padded;
        Array.Clear(padded, 0, Pad);
        padded[Pad] = samples[0];
        for (int i = 1; i < samples.Length; i++)
            padded[Pad + i] = samples[i] - PreEmphasis * samples[i - 1];
        Array.Clear(padded, Pad + samples.Length, Pad);

        var feats = new float[Bins * frames];
        for (int t = 0; t < frames; t++)
        {
            var src = padded.AsSpan(t * ShiftSamples, Fft);
            for (int i = 0; i < Fft; i++) _frame[i] = src[i] * _window[i];
            _fft.Power(_frame, _power);
            for (int b = 0; b < Bins; b++)
            {
                float s = 0;
                var w = _mel[b];
                int o = _melStart[b];
                for (int k = 0; k < w.Length; k++) s += w[k] * _power[o + k];
                feats[b * frames + t] = MathF.Log(s + LogGuard);
            }
        }

        for (int b = 0; b < Bins; b++)
        {
            var row = feats.AsSpan(b * frames, frames);
            double mean = 0;
            foreach (var v in row) mean += v;
            mean /= frames;
            double sq = 0;
            foreach (var v in row) sq += (v - mean) * (v - mean);
            double std = Math.Sqrt(sq / (frames - 1));
            float m = (float)mean, inv = (float)(1.0 / (std + 1e-5));
            for (int t = 0; t < frames; t++) row[t] = (row[t] - m) * inv;
        }
        return feats;
    }
}
