using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SpeechLib.Nemotron;

namespace SpeakerIdBench
{

/// <summary>
/// Section 13 of the speaker-identification spike: the hybrid CAM++ + TitaNet-small graph (build_hybrid.py) in C# with ONNX Runtime 1.30.
///   hybrid-parity --model m.onnx --wavs dir --expected hybrid_expected.json   embedding of every wav against the Python reference
///   hybrid-cost   --waveform a.onnx [--stft b.onnx] [--features c.onnx] --cam cam.onnx --tn tn_small.onnx --wav long.wav [--threads 1,4] [--seconds 1,3,5] [--repeat 20]
/// The C# front ends are the real ones: the spike's KaldiFbank (= SpeechLib.Diarization.KaldiFbank) for CAM++ and the repo's
/// NemotronStreamingMel (linked in as source, one Process call over the whole probe) plus per-feature normalisation for the NeMo mel.
/// </summary>
static class HybridBench
{
    /// <summary>NeMo log-mel of TitaNet from the Nemotron mel front end: [80, n] row-major, per-feature normalised, n = samples / 160.</summary>
    public sealed class NemoMel
    {
        private readonly NemotronStreamingMel _mel = new(80, 512, 160, 400, 16000, 0.97f, 5.9604645e-08f);
        private float[] _frames = [];

        public (float[] Data, int Frames) Compute(ReadOnlySpan<float> x)
        {
            _mel.Reset();
            int f = _mel.FramesFor(x.Length);
            if (_frames.Length < f * 80) _frames = new float[f * 80];
            _mel.Process(x, ReadOnlySpan<float>.Empty, _frames);
            int n = x.Length / 160;
            var o = new float[80 * n];
            for (int b = 0; b < 80; b++)
            {
                double mean = 0;
                for (int t = 0; t < n; t++) mean += _frames[t * 80 + b];
                mean /= n;
                double var = 0;
                for (int t = 0; t < n; t++) { double d = _frames[t * 80 + b] - mean; var += d * d; }
                double std = Math.Sqrt(var / (n - 1));
                for (int t = 0; t < n; t++) o[b * n + t] = (float)((_frames[t * 80 + b] - mean) / (std + 1e-5));
            }
            return (o, n);
        }
    }

    static InferenceSession Open(string path, int intra, int inter = 1, bool parallel = false)
    {
        var o = new SessionOptions { IntraOpNumThreads = intra, InterOpNumThreads = inter, EnableMemoryPattern = false, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        if (parallel) o.ExecutionMode = ExecutionMode.ORT_PARALLEL;
        o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new InferenceSession(path, o);
    }

    static OrtValue Tensor(ReadOnlySpan<float> data, params long[] shape)
    {
        var v = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, shape);
        data.CopyTo(v.GetTensorMutableDataAsSpan<float>());
        return v;
    }

    static float[] RunWave(InferenceSession s, RunOptions ro, ReadOnlySpan<float> x)
    {
        using var w = Tensor(x, 1, x.Length);
        using var r = s.Run(ro, new Dictionary<string, OrtValue> { ["waveform"] = w }, ["embedding"]);
        return r[0].GetTensorDataAsSpan<float>().ToArray();
    }

    static float[] RunFeatures(InferenceSession s, RunOptions ro, float[][] fbank, float[] mel, int n)
    {
        int t = fbank.Length;
        using var fb = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, [1, t, 80]);
        var dst = fb.GetTensorMutableDataAsSpan<float>();
        for (int i = 0; i < t; i++) fbank[i].CopyTo(dst.Slice(i * 80, 80));
        using var m = Tensor(mel, 1, 80, n);
        using var len = OrtValue.CreateTensorValueFromMemory(new long[] { n }, [1L]);
        using var r = s.Run(ro, new Dictionary<string, OrtValue> { ["fbank"] = fb, ["mel"] = m, ["length"] = len }, ["embedding"]);
        return r[0].GetTensorDataAsSpan<float>().ToArray();
    }

    static float[] RunSingle(InferenceSession s, RunOptions ro, string input, string output, float[][] fbank)
    {
        int t = fbank.Length;
        using var fb = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, [1, t, 80]);
        var dst = fb.GetTensorMutableDataAsSpan<float>();
        for (int i = 0; i < t; i++) fbank[i].CopyTo(dst.Slice(i * 80, 80));
        using var r = s.Run(ro, new Dictionary<string, OrtValue> { [input] = fb }, [output]);
        return r[0].GetTensorDataAsSpan<float>().ToArray();
    }

    static float[] RunTitanet(InferenceSession s, RunOptions ro, float[] mel, int n)
    {
        using var m = Tensor(mel, 1, 80, n);
        using var len = OrtValue.CreateTensorValueFromMemory(new long[] { n }, [1L]);
        using var r = s.Run(ro, new Dictionary<string, OrtValue> { ["audio_signal"] = m, ["length"] = len }, ["embs"]);
        return r[0].GetTensorDataAsSpan<float>().ToArray();
    }

    static float[] L2(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; s = Math.Sqrt(s) + 1e-12; return v.Select(x => (float)(x / s)).ToArray(); }

    public static int Parity(Args a, Func<string, float[]> readWav)
    {
        using var s = Open(a.Req("model"), 1);
        using var ro = new RunOptions();
        var expected = System.Text.Json.JsonDocument.Parse(File.ReadAllText(a.Req("expected"))).RootElement;
        double worstCos = 1, worstAbs = 0;
        foreach (var f in Directory.GetFiles(a.Req("wavs"), "*.wav").OrderBy(x => x))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            var got = RunWave(s, ro, readWav(f));
            var want = expected.GetProperty(name).EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            double dot = 0, ng = 0, nw = 0, ma = 0;
            for (int i = 0; i < got.Length; i++) { dot += (double)got[i] * want[i]; ng += (double)got[i] * got[i]; nw += (double)want[i] * want[i]; ma = Math.Max(ma, Math.Abs(got[i] - want[i])); }
            double cos = dot / Math.Sqrt(ng * nw);
            worstCos = Math.Min(worstCos, cos); worstAbs = Math.Max(worstAbs, ma);
            Console.WriteLine($"{name,-12} dim={got.Length} norm={Math.Sqrt(ng):F7} cosine vs reference {cos:F8} max|diff| {ma:E1}");
        }
        Console.WriteLine($"worst cosine {worstCos:F8}  worst abs {worstAbs:E1}  ORT {OrtEnv.Instance().GetVersionString()}");
        return 0;
    }


    /// <summary>
    /// Does the WebGPU plugin EP take this graph? Run ONLY in a child process with a time limit (a plugin or driver fault ends the process):
    /// registers the plugin through SpeechLib's WebGpuExecutionProvider, creates the session with verbose logging (node placement goes to
    /// stderr), runs one embedding and compares it with the CPU session.
    /// </summary>
    public static int WebGpuCheck(Args a, Func<string, float[]> readWav)
    {
        var x = readWav(a.Req("wav"));
        string model = a.Req("model");
        using var cpu = Open(model, 1);
        using var ro = new RunOptions();
        var want = RunWave(cpu, ro, x);
        var o = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_VERBOSE, EnableMemoryPattern = false };
        if (!SpeechLib.WebGpuExecutionProvider.TryApply(o, new SpeechLib.WebGpuRequest(), out var err)) { Console.WriteLine("WebGPU plugin not applied: " + err); return 2; }
        Console.WriteLine("plugin applied; creating session ...");
        using var gpu = new InferenceSession(model, o);
        Console.WriteLine("session created");
        var got = RunWave(gpu, ro, x);
        double dot = 0, ng = 0, nw = 0, ma = 0;
        for (int i = 0; i < got.Length; i++) { dot += (double)got[i] * want[i]; ng += (double)got[i] * got[i]; nw += (double)want[i] * want[i]; ma = Math.Max(ma, Math.Abs(got[i] - want[i])); }
        Console.WriteLine($"WebGPU vs CPU: cosine {dot / Math.Sqrt(ng * nw):F7} max|diff| {ma:E1}");
        var w = new List<double>();
        for (int i = 0; i < 10; i++) { var sw = Stopwatch.StartNew(); RunWave(gpu, ro, x); w.Add(sw.Elapsed.TotalMilliseconds); }
        Console.WriteLine($"WebGPU run median {Median(w):F1} ms");
        return 0;
    }

    static double Median(List<double> l) { l.Sort(); return l[l.Count / 2]; }

    public static int Cost(Args a, Func<string, float[]> readWav)
    {
        var wav = readWav(a.Req("wav"));
        int repeat = int.Parse(a.Get("repeat") ?? "20");
        var kaldi = new KaldiFbank(hamming: false, sampleScale: 1f);
        var nemo = new NemoMel();
        using var ro = new RunOptions();
        Console.WriteLine($"ORT {OrtEnv.Instance().GetVersionString()}  machine load while measuring: see the note in the document");
        foreach (int th in (a.Get("threads") ?? "1,4").Split(',').Select(int.Parse))
        {
            using var cam = Open(a.Req("cam"), th); using var tn = Open(a.Req("tn"), th);
            using var hw = Open(a.Req("waveform"), th);
            using var hs = a.Get("stft") is { } sp ? Open(sp, th) : null;
            using var hf = a.Get("features") is { } fp ? Open(fp, th) : null;
            using var hwPar = Open(a.Req("waveform"), th, 2, parallel: true);
            using var hfPar = a.Get("features") is { } fp2 ? Open(fp2, th, 2, parallel: true) : null;
            foreach (double sec in (a.Get("seconds") ?? "1,3,5").Split(',').Select(double.Parse))
            {
                var seg = wav.AsSpan(16000, (int)(sec * 16000)).ToArray();
                // time one configuration: returns (wall median ms, process CPU median ms)
                (double, double) T(Action act)
                {
                    for (int i = 0; i < 3; i++) act();
                    var w = new List<double>();
                    var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;   // CPU time of the whole loop / repeat (the timer ticks at 15.6 ms)
                    for (int i = 0; i < repeat; i++)
                    {
                        var sw = Stopwatch.StartNew();
                        act();
                        w.Add(sw.Elapsed.TotalMilliseconds);
                    }
                    double cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / repeat;
                    return (Median(w), cpu);
                }
                var feKaldi = T(() => kaldi.Compute(seg));
                var feNemo = T(() => nemo.Compute(seg));
                var fb = kaldi.Compute(seg); var (mel, n) = nemo.Compute(seg);
                var gCam = T(() => RunSingle(cam, ro, cam.InputMetadata.Keys.First(), "embedding", fb));
                var gTn = T(() => RunTitanet(tn, ro, mel, n));
                var sep = T(() => { var f1 = kaldi.Compute(seg); RunSingle(cam, ro, cam.InputMetadata.Keys.First(), "embedding", f1); var (m2, n2) = nemo.Compute(seg); RunTitanet(tn, ro, m2, n2); });
                var hW = T(() => RunWave(hw, ro, seg));
                var hS = hs is null ? (0, 0) : T(() => RunWave(hs, ro, seg));
                var hF = hf is null ? (0, 0) : T(() => { var f1 = kaldi.Compute(seg); var (m2, n2) = nemo.Compute(seg); RunFeatures(hf, ro, f1, m2, n2); });
                var hWp = T(() => RunWave(hwPar, ro, seg));
                var hFp = hfPar is null ? (0, 0) : T(() => { var f1 = kaldi.Compute(seg); var (m2, n2) = nemo.Compute(seg); RunFeatures(hfPar, ro, f1, m2, n2); });
                Console.WriteLine($"threads={th} audio={sec}s | C# fbank {feKaldi.Item1:F1} ms, C# NeMo mel {feNemo.Item1:F1} ms | graphs: CAM++ {gCam.Item1:F1}, TitaNet-S {gTn.Item1:F1} | " +
                                  $"SEPARATE (2 sessions + 2 front ends) wall {sep.Item1:F1} / cpu {sep.Item2:F1} | HYBRID waveform(conv) {hW.Item1:F1} / {hW.Item2:F1}, waveform(stft) {hS.Item1:F1} / {hS.Item2:F1}, features+C# fronts {hF.Item1:F1} / {hF.Item2:F1} | " +
                                  $"PARALLEL exec (inter-op 2): waveform {hWp.Item1:F1} / {hWp.Item2:F1}, features {hFp.Item1:F1} / {hFp.Item2:F1}");
            }
        }
        return 0;
    }
}
}
