using VoiceType.Uno.History;
using VoiceType.Uno.Services;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>The "Compute for speakers and voices" setting: stored values, names, availability, the deferred applier, the report line.</summary>
public sealed class SpeakerComputeSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Default_ShouldBeTheProcessor()
    {
        Assert.Equal("cpu", SpeakerSettings.DefaultCompute);
        Assert.Equal("cpu", new SpeakerSettings().EffectiveCompute(isPhone: false));
        Assert.Equal("cpu", SettingsText.NormalizeSpeakerCompute(null));
    }

    [Theory]
    [InlineData("cpu", "cpu")]
    [InlineData("AUTO", "auto")]
    [InlineData(" webgpu ", "webgpu")]
    [InlineData("webgpu:hp", "cpu")]   // not a stored value of this setting
    [InlineData("cuda", "cpu")]
    [InlineData("", "cpu")]
    public void Normalize_ShouldAcceptOnlyTheThreeStoredValues(string stored, string expected)
    {
        Assert.Equal(expected, SettingsText.NormalizeSpeakerCompute(stored));
        Assert.Equal(expected, new SpeakerSettings { Compute = stored }.EffectiveCompute(isPhone: false));
    }

    [Fact]
    public void Phones_ShouldAlwaysGetTheProcessor()
    {
        Assert.Equal("cpu", new SpeakerSettings { Compute = "webgpu" }.EffectiveCompute(isPhone: true));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]   // desktop without a discrete adapter
    [InlineData(true, true, false)]     // never on Android or iOS
    [InlineData(true, false, false)]
    public void Availability_ShouldNeedADesktopWithADiscreteAdapter(bool mobile, bool discrete, bool expected) =>
        Assert.Equal(expected, SettingsText.SpeakerComputeAvailable(mobile, discrete));

    [Fact]
    public void Options_ShouldHaveHumanNamesForEveryValue()
    {
        var options = SettingsText.SpeakerComputeOptions;
        Assert.Equal(new[] { "cpu", "auto", "webgpu" }, options.Select(o => o.Value).ToArray());
        Assert.All(options, o => { Assert.False(string.IsNullOrWhiteSpace(o.Title)); Assert.DoesNotContain("SpeakerCompute.", o.Title); });
        Assert.Equal("Graphics card (WebGPU)", SettingsText.SpeakerComputeTitle("webgpu"));
    }

    [Fact]
    public void RoundTrip_ShouldKeepTheStoredValue()
    {
        var path = Path.Combine(_dir.Path, "settings.json");
        var settings = new AppSettings();
        settings.History.Speakers.Compute = "auto";
        new SettingsService(path).Save(settings);
        Assert.Equal("auto", new SettingsService(path).Load().History.Speakers.Compute);
        Assert.Null(new AppSettings().History.Speakers.Compute);      // nothing stored = the default
    }

    [Fact]
    public void Change_ShouldApplyAtOnceWhenIdle_AndWaitForStopWhileRecording()
    {
        var live = new AppSettings();
        var applied = new List<AppSettings>();
        var recording = false;
        var applier = new DeferredSettingsApplier(s => { applied.Add(s.Clone()); live = s.Clone(); return Task.CompletedTask; }, () => recording, () => live.Clone());

        applier.ChangeAsync(s => s.History.Speakers.Compute = "webgpu").GetAwaiter().GetResult();
        Assert.Equal("webgpu", live.History.Speakers.Compute);
        Assert.False(applier.HasPending);

        recording = true;
        applier.ChangeAsync(s => s.History.Speakers.Compute = "cpu").GetAwaiter().GetResult();
        Assert.Equal("webgpu", live.History.Speakers.Compute);           // still what runs
        Assert.True(applier.HasPending);
        Assert.Equal("cpu", applier.PendingSpeakerCompute);

        // an unrelated change in the same breath goes through, the compute stays held
        applier.ChangeAsync(s => s.UseVad = !s.UseVad).GetAwaiter().GetResult();
        Assert.Equal("webgpu", live.History.Speakers.Compute);

        recording = false;
        applier.FlushAsync().GetAwaiter().GetResult();
        Assert.Equal("cpu", live.History.Speakers.Compute);
        Assert.False(applier.HasPending);
    }

    [Fact]
    public void IsHeavy_ShouldSeeASpeakerComputeChange()
    {
        var a = new AppSettings();
        var b = a.Clone();
        b.History.Speakers.Compute = "webgpu";
        Assert.True(DeferredSettingsApplier.IsHeavy(a, b));
        Assert.False(DeferredSettingsApplier.IsHeavy(a, a.Clone()));
    }

    [Fact]
    public void Report_ShouldGiveOneLine()
    {
        SpeakerComputeReport.Clear();
        Assert.Equal("", SpeakerComputeReport.Line());
        SpeakerComputeReport.Report(new SpeakerComputeOutcome(SpeakerComputeReport.Diarizer, false, SpeakerComputeReason.NoDiscreteAdapter));
        Assert.Equal("Running on the processor: no separate graphics card was found.", SpeakerComputeReport.Line());
        SpeakerComputeReport.Report(new SpeakerComputeOutcome(SpeakerComputeReport.VoiceModel, true, SpeakerComputeReason.None, "NVIDIA RTX"));
        Assert.Contains("voice recognition", SpeakerComputeReport.Line());
        Assert.Contains("NVIDIA RTX", SpeakerComputeReport.Line());
        SpeakerComputeReport.Clear();
    }

    [Theory]
    [InlineData("integrated graphics are not used", SpeakerComputeReason.NoDiscreteAdapter)]
    [InlineData("no discrete graphics card found", SpeakerComputeReason.NoDiscreteAdapter)]
    [InlineData("the speech recognizer in this process uses WebGPU and keeps priority; the INT8 graph runs on the CPU", SpeakerComputeReason.GpuBusy)]
    [InlineData("another speaker model in this process already uses WebGPU (one at a time)", SpeakerComputeReason.GpuBusy)]
    [InlineData("WebGPU failed earlier in this process (EP_FAIL)", SpeakerComputeReason.Failed)]
    [InlineData("a run failed: access violation; the INT8 graph runs on the CPU", SpeakerComputeReason.Failed)]
    [InlineData("the previous run did not finish, so WebGPU stays off until it is re-enabled", SpeakerComputeReason.CrashMarker)]
    [InlineData("the fp32 diarization graph for WebGPU is not installed (folder nemotron-3-diarization-onnx-fp32, 399 MB)", SpeakerComputeReason.ModelMissing)]
    [InlineData("something unexpected", SpeakerComputeReason.Failed)]
    [InlineData(null, SpeakerComputeReason.None)]
    public void ReasonOf_ShouldMapTheLibraryLines(string? line, SpeakerComputeReason expected) =>
        Assert.Equal(expected, SpeakerComputeReport.ReasonOf(line));

    [Fact]
    public void FromProvider_ShouldKeepTheAdapterOnGpuAndTheDetailOnCpu()
    {
        var gpu = SpeakerComputeReport.FromProvider(SpeakerComputeReport.Diarizer, true, null, "NVIDIA RTX");
        Assert.True(gpu.OnGpu);
        Assert.Equal("NVIDIA RTX", gpu.Adapter);
        var cpu = SpeakerComputeReport.FromProvider(SpeakerComputeReport.VoiceModel, false, "no discrete graphics card found", null);
        Assert.False(cpu.OnGpu);
        Assert.Equal(SpeakerComputeReason.NoDiscreteAdapter, cpu.Reason);
        Assert.Equal("no discrete graphics card found", cpu.Detail);
    }
}
