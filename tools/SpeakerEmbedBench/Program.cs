// SpeakerEmbedBench - measurements of the speaker embedder (voice library phase 2).
//
//   parity    --folder <model folder> --ref-dir <titanet reference dir> --model large|small
//             TitaNet vectors of the saved Python reference wavs, cosine against the saved reference embeddings.
//   fbank     --wav long.wav [--repeat 200]       legacy double-complex fbank vs the new float real-FFT one: features, ms, embedding cosine (needs --folder)
//   cost      --folder f --wav long.wav [--threads 1,2,4] [--seconds 1,3,5] [--repeat 30] [--ep cpu|webgpu]
//             ms per embedding (front end + graph), process CPU seconds per call, median over --repeat runs.
//   batch     --folder f --wav long.wav [--threads 1,2,4] [--seconds 3] [--sizes 1,2,4,8,16] [--repeat 20]
//             one graph run for N equal-length windows against N single runs; max vector difference.
//   gpu-child --folder f --wav long.wav [--seconds 1,3,5] [--repeat 30] [--hold-asr-gate]
//             WebGPU run, ALWAYS started through gpu-child.ps1 (child process, time limit). Prints the provider that was really used.
using System.Diagnostics;
using System.Text.Json;
using SpeakerEmbedBench;
using SpeechLib.Diarization;

var a = Args.Parse(args);
switch (args.Length > 0 ? args[0] : "")
{
    case "parity": return Parity(a);
    case "fbank": return FbankCmp(a);
    case "cost": return Cost(a);
    case "batch": return Batch(a);
    case "gpu-child": return Cost(a);
    default:
        Console.WriteLine("commands: parity | fbank | cost | batch | gpu-child (see the header of Program.cs)");
        return 1;
}

static float[] ReadWav(string p)
{
    var b = File.ReadAllBytes(p);
    int pos = 12;
    while (pos + 8 <= b.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
        int len = BitConverter.ToInt32(b, pos + 4);
        if (id == "data")
        {
            var s = new float[Math.Min(len, b.Length - pos - 8) / 2];
            for (int i = 0; i < s.Length; i++) s[i] = BitConverter.ToInt16(b, pos + 8 + i * 2) / 32768f;
            return s;
        }
        pos += 8 + len;
    }
    throw new InvalidDataException("no data chunk");
}

static double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }

static double Cosine(float[] x, float[] y)
{
    double d = 0, nx = 0, ny = 0;
    for (int i = 0; i < x.Length; i++) { d += (double)x[i] * y[i]; nx += (double)x[i] * x[i]; ny += (double)y[i] * y[i]; }
    return d / Math.Sqrt(nx * ny);
}

static int Parity(Args a)
{
    using var e = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = a.Req("folder"), Threads = 1 });
    string model = a.Req("model");
    var refs = JsonDocument.Parse(File.ReadAllText(Path.Combine(a.Req("ref-dir"), $"titanet_{model}_embeddings.json"))).RootElement;
    double worst = 1;
    foreach (var prop in refs.EnumerateObject())
    {
        var wav = ReadWav(Path.Combine(a.Req("ref-dir"), prop.Name + ".wav"));
        var emb = e.Embed(wav);
        if (emb is null) { Console.WriteLine($"{prop.Name,-10} too short"); continue; }
        var l2 = prop.Value.GetProperty("l2").EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        double cos = Cosine(emb.Vector, l2);
        double maxd = emb.Vector.Zip(l2).Max(p => Math.Abs(p.First - p.Second));
        worst = Math.Min(worst, cos);
        Console.WriteLine($"{prop.Name,-10} samples={wav.Length,7} cosine={cos:F7} maxdiff={maxd:E2}");
    }
    Console.WriteLine($"worst cosine {worst:F7}");
    return worst >= 0.999 ? 0 : 2;
}

static int FbankCmp(Args a)
{
    var wav = ReadWav(a.Req("wav"));
    int repeat = int.Parse(a.Get("repeat") ?? "200");
    var legacy = new LegacyKaldiFbank(LegacyFbankWindow.Povey, 1f);
    var current = new KaldiFbank(FbankWindow.Povey, 1f);
    SpeakerEmbedder? emb = a.Get("folder") is { } f ? SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = f }) : null;
    foreach (double sec in (a.Get("seconds") ?? "1,3,5,10").Split(',').Select(double.Parse))
    {
        var seg = wav.AsSpan(16000, (int)(sec * 16000)).ToArray();
        for (int w = 0; w < 20; w++) { legacy.Compute(seg); current.Compute(seg); }
        var tl = new List<double>(); var tn = new List<double>();
        for (int r = 0; r < repeat; r++)
        {
            var sw = Stopwatch.StartNew(); legacy.Compute(seg); tl.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart(); current.Compute(seg); tn.Add(sw.Elapsed.TotalMilliseconds);
        }
        var fl = legacy.Compute(seg); var fn = current.Compute(seg);
        double maxd = 0; for (int i = 0; i < fl.Length; i++) maxd = Math.Max(maxd, Math.Abs(fl[i] - fn[i]));
        string cos = "";
        if (emb is not null)
        {
            var e1 = emb.Embed(seg)!.Vector;
            // the legacy features through the same graph: the embedding the first production version gave
            var e0 = emb.EmbedFeatures(fl, fl.Length / 80, seg.Length).Vector;
            cos = $" embedding cosine legacy-vs-new {Cosine(e0, e1):F8}";
        }
        Console.WriteLine($"audio {sec,4}s  legacy {Median(tl),7:F3} ms  new {Median(tn),7:F3} ms  speedup {Median(tl) / Median(tn),5:F2}x  max feature diff {maxd:E2}{cos}");
    }
    return 0;
}

static int Cost(Args a)
{
    var wav = ReadWav(a.Req("wav"));
    int repeat = int.Parse(a.Get("repeat") ?? "30");
    string? ep = a.Get("ep");
    foreach (int th in (a.Get("threads") ?? "1").Split(',').Select(int.Parse))
    {
        using var e = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = a.Req("folder"), Threads = th, ExecutionProvider = ep });
        Console.WriteLine($"provider requested={e.Provider.Requested} effective={e.Provider.Effective} adapter={e.Provider.Adapter} reason={e.Provider.Reason}");
        foreach (double sec in (a.Get("seconds") ?? "1,3,5").Split(',').Select(double.Parse))
        {
            var seg = wav.AsSpan(16000, (int)(sec * 16000)).ToArray();
            for (int w = 0; w < 5; w++) e.Embed(seg);
            var ms = new List<double>(); var cpu = new List<double>();
            var proc = Process.GetCurrentProcess();
            for (int r = 0; r < repeat; r++)
            {
                proc.Refresh(); var c0 = proc.TotalProcessorTime;
                var sw = Stopwatch.StartNew(); e.Embed(seg); ms.Add(sw.Elapsed.TotalMilliseconds);
                proc.Refresh(); cpu.Add((proc.TotalProcessorTime - c0).TotalMilliseconds);
            }
            Console.WriteLine($"threads={th} audio={sec,4}s  median {Median(ms),7:F2} ms  p90 {ms[(int)(ms.Count * 0.9)],7:F2} ms  process CPU {Median(cpu),7:F1} ms/call  effective={e.Provider.Effective}");
        }
    }
    return 0;
}

static int Batch(Args a)
{
    var wav = ReadWav(a.Req("wav"));
    int repeat = int.Parse(a.Get("repeat") ?? "20");
    foreach (int th in (a.Get("threads") ?? "1").Split(',').Select(int.Parse))
    {
        using var e = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = a.Req("folder"), Threads = th });
        foreach (double sec in (a.Get("seconds") ?? "3").Split(',').Select(double.Parse))
        foreach (int n in (a.Get("sizes") ?? "1,2,4,8,16").Split(',').Select(int.Parse))
        {
            int len = (int)(sec * 16000);
            var windows = Enumerable.Range(0, n).Select(i => wav.AsSpan(16000 + i * 8000, len).ToArray()).ToList();
            for (int w = 0; w < 3; w++) { e.EmbedBatch(windows); foreach (var x in windows) e.Embed(x); }
            var tb = new List<double>(); var ts = new List<double>();
            for (int r = 0; r < repeat; r++)
            {
                var sw = Stopwatch.StartNew(); var b = e.EmbedBatch(windows); tb.Add(sw.Elapsed.TotalMilliseconds);
                sw.Restart(); foreach (var x in windows) e.Embed(x); ts.Add(sw.Elapsed.TotalMilliseconds);
            }
            var batch = e.EmbedBatch(windows);
            double worst = 1; double maxd = 0;
            for (int i = 0; i < n; i++)
            {
                var single = e.Embed(windows[i])!.Vector;
                worst = Math.Min(worst, Cosine(single, batch[i]!.Vector));
                maxd = Math.Max(maxd, single.Zip(batch[i]!.Vector).Max(p => Math.Abs(p.First - p.Second)));
            }
            Console.WriteLine($"threads={th} window={sec}s N={n,2}  batch {Median(tb),8:F2} ms ({Median(tb) / n,6:F2}/window)  sequential {Median(ts),8:F2} ms ({Median(ts) / n,6:F2}/window)  min cosine {worst:F8} max diff {maxd:E1}");
        }
    }
    return 0;
}

sealed class Args
{
    private readonly Dictionary<string, string> _d = new();
    public static Args Parse(string[] argv)
    {
        var r = new Args();
        for (int i = 1; i < argv.Length; i++)
            if (argv[i].StartsWith("--")) r._d[argv[i][2..]] = i + 1 < argv.Length && !argv[i + 1].StartsWith("--") ? argv[++i] : "true";
        return r;
    }
    public string? Get(string k) => _d.GetValueOrDefault(k);
    public string Req(string k) => Get(k) ?? throw new ArgumentException($"--{k} required");
    public bool Has(string k) => _d.ContainsKey(k);
}
