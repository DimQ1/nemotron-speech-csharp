using Xunit;
using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.Models;
using SpeechLib.Translation;
using VoiceType.Uno.History;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Services;
using VoiceType.Uno.Tests.Fakes;
using VoiceType.Uno.Tests.History.Live;

namespace VoiceType.Uno.Tests.Meetings;

/// <summary>Five minutes of kept audio and some live audio fed through a meeting recording: nothing lost, doubled or reordered.</summary>
public class MeetingCatchUpTests
{
    private const int Rate = 16000, Batch = 1600, KeptBatches = 3000, LiveBatches = 50; // 100 ms batches

    /// <summary>Batch number n carries the value n in its first sample (exact in 16 bits).</summary>
    private static float[] Numbered(int n)
    {
        var batch = new float[Batch];
        batch[0] = n / 32768f;
        return batch;
    }

    private static int Number(float[] batch) => (int)MathF.Round(batch[0] * 32768f);

    /// <summary>Delivers one round of live batches at once, and a second one when told (after the hand-over).</summary>
    private sealed class NumberedSource(ManualResetEventSlim more) : IAudioSource
    {
        public int SourceSampleRate => Rate;

        public void Start(ConcurrentQueueWrapper buffer, ManualResetEventSlim signal, CaptureState state)
        {
            for (var i = 0; i < LiveBatches; i++)
                buffer.Enqueue(Numbered(KeptBatches + i));
            signal.Set();
            var sent = false;
            while (state.IsRunning)
            {
                if (!sent && more.IsSet)
                {
                    for (var i = 0; i < LiveBatches; i++)
                        buffer.Enqueue(Numbered(KeptBatches + LiveBatches + i));
                    signal.Set();
                    sent = true;
                }
                state.Wait(5);
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class Factory(ManualResetEventSlim more) : IAudioSourceFactory
    {
        public IAudioSource Create(CaptureMode mode, int sampleRate) => new NumberedSource(more);
    }

    private sealed class Sink : IWriteAheadSink
    {
        public readonly List<int> Written = [];
        public void Append(float[] batch) => Written.Add(Number(batch));
        public void Muted(int samples)
        {
        }
        public void SourceChanged(string source)
        {
        }
    }

    /// <summary>One sentence every five seconds of audio, named by the first batch number in it.</summary>
    private sealed class Recognizer : IUtteranceStreamingRecognizer
    {
        public readonly List<int> Heard = [];
        private int _sentences;
        public int SampleRate => Rate;
        public int ChunkSamples => Batch;
        public double StopHistoryEouSeconds => 0.5;
        public string? ProcessAudio(float[] chunk) => null;
        public string? Flush() => null;

        public StreamingResult ProcessUtterance(float[] chunk)
        {
            Heard.Add(Number(chunk));
            if (Heard.Count % 50 != 0)
                return new StreamingResult("speaking", null);
            var end = Heard.Count * Batch / (double)Rate;
            var text = $"Sentence number {++_sentences}.";
            return new StreamingResult("", text) { FinalWords = [.. text.Split(' ').Select((word, i) => new WordTiming { Word = word, StartSeconds = end - 4 + i, EndSeconds = end - 3 + i })] };
        }

        public StreamingResult FlushUtterance() => new("", null);
        public void Dispose()
        {
        }
    }

    private sealed class Translator : ITextTranslator
    {
        public readonly List<string> Requests = [];

        public Task<string?> TranslateAsync(string text, string targetLang, string? sourceLang = null, CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(text);
            return Task.FromResult<string?>("T " + text);
        }

        public void Dispose()
        {
        }
    }

    private sealed class Tap(LiveSpeakerSession? speakers) : IRecognitionTap
    {
        public void OnAudio(float[] batch) => speakers?.OnAudio(batch);
        public void OnMuted(int samples)
        {
        }
        public void OnStep(int samples, string? tail, string? committed) => speakers?.OnStep(samples, tail, committed, null, false);
        public void OnStep(int samples, string? tail, string? committed, IReadOnlyList<WordTiming>? words, bool continues) =>
            speakers?.OnStep(samples, tail, committed, words, continues);
        public void OnFlush(string? committed) => speakers?.OnFlush(committed, null, false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FiveMinutesOfBacklog_ComeOutCompleteAndInOrder(bool translate, bool labels)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero));
        using var more = new ManualResetEventSlim();
        using var early = new EarlyCapture(new Factory(more), CaptureMode.Mix, time);
        Assert.True(SpinWait.SpinUntil(() => early.PreRoll.Samples == LiveBatches * Batch, 5000));
        // The kept part of the test: five minutes, numbered from 0, in front of what the fake source delivered.
        var handover = early.HandOver();
        var kept = new List<short[]>();
        for (var i = 0; i < KeptBatches; i++)
        {
            var chunk = new short[Batch];
            chunk[0] = (short)i;
            kept.Add(chunk);
        }
        kept.AddRange(handover.Kept);
        handover = handover with { Kept = kept };

        var sink = new Sink();
        using var feed = new MeetingFeed(handover, sink);
        more.Set(); // the call goes on while the kept sound is recognised
        var recognizer = new Recognizer();
        var pipeline = new UtterancePipeline(recognizer);

        var translator = new Translator();
        await using var translation = new LiveTranslationSession(_ => Task.FromResult<ITextTranslator>(translator));
        translation.DraftsPaused = true;
        translation.TargetLanguage = "ru";

        LiveSpeakerSession? speakers = null;
        if (labels)
        {
            var total = (KeptBatches + LiveBatches) * Batch / (double)Rate;
            var factory = new FakeLiveFactory(() => new FakeLiveDiarizer([(0, total + 10, 0)]));
            var stage = new LiveDiarizationStage(LiveTestModel.Ref, factory);
            speakers = new LiveSpeakerSession(new LiveSpeakerSessionSettings(Rate, true, 0.5), stage) { CatchingUp = true };
            speakers.Start();
        }

        Assert.True(SpinWait.SpinUntil(() => feed.CapturedSeconds >= KeptBatches * 0.1, 10_000));
        var tap = new Tap(speakers);
        var states = new List<CatchUpState>();
        var loop = new CatchUpLoop();
        var stop = false;
        var run = Task.Run(() => loop.Run(feed, batch =>
        {
            tap.OnAudio(batch);
            var step = pipeline.Process(batch);
            tap.OnStep(batch.Length, step.Tail, step.Committed, step.CommittedWords, step.CommittedContinuesPrevious);
            if (translate)
                translation.Feed(pipeline.CommittedText);
        }, _ => { }, () => stop, states.Add));
        Assert.True(SpinWait.SpinUntil(() => feed.CapturedSeconds >= (KeptBatches + 2 * LiveBatches) * 0.1 && feed.BehindSeconds == 0, 60_000));
        stop = true;
        feed.Capture.Stop();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(loop.GaveUp);
        // Kept and live audio: every batch once, in order, also in the file.
        Assert.Equal(Enumerable.Range(0, KeptBatches + 2 * LiveBatches), recognizer.Heard);
        Assert.Equal(recognizer.Heard, sink.Written);
        Assert.True(states.First(s => s.CatchingUp).BehindSeconds > 60);
        Assert.False(states[^1].CatchingUp);

        var sentences = recognizer.Heard.Count / 50;
        var text = string.Join(" ", Enumerable.Range(1, sentences).Select(i => $"Sentence number {i}."));
        Assert.Equal(text, pipeline.CommittedText);

        if (translate)
        {
            await translation.FlushAsync();
            Assert.Equal(sentences, translator.Requests.Count); // one request per sentence, no drafts
            Assert.Equal(string.Join(" ", translator.Requests.Select(r => "T " + r)), translation.DisplayText.ReplaceLineEndings(" ").Trim());
            Assert.Equal(Enumerable.Range(1, sentences).Select(i => $"Sentence number {i}."), translator.Requests);
        }

        if (speakers is not null)
        {
            var outcome = await speakers.CompleteAsync();
            Assert.Equal(LiveStageState.Completed, outcome.Result.State); // never paused
            Assert.Equal(sentences, outcome.Lines.Count);
            Assert.Equal(sentences * 5 - 4, speakers.Segments[^1].Start, 0); // times count from the start of the kept sound
            speakers.Dispose();
        }
    }
}
