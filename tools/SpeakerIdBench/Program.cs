// SpeakerIdBench - speaker-identification spike (see docs/research/asr/speaker-identification-spike.md)
//
//   parity   --model m.onnx --kind wespeaker|3dspeaker --wav a.wav [--features out.f32] [--emb out.f32]
//            Kaldi fbank + embedding in C#; compare with embed_clips/knf in Python (compare_parity.py).
//   cost     --model m.onnx --kind ... --wav long.wav [--threads 1,2] [--seconds 1,2,3,5,10] [--repeat 20]
//            ms per embedding (features and graph separately) on an idle CPU, sequential.
//   hybrid-parity / hybrid-cost: see HybridBench.cs (section 13, hybrid CAM++ + TitaNet-small graph)
//   combined --wav conv.wav --asr <parakeet dir> --diar <diarization dir> --model m.onnx --kind ...
//            [--only asr,diar,embed (any subset)] [--paced] [--diar-threads 4] [--embed-threads 1] [--embed-win 3]
//            [--embed-folder <model folder> [--embed-ep webgpu]] (the production embedder instead of the spike class)
//            [--diar-preset low_latency|ncpp_v3_streaming|eco_2s|...] [--diar-nospin] (session.intra_op.allow_spinning=0 on the diarizer)
//            streaming Parakeet + StreamingDiarizer + one embedding of the last --embed-win seconds per second of audio,
//            alone (--only) or concurrently; unpaced (throughput) or paced at real time (CPU load, lag).
using System.Collections.Concurrent;
using System.Diagnostics;
using SpeakerIdBench;
using SpeakerEmbedder = SpeakerIdBench.SpeakerEmbedder; // the spike class (any model kind); SpeechLib.Diarization has the production one
using SpeechLib;
using SpeechLib.Diarization;
using SpeechLib.ParakeetTdt;

var a = Args.Parse(args);
string cmd = args.Length > 0 ? args[0] : "";
float[] ReadWav(string p)
{
    using var fs = File.OpenRead(p);
    using var br = new BinaryReader(fs);
    br.ReadBytes(12);
    int ch = 1, sr = 16000, bits = 16;
    while (fs.Position < fs.Length)
    {
        var id = new string(br.ReadChars(4)); int len = br.ReadInt32();
        if (id == "fmt ") { br.ReadInt16(); ch = br.ReadInt16(); sr = br.ReadInt32(); br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16(); br.ReadBytes(len - 16); }
        else if (id == "data")
        {
            if (bits != 16 || sr != 16000) throw new NotSupportedException("16 kHz PCM16 only");
            int n = len / 2 / ch; var s = new float[n];
            for (int i = 0; i < n; i++) { short v = br.ReadInt16(); for (int c = 1; c < ch; c++) br.ReadInt16(); s[i] = v / 32768f; }
            return s;
        }
        else br.ReadBytes(len);
    }
    throw new InvalidDataException("no data chunk");
}

switch (cmd)
{
    case "parity":
    {
        using var e = new SpeakerEmbedder(a.Req("model"), a.Req("kind"), 1);
        var wav = ReadWav(a.Req("wav"));
        var f = e.Features(wav);
        var emb = e.EmbedFeatures(f);
        if (a.Get("features") is { } fp) File.WriteAllBytes(fp, f.SelectMany(r => r).SelectMany(BitConverter.GetBytes).ToArray());
        if (a.Get("emb") is { } ep) File.WriteAllBytes(ep, emb.SelectMany(BitConverter.GetBytes).ToArray());
        Console.WriteLine($"frames={f.Length} dim={emb.Length} first={string.Join(",", emb.Take(4).Select(x => x.ToString("F5")))}");
        return 0;
    }
    case "cost":
    {
        var wav = ReadWav(a.Req("wav"));
        int repeat = int.Parse(a.Get("repeat") ?? "20");
        foreach (int th in (a.Get("threads") ?? "1,2").Split(',').Select(int.Parse))
        {
            using var e = new SpeakerEmbedder(a.Req("model"), a.Req("kind"), th);
            foreach (double sec in (a.Get("seconds") ?? "1,2,3,5,10").Split(',').Select(double.Parse))
            {
                int n = (int)(sec * 16000); var seg = wav.AsSpan(16000, n).ToArray();
                for (int w = 0; w < 3; w++) e.Embed(seg); // warm-up
                var tf = new List<double>(); var tm = new List<double>();
                for (int r = 0; r < repeat; r++)
                {
                    var sw = Stopwatch.StartNew(); var f = e.Features(seg); double t1 = sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); e.EmbedFeatures(f); double t2 = sw.Elapsed.TotalMilliseconds;
                    tf.Add(t1); tm.Add(t2);
                }
                tf.Sort(); tm.Sort();
                Console.WriteLine($"threads={th} audio={sec,4}s  features median {tf[tf.Count / 2],6:F1} ms  graph median {tm[tm.Count / 2],7:F1} ms  (p90 graph {tm[(int)(tm.Count * 0.9)],7:F1})  total {tf[tf.Count / 2] + tm[tm.Count / 2],7:F1} ms");
            }
        }
        return 0;
    }
    case "combined":
        return Combined.Run(a, ReadWav(a.Req("wav")));
    case "hybrid-parity":
        return HybridBench.Parity(a, ReadWav);
    case "hybrid-webgpu":
        return HybridBench.WebGpuCheck(a, ReadWav);
    case "hybrid-cost":
        return HybridBench.Cost(a, ReadWav);
    default:
        Console.WriteLine("commands: parity | cost | combined | hybrid-parity | hybrid-cost (see the header of Program.cs)");
        return 1;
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

static class Combined
{
    public static int Run(Args a, float[] wav)
    {
        string? only = a.Get("only");
        bool paced = a.Has("paced");
        int diarThreads = int.Parse(a.Get("diar-threads") ?? "4");
        int embThreads = int.Parse(a.Get("embed-threads") ?? "1");
        double embWin = double.Parse(a.Get("embed-win") ?? "3");
        double audioSec = wav.Length / 16000.0;
        var onlySet = only?.Split(','); bool useAsr = onlySet is null || onlySet.Contains("asr"), useDiar = onlySet is null || onlySet.Contains("diar"), useEmb = onlySet is null || onlySet.Contains("embed");

        ParakeetTdtRecognizer? asr = useAsr ? new ParakeetTdtRecognizer(a.Req("asr")) : null;
        var presetKey = a.Get("diar-preset") ?? "low_latency";
        var preset = Enum.GetValues<DiarizationPreset>().First(p => DiarizationConfig.ConfigKey(p) == presetKey);
        StreamingDiarizer? diar = useDiar
            ? StreamingDiarizer.Create(
                new DiarizationModelOptions { ModelFolder = a.Req("diar"), Threads = diarThreads, DisableThreadSpinning = a.Has("diar-nospin") },
                new StreamingDiarizerOptions { Preset = preset })
            : null;
        // --embed-folder <model folder> runs the PRODUCTION embedder (SpeechLib.Diarization.SpeakerEmbedder: real-FFT fbank, optional
        // --embed-ep webgpu) instead of the spike class of --model/--kind (phase 1 numbers).
        SpeakerEmbedder? emb = useEmb && a.Get("embed-folder") is null ? new SpeakerEmbedder(a.Req("model"), a.Req("kind"), embThreads) : null;
        SpeechLib.Diarization.SpeakerEmbedder? prod = useEmb && a.Get("embed-folder") is { } ef
            ? SpeechLib.Diarization.SpeakerEmbedder.Load(new SpeechLib.Diarization.SpeakerEmbedderOptions { ModelFolder = ef, Threads = embThreads, ExecutionProvider = a.Get("embed-ep") })
            : null;
        if (prod is not null) Console.WriteLine($"embedder: production, provider effective={prod.Provider.Effective} reason={prod.Provider.Reason}");
        // warm-up (not measured)
        asr?.ProcessAudio(new float[asr.ChunkSamples]); asr?.ResetStreamingState();
        emb?.Embed(wav.AsSpan(0, 48000)); prod?.Embed(wav.AsSpan(0, 48000));

        const int Block = 1600; // 0.1 s, the capture batch size
        var qs = new[] { new BlockingCollection<(int, int)>(), new BlockingCollection<(int, int)>(), new BlockingCollection<(int, int)>() };
        var done = new double[3];
        var busy = new double[3];
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var threads = new List<Thread>();

        void Consumer(int idx, Action<int, int> work)
        {
            var t = new Thread(() =>
            {
                foreach (var (s, e) in qs[idx].GetConsumingEnumerable())
                {
                    var sw = Stopwatch.StartNew(); work(s, e); busy[idx] += sw.Elapsed.TotalSeconds;
                }
                done[idx] = wall.Elapsed.TotalSeconds;
            }) { IsBackground = true };
            threads.Add(t); t.Start();
        }
        int asrBuf = 0; var asrPending = new List<float>();
        if (asr is not null) Consumer(0, (s, e) =>
        {
            asrPending.AddRange(wav.AsSpan(s, e - s).ToArray());
            while (asrPending.Count >= asr.ChunkSamples) { asr.ProcessAudio(asrPending.GetRange(0, asr.ChunkSamples).ToArray()); asrPending.RemoveRange(0, asr.ChunkSamples); asrBuf++; }
        });
        if (diar is not null) Consumer(1, (s, e) => diar.Feed(wav.AsSpan(s, e - s)));
        int embCount = 0; int nextEmb = 16000;
        if (emb is not null || prod is not null) Consumer(2, (s, e) =>
        {
            while (nextEmb <= e)
            {
                int n = (int)(embWin * 16000), st = Math.Max(0, nextEmb - n);
                if (prod is not null) prod.Embed(wav.AsSpan(st, nextEmb - st)); else emb!.Embed(wav.AsSpan(st, nextEmb - st)); embCount++; nextEmb += 16000;
            }
        });

        for (int s = 0; s < wav.Length; s += Block)
        {
            int e = Math.Min(wav.Length, s + Block);
            if (paced) { double target = e / 16000.0; while (wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); }
            for (int i = 0; i < 3; i++) if (qs[i].Count >= 0) qs[i].Add((s, e));
        }
        double fedAt = wall.Elapsed.TotalSeconds;
        foreach (var q in qs) q.CompleteAdding();
        foreach (var t in threads) t.Join();
        double total = wall.Elapsed.TotalSeconds;
        var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
        diar?.Flush();
        Console.WriteLine($"diar={(useDiar ? $"{presetKey} threads={diarThreads} spin={(a.Has("diar-nospin") ? "off" : "on")}" : "-")}");
        Console.WriteLine($"mode={(paced ? "paced(1x)" : "unpaced")} only={only ?? "all"} audio={audioSec:F1}s feed-end={fedAt:F1}s wall={total:F1}s  RTF(wall/audio)={total / audioSec:F3}  CPU={cpu:F1}s = {cpu / audioSec:F2} cores-of-audio ({cpu / total:F2} avg busy cores)");
        string[] names = ["asr", "diar", "embed"];
        for (int i = 0; i < 3; i++)
            if (done[i] > 0) Console.WriteLine($"  {names[i],-6} finished at {done[i]:F1}s (lag after audio end {Math.Max(0, done[i] - (paced ? audioSec : done[i])):F1}s), busy {busy[i]:F1}s = {busy[i] / audioSec:F3} s per audio s");
        if (emb is not null || prod is not null) Console.WriteLine($"  embeddings: {embCount} x {embWin:F0}s window, {busy[2] / Math.Max(1, embCount) * 1000:F1} ms each (in this run)");
        asr?.Dispose(); diar?.Dispose(); emb?.Dispose(); prod?.Dispose();
        return 0;
    }
}
