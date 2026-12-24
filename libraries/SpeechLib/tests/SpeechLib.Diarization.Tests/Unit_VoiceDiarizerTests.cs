using SpeechLib.Models;
using Xunit;

namespace SpeechLib.Diarization.Tests;

/// <summary>The speaker of every reply by its own voice: <see cref="ReplyLinker"/> with made-up voices, <see cref="VoiceDiarizer"/> over a scripted model.</summary>
public class Unit_VoiceDiarizerTests
{
    private const int Size = 24;

    /// <summary>The voice of a person as the linker takes it (vector times seconds), with a little of a shared direction in it.</summary>
    private static float[] VoiceOf(int person, double seconds, float shared = 0.3f)
    {
        var v = new float[Size];
        v[person] = 1;
        v[Size - 1] = shared;
        float norm = MathF.Sqrt(1 + shared * shared);
        return v.Select(x => (float)(x / norm * seconds)).ToArray();
    }

    private static Reply Say(int window, int channel, double start, double seconds, int? person) =>
        new(window, channel, (long)(start * 100), (long)((start + seconds) * 100), person is { } p ? VoiceOf(p, seconds) : null, person is null ? 0 : seconds);

    [Fact]
    public void Link_ShouldFindTwelvePeopleAcrossWindowsWithOtherChannelNumbers()
    {
        var replies = new List<Reply>();
        var truth = new List<int>();
        for (int w = 0; w < 12; w++)
            for (int k = 0; k < 4; k++)
            {
                int person = (w * 5 + k * 3) % 12;
                replies.Add(Say(w, k, w * 30 + k * 7, 5, person));
                truth.Add(person);
            }

        var linked = ReplyLinker.Link(replies)!;

        Assert.Equal(12, linked.People);
        // One number per person and one person per number, whatever the channels were called.
        Assert.Equal(12, truth.Zip(linked.PersonOfReply).Distinct().Count());
        // Numbers follow the first reply.
        Assert.Equal(Enumerable.Range(0, 12), linked.PersonOfReply.Distinct());
    }

    [Fact]
    public void Link_ShouldGiveAReplyToItsOwnVoiceNotToItsChannel()
    {
        // In window 1 the model put a sentence of person 0 into the channel of person 1.
        var replies = new[]
        {
            Say(0, 0, 0, 10, 0), Say(0, 1, 12, 10, 1),
            Say(1, 0, 30, 10, 1), Say(1, 0, 42, 2, 0), Say(1, 0, 46, 10, 1),
        };

        var linked = ReplyLinker.Link(replies)!;

        Assert.Equal<IEnumerable<int>>([0, 1, 1, 0, 1], linked.PersonOfReply);
        Assert.Equal(1, linked.PersonOfChannel[(1, 0)]);
    }

    [Fact]
    public void Link_ShouldKeepAReplyWithoutAVoiceInItsChannel()
    {
        var replies = new[] { Say(0, 0, 0, 10, 0), Say(0, 1, 12, 10, 1), Say(1, 3, 30, 10, 1), Say(1, 3, 45, 0.2, null) };

        Assert.Equal<IEnumerable<int>>([0, 1, 1, 1], ReplyLinker.Link(replies)!.PersonOfReply);
    }

    [Fact]
    public void Link_ShouldNotFoundAPersonOnAFewWords()
    {
        // Person 2 says three seconds in the whole recording: not enough for somebody new.
        var replies = new[] { Say(0, 0, 0, 10, 0), Say(0, 1, 12, 10, 1), Say(0, 2, 24, 3, 2) };

        Assert.Equal(2, ReplyLinker.Link(replies)!.People);
    }

    [Fact]
    public void Link_ShouldNeverJoinTwoChannelsOfOneWindow()
    {
        // The same voice in two channels of one window: the model heard two people there.
        var a = Say(0, 0, 0, 10, 0);
        var b = Say(0, 1, 12, 10, 0) with { Voice = VoiceOf(0, 10, shared: 0.6f) };

        var linked = ReplyLinker.Link([a, b])!;

        Assert.Equal(2, linked.People);
        Assert.NotEqual(linked.PersonOfReply[0], linked.PersonOfReply[1]);
    }

    [Fact]
    public void Link_ShouldUseTheSamePersonLineOfTheModel()
    {
        // Two windows whose voices have a cosine of 0.45: one person for a model with low cosines, two for the others.
        var a = Say(0, 0, 0, 10, 0) with { Voice = [10f, 0f] };
        var b = Say(1, 0, 30, 10, 0) with { Voice = [4.5f, 8.93f] };

        Assert.Equal(2, ReplyLinker.Link([a, b])!.People);
        Assert.Equal(1, ReplyLinker.Link([a, b], samePerson: 0.4)!.People);
    }

    [Fact]
    public void Link_ShouldSayNothingWithoutVoices()
    {
        Assert.Null(ReplyLinker.Link([]));
        Assert.Null(ReplyLinker.Link([Say(0, 0, 0, 5, null)]));
        Assert.Null(ReplyLinker.Link([Say(0, 0, 0, 2, 0)]));   // nobody with five seconds
    }

    [Fact]
    public void Check_ShouldMoveOnlyAReplyThatClearlyBelongsToSomebodyElse()
    {
        var unclear = new float[Size];
        unclear[0] = 1;
        unclear[1] = 1.1f;
        var replies = new[]
        {
            Say(0, 0, 0, 10, 0), Say(0, 1, 12, 10, 1),
            Say(0, 0, 24, 2, 1),                                     // the voice of the other one: moves
            Say(0, 0, 28, 0.6, 1),                                   // too short to overrule the model
            Say(0, 0, 32, 2, 0) with { Voice = unclear },            // between the two: stays
        };

        Assert.Equal<IEnumerable<int>>([0, 1, 1, 0, 0], ReplyLinker.Check(replies));
    }

    [Fact]
    public void Check_ShouldNotMoveAnythingToAChannelThatHardlySpoke()
    {
        var replies = new[] { Say(0, 0, 0, 10, 0), Say(0, 1, 12, 2, 1), Say(0, 0, 24, 2, 1) };

        Assert.Equal<IEnumerable<int>>([0, 1, 0], ReplyLinker.Check(replies));
    }

    [Fact]
    public void Mixed_ShouldTellAChannelWithTwoPeopleFromAFewStrayReplies()
    {
        // Ten pieces of one recording: channel 0 is person 0, channel 1 person 1 ...
        List<Reply> Meeting(Func<int, int> inChannelOne) =>
            [.. Enumerable.Range(0, 10).SelectMany(w => new[] { Say(w, 0, w * 30, 8, 0), Say(w, 1, w * 30 + 10, 8, inChannelOne(w)) })];

        Assert.False(ReplyLinker.Mixed(Meeting(_ => 1)).TooMuch);
        Assert.True(ReplyLinker.Mixed(Meeting(w => w % 3 == 0 ? 2 : 1)).TooMuch);      // ... and person 2 in every third piece
        Assert.False(ReplyLinker.Mixed([.. Meeting(_ => 1), Say(9, 0, 295, 3, 1)]).TooMuch);   // one stray reply of 3 s in 163
        Assert.False(ReplyLinker.Mixed([]).TooMuch);
    }

    // ── the whole thing over a scripted model ───────────────────────────

    /// <summary>
    /// Person n talks as a constant level; the "model" hears the level and puts n into channel n % 8, so persons 0 and 8 share a channel, as
    /// happens to the real one when it runs out of channels.
    /// </summary>
    private sealed class CrowdEngine : IDiarizationEngine
    {
        public const float Step = 0.02f;

        public float[] RunFrontend(float[] samples)
        {
            int frames = (samples.Length - DiarizationConfig.NFft) / DiarizationConfig.HopSamples + 1;
            var mel = new float[frames * DiarizationConfig.MelBins];
            for (int r = 0; r < frames; r++)
                mel[r * DiarizationConfig.MelBins] = samples[r * DiarizationConfig.HopSamples + DiarizationConfig.CenterPad];
            return mel;
        }

        public StepOutput RunStep(float[] features, int melFrames, float[] cached, int cachedFrames)
        {
            const int N = DiarizationConfig.NumSpeakers;
            int nIn = melFrames / 8;
            var p10 = new float[8 * (cachedFrames + nIn) * N];
            var p80 = new float[(cachedFrames + nIn) * N];
            for (int j = 0; j < melFrames; j++)
            {
                int person = Person(features[j * DiarizationConfig.MelBins] / (1 - TestConfig.Default.Preemphasis));
                if (person < 0) continue;
                p10[(8 * cachedFrames + j) * N + person % N] = 0.9f;
                p80[(cachedFrames + j / 8) * N + person % N] += 0.9f / 8;
            }
            return new StepOutput(new float[nIn * DiarizationConfig.HiddenSize], p10, p80);
        }

        public static int Person(float level) => (int)MathF.Round(level / Step) - 1;

        public void Dispose() { }
    }

    private static float[] Talk(IReadOnlyList<int> people, double secondsEach)
    {
        var audio = new float[(int)(people.Count * secondsEach * 16000)];
        int each = audio.Length / people.Count;
        for (int i = 0; i < people.Count; i++)
            audio.AsSpan(i * each, each - 4800).Fill((people[i] + 1) * CrowdEngine.Step);   // 0.3 s of silence between two people
        return audio;
    }

    private static float[]? Embed(float[] speech) => VoiceOf(CrowdEngine.Person(speech.Average()), 1);

    private static VoiceDiarizationResult Run(float[] audio, Func<float[], float[]?>? embed = null, IProgress<double>? progress = null)
    {
        using var model = new DiarizationModel(
            new DiarizationModelDescriptor("fake", DiarizationPrecision.Int8, "s", "f", "c", 0, [DiarizationPrecision.Int8]), TestConfig.Default, new CrowdEngine(), "Cpu");
        return new VoiceDiarizer(model, new ReplyVoice(embed ?? Embed)).Diarize(
            () => audio.Chunk(80000).Select(b => new ReadOnlyMemory<float>(b)), audio.Length / 16000.0, progress);
    }

    [Fact]
    public void Diarize_ShouldTellMorePeopleApartThanTheModelHasChannels()
    {
        int[] talk = [.. Enumerable.Range(0, 11), .. Enumerable.Range(0, 11).Reverse(), 8, 0, 9, 1];
        var audio = Talk(talk, 6);

        var result = Run(audio);

        Assert.True(result.Voices.Windowed);
        Assert.Equal(11, result.Timeline.Channels);
        Assert.Equal(audio.Length / 160, result.Timeline.FrameCount);
        Assert.Equal(audio.Length / 16000.0, result.DurationSeconds, 3);
        // Persons are numbered as they first speak, so here a number is the person; words get them through the usual assigner.
        var words = talk.Select((_, i) => new WordTiming { Word = "w", StartSeconds = i * 6 + 2.5, EndSeconds = i * 6 + 3 }).ToList();
        Assert.Equal(talk, SpeakerAssigner.AssignWords(result.Timeline, words).Select(w => w.Speaker));
        Assert.Equal(talk.Distinct().Count(), result.Turns.Select(t => t.Speaker).Distinct().Count());
    }

    [Fact]
    public void Diarize_ShouldSeparatePeopleTheModelPutIntoOneChannelBeforeItRunsOutOfChannels()
    {
        int[] talk = [0, 1, 2, 0, 1, 8, 9, 2, 8, 9];   // five people, three channels: two of them leave, two others come

        var result = Run(Talk(talk, 6));

        Assert.True(result.Voices.Windowed);
        Assert.Equal(5, result.Timeline.Channels);
        Assert.Equal([0, 1, 2, 0, 1, 3, 4, 2, 3, 4], result.Turns.Where(t => t.Duration > 3).Select(t => t.Speaker));
    }

    [Fact]
    public void Diarize_ShouldKeepTheChannelsWhenTheyAreEnough()
    {
        int[] talk = [0, 1, 2, 0, 1, 2, 0];
        var audio = Talk(talk, 6);

        var result = Run(audio);

        Assert.Equal(new ReplyVoiceStats(false, result.Voices.Replies, result.Voices.Replies, 0, 0), result.Voices);
        Assert.Equal(8, result.Timeline.Channels);
        Assert.Equal(talk, result.Turns.Where(t => t.Duration > 3).Select(t => t.Speaker));
    }

    [Fact]
    public void Diarize_ShouldMoveAReplyTheModelPutIntoAnotherChannel()
    {
        // Person 8 lands in the channel of person 0, but the voice of that reply is person 1's.
        int[] talk = [0, 1, 0, 1, 8, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0];
        var result = Run(Talk(talk, 4), s => VoiceOf(CrowdEngine.Person(s.Average()) is var p && p == 8 ? 1 : p, 1));

        Assert.False(result.Voices.Windowed);
        Assert.Equal(1, result.Voices.Moved);
        Assert.Equal(1, result.Turns.Single(t => t.Start is > 15.5 and < 16.5).Speaker);
    }

    [Fact]
    public void Diarize_ShouldFallBackToTheModelWhenNoVoiceCanBeRead()
    {
        var audio = Talk([.. Enumerable.Range(0, 11)], 6);

        var result = Run(audio, _ => null);

        Assert.False(result.Voices.Windowed);
        Assert.Equal(0, result.Voices.Judged);
        Assert.Equal(8, result.Timeline.Channels);
        Assert.Equal(8, result.Turns.Select(t => t.Speaker).Distinct().Count());
    }

    [Fact]
    public void Diarize_ShouldReportProgressThatOnlyGrows()
    {
        var seen = new List<double>();
        Run(Talk([.. Enumerable.Range(0, 10)], 8), progress: new Sink(seen));

        Assert.Equal(seen.Order(), seen);
        Assert.Equal(1, seen[^1]);
        Assert.True(seen.Count > 10);
    }

    [Fact]
    public void Diarize_ShouldStopWhenCancelled()
    {
        using var model = new DiarizationModel(
            new DiarizationModelDescriptor("fake", DiarizationPrecision.Int8, "s", "f", "c", 0, [DiarizationPrecision.Int8]), TestConfig.Default, new CrowdEngine(), "Cpu");
        using var cts = new CancellationTokenSource();
        var audio = Talk([0, 1, 0, 1], 6);
        float[]? Cancelling(float[] speech) { cts.Cancel(); return Embed(speech); }

        Assert.ThrowsAny<OperationCanceledException>(() => new VoiceDiarizer(model, new ReplyVoice(Cancelling)).Diarize(
            () => audio.Chunk(80000).Select(b => new ReadOnlyMemory<float>(b)), audio.Length / 16000.0, null, cts.Token));
    }

    [Fact]
    public void Diarize_ShouldTakeAnEmptyRecording()
    {
        var result = Run([]);

        Assert.Empty(result.Turns);
        Assert.Equal(0, result.DurationSeconds);
    }

    private sealed class Sink(List<double> seen) : IProgress<double>
    {
        public void Report(double value) => seen.Add(value);
    }
}
