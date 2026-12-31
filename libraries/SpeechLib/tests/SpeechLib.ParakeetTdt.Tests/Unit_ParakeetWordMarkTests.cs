using SpeechLib.ParakeetTdt;
using SpeechLib.Providers;
using Xunit;

namespace SpeechLib.ParakeetTdt.Tests;

/// <summary>
/// Models in the Parakeet folder format that are not Parakeet (GigaAM-Multilingual, tools/converters/GigaAmMultilingual/export_window.py):
/// an encoder that is told the language, a vocabulary whose word mark is a token of its own, a context that ends at a pause, and folder
/// defaults for the whole stream. The graphs are the few-KB toy model of <see cref="Unit_ParakeetGeometryTests"/>, which says its tokens
/// 0 and 1 in turn, one per loud frame of 40 ms.
/// </summary>
public sealed class Unit_ParakeetWordMarkTests : IDisposable
{
    private const int Rate = 16000;
    private const string Geometry = "\"model_type\": \"nemo-conformer-tdt\", \"features_size\": 2, \"max_tokens_per_step\": 10, \"encoder_frame_samples\": 640, \"window_align_samples\": 1280";
    private const string Languages = ", \"language\": { \"slots\": 4, \"languages\": [\"ru\", \"en\", \"kk\"], \"aliases\": { \"kz\": \"kk\" } }";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "word-marks-" + Guid.NewGuid().ToString("N"));

    /// <param name="more">Further keys of config.json, starting with a comma.</param>
    /// <param name="vocab">The words of the two tokens.</param>
    /// <param name="memory">The encoder asks whether it was Russian a step ago and hears twice as well when it was.</param>
    /// <param name="language">The encoder takes a language: it is deaf when told "en" (tools/converters/Alloy/scripts/make_toy_geometry_model.py).</param>
    private string MakeFolder(string more = "", string vocab = "▁a 0\nb 1\n<blk> 2\n", bool language = false, bool memory = false)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var toy = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        foreach (var f in new[] { "decoder_joint-model.onnx", "nemo128.onnx" })
            File.Copy(Path.Combine(toy, "toy-geometry", f), Path.Combine(dir, f));
        File.Copy(Path.Combine(toy, language ? "toy-language" : memory ? "toy-memory" : "toy-geometry", "encoder-model.onnx"), Path.Combine(dir, "encoder-model.onnx"));
        File.WriteAllText(Path.Combine(dir, "vocab.txt"), vocab);
        File.WriteAllText(Path.Combine(dir, "config.json"), "{ " + Geometry + more + " }");
        return dir;
    }

    /// <summary>Tones of the given lengths, each after <paramref name="pause"/> seconds of silence, and silence at the end.</summary>
    private static float[] Tones(double pause, params double[] seconds)
    {
        var samples = new List<float>();
        foreach (var tone in seconds)
        {
            samples.AddRange(new float[(int)(pause * Rate)]);
            samples.AddRange(Enumerable.Range(0, (int)(tone * Rate)).Select(i => 0.5f * (float)Math.Sin(2 * Math.PI * 440 * i / Rate)));
        }

        samples.AddRange(new float[(int)(pause * Rate)]);
        return [.. samples];
    }

    private static List<StreamingResult> Stream(ParakeetTdtRecognizer recognizer, float[] audio)
    {
        var results = new List<StreamingResult>();
        for (int i = 0; i < audio.Length; i += 1600)
            results.Add(recognizer.ProcessUtterance(audio.AsSpan(i, Math.Min(1600, audio.Length - i)).ToArray()));
        return results;
    }

    private static int Letters(string? text) => text?.Count(char.IsLetter) ?? 0;

    // ── the language ────────────────────────────────────────────────────

    [Fact]
    public void Language_ShouldBeNull_ForAModelThatTakesNone()
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(Languages));
        Assert.Null(recognizer.Language);
        Assert.False(recognizer.TrySetLanguage("ru"));
    }

    [Theory]
    [InlineData("ru", "ru", true)]
    [InlineData("en-US", "en", false)]      // the toy model hears nothing when it is told its second language
    [InlineData("kz", "kk", true)]
    [InlineData("auto", "auto", true)]
    [InlineData("en,ru", "ru,en", true)]    // half the weight each: half as loud, still heard
    [InlineData("ja,en", "en", false)]      // the model does not know Japanese
    public void TrySetLanguage_ShouldTellTheEncoder(string language, string expected, bool hears)
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(Languages, language: true));
        Assert.Equal("auto", recognizer.Language);
        Assert.True(recognizer.TrySetLanguage(language));
        Assert.Equal(expected, recognizer.Language);
        Assert.Equal(hears, Letters(recognizer.Transcribe(Tones(0.5, 1.28))) > 0);
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("ja,zh")]
    public void TrySetLanguage_ShouldKeepTheLanguage_WhenTheModelKnowsNone(string language)
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(Languages, language: true));
        Assert.True(recognizer.TrySetLanguage("ru"));
        Assert.False(recognizer.TrySetLanguage(language));
        Assert.Equal("ru", recognizer.Language);
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("auto", "ru,kk", "kk", "ru")]
    [InlineData("", "ru", "ru", "ja")]
    [InlineData("auto", "auto", "ja")]
    [InlineData("en", "en", "ru", "kk")]    // a language that was set wins over the languages the user speaks
    public void Factory_ShouldPassTheSpokenLanguages_OnAutomaticDetection(string? language, string expected, params string[] spoken)
    {
        using var recognizer = RecognizerFactory.Create(new RecognizerFactoryOptions
        {
            ModelPath = MakeFolder(Languages, language: true),
            Language = language,
            ExpectedLanguages = spoken,
        });
        Assert.Equal(expected, Assert.IsType<ParakeetTdtRecognizer>(recognizer).Language);

        // The same rule when the setting changes while the model is loaded.
        Assert.True(RecognizerFactory.TrySetLanguage(recognizer, "kk", spoken));
        Assert.Equal("kk", ((ParakeetTdtRecognizer)recognizer).Language);
        RecognizerFactory.TrySetLanguage(recognizer, language, spoken);
        Assert.Equal(expected, ((ParakeetTdtRecognizer)recognizer).Language);
    }

    [Fact]
    public void Constructor_ShouldRejectMoreLanguagesThanTheEncoderHasSlots()
    {
        var dir = MakeFolder(Languages.Replace("\"kk\"]", "\"kk\", \"de\"]"), language: true);
        Assert.Throws<InvalidDataException>(() => new ParakeetTdtRecognizer(dir));
    }

    // ── folder defaults ─────────────────────────────────────────────────

    private const string Defaults = ", \"streaming_defaults\": { \"right_context_seconds\": 1.28, \"chunk_seconds\": 0.64, \"commit_warmup_seconds\": 0, \"onset_context_seconds\": 0 }";

    [Fact]
    public void StreamingDefaults_ShouldComeFromTheFolder()
    {
        using var recognizer = Assert.IsType<ParakeetTdtRecognizer>(RecognizerFactory.Create(new RecognizerFactoryOptions { ModelPath = MakeFolder(Defaults) }));
        Assert.Equal((0.64, 1.28, 1.28, 0.0), (recognizer.ChunkSeconds, recognizer.RightContextSeconds, recognizer.OnsetContextSeconds, recognizer.CommitWarmupSeconds));

        using var ordinary = new ParakeetTdtRecognizer(MakeFolder());
        Assert.Equal((0.32, 3.84), (ordinary.ChunkSeconds, ordinary.CommitWarmupSeconds));
    }

    [Fact]
    public void StreamingDefaults_ShouldYieldToExplicitValues()
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(Defaults), chunkSeconds: 0.32, rightContextSeconds: 0.64, onsetContextSeconds: 2);
        Assert.Equal((0.32, 0.64), (recognizer.ChunkSeconds, recognizer.RightContextSeconds));
        Assert.InRange(recognizer.OnsetContextSeconds, 1.92, 2.0);
    }

    [Fact]
    public void ExecutionProvider_ShouldStayTheCpu_WhenTheFolderSaysSo()
    {
        // A provider that does not exist here falls back to the CPU anyway; this one must not even be asked for.
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(", \"execution_provider\": \"cpu\""), executionProvider: "webgpu");
        Assert.True(Letters(recognizer.Transcribe(Tones(0.5, 1.28))) > 0);
    }

    // ── word marks that are tokens of their own ─────────────────────────

    private const string SeparateMarks = "▁ 0\nb 1\n<blk> 2\n";

    [Fact]
    public void SeparateMark_ShouldStartAWordAndBeNoText()
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(vocab: SeparateMarks), refineTimings: false);
        var audio = Tones(1.0, 1.28);
        var words = recognizer.TranscribeWords(audio);

        // Mark, 'b', mark, 'b', ...: one word per two frames, timed by its letter and not by the mark a frame before it.
        Assert.InRange(words.Count, 15, 17);
        Assert.All(words, w => Assert.Equal("b", w.Word.Trim()));
        Assert.InRange(words[0].StartSeconds, 1.03, 1.09);
        Assert.Equal(string.Join(' ', words.Select(_ => "b")), recognizer.Transcribe(audio));
    }

    [Fact]
    public void SeparateMark_ShouldNotKeepAnUtteranceOpen()
    {
        // 33 loud frames: the last thing said is a mark without a word. The pause after it must end the utterance all the same.
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(vocab: SeparateMarks), refineTimings: false);
        var results = Stream(recognizer, Tones(4.0, 1.32, 1.32));
        var finals = results.Where(r => !string.IsNullOrEmpty(r.Final)).Select(r => r.Final!).ToList();

        Assert.Equal(2, finals.Count);                                     // both before any flush
        Assert.All(finals, f => Assert.Equal(f.Trim(), f));
        Assert.All(finals, f => Assert.All(f.Split(' '), w => Assert.Equal("b", w)));
        Assert.All(finals, f => Assert.InRange(Letters(f), 15, 18));
    }

    [Fact]
    public void SeparateMark_ShouldSeparateTheWordsOfPlainOutput()
    {
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(vocab: SeparateMarks), refineTimings: false);
        var text = new System.Text.StringBuilder();
        var audio = Tones(4.0, 1.28, 1.28);
        for (int i = 0; i < audio.Length; i += 1600)
            text.Append(recognizer.ProcessAudio(audio.AsSpan(i, Math.Min(1600, audio.Length - i)).ToArray()));
        text.Append(recognizer.Flush());

        Assert.InRange(Letters(text.ToString()), 30, 34);
        Assert.All(text.ToString().Split(' '), w => Assert.Equal("b", w));   // no word glued to the next one, no double blank
    }

    /// <summary>
    /// A token without a duration leaves the boundary on the frame that emitted it. After the pause the decoder starts anew and saw that frame again: the
    /// word was written on every step until the next sentence ("она" eleven times).
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData(", \"fresh_context_after_pause\": 1")]
    public void Pause_ShouldNotWriteTheLastWordAgain_WhenTokensHaveNoDuration(string more)
    {
        var folder = MakeFolder(more);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "toy-rnnt", "decoder_joint-model.onnx"), Path.Combine(folder, "decoder_joint-model.onnx"), overwrite: true);
        using var recognizer = new ParakeetTdtRecognizer(folder, refineTimings: false);
        var text = Stream(recognizer, Tones(4.0, 0.04, 0.04)).Sum(r => Letters(r.Final)) + Letters(recognizer.FlushUtterance().Final);
        Assert.Equal(2, text);   // two short sounds, a word each
    }

    /// <summary>The hybrid needs more to leave Russian than to stay in it, so it is told whether the step before was Russian (the last value of its frames).</summary>
    [Fact]
    public void HeardRussian_ShouldBeToldToTheNextStep_UntilTheStreamIsReset()
    {
        float[] soft = [.. Tones(0.5, 1.28).Select(x => x * 0.4f)];   // too soft for the toy model, unless it was told
        using var recognizer = new ParakeetTdtRecognizer(MakeFolder(memory: true), refineTimings: false);
        int Count(params float[][] parts) => parts.Sum(p => Stream(recognizer, p).Sum(r => Letters(r.Final))) + Letters(recognizer.FlushUtterance().Final);

        Assert.Equal(0, Count(soft));
        recognizer.ResetStreamingState();
        Assert.InRange(Count(Tones(0.5, 1.28), soft), 60, 68);        // the loud tone and, after it, the soft one
        recognizer.ResetStreamingState();
        Assert.Equal(0, Count(soft));
    }

    // ── word times ──────────────────────────────────────────────────────

    [Fact]
    public void TokenDelay_ShouldMoveWordsBackToTheirSound()
    {
        using var plain = new ParakeetTdtRecognizer(MakeFolder());
        using var delayed = new ParakeetTdtRecognizer(MakeFolder(", \"word_timing\": { \"token_delay_seconds\": 0.2 }"));
        var audio = Tones(1.0, 2.56);
        var (expected, words) = (plain.TranscribeWords(audio), delayed.TranscribeWords(audio));

        Assert.Equal(expected.Select(w => w.Word), words.Select(w => w.Word));
        Assert.True(words.Count > 20);
        for (int i = 4; i < words.Count; i++)
            Assert.Equal(expected[i].StartSeconds - 0.2, words[i].StartSeconds, 0.011);
        Assert.All(words, w => Assert.InRange(w.StartSeconds, 0.98, 3.56));   // the first ones wait for the sound to begin
        Assert.Equal(words.OrderBy(w => w.StartSeconds), words);

        var streamed = Stream(delayed, audio).Where(r => r.FinalWords is not null).SelectMany(r => r.FinalWords!).ToList();
        Assert.All(streamed, w => Assert.InRange(w.StartSeconds, 0.98, 3.56));
    }

    // ── a context that ends at a pause ──────────────────────────────────

    [Fact]
    public void FreshContext_ShouldNotEncodeWhatWasSaidBeforeThePause()
    {
        var audio = Tones(3.0, 1.28, 1.28, 1.28);
        using var remembers = new ParakeetTdtRecognizer(MakeFolder(), refineTimings: false);
        using var forgets = new ParakeetTdtRecognizer(MakeFolder(", \"fresh_context_after_pause\": 1"), refineTimings: false);
        var expected = Stream(remembers, audio).Sum(r => Letters(r.Final));
        var results = Stream(forgets, audio);

        Assert.InRange(expected, 90, 102);                                 // 3 tones of 32 frames
        Assert.InRange(results.Sum(r => Letters(r.Final)), 90, 102);       // the toy model needs no context: nothing may be lost
        Assert.True(forgets.EncodedSeconds < remembers.EncodedSeconds - 1, $"{forgets.EncodedSeconds:F1} s against {remembers.EncodedSeconds:F1} s");

        var words = results.Where(r => r.FinalWords is not null).SelectMany(r => r.FinalWords!).ToList();
        foreach (double start in new[] { 3.0, 7.28, 11.56 })                // the clock goes on
            Assert.Contains(words, w => Math.Abs(w.StartSeconds - start) < 0.06);
    }

    /// <summary>
    /// The encoder forgets the last sentence when somebody speaks up again, not in the pause: a model that has forgotten whom it listened to writes down
    /// people in the background (Common Voice with four other voices 15 dB below: 199 errors instead of 72). What the encoder computes shows it: after
    /// a new start the window holds no frame from before the pause.
    /// </summary>
    [Theory]
    [InlineData(0.5, 0.0, true)]       // as loud as before
    [InlineData(0.05, 0.0, true)]      // 20 dB quieter in a quiet room: another speaker
    [InlineData(0.05, 0.05, false)]    // no louder than what is heard in the pauses all the time
    [InlineData(0.5, 0.05, true)]
    public void FreshContext_ShouldStartWithTheNextVoice(double loudness, double background, bool startsAnew)
    {
        float[] Heard(float[] audio, double gain) =>
            [.. audio.Select((x, i) => x == 0 ? (float)(background * Math.Sin(2 * Math.PI * 300 * i / Rate)) : (float)(x * gain))];
        float[] sentence = Heard(Tones(3.0, 1.28), 1), next = Heard([.. Tones(0.0, 1.28), .. new float[2 * Rate]], loudness / 0.5);
        double Encoded(string more)
        {
            using var recognizer = new ParakeetTdtRecognizer(MakeFolder(more), refineTimings: false);
            Stream(recognizer, sentence);
            double before = recognizer.EncodedSeconds;
            Stream(recognizer, next);
            return recognizer.EncodedSeconds - before;
        }

        double remembers = Encoded(""), forgets = Encoded(", \"fresh_context_after_pause\": 1");
        if (startsAnew)
            Assert.True(forgets < remembers - 1, $"{forgets:F1} s against {remembers:F1} s");
        else
            Assert.Equal(remembers, forgets, 3);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
