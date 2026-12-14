using SpeechLib.GigaAm;
using SpeechLib.ModelFormats;
using SpeechLib.Nemotron;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>GigaAM-Multilingual recognizer logic without a model: manifest, vocabulary, language slots, mel front end, buffering, flush, reset, faults.</summary>
public sealed class Unit_GigaAmTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "voicetype-gigaam-" + Guid.NewGuid().ToString("N"));

    public Unit_GigaAmTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private const string Manifest = """
        {
          "model_type": "gigaam-multilingual-streaming",
          "sample_rate": 16000, "num_mels": 64, "n_fft": 320, "win_length": 320, "hop_length": 160,
          "subsampling_factor": 4, "frame_ms": 40, "left_context_frames": 32,
          "future_context_ms": [160, 320, 640], "chunk_frames": [4, 8, 16],
          "streaming_defaults": { "future_context_ms": 640 },
          "encoder": { "file": "encoder_step.onnx", "mel": "mel", "mel_length": "mel_len", "cache_valid": "cache_valid",
                       "language": "language_vector", "encoded_length": "encoded_len",
                       "caches": [ { "name": "front_0", "shape": [1, 1, 2, 64] }, { "name": "key_0", "shape": [1, 32, 1024] } ] },
          "language": { "slots": 32, "languages": ["ru", "en", "kk", "de"], "aliases": { "kz": "kk" } },
          "heads": { "e2e": { "decoder": "decoder_e2e.onnx", "joint": "joint_e2e.onnx", "vocab": "vocab_e2e.txt", "classes": 5,
                              "blank_id": 4, "max_symbols_per_step": 3, "pred_hidden": 320, "enc_output": "enc_e2e" } },
          "default_head": "e2e"
        }
        """;

    private GigaAmModelConfig LoadConfig(string json = Manifest)
    {
        File.WriteAllText(Path.Combine(_root, "config.json"), json);
        return GigaAmModelConfig.Load(_root);
    }

    // ---- manifest and folder detection ----

    [Fact]
    public void Load_ParsesTheManifest()
    {
        var config = LoadConfig();

        Assert.Equal(16000, config.SampleRate);
        Assert.Equal(new[] { 4, 8, 16 }, config.ChunkFrames.ToArray());
        Assert.Equal(640, config.DefaultFutureContextMs);
        Assert.Equal(2, config.Caches.Count);
        Assert.Equal("e2e", config.DefaultHead);
        Assert.Equal(4, config.Heads["e2e"].BlankId);
        Assert.Equal("fp32", config.Precision);
        Assert.Equal(10240, config.SamplesPerChunk(16));
    }

    [Theory]
    [InlineData(100, 4)]
    [InlineData(160, 4)]
    [InlineData(200, 8)]
    [InlineData(320, 8)]
    [InlineData(500, 16)]
    [InlineData(640, 16)]
    [InlineData(5000, 16)]
    public void ChunkFramesFor_RoundsUpToASupportedChunk(int ms, int frames) =>
        Assert.Equal(frames, LoadConfig().ChunkFramesFor(ms));

    [Fact]
    public void Load_RejectsAChunkThatDoesNotMatchItsFutureContext()
    {
        var bad = Manifest.Replace("\"chunk_frames\": [4, 8, 16]", "\"chunk_frames\": [4, 8, 12]");

        Assert.Throws<InvalidDataException>(() => LoadConfig(bad));
    }

    [Fact]
    public void Load_RejectsAForeignModelType()
    {
        var bad = Manifest.Replace("gigaam-multilingual-streaming", "nemo-conformer-tdt");

        Assert.Throws<InvalidDataException>(() => LoadConfig(bad));
    }

    [Fact]
    public void Detector_FindsTheManifestAndOnlyTheManifest()
    {
        LoadConfig();
        Assert.True(GigaAmModelDetector.IsGigaAmModel(_root));
        Assert.True(ModelFolderScanner.IsModelDirectory(_root));

        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "config.json"), """{"model_type":"gigaam"}""");
        Assert.False(GigaAmModelDetector.IsGigaAmModel(other));
        Assert.False(GigaAmModelDetector.IsGigaAmModel(null));
        Assert.False(GigaAmModelDetector.IsGigaAmModel(Path.Combine(_root, "missing")));
    }

    // ---- languages ----

    [Theory]
    [InlineData(null, 0, "auto")]
    [InlineData("", 0, "auto")]
    [InlineData("auto", 0, "auto")]
    [InlineData("ru", 1, "ru")]
    [InlineData("RU", 1, "ru")]
    [InlineData("de-DE", 4, "de")]
    [InlineData("en_US", 2, "en")]
    [InlineData("kz", 3, "kk")]
    [InlineData("kk-KZ", 3, "kk")]
    public void TrySlot_MapsCodesToSlots(string? value, int slot, string code)
    {
        var result = GigaAmLanguages.TrySlot(LoadConfig(), value, out var normalised);

        Assert.Equal(slot, result);
        Assert.Equal(code, normalised);
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("zh-CN")]
    [InlineData("xx")]
    public void TrySlot_RefusesLanguagesTheModelDoesNotKnow(string value) =>
        Assert.Null(GigaAmLanguages.TrySlot(LoadConfig(), value, out _));

    [Fact]
    public void TrySlot_AcceptsTheNemotronNumericIds()
    {
        var config = LoadConfig();
        var ru = LanguageMapper.Resolve("ru");
        Assert.NotNull(ru);

        Assert.Equal(1, GigaAmLanguages.TrySlot(config, ru, out var code));
        Assert.Equal("ru", code);
    }

    [Fact]
    public void CodeForId_IsTheInverseOfResolve()
    {
        foreach (var code in new[] { "en", "ru", "de", "fr", "es" })
        {
            var id = LanguageMapper.Resolve(code);
            Assert.NotNull(id);
            Assert.Equal(code, LanguageMapper.CodeForId(int.Parse(id)));
        }
    }

    // ---- vocabulary ----

    [Fact]
    public void Vocabulary_DecodesPiecesAndDropsUnkAndBlank()
    {
        var vocab = GigaAmVocabulary.FromPieces(["<unk>", "▁", "▁при", "вет"]);

        Assert.Equal(" привет", vocab.Decode([2, 3]));
        Assert.Equal("", vocab.Piece(0));
        Assert.Equal("", vocab.Piece(vocab.BlankId));
        Assert.Equal("", vocab.Piece(999));
        Assert.True(vocab.StartsWord(2));
        Assert.False(vocab.StartsWord(3));
    }

    [Fact]
    public void Vocabulary_Load_RequiresTheBlankToFollowTheLastPiece()
    {
        var path = Path.Combine(_root, "vocab.txt");
        File.WriteAllText(path, "<unk>\n▁\n▁a\n");

        Assert.Equal(3, GigaAmVocabulary.Load(path, 3).Count);
        Assert.Throws<InvalidDataException>(() => GigaAmVocabulary.Load(path, 4));
    }

    // ---- mel front end against torchaudio (MelSpectrogram n_fft 320, hop 160, HTK, no norm, log(clamp(1e-9, 1e9))) ----

    [Fact]
    public void Mel_MatchesTorchaudioOnAToneMix()
    {
        const int sr = 16000;
        var x = new float[3200];
        for (var n = 0; n < x.Length; n++)
            x[n] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * n / sr) + 0.2 * Math.Sin(2 * Math.PI * 2500 * n / sr + 0.7));
        var mel = new GigaAmStreamingMel(sr, 64, 320, 320, 160);

        mel.Push(x);

        Assert.Equal(19, mel.FramesReady);
        var frames = new float[19 * 64];
        mel.Take(19, frames);
        float[] expected0 = [-10.8454f, -5.0081f, -1.3067f, -10.4458f, -14.3582f, -17.0950f, -19.2169f, -20.7233f, -20.7233f, -20.7233f];
        float[] expected18 = [-10.8453f, -5.0081f, -1.3067f, -10.4457f, -14.3586f, -17.0905f, -19.2213f, -20.7233f, -20.7233f, -20.7233f];
        for (var i = 0; i < expected0.Length; i++)
        {
            Assert.InRange(frames[i * 7], expected0[i] - 0.02f, expected0[i] + 0.02f);
            Assert.InRange(frames[18 * 64 + i * 7], expected18[i] - 0.02f, expected18[i] + 0.02f);
        }
    }

    [Fact]
    public void Mel_ChunkedPushGivesTheSameFramesAsOnePush()
    {
        var rng = new Random(7);
        var x = new float[8000];
        for (var i = 0; i < x.Length; i++)
            x[i] = (float)(rng.NextDouble() - 0.5) * 0.2f;
        var whole = new GigaAmStreamingMel(16000, 64, 320, 320, 160);
        var split = new GigaAmStreamingMel(16000, 64, 320, 320, 160);

        whole.Push(x);
        for (var at = 0; at < x.Length; at += 777)
            split.Push(x.AsSpan(at, Math.Min(777, x.Length - at)));

        Assert.Equal(whole.FramesReady, split.FramesReady);
        var a = new float[whole.FramesReady * 64];
        var b = new float[a.Length];
        whole.Take(whole.FramesReady, a);
        split.Take(split.FramesReady, b);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Mel_ReplacesNonFiniteSamplesAndCountsThem()
    {
        var mel = new GigaAmStreamingMel(16000, 64, 320, 320, 160);
        var x = new float[640];
        x[10] = float.NaN;
        x[11] = float.PositiveInfinity;

        mel.Push(x);

        Assert.Equal(2, mel.NonFiniteSamples);
        var frames = new float[mel.FramesReady * 64];
        mel.Take(mel.FramesReady, frames);
        Assert.All(frames, v => Assert.True(float.IsFinite(v)));
    }

    // ---- recognizer over a fake engine ----

    private sealed class FakeEngine(int chunkFrames) : IGigaAmChunkEngine
    {
        public int ChunkFrames => chunkFrames;
        public int MelFramesPerStep => chunkFrames * 4;
        public int LanguageSlot { get; set; }
        public int Resets;
        public bool Throw;
        public readonly List<(int Frames, int Index, int Slot)> Steps = [];
        public bool Disposed;

        public void Reset() { Resets++; }

        public int Step(ReadOnlySpan<float> mel, int melFrames, int stepIndex, List<NemotronToken> sink)
        {
            if (Throw)
                throw new InvalidOperationException("boom");
            Steps.Add((melFrames, stepIndex, LanguageSlot));
            // one token per step: id 2 = "▁a", on the first encoder frame of the step
            sink.Add(new NemotronToken(2, stepIndex, 0, 0, stepIndex * chunkFrames, 0f));
            return 1;
        }

        public void Dispose() => Disposed = true;
    }

    private (GigaAmRecognizer Recognizer, FakeEngine Engine) Fake(int chunkFrames = 4, string? language = null, double flushPad = 0)
    {
        var config = LoadConfig();
        var engine = new FakeEngine(chunkFrames);
        var vocab = GigaAmVocabulary.FromPieces(["<unk>", "▁", "▁a", "b"]);
        var recognizer = new GigaAmRecognizer(engine, config, vocab, language, new GigaAmOptions { FlushPaddingSeconds = flushPad });
        return (recognizer, engine);
    }

    [Fact]
    public void ProcessAudio_RunsOneStepPerCompleteChunkAndKeepsTheRemainder()
    {
        var (recognizer, engine) = Fake(chunkFrames: 4);
        Assert.Equal(2560, recognizer.ChunkSamples);

        // A step of 16 mel frames needs 15 hops plus a 320-sample window = 2720 samples.
        Assert.Null(recognizer.ProcessAudio(new float[2500]));
        Assert.Empty(engine.Steps);

        var text = recognizer.ProcessAudio(new float[300]);
        Assert.Equal(" a", text);
        Assert.Single(engine.Steps);
        Assert.Equal((16, 0, 0), engine.Steps[0]);
        Assert.Equal(1, recognizer.LastTokenCount);
    }

    [Fact]
    public void ProcessAudio_SplitInputGivesTheSameStepsAsOneBigInput()
    {
        var (a, ea) = Fake();
        var (b, eb) = Fake();
        var audio = new float[2560 * 5];

        a.ProcessAudio(audio);
        for (var at = 0; at < audio.Length; at += 1000)
            b.ProcessAudio(audio.AsSpan(at, Math.Min(1000, audio.Length - at)).ToArray());

        Assert.Equal(ea.Steps, eb.Steps);
        Assert.Equal(a.Tokens.Select(t => t.GlobalFrame), b.Tokens.Select(t => t.GlobalFrame));
    }

    [Fact]
    public void Flush_RunsTheRemainingFramesAsOnePaddedStep()
    {
        var (recognizer, engine) = Fake();
        recognizer.ProcessAudio(new float[3000]);   // one step, 280 samples (1 mel frame + part) left
        engine.Steps.Clear();

        var text = recognizer.Flush();

        Assert.Single(engine.Steps);
        Assert.True(engine.Steps[0].Frames is > 0 and < 16);
        Assert.Equal(" a", text);
    }

    [Fact]
    public void Flush_WithPaddingCompletesTheLastChunkOfAShortStream()
    {
        var (recognizer, engine) = Fake(chunkFrames: 4, flushPad: 1.0);
        recognizer.ProcessAudio(new float[1000]);

        recognizer.Flush();

        Assert.NotEmpty(engine.Steps);
        Assert.Equal(16, engine.Steps[0].Frames);
    }

    [Fact]
    public void Flush_OnAnEmptyStreamReturnsNull()
    {
        var (recognizer, _) = Fake();

        Assert.Null(recognizer.Flush());
    }

    [Fact]
    public void ResetStreamingState_RestartsTheStepClockAndClearsTokens()
    {
        var (recognizer, engine) = Fake();
        recognizer.ProcessAudio(new float[2560 * 3 + 400]);
        Assert.Equal(3, recognizer.Tokens.Count);

        recognizer.ResetStreamingState();
        recognizer.ProcessAudio(new float[2800]);

        Assert.Equal(1, engine.Resets);
        Assert.Single(recognizer.Tokens);
        Assert.Equal(0, engine.Steps[^1].Index);
    }

    [Fact]
    public void AnEngineFailure_FaultsTheRecognizerUntilItIsReset()
    {
        var (recognizer, engine) = Fake();
        engine.Throw = true;

        Assert.Throws<InvalidOperationException>(() => recognizer.ProcessAudio(new float[3000]));
        Assert.True(recognizer.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => recognizer.ProcessAudio(new float[10]));
        Assert.Throws<InvalidOperationException>(() => recognizer.Flush());

        engine.Throw = false;
        recognizer.ResetStreamingState();
        Assert.False(recognizer.IsFaulted);
        Assert.NotNull(recognizer.ProcessAudio(new float[3000]));
    }

    [Fact]
    public void TrySetLanguage_ForcesTheSlotOfTheNextSteps()
    {
        var (recognizer, engine) = Fake(language: "ru");
        Assert.Equal("ru", recognizer.Language);
        recognizer.ProcessAudio(new float[3000]);

        Assert.True(recognizer.TrySetLanguage("de-DE"));
        recognizer.ProcessAudio(new float[3000]);
        Assert.False(recognizer.TrySetLanguage("ja"));
        Assert.True(recognizer.TrySetLanguage("auto"));
        recognizer.ProcessAudio(new float[3000]);

        Assert.Equal(new[] { 1, 4, 0 }, engine.Steps.Select(s => s.Slot).ToArray());
        Assert.Equal("auto", recognizer.Language);
    }

    [Fact]
    public void AnUnsupportedConstructorLanguage_MeansAuto()
    {
        var (recognizer, engine) = Fake(language: "ja");

        Assert.Equal("auto", recognizer.Language);
        Assert.Equal(0, engine.LanguageSlot);
    }

    [Fact]
    public void FutureContext_FollowsTheEnginesChunk()
    {
        Assert.Equal(160, Fake(4).Recognizer.FutureContextMs);
        Assert.Equal(320, Fake(8).Recognizer.FutureContextMs);
        Assert.Equal(640, Fake(16).Recognizer.FutureContextMs);
        Assert.Equal(10240, Fake(16).Recognizer.ChunkSamples);
    }

    [Fact]
    public void Dispose_DisposesTheEngineAndBlocksFurtherUse()
    {
        var (recognizer, engine) = Fake();

        recognizer.Dispose();

        Assert.True(engine.Disposed);
        Assert.Throws<ObjectDisposedException>(() => recognizer.ProcessAudio(new float[10]));
    }

    [Fact]
    public void NonFiniteInput_IsCountedAndDoesNotFault()
    {
        var (recognizer, _) = Fake();
        var x = new float[3000];
        x[5] = float.NaN;

        recognizer.ProcessAudio(x);

        Assert.Equal(1, recognizer.NonFiniteSamples);
        Assert.False(recognizer.IsFaulted);
    }
}
