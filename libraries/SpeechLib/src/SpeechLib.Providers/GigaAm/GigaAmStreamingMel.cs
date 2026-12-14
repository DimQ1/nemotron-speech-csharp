namespace SpeechLib.GigaAm;

/// <summary>
/// Streaming log-mel front end of GigaAM: the same numbers as the upstream <c>torchaudio.transforms.MelSpectrogram</c> followed by
/// <c>log(clamp(x, 1e-9, 1e9))</c> with 64 HTK mel bins, a periodic Hann window, <c>n_fft = win_length = 320</c>, hop 160 and
/// <c>center = false</c>: frame <c>t</c> covers samples <c>[160 t, 160 t + 320)</c> of the stream, no padding, no per-utterance
/// normalisation. Samples that do not yet fill a window wait for the next call; a trailing partial window at the end of a stream is
/// dropped, as upstream does.
/// </summary>
/// <remarks>
/// The 320-point transform is a direct DFT with the window folded into the tables (320 is not a power of two; 161 bins x 320 taps x 2
/// is about 10 million multiply-adds per second of audio), accumulated in double precision, so it is at least as exact as the
/// float32 FFT of the reference.
/// </remarks>
internal sealed class GigaAmStreamingMel
{
    private readonly int _nFft;
    private readonly int _hop;
    private readonly int _mels;
    private readonly int _bins;
    private readonly double[] _cos;     // [bin, n] = window[n] * cos(2 pi bin n / nFft)
    private readonly double[] _sin;
    private readonly double[] _filters; // [bin, mel]

    private float[] _samples = new float[4096];
    private int _sampleCount;
    private float[] _frames = new float[64 * 64];
    private int _frameStart;            // floats
    private int _frameEnd;              // floats

    public GigaAmStreamingMel(int sampleRate, int numMels, int nFft, int winLength, int hopLength)
    {
        if (winLength != nFft)
            throw new NotSupportedException("The GigaAM front end uses a window as long as the FFT.");
        _nFft = nFft;
        _hop = hopLength;
        _mels = numMels;
        _bins = nFft / 2 + 1;
        _cos = new double[_bins * nFft];
        _sin = new double[_bins * nFft];
        for (var n = 0; n < nFft; n++)
        {
            var window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * n / winLength);   // periodic Hann
            for (var k = 0; k < _bins; k++)
            {
                var angle = 2.0 * Math.PI * ((long)k * n % nFft) / nFft;
                _cos[k * nFft + n] = window * Math.Cos(angle);
                _sin[k * nFft + n] = window * Math.Sin(angle);
            }
        }
        _filters = MelFilterBank(sampleRate, numMels, _bins);
    }

    public int NumMels => _mels;

    /// <summary>Mel frames computed and not yet taken.</summary>
    public int FramesReady => (_frameEnd - _frameStart) / _mels;

    /// <summary>NaN and infinite input samples replaced by zero since construction (diagnostics).</summary>
    public long NonFiniteSamples { get; private set; }

    public void Reset()
    {
        _sampleCount = 0;
        _frameStart = _frameEnd = 0;
    }

    /// <summary>Appends samples and computes every mel frame they complete.</summary>
    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return;
        if (_sampleCount + samples.Length > _samples.Length)
            Array.Resize(ref _samples, Math.Max(_samples.Length * 2, _sampleCount + samples.Length));
        for (var i = 0; i < samples.Length; i++)
        {
            var v = samples[i];
            if (!float.IsFinite(v))
            {
                v = 0f;
                NonFiniteSamples++;
            }
            _samples[_sampleCount + i] = v;
        }
        _sampleCount += samples.Length;

        var frames = _sampleCount < _nFft ? 0 : (_sampleCount - _nFft) / _hop + 1;
        if (frames == 0)
            return;
        EnsureFrameRoom(frames * _mels);
        var power = new double[_bins];
        for (var t = 0; t < frames; t++)
        {
            ComputeFrame(_samples.AsSpan(t * _hop, _nFft), power, _frames.AsSpan(_frameEnd, _mels));
            _frameEnd += _mels;
        }
        var consumed = frames * _hop;
        Buffer.BlockCopy(_samples, consumed * sizeof(float), _samples, 0, (_sampleCount - consumed) * sizeof(float));
        _sampleCount -= consumed;
    }

    /// <summary>Copies the oldest <paramref name="frames"/> frames ([frames, mels], row per frame) to <paramref name="destination"/> and drops them.</summary>
    public void Take(int frames, Span<float> destination)
    {
        var floats = frames * _mels;
        if (frames < 0 || floats > _frameEnd - _frameStart)
            throw new ArgumentOutOfRangeException(nameof(frames));
        _frames.AsSpan(_frameStart, floats).CopyTo(destination);
        _frameStart += floats;
        if (_frameStart == _frameEnd)
            _frameStart = _frameEnd = 0;
    }

    private void EnsureFrameRoom(int floats)
    {
        if (_frameEnd + floats <= _frames.Length)
            return;
        var live = _frameEnd - _frameStart;
        if (live + floats <= _frames.Length)
        {
            Buffer.BlockCopy(_frames, _frameStart * sizeof(float), _frames, 0, live * sizeof(float));
        }
        else
        {
            var bigger = new float[Math.Max(_frames.Length * 2, live + floats)];
            Buffer.BlockCopy(_frames, _frameStart * sizeof(float), bigger, 0, live * sizeof(float));
            _frames = bigger;
        }
        _frameStart = 0;
        _frameEnd = live;
    }

    private void ComputeFrame(ReadOnlySpan<float> x, double[] power, Span<float> mel)
    {
        for (var k = 0; k < _bins; k++)
        {
            double re = 0, im = 0;
            var cos = _cos.AsSpan(k * _nFft, _nFft);
            var sin = _sin.AsSpan(k * _nFft, _nFft);
            for (var n = 0; n < x.Length; n++)
            {
                double v = x[n];
                re += v * cos[n];
                im += v * sin[n];
            }
            power[k] = re * re + im * im;
        }
        for (var m = 0; m < _mels; m++)
        {
            double sum = 0;
            for (var k = 0; k < _bins; k++)
                sum += power[k] * _filters[k * _mels + m];
            mel[m] = (float)Math.Log(Math.Clamp(sum, 1e-9, 1e9));
        }
    }

    /// <summary><c>torchaudio.functional.melscale_fbanks</c> with <c>f_min = 0</c>, <c>f_max = sampleRate / 2</c>, <c>norm = None</c>, HTK scale.</summary>
    internal static double[] MelFilterBank(int sampleRate, int numMels, int bins)
    {
        static double HzToMel(double hz) => 2595.0 * Math.Log10(1.0 + hz / 700.0);
        static double MelToHz(double mel) => 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);

        var fMax = sampleRate / 2.0;
        var allFreqs = new double[bins];
        for (var i = 0; i < bins; i++)
            allFreqs[i] = fMax * i / (bins - 1);
        var mMin = HzToMel(0);
        var mMax = HzToMel(fMax);
        var fPts = new double[numMels + 2];
        for (var i = 0; i < fPts.Length; i++)
            fPts[i] = MelToHz(mMin + (mMax - mMin) * i / (numMels + 1));
        var filters = new double[bins * numMels];
        for (var m = 0; m < numMels; m++)
        {
            var left = fPts[m];
            var center = fPts[m + 1];
            var right = fPts[m + 2];
            var downDiff = center - left;
            var upDiff = right - center;
            for (var k = 0; k < bins; k++)
            {
                var down = -(left - allFreqs[k]) / downDiff;
                var up = (right - allFreqs[k]) / upDiff;
                filters[k * numMels + m] = Math.Max(0.0, Math.Min(down, up));
            }
        }
        return filters;
    }
}
