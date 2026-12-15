namespace SpeechLib.Diarization.Tests;

/// <summary>
/// <see cref="StreamingDiarizerOptions.SkipQuietChunks"/>: a long stretch of silence or room tone does not run the model, and the speaker
/// timeline and turns are the ones the model-on-every-chunk run gives (the fake graphs read speakers from the signal, so silence is
/// exactly "no speaker").
/// </summary>
public sealed class Unit_StreamingDiarizerQuietTests
{
    private static StreamingDiarizer Create(FakeEngine engine, bool skip) =>
        new(FakeEngine.CreateModel(engine), new StreamingDiarizerOptions
        {
            Preset = DiarizationPreset.NcppV3Streaming,
            PostProcessing = PostProcessingOptions.Raw,
            SkipQuietChunks = skip,
        });

    private static void Feed(IDiarizer d, float[] audio, int block = 1600)
    {
        for (int i = 0; i < audio.Length; i += block)
            d.Feed(audio.AsSpan(i, Math.Min(block, audio.Length - i)));
        d.Flush();
    }

    /// <summary>Uniform noise of the given RMS (dBFS) added to the audio.</summary>
    private static void AddRoomTone(float[] audio, double rmsDb, int seed = 3)
    {
        var rng = new Random(seed);
        double amplitude = Math.Pow(10, rmsDb / 20) * Math.Sqrt(3);
        for (int i = 0; i < audio.Length; i++)
            audio[i] += (float)((rng.NextDouble() * 2 - 1) * amplitude);
    }

    // speaker 0 for 5 s, 100 s of nothing, speaker 1 for 5 s, 40 s of nothing, speaker 0 again
    private static float[] LongPause() => FakeEngine.Audio(160, (0, 5, 0.5f), (105, 110, -0.5f), (150, 160, 0.5f));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkipQuietChunks_ShouldGiveTheTimelineOfARunThatNeverSkips(bool roomTone)
    {
        var audio = LongPause();
        if (roomTone)
            AddRoomTone(audio, -55);

        var reference = new FakeEngine();
        using var full = Create(reference, skip: false);
        Feed(full, audio);

        var engine = new FakeEngine();
        using var skipping = Create(engine, skip: true);
        Feed(skipping, audio);

        Assert.Equal(full.Timeline.FrameCount, skipping.Timeline.FrameCount);
        Assert.Equal(full.Timeline.ToMatrix(), skipping.Timeline.ToMatrix());
        Assert.Equal(full.GetTurns(), skipping.GetTurns());
        Assert.True(skipping.SkippedChunks > 60, $"skipped {skipping.SkippedChunks} of {skipping.SkippedChunks + skipping.ModelChunks}");
        Assert.True(engine.StepCalls < reference.StepCalls / 2, $"model steps {engine.StepCalls} against {reference.StepCalls}");
    }

    [Fact]
    public void SkipQuietChunks_ShouldNotLoseASpeakerAtTheOnsetAfterAPause()
    {
        var audio = LongPause();
        using var d = Create(new FakeEngine(), skip: true);
        Feed(d, audio);

        var turns = d.GetTurns();
        Assert.Equal(3, turns.Count);
        Assert.Equal([0, 1, 0], turns.Select(t => t.Speaker));
        Assert.InRange(turns[1].Start, 104.95, 105.05);   // right at the onset, not a chunk late
        Assert.InRange(turns[2].Start, 149.95, 150.05);
    }

    [Fact]
    public void SkipQuietChunks_ShouldNotSkipWhileTheFifoIsStillFillingWithSilence()
    {
        // 6 s of silence is less than the FIFO (6.4 s) plus a second: the model runs on all of it
        var audio = FakeEngine.Audio(20, (0, 5, 0.5f), (11, 20, -0.5f));
        using var d = Create(new FakeEngine(), skip: true);
        Feed(d, audio);
        Assert.Equal(0, d.SkippedChunks);
    }

    [Fact]
    public void SkipQuietChunks_ShouldBeOffByDefault()
    {
        using var d = new StreamingDiarizer(FakeEngine.CreateModel(new FakeEngine()),
            new StreamingDiarizerOptions { Preset = DiarizationPreset.NcppV3Streaming });
        Feed(d, LongPause());
        Assert.Equal(0, d.SkippedChunks);
    }

    [Fact]
    public void SkipQuietChunks_ShouldNotApplyToTheOfflinePreset()
    {
        using var d = new StreamingDiarizer(FakeEngine.CreateModel(new FakeEngine()),
            new StreamingDiarizerOptions { Preset = DiarizationPreset.Offline, SkipQuietChunks = true });
        Feed(d, LongPause());
        Assert.Equal(0, d.SkippedChunks);
    }

    [Fact]
    public void SkipQuietChunks_ShouldGiveTheSameTimelineForAnyBlockSize()
    {
        var audio = LongPause();
        float[]? reference = null;
        foreach (int block in new[] { 16000 * 160, 16000, 1600, 1599, 137 })
        {
            using var d = Create(new FakeEngine(), skip: true);
            Feed(d, audio, block);
            var m = d.Timeline.ToMatrix();
            reference ??= m;
            Assert.Equal(reference, m);
        }
    }

    [Fact]
    public void SkipQuietChunks_ShouldKeepBuffersBounded()
    {
        using var d = Create(new FakeEngine(), skip: true);
        var silence = new float[16000 * 10];
        int peakSamples = 0, peakMel = 0;
        for (int i = 0; i < 6 * 60; i++)  // an hour
        {
            d.Feed(silence);
            peakSamples = Math.Max(peakSamples, d.BufferedSamples);
            peakMel = Math.Max(peakMel, d.BufferedMelFrames);
        }
        d.Flush();
        Assert.True(peakSamples < 16000 * 15, $"buffered samples {peakSamples}");
        Assert.True(peakMel < 2000, $"buffered mel frames {peakMel}");
        Assert.True(d.SkippedChunks > 3000);
    }

    [Fact]
    public void UpdateSilent_ShouldPushSilenceRowsAndKeepTheProbabilitiesOfWhatIsThere()
    {
        var silence = Enumerable.Repeat(-7f, AoscState.Hidden).ToArray();
        var s = new AoscState(fifoLen: 4, updatePeriod: 2, silence, cacheLen: 32);
        var embeds = new float[3 * AoscState.Hidden];
        for (int i = 0; i < 3; i++) Array.Fill(embeds, i + 1f, i * AoscState.Hidden, AoscState.Hidden);
        var probs = new float[3 * AoscState.NSpk];
        for (int r = 0; r < 3; r++) probs[r * AoscState.NSpk] = 0.9f;
        s.Update(embeds, probs);

        s.UpdateSilent(3);   // fifo would hold 6 > 4: two rows move to the cache, the three silent rows are the newest

        Assert.Equal(2, s.CacheFrames);
        Assert.Equal(4, s.FifoFrames);
        var cached = new float[s.CachedFrames * AoscState.Hidden];
        s.CopyCached(cached);
        Assert.Equal([1f, 2f, 3f, -7f, -7f, -7f], Enumerable.Range(0, 6).Select(i => cached[i * AoscState.Hidden]));
    }
}
