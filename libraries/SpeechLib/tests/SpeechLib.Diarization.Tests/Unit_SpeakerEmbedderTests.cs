namespace SpeechLib.Diarization.Tests;

/// <summary>Kaldi fbank, the embedder around a fake graph, and the model-folder locator: no model files needed.</summary>
public sealed class Unit_SpeakerEmbedderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "spk-embed-" + Guid.NewGuid().ToString("N"));

    public Unit_SpeakerEmbedderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class FakeEmbeddingEngine(int dim = 192) : ISpeakerEmbeddingEngine
    {
        public int Calls, LastFrames;
        public bool Disposed;

        public float[] Run(float[] features, int frames)
        {
            Calls++;
            LastFrames = frames;
            // A deterministic, input-dependent vector that is not unit length.
            var v = new float[dim];
            for (int i = 0; i < dim; i++) v[i] = 3f + features[(i % KaldiFbank.Bins)] + i * 0.01f;
            return v;
        }

        public void Dispose() => Disposed = true;
    }

    private static SpeakerEmbeddingModelDescriptor Descriptor(string id = "campplus-test", int dim = 192, SpeakerFeatureKind kind = SpeakerFeatureKind.ThreeDSpeaker) =>
        new("fake", "fake/model.onnx", id, dim, kind, 1);

    private static float[] Tone(double hz, double seconds, float amplitude = 0.3f)
    {
        var a = new float[(int)(seconds * 16000)];
        for (int i = 0; i < a.Length; i++) a[i] = amplitude * (float)Math.Sin(2 * Math.PI * hz * i / 16000.0);
        return a;
    }

    // ---- KaldiFbank -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 0)]
    [InlineData(399, 0)]
    [InlineData(400, 1)]
    [InlineData(559, 1)]
    [InlineData(560, 2)]
    [InlineData(16000, 98)]
    public void FrameCount_ShouldSnipEdges(int samples, int frames) =>
        Assert.Equal(frames, KaldiFbank.FrameCount(samples));

    [Fact]
    public void Compute_ShouldReturnZeroMeanFeaturesPerBin()
    {
        var f = new KaldiFbank(FbankWindow.Povey, 1f).Compute(Tone(440, 1.0));
        int frames = f.Length / KaldiFbank.Bins;
        Assert.Equal(KaldiFbank.FrameCount(16000), frames);
        for (int b = 0; b < KaldiFbank.Bins; b++)
        {
            double m = 0;
            for (int t = 0; t < frames; t++) m += f[t * KaldiFbank.Bins + b];
            Assert.True(Math.Abs(m / frames) < 1e-4, $"bin {b} mean {m / frames}");
        }
    }

    /// <summary>Two tones after each other: features are mean-removed over time, so a stationary signal has no structure left.</summary>
    private static float[] TwoTones(double firstHz, double secondHz, double secondsEach) =>
        [.. Tone(firstHz, secondsEach), .. Tone(secondHz, secondsEach)];

    [Fact]
    public void Compute_ShouldRaiseTheBandOfTheTonePlayingInAFrame()
    {
        var f = new KaldiFbank(FbankWindow.Povey, 1f).Compute(TwoTones(300, 3000, 0.5));
        int frames = f.Length / KaldiFbank.Bins;
        // Early frames hold the 300 Hz tone: low bins above the mean, high bins below; late frames the opposite.
        float Band(int t, int from, int to) => Enumerable.Range(from, to - from).Average(b => f[t * KaldiFbank.Bins + b]);
        Assert.True(Band(5, 0, 12) > Band(5, 60, 80));
        Assert.True(Band(frames - 5, 0, 12) < Band(frames - 5, 60, 80));
    }

    [Fact]
    public void Compute_ShouldTreatAnAllZeroInputAsFloorLevelWithoutNaN()
    {
        var f = new KaldiFbank(FbankWindow.Povey, 1f).Compute(new float[16000]);
        Assert.All(f, v => Assert.False(float.IsNaN(v) || float.IsInfinity(v)));
        Assert.All(f, v => Assert.Equal(0f, v)); // log(eps) everywhere, minus its own mean
    }

    [Fact]
    public void Compute_ShouldDifferBetweenPoveyAndHammingWindows()
    {
        var x = TwoTones(300, 2000, 0.25);
        var povey = new KaldiFbank(FbankWindow.Povey, 1f).Compute(x);
        var hamming = new KaldiFbank(FbankWindow.Hamming, 1f).Compute(x);
        Assert.Equal(povey.Length, hamming.Length);
        Assert.Contains(povey.Zip(hamming), p => Math.Abs(p.First - p.Second) > 1e-3f);
    }

    [Fact]
    public void Compute_ShouldBeRepeatable()
    {
        var fb = new KaldiFbank(FbankWindow.Povey, 1f);
        var x = Tone(500, 0.4);
        Assert.Equal(fb.Compute(x), fb.Compute(x));
    }

    // ---- SpeakerEmbedder --------------------------------------------------------------------------------------------

    [Fact]
    public void Embed_ShouldReturnAUnitVectorTaggedWithTheModelId()
    {
        var engine = new FakeEmbeddingEngine();
        using var embedder = new SpeakerEmbedder(Descriptor("campplus-zh-en-advanced-onnx"), engine);

        var e = embedder.Embed(Tone(300, 3.0));

        Assert.NotNull(e);
        Assert.Equal("campplus-zh-en-advanced-onnx", e!.ModelId);
        Assert.Equal(192, e.Vector.Length);
        Assert.Equal(1.0, Math.Sqrt(e.Vector.Sum(v => (double)v * v)), 5);
        Assert.Equal(3.0, e.Seconds, 3);
        Assert.Equal(KaldiFbank.FrameCount(48000), engine.LastFrames);
    }

    [Fact]
    public void Embed_ShouldReturnNullForAudioShorterThanHalfASecond()
    {
        var engine = new FakeEmbeddingEngine();
        using var embedder = new SpeakerEmbedder(Descriptor(), engine);

        Assert.Null(embedder.Embed(new float[SpeakerEmbedder.MinSamples - 1]));
        Assert.Equal(0, engine.Calls);
        Assert.NotNull(embedder.Embed(new float[SpeakerEmbedder.MinSamples]));
    }

    [Fact]
    public void Embed_ShouldFailWhenTheGraphReturnsTheWrongDimension()
    {
        using var embedder = new SpeakerEmbedder(Descriptor(dim: 256), new FakeEmbeddingEngine(dim: 192));
        Assert.Throws<InvalidOperationException>(() => embedder.Embed(Tone(300, 1.0)));
    }

    [Fact]
    public void Embed_ShouldUseHammingInt16FeaturesForAWeSpeakerFolder()
    {
        var x = TwoTones(300, 2000, 0.5);
        var povey = new SpeakerEmbedder(Descriptor(), new FakeEmbeddingEngine()).Features(x);
        var wespeaker = new SpeakerEmbedder(Descriptor(kind: SpeakerFeatureKind.WeSpeaker), new FakeEmbeddingEngine()).Features(x);
        Assert.Contains(povey.Zip(wespeaker), p => Math.Abs(p.First - p.Second) > 1e-3f);
    }

    [Fact]
    public void Embed_ShouldBeSerializedAcrossThreads()
    {
        var engine = new FakeEmbeddingEngine();
        using var embedder = new SpeakerEmbedder(Descriptor(), engine);
        var x = Tone(300, 1.0);
        var results = new SpeakerEmbedding?[8];
        Parallel.For(0, 8, i => results[i] = embedder.Embed(x));
        Assert.Equal(8, engine.Calls);
        Assert.All(results, r => Assert.Equal(results[0]!.Vector, r!.Vector));
    }

    [Fact]
    public void Dispose_ShouldReleaseTheEngineAndRejectFurtherUse()
    {
        var engine = new FakeEmbeddingEngine();
        var embedder = new SpeakerEmbedder(Descriptor(), engine);
        embedder.Dispose();
        embedder.Dispose();
        Assert.True(engine.Disposed);
        Assert.Throws<ObjectDisposedException>(() => embedder.Embed(Tone(300, 1.0)));
    }

    // ---- SpeakerEmbedding -------------------------------------------------------------------------------------------

    [Fact]
    public void Cosine_ShouldBeTheDotProductOfUnitVectors()
    {
        var a = new SpeakerEmbedding("m", [1f, 0f], 1);
        var b = new SpeakerEmbedding("m", [0.6f, 0.8f], 1);
        Assert.Equal(0.6f, SpeakerEmbedding.Cosine(a, b), 5);
        Assert.Equal(1f, SpeakerEmbedding.Cosine(a, a), 5);
    }

    [Fact]
    public void Cosine_ShouldRefuseVectorsOfDifferentModels()
    {
        var a = new SpeakerEmbedding("campplus-v1", [1f, 0f], 1);
        var b = new SpeakerEmbedding("campplus-v2", [1f, 0f], 1);
        Assert.Throws<InvalidOperationException>(() => SpeakerEmbedding.Cosine(a, b));
    }

    // ---- locator ----------------------------------------------------------------------------------------------------

    private string MakeFolder(string name, string? metadata = null, bool withModel = true)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        if (withModel) File.WriteAllBytes(Path.Combine(dir, SpeakerEmbeddingModelLocator.ModelFile), [1, 2, 3]);
        if (metadata is not null) File.WriteAllText(Path.Combine(dir, SpeakerEmbeddingModelLocator.MetadataFile), metadata);
        return dir;
    }

    [Fact]
    public void Locator_ShouldDefaultToCamPlusWithoutMetadata()
    {
        var dir = MakeFolder(SpeakerEmbeddingModelLocator.CamPlusFolderName);

        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(dir, out var d, out _));
        Assert.Equal(SpeakerEmbeddingModelLocator.CamPlusFolderName, d.ModelId);
        Assert.Equal(192, d.Dimension);
        Assert.Equal(SpeakerFeatureKind.ThreeDSpeaker, d.Features);
        Assert.Equal(3, d.Bytes);
    }

    [Fact]
    public void Locator_ShouldReadIdDimensionAndFeaturesFromMetadata()
    {
        var dir = MakeFolder("x", """{ "id": "wespeaker-resnet34-v2", "dim": 256, "features": "wespeaker" }""");

        Assert.True(SpeakerEmbeddingModelLocator.TryValidate(dir, out var d, out _));
        Assert.Equal("wespeaker-resnet34-v2", d.ModelId);
        Assert.Equal(256, d.Dimension);
        Assert.Equal(SpeakerFeatureKind.WeSpeaker, d.Features);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{ "features": "mystery" }""")]
    public void Locator_ShouldRejectBrokenMetadata(string metadata)
    {
        var dir = MakeFolder("bad", metadata);
        Assert.False(SpeakerEmbeddingModelLocator.TryValidate(dir, out _, out var error));
        Assert.Contains(SpeakerEmbeddingModelLocator.MetadataFile, error);
    }

    [Fact]
    public void Locator_ShouldRejectAFolderWithoutTheModelFile()
    {
        var dir = MakeFolder("empty", withModel: false);
        Assert.False(SpeakerEmbeddingModelLocator.TryValidate(dir, out _, out var error));
        Assert.Contains(SpeakerEmbeddingModelLocator.ModelFile, error);
    }

    [Fact]
    public void Find_ShouldTakeTheFirstRootThatHasTheCamPlusFolder()
    {
        var first = Path.Combine(_root, "a");
        var second = Path.Combine(_root, "b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(Path.Combine(second, SpeakerEmbeddingModelLocator.CamPlusFolderName));
        File.WriteAllBytes(Path.Combine(second, SpeakerEmbeddingModelLocator.CamPlusFolderName, SpeakerEmbeddingModelLocator.ModelFile), [1]);

        var found = SpeakerEmbeddingModelLocator.Find([first, "", second]);

        Assert.NotNull(found);
        Assert.StartsWith(second, found!.Folder);
        Assert.Null(SpeakerEmbeddingModelLocator.Find([first]));
    }

    [Fact]
    public void Load_ShouldThrowAModelExceptionForAnInvalidFolder()
    {
        Assert.Throws<DiarizationModelException>(() => SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder = Path.Combine(_root, "none") }));
    }
}
