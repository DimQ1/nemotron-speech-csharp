using SpeechLib.Diarization;
using Xunit;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

public sealed class LiveVoiceNamerTests
{
    private static readonly SpeakerModelProfile Profile = VoiceFakes.Profile();

    private static IReadOnlyList<VoicePerson> People(params (string Name, float[] Vector)[] people)
    {
        var library = new VoiceLibrary();
        foreach (var (name, vector) in people)
            library.AddPerson(name, [VoiceFakes.Stored(Profile.Space, vector)]);
        for (var i = library.Count; i < 20; i++)
            library.AddPerson("Filler " + i, [VoiceFakes.Stored(Profile.Space, VoiceFakes.Vector(8 + i % 6, 0.2, i))]);
        return library.People;
    }

    [Fact]
    public void Name_ShouldAppearAfterThreeSecondsAndTwoAgreeingRounds()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        var voice = VoiceFakes.AtCosine(0, 0.9);

        namer.OnWindow(2, voice, 1);
        Assert.Null(namer.NameOf(2));            // 1 s: nobody is named, no question either (2 s needed to suggest)
        namer.OnWindow(2, voice, 1);
        Assert.Equal(new LiveSpeakerLabel("Anna", true), namer.NameOf(2));   // 2 s: a question
        namer.OnWindow(2, voice, 1);             // 3 s, first firm round
        Assert.True(namer.NameOf(2)!.IsSuggestion);
        namer.OnWindow(2, voice, 1);             // second agreeing round
        Assert.Equal(new LiveSpeakerLabel("Anna", false), namer.NameOf(2));
    }

    [Theory]
    [InlineData("en", true)]
    [InlineData("ru", false)]
    [InlineData("auto", false)]
    public void Name_ShouldFollowTheAcceptLineOfTheRecordingLanguage(string language, bool named)
    {
        // Hybrid rule, L = 20: en T(3 s) = 0.497, ru 0.539; four windows of cosine 0.52 (4 s of speech: bonus 0.0085, so en 0.506, ru 0.548).
        var profile = new SpeakerModelProfile("fake-hybrid", 1, "fake-hybrid-onnx", "fake", VoiceFakes.Dim, SpeakerFeatureKind.ThreeDSpeaker, SpeakerThresholdRule.Hybrid);
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(0), 4)]);    // a one-clip enrolment: no enrolment bonus
        for (var i = 1; i < 20; i++)
            library.AddPerson("Filler " + i, [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(8 + i % 6, 0.2, i), 4)]);
        var namer = new LiveVoiceNamer(library.People, profile, language);
        for (var i = 0; i < 4; i++)
            namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.52), 1);
        Assert.Equal(named, namer.NameOf(0) is { IsSuggestion: false });
    }

    [Fact]
    public void UnknownVoice_ShouldKeepItsNumber()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        for (var i = 0; i < 6; i++)
            namer.OnWindow(0, VoiceFakes.Vector(5), 1);
        Assert.Null(namer.NameOf(0));
        Assert.Empty(namer.Results());
    }

    [Fact]
    public void Names_ShouldBeUniqueAcrossChannels()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        for (var i = 0; i < 6; i++)
        {
            namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.95), 1);
            namer.OnWindow(1, VoiceFakes.AtCosine(0, 0.85), 1);
        }
        Assert.Equal("Anna", namer.NameOf(0)!.Name);
        Assert.False(namer.NameOf(0)!.IsSuggestion);
        Assert.Null(namer.NameOf(1));              // the second channel resembles Anna too but the name is taken
    }

    [Fact]
    public void Named_ShouldBeSticky_AndDropAfterThreeRoundsBelowTheSameNameThreshold()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        for (var i = 0; i < 4; i++)
            namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.95), 1);
        Assert.False(namer.NameOf(0)!.IsSuggestion);

        // a few windows of another voice: the name holds (windows are averaged, and it needs three rounds below 0.45)
        var other = VoiceFakes.Vector(6);
        namer.OnWindow(0, other, 1);
        Assert.Equal("Anna", namer.NameOf(0)!.Name);
        for (var i = 0; i < 12; i++)
            namer.OnWindow(0, other, 1);
        Assert.Null(namer.NameOf(0));
    }

    [Fact]
    public void Version_ShouldMoveOnlyWhenALabelChanges()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        var changes = 0;
        namer.Changed += () => changes++;
        var v0 = namer.Version;
        for (var i = 0; i < 8; i++)
            namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.95), 1);
        Assert.True(namer.Version > v0);
        var settled = namer.Version;
        namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.95), 1);
        Assert.Equal(settled, namer.Version);
        Assert.Equal(namer.Version - v0, changes);
    }

    [Fact]
    public void Results_ShouldListNamedAndSuggestedChannels()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0)), ("Mark", VoiceFakes.Vector(1))), Profile);
        for (var i = 0; i < 5; i++)
            namer.OnWindow(0, VoiceFakes.AtCosine(0, 0.95), 1);
        var accept = Profile.Thresholds.Accept(20, 3);
        var suggest = Profile.Thresholds.Suggest(20, 3);
        for (var i = 0; i < 2; i++)
            namer.OnWindow(3, VoiceFakes.AtCosine(1, (accept + suggest) / 2), 1.5);
        var results = namer.Results();
        Assert.Equal(VoiceMatchState.Named, results.Single(r => r.Channel == 0).State);
        Assert.Equal(VoiceMatchState.Suggested, results.Single(r => r.Channel == 3).State);
    }

    [Fact]
    public void LiveSpeakerNames_ShouldFallBackToTheNumberedName()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        for (var i = 0; i < 5; i++)
            namer.OnWindow(1, VoiceFakes.AtCosine(0, 0.95), 1);
        try
        {
            LiveSpeakerNames.Current = namer;
            Assert.Equal("Anna", LiveSpeakerNames.Display(1, 2, n => "Speaker " + n));
            Assert.Equal("Speaker 3", LiveSpeakerNames.Display(4, 3, n => "Speaker " + n));
        }
        finally
        {
            LiveSpeakerNames.Current = null;
        }
        Assert.Equal("Speaker 2", LiveSpeakerNames.Display(1, 2, n => "Speaker " + n));
    }

    /// <summary>Speaks <paramref name="seconds"/> into a channel the way the live probe does: a window whenever the namer wants one. Returns the times of the windows.</summary>
    private static List<double> Speak(LiveVoiceNamer namer, int channel, float[] voice, double seconds)
    {
        var windows = new List<double>();
        var fresh = 0.0;
        for (var t = 0.1; t <= seconds + 1e-6; t += 0.1)
        {
            fresh += 0.1;
            if (fresh + 1e-6 < namer.FreshSecondsNeeded(channel))
                continue;
            namer.OnWindow(channel, voice, fresh);
            windows.Add(Math.Round(t, 1));
            fresh = 0;
        }
        return windows;
    }

    [Fact]
    public void ASettledName_ShouldCostAWindowOnlyNowAndThen()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        Speak(namer, 0, VoiceFakes.AtCosine(0, 0.9), 4.0);
        Assert.Equal(new LiveSpeakerLabel("Anna", false), namer.NameOf(0));     // as early as with a window every second
        Assert.InRange(Speak(namer, 0, VoiceFakes.AtCosine(0, 0.9), 120).Count, 12, 20);
        Assert.Equal("Anna", namer.NameOf(0)!.Name);
    }

    [Fact]
    public void AnUnknownVoice_ShouldBeAskedLessOften_ButNamedSoonAfterItFits()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0))), Profile);
        Assert.InRange(Speak(namer, 0, VoiceFakes.Vector(5), 120).Count, 20, 32);
        Assert.Null(namer.NameOf(0));
        Speak(namer, 0, VoiceFakes.AtCosine(0, 0.97), 20);                      // another person on the channel
        Assert.Equal("Anna", namer.NameOf(0)?.Name);
    }

    [Fact]
    public void ANameThatStopsFitting_ShouldBeCheckedCloselyAndDropped()
    {
        var namer = new LiveVoiceNamer(People(("Anna", VoiceFakes.Vector(0)), ("Mark", VoiceFakes.Vector(1))), Profile);
        Speak(namer, 0, VoiceFakes.AtCosine(0, 0.95), 60);
        Assert.Equal("Anna", namer.NameOf(0)!.Name);
        var windows = Speak(namer, 0, VoiceFakes.AtCosine(1, 0.95), 25);
        Assert.Equal(new LiveSpeakerLabel("Mark", false), namer.NameOf(0));
        Assert.True(windows.Zip(windows.Skip(1), (a, b) => b - a).Min() < 2, "no close rounds");
    }
}
