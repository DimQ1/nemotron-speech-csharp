// IdleCpuEval: what does a live recording cost when nothing is said?
//
//   IdleCpuEval gen <outDir> [--clips <Test-Audio/cv17>] [--seconds 120]
//       writes sil.wav (digital silence), room50/room55/room60.wav (pink noise + mains hum at -50/-55/-60 dBFS RMS),
//       speech-en.wav, speech-ru.wav (Common Voice clips with room-tone gaps), mix-en.wav, mix-ru.wav (30 s speech, 60 s room tone, 30 s speech)
//   IdleCpuEval diarcmp <wav> [--models-root <models>]
//       runs the real live diarizer (int8, CPU) over the file twice, with and without the quiet-chunk shortcut, as fast as possible, and
//       compares the speaker timelines and turns (the shortcut must not change them) and the number of model chunks.
//   IdleCpuEval run --model <folder> --audio <wav> [--label x] [--lang auto] [--diar] [--voices] [--chunk-ms 100] [--seconds N]
//                   [--models-root <models>] [--csv result.csv]
//       builds the recognizer the way the Uno RecognitionService does (RecognizerFactory options, NemotronStreamPolicy, warm-up, the
//       recognition pipeline of Core), optionally the live speaker labels (LiveDiarizationStage + LiveSpeakerSession) and the
//       live voice probe, feeds the file in REAL time (paced batches on the clock, as live capture does) and reports the CPU time of the
//       whole process per second of audio.
//
// Feeds files only: no microphone, no loopback, no playback. CPU execution provider only.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SpeechLib;
using SpeechLib.Diarization;
using SpeechLib.Nemotron;
using SpeechLib.Providers;
using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;

if (args.Length == 0 || args[0] is not ("gen" or "run" or "diarcmp"))
{
    Console.WriteLine("usage: IdleCpuEval gen <outDir> | run --model <folder> --audio <wav> [--label x] [--lang auto] [--diar] [--voices] [--chunk-ms 100] [--seconds N]");
    return 1;
}

if (args[0] == "diarcmp")
    return DiarCompare.Run(args);
return args[0] == "gen" ? Gen.Run(args) : await Runner.Run(args);

internal static class Wav
{
    public static float[] Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var id = Encoding.ASCII.GetString(bytes, pos, 4);
            var length = BitConverter.ToInt32(bytes, pos + 4);
            if (id == "data")
            {
                var result = new float[Math.Min(length, bytes.Length - pos - 8) / 2];
                for (var i = 0; i < result.Length; i++)
                    result[i] = BitConverter.ToInt16(bytes, pos + 8 + i * 2) / 32768f;
                return result;
            }
            pos += 8 + length;
        }
        throw new InvalidDataException($"{path} has no data chunk");
    }

    public static void Write(string path, float[] samples)
    {
        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + samples.Length * 2);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(samples.Length * 2);
        foreach (var s in samples)
            w.Write((short)Math.Clamp((int)MathF.Round(s * 32768f), -32768, 32767));
    }
}

internal static class Gen
{
    // Paul Kellet's economy pink filter on white noise, then scaled to the wanted RMS; plus a 50 Hz hum 10 dB below the noise.
    public static float[] RoomTone(int samples, double rmsDb, int seed)
    {
        var rng = new Random(seed);
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        var x = new float[samples];
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            var white = rng.NextDouble() * 2 - 1;
            b0 = 0.99886 * b0 + white * 0.0555179; b1 = 0.99332 * b1 + white * 0.0750759; b2 = 0.96900 * b2 + white * 0.1538520;
            b3 = 0.86650 * b3 + white * 0.3104856; b4 = 0.55000 * b4 + white * 0.5329522; b5 = -0.7616 * b5 - white * 0.0168980;
            var pink = b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362; b6 = white * 0.115926;
            x[i] = (float)pink;
            sum += pink * pink;
        }
        var rms = Math.Sqrt(sum / samples);
        var target = Math.Pow(10, rmsDb / 20);
        var gain = target / rms;
        var hum = target * Math.Pow(10, -10.0 / 20) * Math.Sqrt(2);
        for (var i = 0; i < samples; i++)
            x[i] = (float)(x[i] * gain + hum * Math.Sin(2 * Math.PI * 50 * i / 16000.0));
        return x;
    }

    private static float[] Clip(string path)
    {
        var x = Wav.Read(path);
        var peak = x.Length == 0 ? 0 : x.Max(Math.Abs);
        if (peak > 0)
        {
            var g = 0.35f / peak; // speech at a normal microphone level: peak about -9 dBFS
            for (var i = 0; i < x.Length; i++) x[i] *= g;
        }
        return x;
    }

    // Concatenates clips (cycling) with 0.5 s of -60 dBFS room tone in between until the wanted length is reached.
    private static float[] Speech(string dir, int samples, int seed)
    {
        var files = Directory.GetFiles(dir, "*.wav").OrderBy(f => f).ToArray();
        var rng = new Random(seed);
        var result = new List<float>(samples + 200000);
        var gap = RoomTone(8000, -60, seed + 1);
        var i = rng.Next(files.Length);
        while (result.Count < samples)
        {
            var c = Clip(files[i++ % files.Length]);
            if (c.Length < 16000 || c.Length > 16000 * 12) continue;
            result.AddRange(c);
            result.AddRange(gap);
        }
        return result.Take(samples).ToArray();
    }

    public static int Run(string[] args)
    {
        var outDir = args[1];
        var clips = @"E:\Learn\nemotron-speech-csharp\Test-Audio\cv17";
        var seconds = 120;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--clips") clips = args[++i];
            else if (args[i] == "--seconds") seconds = int.Parse(args[++i]);
        }
        Directory.CreateDirectory(outDir);
        var n = seconds * 16000;
        Wav.Write(Path.Combine(outDir, "sil.wav"), new float[n]);
        foreach (var db in new[] { -50, -55, -60 })
            Wav.Write(Path.Combine(outDir, $"room{-db}.wav"), RoomTone(n, db, 7 + db));
        foreach (var lang in new[] { "en", "ru" })
        {
            var dir = Path.Combine(clips, lang);
            Wav.Write(Path.Combine(outDir, $"speech-{lang}.wav"), Speech(dir, n, 11));
            var q = n / 4;
            var mix = new List<float>(n);
            mix.AddRange(Speech(dir, q, 21));
            mix.AddRange(RoomTone(n / 2, -55, 99));
            mix.AddRange(Speech(dir, q, 22));
            Wav.Write(Path.Combine(outDir, $"mix-{lang}.wav"), mix.ToArray());
        }
        Console.WriteLine($"written to {outDir}");
        return 0;
    }
}

internal static class Runner
{
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static Dictionary<int, double> ThreadCpu()
    {
        var map = new Dictionary<int, double>();
        using var p = Process.GetCurrentProcess();
        foreach (ProcessThread t in p.Threads)
        {
            try { map[t.Id] = t.TotalProcessorTime.TotalSeconds; }
            catch (Exception) { /* exited */ }
        }
        return map;
    }

    private static double ProcessCpu()
    {
        using var p = Process.GetCurrentProcess();
        return p.TotalProcessorTime.TotalSeconds;
    }

    public static async Task<int> Run(string[] args)
    {
        string? model = null, audio = null, csv = null;
        var label = "";
        var lang = "auto";
        var modelsRoot = @"E:\Learn\nemotron-speech-csharp\models";
        var chunkMs = 100;
        double? seconds = null;
        bool diar = false, voices = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--model": model = args[++i]; break;
                case "--audio": audio = args[++i]; break;
                case "--label": label = args[++i]; break;
                case "--lang": lang = args[++i]; break;
                case "--csv": csv = args[++i]; break;
                case "--models-root": modelsRoot = args[++i]; break;
                case "--chunk-ms": chunkMs = int.Parse(args[++i]); break;
                case "--seconds": seconds = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--diar": diar = true; break;
                case "--voices": voices = true; break;
            }
        }
        if (model is null || audio is null)
        {
            Console.WriteLine("--model and --audio are required");
            return 1;
        }

        var samples = Wav.Read(audio);
        if (seconds is { } sec)
            samples = samples.Take((int)(sec * 16000)).ToArray();
        var batch = 16 * chunkMs;

        // ── the recognizer as the Uno app builds it ──
        var load = Stopwatch.StartNew();
        var recognizer = RecognizerFactory.Create(new RecognizerFactoryOptions
        {
            ModelPath = model,
            ExecutionProvider = "cpu",
            Language = lang,
            UseVad = true,
            RepetitionPenalty = 1.1,
            NemotronPauseState = new NemotronPauseStateOptions { Policy = NemotronPauseState.DualBranch, KeepLanguages = ["ru"] },
            NemotronFlushClosingChunks = 1,
        });
        RecognizerWarmup.Run(recognizer);
        var loadSeconds = load.Elapsed.TotalSeconds;
        if (recognizer is IRuntimeConfigurable rc)
        {
            rc.TrySetVad(true);
            rc.TrySetSearchOptions(1, 1.1);
        }
        if (recognizer is ILanguageConfigurable lc && !string.IsNullOrWhiteSpace(lang))
            lc.TrySetLanguage(lang);
        var pipeline = RecognitionPipelineFactory.Create(recognizer);
        recognizer.ResetStreamingState();
        pipeline.Reset();

        // ── live speaker labels (diarizer stage) and live voice probe ──
        LiveSpeakerSession? session = null;
        LiveChannelEmbeddingProbe? probe = null;
        var embeddedWindows = 0;
        if (diar)
        {
            var roots = new[] { Path.Combine(modelsRoot, "diarization") };
            var factory = new OnnxDiarizerFactory(() => roots, () => "cpu");
            var dmodel = factory.Find(null) ?? throw new InvalidOperationException("no diarization model");
            if (voices)
            {
                var vf = new VoiceEmbedderFactory(() => roots, () => new VoiceLibrarySettings { ModelId = "campp-titanet-s-hybrid" }, () => "cpu");
                probe = new LiveChannelEmbeddingProbe(vf.CreateLive() ?? throw new InvalidOperationException("no voice model"));
                probe.Embedded += (_, _, _) => Interlocked.Increment(ref embeddedWindows);
            }
            var stage = new LiveDiarizationStage(dmodel, factory, new LiveDiarizationOptions { Diarizer = new LiveDiarizerOptions { Threads = 4 } });
            session = new LiveSpeakerSession(
                new LiveSpeakerSessionSettings(recognizer.SampleRate, recognizer is IUtteranceStreamingRecognizer, (recognizer as IUtteranceStreamingRecognizer)?.StopHistoryEouSeconds ?? 0),
                stage, probe);
            session.Start();
            var wait = Stopwatch.StartNew();
            while (session.StageState == LiveStageState.Loading && wait.Elapsed < TimeSpan.FromSeconds(120))
                Thread.Sleep(50);
            if (session.StageState != LiveStageState.Running)
                throw new InvalidOperationException("live diarizer did not start: " + session.StageState);
        }

        // let the loaded process settle, then measure what it costs doing nothing
        GC.Collect();
        Thread.Sleep(3000);
        var idleStart = ProcessCpu();
        Thread.Sleep(5000);
        var idleCores = (ProcessCpu() - idleStart) / 5.0;

        var counters0 = Counters(recognizer);
        var threads0 = ThreadCpu();
        var cpu0 = ProcessCpu();
        var decodeThread = (int)GetCurrentThreadId();
        var clock = Stopwatch.StartNew();
        var processWall = 0.0;
        var maxLag = 0.0;
        var words = 0;
        var text = new StringBuilder();
        var n = samples.Length / batch;
        for (var i = 0; i < n; i++)
        {
            var due = TimeSpan.FromMilliseconds((i + 1) * chunkMs) - clock.Elapsed; // a batch exists once it has been recorded
            if (due > TimeSpan.Zero)
                Thread.Sleep(due);
            var b = new float[batch];
            Array.Copy(samples, i * batch, b, 0, batch);
            var t = Stopwatch.GetTimestamp();
            session?.OnAudio(b);
            var step = pipeline.Process(b);
            session?.OnStep(b.Length, step.Tail, step.Committed, step.CommittedWords, step.CommittedContinuesPrevious);
            processWall += Stopwatch.GetElapsedTime(t).TotalSeconds;
            if (step.Committed is { Length: > 0 } c)
            {
                words += c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                if (text.Length < 160) text.Append(c).Append(' ');
            }
            maxLag = Math.Max(maxLag, clock.Elapsed.TotalSeconds - (i + 1) * chunkMs / 1000.0);
        }
        var cpu1 = ProcessCpu();
        var threads1 = ThreadCpu();
        var wall = clock.Elapsed.TotalSeconds;
        var audioSeconds = n * chunkMs / 1000.0;
        var counters1 = Counters(recognizer);

        var decodeCores = threads1.TryGetValue(decodeThread, out var d1) && threads0.TryGetValue(decodeThread, out var d0) ? (d1 - d0) / audioSeconds : double.NaN;
        var top = threads1.Select(kv => (kv.Key, Cpu: kv.Value - (threads0.TryGetValue(kv.Key, out var v) ? v : 0)))
            .OrderByDescending(x => x.Cpu).Take(8).Where(x => x.Cpu > 0.01)
            .Select(x => $"{(x.Key == decodeThread ? "decode" : x.Key.ToString())}:{x.Cpu / audioSeconds:F3}");

        string diarInfo = "";
        if (session is not null)
        {
            var stats = session.ProbeStats;
            var result = await session.CompleteAsync();
            diarInfo = $" diarBusyPerS={result.Result.BusySeconds / Math.Max(1, result.Result.DurationSeconds):F3} diarMaxLag={result.Result.MaxLagSeconds:F2} diarState={result.Result.State}" +
                       (stats is null ? "" : $" embeddings={stats.Embeddings} embedBusyS={stats.BusySeconds:F1} embedSkipped={stats.Skipped}");
            session.Dispose();
        }
        recognizer.Dispose();

        var cores = (cpu1 - cpu0) / audioSeconds;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"RESULT {label} audio={Path.GetFileNameWithoutExtension(audio)} model={Path.GetFileName(model.TrimEnd('\\', '/'))} diar={diar} voices={voices} " +
            $"audioS={audioSeconds:F0} cpuS={cpu1 - cpu0:F1} cores={cores:F3} decodeThreadCores={decodeCores:F3} processWallPerS={processWall / audioSeconds:F3} " +
            $"idleLoadedCores={idleCores:F3} maxLagS={maxLag:F2} words={words} loadS={loadSeconds:F0}{Delta(counters0, counters1)}{diarInfo}");
        Console.WriteLine(line);
        Console.WriteLine("  threads(cores): " + string.Join(" ", top));
        Console.WriteLine("  text: " + text.ToString().Trim());
        if (csv is not null)
            File.AppendAllText(csv, line + Environment.NewLine);
        return 0;
    }

    private static Dictionary<string, double> Counters(IStreamingSpeechRecognizer r)
    {
        var map = new Dictionary<string, double>();
        switch (r)
        {
            case SpeechLib.ParakeetTdt.ParakeetTdtRecognizer p:
                map["encoderRuns"] = p.EncoderRuns;
                map["silenceSkips"] = p.SilenceSkips;
                map["roomToneSkips"] = p.RoomToneSkips;
                map["encodedS"] = p.EncodedSeconds;
                break;
            case NemotronUtteranceRecognizer nem:
                var engine = nem.GetType().GetProperty("Engine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(nem);
                if (engine is NemotronRnntRecognizer e)
                {
                    map["chunks"] = e.ChunksConsumed;
                    map["chunksDropped"] = e.ChunksDropped;
                }
                break;
        }
        return map;
    }

    private static string Delta(Dictionary<string, double> a, Dictionary<string, double> b) =>
        string.Concat(b.Select(kv => string.Create(CultureInfo.InvariantCulture, $" {kv.Key}={kv.Value - (a.TryGetValue(kv.Key, out var v) ? v : 0):F1}")));
}

internal static class DiarCompare
{
    public static int Run(string[] args)
    {
        var wav = args[1];
        var root = args.Length > 3 && args[2] == "--models-root" ? args[3] : @"E:\Learn\nemotron-speech-csharp\models";
        var samples = Wav.Read(wav);
        var folder = Path.Combine(root, "diarization", "nemotron-3-diarization-onnx-int8");
        var results = new List<(StreamingDiarizer D, double Seconds)>();
        foreach (var skip in new[] { false, true })
        {
            var model = DiarizationModel.Load(new DiarizationModelOptions { ModelFolder = folder, Threads = 4, DisableThreadSpinning = true });
            var d = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming, PostProcessing = PostProcessingOptions.Default, SkipQuietChunks = skip });
            var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
            for (var i = 0; i < samples.Length; i += 16000)
                d.Feed(samples.AsSpan(i, Math.Min(16000, samples.Length - i)));
            d.Flush();
            var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
            Console.WriteLine($"skip={skip}: model chunks {d.ModelChunks} skipped {d.SkippedChunks} cpu {cpu:F1} s for {samples.Length / 16000.0:F0} s of audio, turns {d.GetTurns().Count}");
            results.Add((d, cpu));
        }
        var a = results[0].D.Timeline.ToMatrix();
        var b = results[1].D.Timeline.ToMatrix();
        int frames = Math.Min(a.Length, b.Length) / 8, differing = 0;
        double maxDiff = 0;
        for (var f = 0; f < frames; f++)
        {
            var diff = false;
            for (var k = 0; k < 8; k++)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(a[f * 8 + k] - b[f * 8 + k]));
                if ((a[f * 8 + k] >= 0.5f) != (b[f * 8 + k] >= 0.5f)) diff = true;
            }
            if (diff) differing++;
        }
        Console.WriteLine($"frames {frames}: frames with a different active-speaker set {differing}, max probability difference {maxDiff:F3}");
        var ta = results[0].D.GetTurns(); var tb = results[1].D.GetTurns();
        Console.WriteLine("turns without shortcut: " + string.Join(" ", ta.Select(t => $"[{t.Speaker}:{t.Start:F2}-{t.End:F2}]")));
        Console.WriteLine("turns with shortcut:    " + string.Join(" ", tb.Select(t => $"[{t.Speaker}:{t.Start:F2}-{t.End:F2}]")));
        Console.WriteLine(ta.SequenceEqual(tb) ? "TURNS IDENTICAL" : "TURNS DIFFER");
        return 0;
    }
}
