using System.Diagnostics;
using SpeechLib.Diarization;

// Prototype of variant 2 (diarizer + embedder in a helper process): framed messages over stdin/stdout.
//   frame = [type:byte][length:int32 LE][payload]
//   host -> worker: 'A' audio (float32[] 16 kHz) | 'E' embed request (int32 id + float32[]) | 'F' flush | 'Q' quit
//   worker -> host: 'R' ready (utf8: diarizer provider + embedder provider) | 'U' update (double frontier, int turns, turns x (double start, double end, int speaker)) | 'V' embedding (int id + float32[192]) | 'X' error (utf8)
static class Frames
{
    public static void Write(Stream s, byte type, ReadOnlySpan<byte> payload)
    {
        Span<byte> head = stackalloc byte[5];
        head[0] = type;
        BitConverter.TryWriteBytes(head[1..], payload.Length);
        s.Write(head);
        s.Write(payload);
        s.Flush();
    }

    public static bool Read(Stream s, out byte type, out byte[] payload)
    {
        var head = new byte[5];
        if (!ReadFully(s, head)) { type = 0; payload = []; return false; }
        type = head[0];
        payload = new byte[BitConverter.ToInt32(head, 1)];
        return ReadFully(s, payload);
    }

    private static bool ReadFully(Stream s, byte[] buffer)
    {
        int n = 0;
        while (n < buffer.Length)
        {
            int r = s.Read(buffer, n, buffer.Length - n);
            if (r <= 0) return false;
            n += r;
        }
        return true;
    }

    public static byte[] Floats(float[] f)
    {
        var b = new byte[f.Length * 4];
        Buffer.BlockCopy(f, 0, b, 0, b.Length);
        return b;
    }

    public static float[] ToFloats(byte[] b, int offset = 0)
    {
        var f = new float[(b.Length - offset) / 4];
        Buffer.BlockCopy(b, offset, f, 0, f.Length * 4);
        return f;
    }
}

static class Worker
{
    public static int Run(Args a)
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var sw = Stopwatch.StartNew();
        // stdout carries frames only: anything the libraries print goes to stderr.
        var realOut = Console.Out;
        Console.SetOut(Console.Error);
        try
        {
            var model = DiarizationModel.Load(new DiarizationModelOptions
            {
                ModelFolder = a.Req("diar"), Threads = 4, DisableThreadSpinning = true, ExecutionProvider = a.Get("ep") ?? "webgpu",
            });
            var diar = new StreamingDiarizer(model, new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });
            var emb = SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = a.Req("embed"), Threads = 1, ExecutionProvider = a.Get("ep") ?? "webgpu" });
            Frames.Write(stdout, (byte)'R', System.Text.Encoding.UTF8.GetBytes(
                $"diar={model.Provider.Effective}/{model.Provider.Precision} embed={emb.Provider.Effective} startup={sw.Elapsed.TotalSeconds:F1}s reason={model.Provider.Reason ?? emb.Provider.Reason}"));
            while (Frames.Read(stdin, out var type, out var payload))
            {
                if (type == 'Q') break;
                if (type == 'A')
                {
                    var u = diar.Feed(Frames.ToFloats(payload));
                    var ms = new MemoryStream();
                    var w = new BinaryWriter(ms);
                    w.Write(u.FrontierSeconds);
                    w.Write(u.NewTurns.Count);
                    foreach (var t in u.NewTurns) { w.Write(t.Start); w.Write(t.End); w.Write(t.Speaker); }
                    Frames.Write(stdout, (byte)'U', ms.ToArray());
                }
                else if (type == 'E')
                {
                    int id = BitConverter.ToInt32(payload, 0);
                    var v = emb.Embed(Frames.ToFloats(payload, 4));
                    var body = new byte[4 + 192 * 4];
                    BitConverter.TryWriteBytes(body, id);
                    if (v is not null) Buffer.BlockCopy(v.Vector, 0, body, 4, 192 * 4);
                    Frames.Write(stdout, (byte)'V', body);
                }
                else if (type == 'F') diar.Flush();
            }
            return 0;
        }
        catch (Exception e)
        {
            Frames.Write(stdout, (byte)'X', System.Text.Encoding.UTF8.GetBytes(e.Message));
            return 2;
        }
    }
}

static class Host
{
    public static int Run(Args a)
    {
        var wavPath = a.Req("wav");
        var wav = Program0.ReadWav(wavPath);
        bool paced = a.Has("paced");
        int loops = int.Parse(a.Get("loops") ?? "1");
        double? killAfter = a.Get("kill-after") is { } k ? double.Parse(k) : null;
        var t0 = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(Environment.ProcessPath!, ["worker", "--diar", a.Req("diar"), "--embed", a.Req("embed"), "--ep", a.Get("ep") ?? "webgpu"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.Environment["SPEECHLIB_WEBGPU_SHARING"] = "exclusive";
        using var worker = Process.Start(psi)!;
        var err = new System.Text.StringBuilder();
        worker.ErrorDataReceived += (_, e) => { if (e.Data is not null && (e.Data.Contains("Warning") || e.Data.Contains("rror"))) err.AppendLine(e.Data); };
        worker.BeginErrorReadLine();
        var stdin = worker.StandardInput.BaseStream;
        var stdout = worker.StandardOutput.BaseStream;

        if (!Frames.Read(stdout, out var type, out var ready) || type != 'R')
        {
            Console.WriteLine($"worker did not start: {(type == 'X' ? System.Text.Encoding.UTF8.GetString(ready) : "no ready message")}; exit {(worker.HasExited ? worker.ExitCode : -1)} {err}");
            return 2;
        }
        double startup = t0.Elapsed.TotalSeconds;
        Console.WriteLine($"worker ready after {startup:F1}s: {System.Text.Encoding.UTF8.GetString(ready)}");

        var rtt = new List<double>(); var embRtt = new List<double>();
        int turns = 0, embeds = 0; double frontier = 0; bool workerLost = false; double lostAt = 0;
        var wall = Stopwatch.StartNew();
        const int block = 1600;
        long peakWorkingSet = 0;
        try
        {
            for (int l = 0; l < loops && !workerLost; l++)
            {
                for (int i = 0; i < wav.Length && !workerLost; i += block)
                {
                    int n = Math.Min(block, wav.Length - i);
                    double target = (l * wav.Length + i + n) / 16000.0;
                    if (paced) { while (wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); }
                    if (killAfter is { } ka && wall.Elapsed.TotalSeconds > ka && !worker.HasExited)
                    {
                        Console.WriteLine($"killing the worker at {wall.Elapsed.TotalSeconds:F1}s (test)");
                        worker.Kill(true);
                        killAfter = null;
                    }
                    var t1 = Stopwatch.GetTimestamp();
                    try
                    {
                        Frames.Write(stdin, (byte)'A', Frames.Floats(wav.AsSpan(i, n).ToArray()));
                        if (!Frames.Read(stdout, out type, out var upd)) throw new IOException("worker closed the pipe");
                        rtt.Add(Stopwatch.GetElapsedTime(t1).TotalMilliseconds);
                        var r = new BinaryReader(new MemoryStream(upd));
                        frontier = r.ReadDouble(); turns += r.ReadInt32();
                        int sec = (i + n) / 16000;
                        if ((i + n) % 16000 == 0 && sec >= 3)
                        {
                            var win = Frames.Floats(wav.AsSpan((sec - 3) * 16000, 48000).ToArray());
                            var req = new byte[4 + win.Length]; BitConverter.TryWriteBytes(req, sec); Buffer.BlockCopy(win, 0, req, 4, win.Length);
                            var t2 = Stopwatch.GetTimestamp();
                            Frames.Write(stdin, (byte)'E', req);
                            if (!Frames.Read(stdout, out type, out _)) throw new IOException("worker closed the pipe");
                            embRtt.Add(Stopwatch.GetElapsedTime(t2).TotalMilliseconds); embeds++;
                        }
                        if (i % (16000 * 10) == 0) { worker.Refresh(); peakWorkingSet = Math.Max(peakWorkingSet, worker.PeakWorkingSet64); }
                    }
                    catch (IOException e)
                    {
                        workerLost = true; lostAt = wall.Elapsed.TotalSeconds;
                        Console.WriteLine($"WORKER LOST at {lostAt:F2}s (audio {(l * wav.Length + i) / 16000.0:F1}s): {e.Message}; host still alive, recording would continue (labels paused); worker exit code {(worker.WaitForExit(2000) ? worker.ExitCode : -1)}");
                    }
                }
            }
            if (!workerLost) { Frames.Write(stdin, (byte)'F', []); Frames.Write(stdin, (byte)'Q', []); }
        }
        catch (IOException) { }
        double total = wall.Elapsed.TotalSeconds;
        rtt.Sort(); embRtt.Sort();
        if (rtt.Count > 0)
            Console.WriteLine($"audio blocks {rtt.Count}: round trip ms p50={rtt[rtt.Count / 2]:F2} p95={rtt[(int)(rtt.Count * .95)]:F2} max={rtt[^1]:F2}; embeddings {embeds}: p50={(embRtt.Count > 0 ? embRtt[embRtt.Count / 2] : 0):F1} p95={(embRtt.Count > 0 ? embRtt[(int)(embRtt.Count * .95)] : 0):F1}; turns {turns}; wall {total:F1}s for {loops * wav.Length / 16000.0:F0}s audio");
        worker.WaitForExit(5000);
        var me = Process.GetCurrentProcess();
        Console.WriteLine($"host: CPU {me.TotalProcessorTime.TotalSeconds:F1}s, working set {me.PeakWorkingSet64 / 1048576} MB; worker: peak working set {peakWorkingSet / 1048576} MB, CPU {(worker.HasExited ? worker.TotalProcessorTime.TotalSeconds : -1):F1}s; {err}");
        return workerLost ? 4 : 0;
    }
}

static class Program0
{
    public static float[] ReadWav(string p)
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
}
