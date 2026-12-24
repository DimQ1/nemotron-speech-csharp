using System.Diagnostics;

namespace SpeechLib.Diarization;

/// <summary>What <see cref="VoiceDiarizer"/> did with a recording.</summary>
/// <param name="Windowed">
/// The channels of the model were not enough or held several people each, so the recording was diarized again in independent windows and the people
/// were put together by their voices.
/// </param>
/// <param name="Replies">Replies looked at.</param>
/// <param name="Judged">Replies with enough speech of one person for a voice of their own (0.3 s).</param>
/// <param name="Moved">Replies that got another speaker than their channel has.</param>
/// <param name="Mixed">Share of speech of somebody else than the main person of its channel, 0..1, after the model followed the whole recording; 0 when it did not get to the end.</param>
public sealed record ReplyVoiceStats(bool Windowed, int Replies, int Judged, int Moved, double Mixed);

/// <summary>Output of a <see cref="VoiceDiarizer"/>.</summary>
/// <param name="Turns">Turns sorted by start time; <see cref="SpeakerTurn.Speaker"/> is a channel of <paramref name="Timeline"/>.</param>
/// <param name="Timeline">10 ms probabilities, one channel per person (8 of the model when it was enough).</param>
/// <param name="DurationSeconds">Audio length.</param>
/// <param name="ElapsedSeconds">Wall-clock time of the run.</param>
/// <param name="Voices">What the voices decided.</param>
public sealed record VoiceDiarizationResult(
    IReadOnlyList<SpeakerTurn> Turns, SpeakerActivityTimeline Timeline, double DurationSeconds, double ElapsedSeconds, ReplyVoiceStats Voices);

/// <summary>The voice model as <see cref="VoiceDiarizer"/> needs it.</summary>
/// <param name="Embed">Unit voice vector of 16 kHz mono speech, or null when it cannot say (see <see cref="SpeakerEmbedder"/>).</param>
/// <param name="SamePerson">Two groups of replies are one person from this cosine on: every model has its own scale (<see cref="SpeakerThresholdRule.SamePerson"/>).</param>
public sealed record ReplyVoice(Func<float[], float[]?> Embed, double SamePerson = ReplyLinker.SamePerson);

/// <summary>
/// Diarizes a whole recording and decides the speaker of every reply by its own voice instead of trusting the channel it came in.
/// The diarization model knows 8 speakers: with more people, and from a far microphone with fewer already, it puts several of them into one
/// channel, and there is no way to tell from its output. So:
/// <list type="number">
/// <item>The model follows the recording from start to end, as <see cref="OfflineDiarizer"/> does.</item>
/// <item>As long as it does not need all 8 channels and nearly every channel is one person's (<see cref="ReplyLinker.Mixed"/>), its channels are the
/// people. The voices still have the last word (<see cref="ReplyLinker.Check"/>): two voices in one channel are two people, one voice in two channels is
/// one, and a reply that clearly belongs to somebody else goes there.</item>
/// <item>Otherwise the recording is diarized again in windows of 30 s that know nothing of each other (nobody has more than 8 speakers in
/// 30 s), and the replies of all windows are put together by voice (<see cref="ReplyLinker"/>): any number of people.</item>
/// </list>
/// Memory does not grow with the recording except for the probabilities; vectors live only as long as the run.
/// </summary>
public sealed class VoiceDiarizer
{
    /// <summary>Length of the independent windows: 30 s was better than 60, 120 and 240 s (docs/research/asr/diarization-quality.md).</summary>
    public const double WindowSeconds = 30;

    /// <summary>A channel counts as used from this much speech.</summary>
    public const double UsedChannelSeconds = 5;

    /// <summary>Shortest speech of one person that is asked for a voice.</summary>
    public const double MinVoiceSeconds = 0.3;

    private const int Model = SpeakerActivityTimeline.Speakers;
    private const int FrameSamples = DiarizationConfig.SampleRate / 100;
    private const int WindowFrames = (int)(WindowSeconds * 100);
    private const int VoicePieceSamples = 3 * DiarizationConfig.SampleRate;   // the length the voice models are measured with
    private const int EdgeFrames = 10;   // a turn begins and ends with soft frames that belong to it

    /// <summary>Somebody talks where the channels add up to this much, though none of them reaches the threshold: the model cannot tell who it is.</summary>
    private const float SomebodyTalks = 0.8f;
    private const int MinUndecidedFrames = 30;

    private readonly DiarizationModel _model;
    private readonly ReplyVoice _voice;
    private readonly OfflineDiarizerOptions _options;

    /// <param name="model">The diarization model; not disposed.</param>
    /// <param name="voice">The voice model.</param>
    /// <param name="options">As for <see cref="OfflineDiarizer"/>; the probabilities are always kept.</param>
    public VoiceDiarizer(DiarizationModel model, ReplyVoice voice, OfflineDiarizerOptions? options = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _voice = voice ?? throw new ArgumentNullException(nameof(voice));
        _options = options ?? new OfflineDiarizerOptions();
    }

    /// <summary>Diarizes audio that can be read twice. <paramref name="totalSeconds"/> only drives <paramref name="progress"/> (0..1).</summary>
    /// <param name="audio">Starts reading the 16 kHz mono recording from its beginning, in blocks of any size.</param>
    public VoiceDiarizationResult Diarize(Func<IEnumerable<ReadOnlyMemory<float>>> audio, double totalSeconds,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var clock = Stopwatch.StartNew();
        // Every pass gets a part of the bar; one that stops early or is not needed leaves its part to the next.
        double done = 0;
        void Report(double from, double to, long samples)
        {
            if (totalSeconds <= 0) return;
            done = Math.Max(done, from + (to - from) * Math.Min(1, samples / (double)DiarizationConfig.SampleRate / totalSeconds));
            progress?.Report(Math.Min(0.99, done));
        }

        long length = 0;
        var mixed = default(MixedSpeech);
        VoiceDiarizationResult Result(SpeakerActivityTimeline timeline, bool windowed, List<Reply> replies, int moved)
        {
            progress?.Report(1);
            return new VoiceDiarizationResult(TurnsOf(timeline), timeline, length / (double)DiarizationConfig.SampleRate, clock.Elapsed.TotalSeconds,
                new ReplyVoiceStats(windowed, replies.Count, replies.Count(r => r.Voice is not null), moved, mixed.Share));
        }

        // The recording cut into windows, each with its probabilities; the replies in them with their voices.
        List<Reply> Replies(Func<long, float[], float[]> rowsOf, Action<long> report)
        {
            var replies = new List<Reply>();
            int window = 0;
            length = 0;
            foreach (var piece in Windows(audio()))
            {
                ct.ThrowIfCancellationRequested();
                long first = (long)window * WindowFrames;
                Read(replies, rowsOf(first, piece), piece, window, first, ct);
                length += piece.Length;
                window++;
                report(length);
            }
            return replies;
        }

        var whole = Follow(audio(), s => Report(0, 0.4, s), ct);
        if (whole is not null)
        {
            var known = Replies((first, _) => whole.CopyRange(first, first + WindowFrames), s => Report(0.4, 0.6, s));
            mixed = ReplyLinker.Mixed(known, _voice.SamePerson);
            if (!mixed.TooMuch)
            {
                var channel = ReplyLinker.Check(known, _voice.SamePerson);
                int moved = Enumerable.Range(0, channel.Length).Count(i => channel[i] != known[i].Channel);
                return Result(moved == 0 ? whole : Move(whole, known, channel), windowed: false, known, moved);
            }
        }

        double start = done;
        var windows = new SpeakerActivityTimeline();
        var replies = Replies((_, piece) =>
        {
            var rows = Alone(piece, ct);
            Decide(rows, _options.PostProcessing.Threshold);
            windows.Append(rows);
            return rows;
        }, s => Report(start, 1, s));
        if (ReplyLinker.Link(replies, _voice.SamePerson) is { } linked)
            return Result(Spread(windows, replies, linked), windowed: true, replies,
                Enumerable.Range(0, replies.Count).Count(i => linked.PersonOfReply[i] != linked.PersonOfChannel[(replies[i].Window, replies[i].Channel)]));

        // Too many people for the channels but no voice to go by: what the model says about the whole recording is the best there is.
        return Result(whole ?? Follow(audio(), _ => { }, ct, stopWhenFull: false)!, windowed: false, replies, 0);
    }

    /// <summary>The model over the whole recording; null as soon as all its channels are in use.</summary>
    private SpeakerActivityTimeline? Follow(IEnumerable<ReadOnlyMemory<float>> audio, Action<long> progress, CancellationToken ct, bool stopWhenFull = true)
    {
        using var stream = new StreamingDiarizer(_model, new StreamingDiarizerOptions { Preset = _options.Preset, PostProcessing = _options.PostProcessing });
        var seconds = new double[Model];
        long samples = 0;
        foreach (var block in audio)
        {
            ct.ThrowIfCancellationRequested();
            if (Full(stream.Feed(block.Span, ct))) return null;
            samples += block.Length;
            progress(samples);
        }
        return Full(stream.Flush(ct)) ? null : Decided(stream.Timeline);

        bool Full(DiarizationUpdate update)
        {
            foreach (var t in update.NewTurns) seconds[t.Speaker] += t.Duration;
            return stopWhenFull && seconds.All(s => s >= UsedChannelSeconds);
        }
    }

    /// <summary>
    /// The probabilities without undecided speech. Between voices it finds alike the model sometimes gives everybody a share, 0.46 + 0.27 + 0.25, for a
    /// whole reply: no channel reaches the threshold and the reply would be lost. It becomes a reply of the strongest channel, and its voice says whose it is.
    /// </summary>
    private SpeakerActivityTimeline Decided(SpeakerActivityTimeline whole)
    {
        var result = new SpeakerActivityTimeline(whole.Channels);
        for (long at = 0; at < whole.FrameCount; at += WindowFrames)
        {
            var rows = whole.CopyRange(at, at + WindowFrames);
            Decide(rows, _options.PostProcessing.Threshold);
            result.Append(rows);
        }
        return result;
    }

    internal static void Decide(float[] rows, float threshold)
    {
        int frames = rows.Length / Model;
        for (int f = 0; f < frames; f++)
        {
            int from = f;
            var share = new double[Model];
            for (; f < frames && Undecided(f); f++)
                for (int k = 0; k < Model; k++) share[k] += rows[f * Model + k];
            if (f - from < MinUndecidedFrames) continue;
            int strongest = Array.IndexOf(share, share.Max());
            for (int i = from; i < f; i++)
                rows[i * Model + strongest] = Math.Min(0.99f, rows.AsSpan(i * Model, Model).ToArray().Sum());
        }

        bool Undecided(int f)
        {
            float sum = 0;
            foreach (float p in rows.AsSpan(f * Model, Model))
            {
                if (p >= threshold) return false;
                sum += p;
            }
            return sum >= SomebodyTalks;
        }
    }

    /// <summary>The model over one window that knows nothing of the rest: exactly one row per 10 ms of <paramref name="piece"/>.</summary>
    private float[] Alone(float[] piece, CancellationToken ct)
    {
        using var stream = new StreamingDiarizer(_model, new StreamingDiarizerOptions { Preset = DiarizationPreset.Offline, PostProcessing = _options.PostProcessing });
        stream.Feed(piece, ct);
        stream.Flush(ct);
        var rows = new float[(piece.Length + FrameSamples - 1) / FrameSamples * Model];
        var given = stream.Timeline.ToMatrix();
        given.AsSpan(0, Math.Min(given.Length, rows.Length)).CopyTo(rows);
        return rows;
    }

    private static IEnumerable<float[]> Windows(IEnumerable<ReadOnlyMemory<float>> blocks)
    {
        var window = new float[WindowFrames * FrameSamples];
        int filled = 0;
        foreach (var block in blocks)
        {
            for (int o = 0; o < block.Length;)
            {
                int take = Math.Min(block.Length - o, window.Length - filled);
                block.Slice(o, take).CopyTo(window.AsMemory(filled));
                o += take;
                filled += take;
                if (filled < window.Length) continue;
                yield return window;
                filled = 0;
            }
        }
        if (filled > 0)
            yield return window[..filled];
    }

    /// <summary>Adds the replies of a window with their voices: only frames in which nobody else talks say who it is.</summary>
    private void Read(List<Reply> replies, float[] rows, float[] audio, int window, long first, CancellationToken ct)
    {
        var turns = TurnBuilder.Process(rows, _options.PostProcessing);
        var talking = new byte[rows.Length / Model];
        foreach (var t in turns)
            for (int f = Frame(t.Start); f < Frame(t.End); f++) talking[f]++;

        foreach (var t in turns)
        {
            ct.ThrowIfCancellationRequested();
            var speech = new List<float>();
            for (int f = Frame(t.Start); f < Frame(t.End); f++)
            {
                int from = f * FrameSamples, to = Math.Min(from + FrameSamples, audio.Length);
                if (talking[f] == 1 && to > from) speech.AddRange(audio.AsSpan(from, to - from));
            }
            var (voice, seconds) = Voice(speech.ToArray());
            replies.Add(new Reply(window, t.Speaker, first + Frame(t.Start), first + Frame(t.End), voice, seconds));
        }

        static int Frame(double seconds) => (int)Math.Round(seconds / SpeakerActivityTimeline.FrameSeconds);
    }

    /// <summary>The voice of a stretch of speech: about 3 s at a time, added up by their length.</summary>
    private (float[]? Voice, double Seconds) Voice(float[] speech)
    {
        if (speech.Length < MinVoiceSeconds * DiarizationConfig.SampleRate)
            return (null, 0);
        int pieces = Math.Max(1, (int)Math.Round(speech.Length / (double)VoicePieceSamples));
        float[]? sum = null;
        double seconds = 0;
        for (int i = 0; i < pieces; i++)
        {
            int from = (int)((long)speech.Length * i / pieces), to = (int)((long)speech.Length * (i + 1) / pieces);
            if (_voice.Embed(speech[from..to]) is not { } v) continue;
            float weight = (to - from) / (float)DiarizationConfig.SampleRate;
            sum ??= new float[v.Length];
            for (int k = 0; k < v.Length; k++) sum[k] += weight * v[k];
            seconds += weight;
        }
        return (sum, seconds);
    }

    /// <summary>The whole-recording probabilities with the moved replies in the channel of their person; there can be more of these than the model has.</summary>
    private static SpeakerActivityTimeline Move(SpeakerActivityTimeline whole, List<Reply> replies, int[] channel)
    {
        int old = whole.Channels, now = Math.Max(old, channel.Max() + 1);
        var result = new SpeakerActivityTimeline(now);
        for (long at = 0; at < whole.FrameCount; at += WindowFrames)
        {
            var source = whole.CopyRange(at, at + WindowFrames);
            int frames = source.Length / old;
            var rows = new float[frames * now];
            for (int f = 0; f < frames; f++) source.AsSpan(f * old, old).CopyTo(rows.AsSpan(f * now));
            for (int pass = 0; pass < 2; pass++)   // first everything leaves, then it arrives: two replies can change places
                for (int i = 0; i < replies.Count; i++)
                {
                    int from = replies[i].Channel, to = channel[i];
                    if (from == to) continue;
                    for (long f = Math.Max(0, replies[i].Start - at - EdgeFrames); f < Math.Min(frames, replies[i].End - at + EdgeFrames); f++)
                    {
                        if (pass == 0) rows[f * now + from] = 0;
                        else rows[f * now + to] = Math.Max(rows[f * now + to], source[f * old + from]);
                    }
                }
            result.Append(rows);
        }
        return result;
    }

    /// <summary>One channel per person: a reply goes to its person, what else a channel holds (soft frames) to the person of the channel.</summary>
    private static SpeakerActivityTimeline Spread(SpeakerActivityTimeline windows, List<Reply> replies, LinkedReplies linked)
    {
        var result = new SpeakerActivityTimeline(linked.People);
        var ofWindow = Enumerable.Range(0, replies.Count).ToLookup(i => replies[i].Window);
        for (long at = 0; at < windows.FrameCount; at += WindowFrames)
        {
            var source = windows.CopyRange(at, at + WindowFrames);
            int frames = source.Length / Model, window = (int)(at / WindowFrames);
            var owner = new int[source.Length];
            for (int k = 0; k < Model; k++)
            {
                int person = linked.PersonOfChannel.GetValueOrDefault((window, k), -1);
                for (int f = 0; f < frames; f++) owner[f * Model + k] = person;
            }
            foreach (int i in ofWindow[window])
            {
                var r = replies[i];
                for (long f = Math.Max(0, r.Start - at - EdgeFrames); f < Math.Min(frames, r.End - at + EdgeFrames); f++)
                    owner[f * Model + r.Channel] = linked.PersonOfReply[i];
            }
            var rows = new float[frames * linked.People];
            for (int i = 0; i < source.Length; i++)
            {
                if (owner[i] < 0) continue;
                ref float p = ref rows[i / Model * linked.People + owner[i]];
                p = Math.Max(p, source[i]);
            }
            result.Append(rows);
        }
        return result;
    }

    private List<SpeakerTurn> TurnsOf(SpeakerActivityTimeline timeline)
    {
        var builder = new TurnBuilder(_options.PostProcessing, timeline.Channels);
        var turns = new List<SpeakerTurn>();
        for (long at = 0; at < timeline.FrameCount; at += WindowFrames)
            builder.Push(timeline.CopyRange(at, at + WindowFrames), turns);
        builder.Finish(turns);
        TurnBuilder.SortTurns(turns);
        return turns;
    }
}
