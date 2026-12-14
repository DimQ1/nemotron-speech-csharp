// WebGpuShare - several WebGPU users in one process.
//   multi --wav f.wav --components asr,diar,embed [--asr <nemotron dir>] [--diar <diarization folder>] [--embed <speaker model folder>]
//         [--loops 2] [--paced] [--late 5 (create diar/embed 5 s after the ASR started)] [--sequential-create] [--ep-asr webgpu:hp] [--ep-diar webgpu] [--ep-embed webgpu]
//   turns  --wav f.wav --diar <diarization folder>   the same file through the INT8 CPU graph, the fp32 CPU graph and the fp32 WebGPU graph (one after the other, offline-style feed):
//          turns, speech seconds and the frame-level difference of the per-channel activity (10 ms frames; a DER-equivalent against the INT8 CPU run).
//   host   --wav f.wav --diar <folder> --embed <folder> [--ep webgpu] [--paced] [--kill-after 30]   TWO processes: this process feeds the file to a worker
//          process (this exe, mode 'worker') that runs the diarizer + embedder; segments and vectors come back over the pipes.
//   Every component runs on its own thread over the same file (looped). Unpaced = as fast as it goes (maximum overlap, the crash hunt);
//   --paced = audio at 1x (real-time lag and latency). Prints one line per component and the process totals; exit code 0 = no crash.
using System.Diagnostics;
using SpeechLib;
using SpeechLib.Diarization;
using SpeechLib.Nemotron;

var a = Args.Parse(args);
return a.Cmd switch
{
    "multi" => Multi(a),
    "turns" => Turns(a),
    "worker" => Worker.Run(a),
    "host" => Host.Run(a),
    _ => Usage(),
};

static int Usage()
{
    Console.WriteLine("commands: multi | turns | worker | host (see the header of Program.cs)");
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

static int Turns(Args a)
{
    var wav = ReadWav(a.Req("wav"));
    var folder = a.Req("diar");
    var runs = new List<(string Name, IReadOnlyList<SpeakerTurn> Turns, string Provider)>();
    foreach (var (name, ep, precision) in new[] { ("int8-cpu", "cpu", DiarizationPrecision.Int8), ("fp32-cpu", "cpu", DiarizationPrecision.Fp32), ("fp32-webgpu", "webgpu", DiarizationPrecision.Auto) })
    {
        using var model = DiarizationModel.Load(new DiarizationModelOptions { ModelFolder = folder, Precision = precision, Threads = 4, DisableThreadSpinning = true, ExecutionProvider = ep });
        using var diar = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });
        for (int i = 0; i < wav.Length; i += 1600) diar.Feed(wav.AsSpan(i, Math.Min(1600, wav.Length - i)));
        diar.Flush();
        runs.Add((name, diar.GetTurns(), $"{model.Provider.Effective}/{model.Provider.Precision}"));
    }
    int frames = wav.Length / 160 + 1;
    bool[][] Activity(IReadOnlyList<SpeakerTurn> turns)
    {
        var act = Enumerable.Range(0, 8).Select(_ => new bool[frames]).ToArray();
        foreach (var t in turns)
            for (int f = (int)(t.Start * 100); f < Math.Min(frames, (int)(t.End * 100)); f++) act[t.Speaker][f] = true;
        return act;
    }
    var reference = Activity(runs[0].Turns);
    double speech = reference.Sum(c => c.Count(x => x)) / 100.0;
    foreach (var (name, turns, provider) in runs)
    {
        var act = Activity(turns);
        double xor = 0, own = act.Sum(c => c.Count(x => x)) / 100.0;
        for (int k = 0; k < 8; k++) for (int f = 0; f < frames; f++) if (act[k][f] != reference[k][f]) xor++;
        Console.WriteLine($"{name,-12} {provider,-12} turns={turns.Count,3} speech(channel-seconds)={own,6:F1}  frame difference to int8-cpu {xor / 100.0,6:F2} s = {100 * xor / 100.0 / speech,5:F2} % of its speech");
    }
    return 0;
}

static int Multi(Args a)
{
    var wav = ReadWav(a.Req("wav"));
    var comps = (a.Get("components") ?? "asr,diar,embed").Split(',');
    int loops = int.Parse(a.Get("loops") ?? "2");
    bool paced = a.Has("paced");
    double audioSeconds = wav.Length / 16000.0 * loops;
    Console.WriteLine($"sharing={Environment.GetEnvironmentVariable("SPEECHLIB_WEBGPU_SHARING") ?? "exclusive"} components={string.Join('+', comps)} audio={audioSeconds:F0}s paced={paced}");

    var report = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
    var ready = new CountdownEvent(comps.Length);
    var go = new ManualResetEventSlim(false);
    var threads = new List<Thread>();
    var proc = Process.GetCurrentProcess();
    var cpu0 = proc.TotalProcessorTime;
    object createGate = new();
    bool sequential = a.Has("sequential-create");
    double late = double.Parse(a.Get("late") ?? "0");   // diar/embed are created this many seconds AFTER the ASR started running (the live case: the recording starts later than the app)

    void Start(string name, Action<string> body)
    {
        var t = new Thread(() =>
        {
            try { body(name); }
            catch (Exception e) { report[name] = $"FAILED {e.GetType().Name}: {e.Message}"; ready.Signal(); }
        }) { IsBackground = true, Name = name };
        threads.Add(t);
        t.Start();
    }

    T Create<T>(Func<T> make)
    {
        if (!sequential) return make();
        lock (createGate) return make();
    }

    if (comps.Contains("asr")) Start("asr", name =>
    {
        var sw = Stopwatch.StartNew();
        using var asr = Create(() => new NemotronUtteranceRecognizer(a.Req("asr"), a.Get("ep-asr") ?? "webgpu:hp", null, false, new NemotronRecognizerOptions()));
        double load = sw.Elapsed.TotalSeconds;
        var chunk = asr.ChunkSamples;
        var lat = new List<double>(); double worstLag = 0;
        ready.Signal(); go.Wait();
        var wall = Stopwatch.StartNew();
        for (int l = 0; l < loops; l++)
        {
            asr.ResetStreamingState();
            for (int i = 0; i + chunk <= wav.Length; i += chunk)
            {
                double target = (l * wav.Length + i + chunk) / 16000.0;
                if (paced) { while (wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); }
                var t0 = Stopwatch.GetTimestamp();
                asr.ProcessAudio(wav.AsSpan(i, chunk).ToArray());
                lat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                if (paced) worstLag = Math.Max(worstLag, wall.Elapsed.TotalSeconds - target);
            }
        }
        lat.Sort();
        var p = asr.ExecutionProvider;
        report[name] = $"asr   provider={p.Effective} load={load:F1}s chunks={lat.Count} latency ms p50={lat[lat.Count / 2]:F1} p95={lat[(int)(lat.Count * 0.95)]:F1} max={lat[^1]:F1}  wall={wall.Elapsed.TotalSeconds:F1}s RTF={wall.Elapsed.TotalSeconds / audioSeconds:F3}" + (paced ? $" worst lag={worstLag:F2}s" : "") + (p.Reason is null ? "" : $" reason=[{p.Reason}]");
    });

    if (comps.Contains("diar")) Start("diar", name =>
    {
        if (late > 0) { ready.Signal(); go.Wait(); Thread.Sleep((int)(late * 1000)); }
        var sw = Stopwatch.StartNew();
        var folder = a.Req("diar");
        var opts = new DiarizationModelOptions { ModelFolder = folder, Threads = 4, DisableThreadSpinning = true, ExecutionProvider = a.Get("ep-diar") ?? "webgpu", Precision = DiarizationPrecision.Auto };
        if (opts.ExecutionProvider is "cpu") opts.Precision = DiarizationPrecision.Int8;
        using var model = Create(() => DiarizationModel.Load(opts));
        using var diar = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });
        double load = sw.Elapsed.TotalSeconds;
        var lat = new List<double>(); double worstLag = 0;
        if (late <= 0) { ready.Signal(); go.Wait(); }
        var wall = Stopwatch.StartNew();
        const int block = 1600;
        int turns = 0;
        for (int l = 0; l < loops; l++)
        {
            for (int i = 0; i < wav.Length; i += block)
            {
                int n = Math.Min(block, wav.Length - i);
                double target = (l * wav.Length + i + n) / 16000.0;
                if (paced) { while (wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); }
                var t0 = Stopwatch.GetTimestamp();
                diar.Feed(wav.AsSpan(i, n));
                lat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                if (paced) worstLag = Math.Max(worstLag, wall.Elapsed.TotalSeconds - target);
            }
        }
        diar.Flush(); turns = diar.GetTurns().Count;
        lat.Sort();
        var p = model.Provider;
        report[name] = $"diar  provider={p.Effective}/{p.Precision} load={load:F1}s turns={turns} feed ms p50={lat[lat.Count / 2]:F1} p95={lat[(int)(lat.Count * 0.95)]:F1} max={lat[^1]:F1}  wall={wall.Elapsed.TotalSeconds:F1}s RTF={wall.Elapsed.TotalSeconds / audioSeconds:F3}" + (paced ? $" worst lag={worstLag:F2}s" : "") + (p.Reason is null ? "" : $" reason=[{p.Reason}]");
    });

    if (comps.Contains("embed")) Start("embed", name =>
    {
        if (late > 0) { ready.Signal(); go.Wait(); Thread.Sleep((int)(late * 1000)); }
        var sw = Stopwatch.StartNew();
        using var emb = Create(() => SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = a.Req("embed"), Threads = 1, ExecutionProvider = a.Get("ep-embed") ?? "webgpu" }));
        double load = sw.Elapsed.TotalSeconds;
        var lat = new List<double>();
        if (late <= 0) { ready.Signal(); go.Wait(); }
        var wall = Stopwatch.StartNew();
        int win = 48000, count = 0;
        for (int l = 0; l < loops; l++)
        {
            for (int sec = 3; sec * 16000 <= wav.Length; sec++)
            {
                double target = (l * wav.Length + sec * 16000) / 16000.0;
                if (paced) { while (wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); }
                var t0 = Stopwatch.GetTimestamp();
                emb.Embed(wav.AsSpan(sec * 16000 - win, win));
                lat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); count++;
            }
        }
        lat.Sort();
        var p = emb.Provider;
        report[name] = $"embed provider={p.Effective} load={load:F1}s embeddings={count} latency ms p50={lat[lat.Count / 2]:F1} p95={lat[(int)(lat.Count * 0.95)]:F1} max={lat[^1]:F1}  wall={wall.Elapsed.TotalSeconds:F1}s" + (p.Reason is null ? "" : $" reason=[{p.Reason}]");
    });

    ready.Wait();
    Console.WriteLine("all components loaded; running");
    go.Set();
    foreach (var t in threads) t.Join();
    proc.Refresh();
    foreach (var (k, v) in report.OrderBy(x => x.Key)) Console.WriteLine(v);
    var st = WebGpuScheduler.Shared.Stats;
    Console.WriteLine($"process CPU {(proc.TotalProcessorTime - cpu0).TotalSeconds:F1}s ({(proc.TotalProcessorTime - cpu0).TotalSeconds / audioSeconds:F2} cores of audio), peak working set {proc.PeakWorkingSet64 / 1048576} MB, private {proc.PrivateMemorySize64 / 1048576} MB; scheduler calls={st.Calls} waited={st.Waits} total wait {st.Waited.TotalSeconds:F1}s");
    return report.Values.Any(v => v.StartsWith("FAILED")) ? 3 : 0;
}

sealed class Args
{
    private readonly Dictionary<string, string> _d = new();
    public string Cmd { get; private set; } = "";
    public static Args Parse(string[] argv)
    {
        var r = new Args { Cmd = argv.Length > 0 ? argv[0] : "" };
        for (int i = 1; i < argv.Length; i++)
            if (argv[i].StartsWith("--")) r._d[argv[i][2..]] = i + 1 < argv.Length && !argv[i + 1].StartsWith("--") ? argv[++i] : "true";
        return r;
    }
    public string? Get(string k) => _d.GetValueOrDefault(k);
    public string Req(string k) => Get(k) ?? throw new ArgumentException($"--{k} required");
    public bool Has(string k) => _d.ContainsKey(k);
}
