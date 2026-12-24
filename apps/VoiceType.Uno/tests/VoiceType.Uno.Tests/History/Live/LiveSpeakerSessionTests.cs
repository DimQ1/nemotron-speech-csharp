using Xunit;
using SpeechLib.Models;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Tests.History.Live;

public class LiveSpeakerSessionTests
{
    private const int Batch = 1600; // 0.1 s
    private static readonly SpeechLib.Diarization.SpeakerTurn[] NoTurns = [];

    private sealed class Rig : IDisposable
    {
        public Rig((double, double, int)[] script, double latency, LiveDiarizationOptions? options = null, Action<FakeLiveDiarizer>? tweak = null,
            LiveChannelEmbeddingProbe? probe = null)
        {
            Factory = new FakeLiveFactory(() =>
            {
                var d = new FakeLiveDiarizer(script, latency);
                tweak?.Invoke(d);
                return d;
            });
            // Unpaced test audio is a burst, not lag: only the lag test uses the real limit.
            Stage = new LiveDiarizationStage(LiveTestModel.Ref, Factory, options ?? new LiveDiarizationOptions { MaxLagSeconds = 1000 });
            Session = new LiveSpeakerSession(new LiveSpeakerSessionSettings(16000, UtteranceCommits: true, CommitLagSeconds: 0.5), Stage, probe);
            Session.Changed += s => Snapshots.Add(s);
            Session.Start();
            Assert.True(LiveTestModel.WaitUntil(() => Stage.State == LiveStageState.Running));
        }

        public FakeLiveFactory Factory { get; }
        public LiveDiarizationStage Stage { get; }
        public LiveSpeakerSession Session { get; }
        public List<LiveSpeakerSnapshot> Snapshots { get; } = [];
        public int Batches { get; private set; }

        /// <summary>The recognizer reads <paramref name="seconds"/> more audio; one commit with exact times may arrive in the last batch.</summary>
        public void Run(double seconds, string? tail = null, (string Text, double Start, double End)? commit = null)
        {
            var n = (int)Math.Round(seconds * 10);
            for (var i = 0; i < n; i++)
            {
                Session.OnAudio(new float[Batch]);
                Batches++;
                var last = i == n - 1;
                string? committed = last && commit is { } c ? c.Text : null;
                IReadOnlyList<WordTiming>? words = last && commit is { } c2 ? Words(c2) : null;
                Session.OnStep(Batch, last && commit is not null ? "" : tail, committed, words, false);
            }
        }

        /// <summary>
        /// One second of audio, then the time that real time would give: until the stage has reached <paramref name="frontier"/> and the round of
        /// embedding it started on a worker task is over. Without it a busy machine drops rounds.
        /// </summary>
        public void RunSecond(LiveChannelEmbeddingProbe probe, double frontier)
        {
            Run(1.0);
            Assert.True(LiveTestModel.WaitUntil(() => Stage.FrontierSeconds >= frontier - 0.5), $"frontier {Stage.FrontierSeconds}, expected {frontier}");
            Thread.Sleep(5); // the round starts right after the frontier has moved
            Assert.True(LiveTestModel.WaitUntil(() => !probe.IsBusy));
        }

        public static List<WordTiming> Words((string Text, double Start, double End) c)
        {
            var words = c.Text.Split(' ');
            var step = (c.End - c.Start) / words.Length;
            return words.Select((w, i) => new WordTiming { Word = w, StartSeconds = c.Start + i * step, EndSeconds = c.Start + (i + 1) * step }).ToList();
        }

        public void Dispose() => Session.Dispose();
    }

    [Fact]
    public void Snapshot_ShouldStartInLoadingStateAndBecomeActiveWhenTheModelIsUp()
    {
        var factory = new FakeLiveFactory(() => new FakeLiveDiarizer([(0, 5, 0)]));
        factory.LoadGate = new ManualResetEventSlim(false);
        var stage = new LiveDiarizationStage(LiveTestModel.Ref, factory);
        using var session = new LiveSpeakerSession(new LiveSpeakerSessionSettings(16000, true, 0.5), stage);
        session.Start();
        Assert.Equal(LiveStageState.Loading, session.StageState);

        factory.LoadGate.Set();
        Assert.True(LiveTestModel.WaitUntil(() => session.Snapshot.State == LiveLabelState.Active));
    }

    [Fact]
    public async Task Label_ShouldAppearOnlyAfterTheFrontierCoversThePhrase()
    {
        // The diarizer trails by 2 s. A phrase spoken 2.0 to 5.0 is committed while 6.0 s were fed: the frontier is at 4.0.
        using var rig = new Rig([(0, 6, 0), (6, 10, 1)], latency: 2.0);

        rig.Run(5.9);
        rig.Run(0.1, commit: ("good morning everyone", 2.0, 5.0));
        Assert.True(LiveTestModel.WaitUntil(() => rig.Stage.FrontierSeconds >= 3.99));

        var pending = rig.Session.Snapshot;
        var phrase = Assert.Single(pending.Turns);
        Assert.False(phrase.IsLabelled);
        Assert.True(phrase.IsPending);
        Assert.Equal("good morning everyone", phrase.Text);

        rig.Run(1.2); // 7.2 s fed: the frontier passed 5.0
        Assert.True(LiveTestModel.WaitUntil(() => rig.Session.Snapshot.Turns[0].IsLabelled));
        var labelled = rig.Session.Snapshot.Turns[0];
        Assert.Equal(1, labelled.Number);
        Assert.Equal("00:02", labelled.Stamp);
        Assert.Equal(1, rig.Session.Snapshot.SpeakerCount);
        await rig.Session.CompleteAsync();
    }

    [Fact]
    public async Task Numbers_ShouldFollowTheOrderOfTheFirstTurnsNotTheOrderOfTheLabelledPhrases()
    {
        // Speaker 0 talks for the first two seconds without a committed phrase of its own; the first phrase is speaker 1's.
        using var rig = new Rig([(0, 2, 0), (2, 12, 1)], latency: 1.0);
        rig.Run(7.0, commit: ("the first phrase", 3.0, 6.0));
        rig.Run(2.0);
        await rig.Session.CompleteAsync();

        var turn = Assert.Single(rig.Session.Snapshot.Turns);
        Assert.Equal(2, turn.Number);
        Assert.Equal(1, turn.Color);
    }

    [Fact]
    public async Task Preview_ShouldStayUnlabelledAndNeverBecomeATurn()
    {
        using var rig = new Rig([(0, 20, 0)], latency: 1.0);
        rig.Run(3.0, tail: "still talking <en-US>");

        var s = rig.Session.Snapshot;
        Assert.Equal("still talking", s.Preview);
        Assert.Empty(s.Turns);
        await rig.Session.CompleteAsync();
    }

    [Fact]
    public async Task Turns_ShouldGetAHeaderWhenTheSpeakerChanges()
    {
        using var rig = new Rig([(0, 6, 0), (6, 12, 1), (12, 20, 0)], latency: 1.0);

        rig.Run(5.0, commit: ("welcome to the meeting", 1.0, 4.0));
        rig.Run(5.0, commit: ("thanks for having me", 7.0, 9.5));
        rig.Run(5.0, commit: ("let us begin", 13.0, 15.0));
        rig.Run(3.0);
        var outcome = await rig.Session.CompleteAsync();

        var turns = rig.Session.Snapshot.Turns;
        Assert.Equal(3, turns.Count);
        Assert.Equal([1, 2, 1], turns.Select(t => t.Number));
        Assert.Equal(["00:01", "00:07", "00:13"], turns.Select(t => t.Stamp));
        Assert.Equal(2, rig.Session.Snapshot.SpeakerCount);
        Assert.True(outcome.IsComplete);
        Assert.Equal(3, outcome.Lines.Count(l => l.IsLabelled));
    }

    [Fact]
    public async Task Complete_ShouldLabelPhrasesStillBehindTheFrontierAfterTheDiarizerIsFlushed()
    {
        using var rig = new Rig([(0, 20, 0)], latency: 3.0);
        rig.Run(4.0, commit: ("last words", 2.5, 3.9));
        // 4 s fed, frontier 1 s: the phrase is far behind it.
        Assert.False(rig.Session.Snapshot.Turns[0].IsLabelled);

        rig.Session.OnFlush(null, null, false);
        var outcome = await rig.Session.CompleteAsync();

        Assert.True(rig.Session.Snapshot.Turns[0].IsLabelled);
        Assert.True(outcome.IsComplete);
        Assert.False(outcome.NeedsOfflineRun);
    }

    [Fact]
    public async Task LagFallback_ShouldPauseLabelsKeepTheOnesGivenAndAskForTheOfflineRun()
    {
        var gate = new ManualResetEventSlim(true);
        using var rig = new Rig([(0, 60, 0)], latency: 1.0, new LiveDiarizationOptions(), tweak: d => d.FeedGate = gate);

        // The real 3 s limit is on, and Run feeds unpaced: 4 s at once could queue past it on a slow runner and pause the stage
        // before the first label. Feed it in two halves and let the queue drain in between.
        rig.Run(2.0);
        Assert.True(LiveTestModel.WaitUntil(() => rig.Stage.LagSeconds == 0));
        rig.Run(2.0, commit: ("before the lag", 0.5, 2.5)); // labelled: frontier 3.0
        Assert.True(LiveTestModel.WaitUntil(() => rig.Session.Snapshot.Turns.Count == 1 && rig.Session.Snapshot.Turns[0].IsLabelled));

        gate.Reset(); // the diarizer stalls
        rig.Run(5.0);  // more than 3 s of audio queue up
        Assert.True(LiveTestModel.WaitUntil(() => rig.Session.Snapshot.State == LiveLabelState.Paused));
        rig.Run(2.0, commit: ("after the lag", 9.0, 10.5));
        gate.Set();

        var outcome = await rig.Session.CompleteAsync();

        Assert.Equal(LiveLabelState.Paused, rig.Session.Snapshot.State);
        Assert.True(outcome.NeedsOfflineRun);
        Assert.False(outcome.IsComplete);
        Assert.Equal(LiveStageState.Paused, outcome.Result.State);
        var turns = rig.Session.Snapshot.Turns;
        Assert.True(turns[0].IsLabelled);          // given before the pause, kept
        Assert.False(turns[^1].IsLabelled);        // after it: no label
        Assert.False(turns[^1].IsPending);         // and not waiting for one either
        Assert.True(rig.Factory.Only.Disposed);
    }

    [Fact]
    public async Task Failure_ShouldNotDisturbTheRecognitionCalls()
    {
        using var rig = new Rig([(0, 20, 0)], latency: 1.0, tweak: d => d.ThrowOnFeed = true);
        rig.Run(2.0, commit: ("text goes on", 0.2, 1.5));
        Assert.True(LiveTestModel.WaitUntil(() => rig.Session.Snapshot.State == LiveLabelState.Failed));

        rig.Run(1.0, tail: "more"); // no exception
        var outcome = await rig.Session.CompleteAsync();
        Assert.True(outcome.NeedsOfflineRun);
        Assert.Equal("text goes on", rig.Session.Snapshot.Turns[0].Text);
    }

    [Fact]
    public async Task ClearView_ShouldHideEarlierPhrasesButKeepTheLabelsForTheRun()
    {
        using var rig = new Rig([(0, 30, 0)], latency: 1.0);
        rig.Run(3.0, commit: ("first phrase", 0.5, 2.0));
        rig.Session.ClearView();
        Assert.Empty(rig.Session.Snapshot.Turns);

        rig.Run(3.0, commit: ("second phrase", 3.5, 5.0));
        rig.Run(2.0);
        await rig.Session.CompleteAsync();

        Assert.Equal("second phrase", Assert.Single(rig.Session.Snapshot.Turns).Text);
        Assert.Equal(2, rig.Session.Segments.Count);
    }

    [Fact]
    public async Task Changed_ShouldFireWhenALabelArrivesAndATextChanges()
    {
        using var rig = new Rig([(0, 30, 0)], latency: 3.0);
        rig.Run(3.0, commit: ("some words here", 0.5, 2.0));
        rig.Run(2.0);
        await rig.Session.CompleteAsync();
        Assert.Contains(rig.Snapshots, s => s.Turns.Count == 1 && !s.Turns[0].IsLabelled);
        Assert.Contains(rig.Snapshots, s => s.Turns.Count == 1 && s.Turns[0].IsLabelled);
    }

    [Fact]
    public async Task EmbeddingProbe_ShouldMeasureOnceASecondPerChannelOnlyWhenGiven()
    {
        var embedder = new CountingEmbedder();
        using var probe = new LiveChannelEmbeddingProbe(embedder);
        using var rig = new Rig([(0, 6, 0), (6, 12, 1)], latency: 1.0, probe: probe);

        for (var s = 0; s < 14; s++)
        {
            rig.RunSecond(probe, s + 1 - 1.0);
        }
        await rig.Session.CompleteAsync();
        Assert.True(LiveTestModel.WaitUntil(() => probe.Stats.Embeddings >= 6), $"embeddings {probe.Stats.Embeddings} skipped {probe.Stats.Skipped} frontier {rig.Stage.FrontierSeconds}");

        var stats = rig.Session.ProbeStats!;
        Assert.True(stats.Embeddings >= 6);
        Assert.Contains(0, stats.LastSeconds.Keys);
        Assert.Contains(1, stats.LastSeconds.Keys);
        Assert.All(embedder.SampleCounts, n => Assert.InRange(n, 16000, 3 * 16000 + 200)); // 1 to 3 s of exclusive speech
    }

    [Fact]
    public async Task EmbeddingProbe_ShouldNotEmbedTheSameSpeechAgainInTheSilenceAfterATurn()
    {
        var embedder = new CountingEmbedder();
        using var probe = new LiveChannelEmbeddingProbe(embedder);
        using var rig = new Rig([(0, 4, 0)], latency: 1.0, probe: probe);

        for (var s = 0; s < 24; s++)
        {
            rig.RunSecond(probe, s + 1 - 1.0);
        }
        await rig.Session.CompleteAsync();

        // one round a second while the speaker talks (4 s), none in the 20 s of silence that follow (the look-back ring still holds the turn)
        Assert.InRange(probe.Stats.Embeddings, 2, 6);
    }

    [Fact]
    public async Task EmbeddingProbe_ShouldBeOffByDefault()
    {
        using var rig = new Rig([(0, 6, 0)], latency: 1.0);
        rig.Run(3.0);
        await rig.Session.CompleteAsync();
        Assert.Null(rig.Session.ProbeStats);
    }

    private sealed class CountingEmbedder : IChannelEmbedder
    {
        private readonly List<int> _counts = [];
        public IReadOnlyList<int> SampleCounts { get { lock (_counts) return _counts.ToArray(); } }

        public SpeechLib.Diarization.SpeakerEmbedding? Embed(ReadOnlySpan<float> samples16k)
        {
            lock (_counts)
                _counts.Add(samples16k.Length);
            Thread.Sleep(50); // a slow machine: the tests must not depend on how fast a round is
            return new SpeechLib.Diarization.SpeakerEmbedding("fake", new float[192], samples16k.Length / 16000.0);
        }

        public void Dispose() { }
    }
}
