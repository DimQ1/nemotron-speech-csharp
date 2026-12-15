using Xunit;
using SpeechLib.Diarization;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

public sealed class VoiceMatcherTests
{
    private static readonly SpeakerModelProfile Profile = VoiceFakes.Profile();
    private static readonly string Space = Profile.Space;

    private static VoiceLibrary Library(params (string Name, float[] Vector)[] people)
    {
        var library = new VoiceLibrary();
        foreach (var (name, vector) in people)
            library.AddPerson(name, [VoiceFakes.Stored(Space, vector)]);
        return library;
    }

    private static VoiceProbe Probe(string key, float[] vector, double seconds = 6) => new(key, vector, seconds, 2);

    /// <summary>Twenty filler people so the library size L is the measured minimum.</summary>
    private static VoiceLibrary Padded(params (string, float[])[] people)
    {
        var library = Library(people);
        for (var i = library.Count; i < 20; i++)
            library.AddPerson("Filler " + i, [VoiceFakes.Stored(Space, VoiceFakes.Vector(8 + i % 6, 0.2, i))]);
        return library;
    }

    [Fact]
    public void Identify_ShouldNameAClearMatch()
    {
        var library = Padded(("Anna", VoiceFakes.Vector(0)));
        var result = VoiceMatcher.Identify([Probe("c0", VoiceFakes.AtCosine(0, 0.9))], library.People, Profile);
        var m = Assert.Single(result);
        Assert.Equal(VoiceMatchState.Named, m.State);
        Assert.Equal("Anna", library.Find(m.PersonId)!.Name);
        Assert.Equal(0.9, m.Score, 2);
    }

    [Fact]
    public void Identify_ShouldSuggestBetweenTheSuggestAndAcceptThresholds()
    {
        var library = Padded(("Anna", VoiceFakes.Vector(0)));
        var accept = Profile.Thresholds.Accept(20, 6);
        var suggest = Profile.Thresholds.Suggest(20, 6);
        var between = (accept + suggest) / 2;
        var m = VoiceMatcher.Identify([Probe("c0", VoiceFakes.AtCosine(0, between))], library.People, Profile).Single();
        Assert.Equal(VoiceMatchState.Suggested, m.State);
        var low = VoiceMatcher.Identify([Probe("c0", VoiceFakes.AtCosine(0, suggest - 0.03))], library.People, Profile).Single();
        Assert.Equal(VoiceMatchState.Unknown, low.State);
        Assert.Null(low.PersonId);
    }

    [Fact]
    public void Identify_ShouldNeedThreeSecondsToNameAndTwoToSuggest()
    {
        var library = Padded(("Anna", VoiceFakes.Vector(0)));
        var strong = VoiceFakes.AtCosine(0, 0.95);
        Assert.Equal(VoiceMatchState.Suggested, VoiceMatcher.Identify([Probe("c", strong, 2.5)], library.People, Profile).Single().State);
        Assert.Equal(VoiceMatchState.Unknown, VoiceMatcher.Identify([Probe("c", strong, 1.5)], library.People, Profile).Single().State);
        Assert.Equal(VoiceMatchState.Named, VoiceMatcher.Identify([Probe("c", strong, 3)], library.People, Profile).Single().State);
    }

    [Fact]
    public void Identify_ShouldGiveEachNameToOnlyOneSpeaker()
    {
        // Two clusters both resemble Anna; the closer one gets her, the other stays unknown or takes the next best (Bea).
        var library = Padded(("Anna", VoiceFakes.Vector(0)), ("Bea", VoiceFakes.Vector(1)));
        var close = Probe("close", VoiceFakes.AtCosine(0, 0.95));
        var farther = Probe("far", VoiceFakes.AtCosine(0, 0.80));
        var result = VoiceMatcher.Identify([farther, close], library.People, Profile);
        var byKey = result.ToDictionary(r => r.Key);
        Assert.Equal(VoiceMatchState.Named, byKey["close"].State);
        Assert.Equal("Anna", library.Find(byKey["close"].PersonId)!.Name);
        Assert.NotEqual(byKey["close"].PersonId, byKey["far"].PersonId);
        Assert.Equal(VoiceMatchState.Unknown, byKey["far"].State);

        var names = result.Where(r => r.PersonId is not null).Select(r => r.PersonId).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Identify_ShouldPickTheBestTotalNotTheFirstGreedyChoice()
    {
        // p0 resembles Anna 0.90 and Bea 0.85; p1 resembles Anna 0.88 and Bea 0.10. Greedy gives Anna to p0 and leaves p1 with nothing;
        // the best total is p0 -> Bea (0.85) and p1 -> Anna (0.88).
        var anna = VoiceFakes.Vector(0);
        var bea = VoiceFakes.Vector(1);
        var library = Padded(("Anna", anna), ("Bea", bea));
        var p0 = VoiceMath.Normalize([.. anna.Select((x, i) => x * 0.90f + bea[i] * 0.85f)]);
        var p1 = VoiceFakes.AtCosine(0, 0.88);
        var result = VoiceMatcher.Identify([Probe("p0", p0), Probe("p1", p1)], library.People, Profile).ToDictionary(r => r.Key);
        Assert.Equal("Anna", library.Find(result["p1"].PersonId)?.Name);
        Assert.Equal("Bea", library.Find(result["p0"].PersonId)?.Name);
    }

    [Fact]
    public void Identify_ShouldNotOfferNamesTheRecordingAlreadyUses()
    {
        var library = Padded(("Anna", VoiceFakes.Vector(0)));
        var m = VoiceMatcher.Identify([Probe("c", VoiceFakes.AtCosine(0, 0.95))], library.People, Profile, ["  anna "]).Single();
        Assert.Equal(VoiceMatchState.Unknown, m.State);
    }

    [Theory]
    [InlineData("en", VoiceMatchState.Named)]
    [InlineData("en-US", VoiceMatchState.Named)]
    [InlineData("ru", VoiceMatchState.Suggested)]
    [InlineData("auto", VoiceMatchState.Suggested)]
    [InlineData(null, VoiceMatchState.Suggested)]
    [InlineData("de", VoiceMatchState.Suggested)]
    public void Identify_ShouldUseTheAcceptLineOfTheSpeechLanguage(string? language, VoiceMatchState expected)
    {
        // Hybrid rule, L = 20, 3 s: en T = 0.419 + 0.060 log10 20 = 0.497, ru T = 0.539, the default (auto, unknown) = 0.536 (spike section 14).
        var profile = new SpeakerModelProfile("fake-hybrid", 1, "fake-hybrid-onnx", "fake", VoiceFakes.Dim, SpeakerFeatureKind.ThreeDSpeaker, SpeakerThresholdRule.Hybrid);
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(0), 4)]);   // a one-clip enrolment: no enrolment bonus
        for (var i = 1; i < 20; i++)
            library.AddPerson("Filler " + i, [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(8 + i % 6, 0.2, i), 4)]);
        var m = VoiceMatcher.Identify([Probe("c", VoiceFakes.AtCosine(0, 0.52), 3)], library.People, profile, null, language).Single();
        Assert.Equal(expected, m.State);
    }

    [Theory]
    [InlineData(4, VoiceMatchState.Named)]
    [InlineData(15, VoiceMatchState.Suggested)]
    public void Identify_ShouldDemandMoreAgainstAPersonEnrolledWithMoreSpeech(double enrolledSeconds, VoiceMatchState expected)
    {
        // Hybrid, English, L = 20, 3 s probe: T = 0.497 against a 4 s enrolment, 0.527 against a 15 s one (spike section 14); the probe scores 0.52.
        var profile = new SpeakerModelProfile("fake-hybrid", 1, "fake-hybrid-onnx", "fake", VoiceFakes.Dim, SpeakerFeatureKind.ThreeDSpeaker, SpeakerThresholdRule.Hybrid);
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(0), enrolledSeconds)]);
        for (var i = 1; i < 20; i++)
            library.AddPerson("Filler " + i, [VoiceFakes.Stored(profile.Space, VoiceFakes.Vector(8 + i % 6, 0.2, i), 4)]);
        var m = VoiceMatcher.Identify([Probe("c", VoiceFakes.AtCosine(0, 0.52), 3)], library.People, profile, null, "en").Single();
        Assert.Equal(expected, m.State);
    }

    [Fact]
    public void Identify_ShouldIgnorePeopleOfAnotherModel()
    {
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored("other-model@1", VoiceFakes.Vector(0))]);
        var m = VoiceMatcher.Identify([Probe("c", VoiceFakes.Vector(0))], library.People, Profile).Single();
        Assert.Equal(VoiceMatchState.Unknown, m.State);
    }

    [Fact]
    public void Identify_ShouldDemandMoreAsTheLibraryGrows()
    {
        var probe = VoiceFakes.AtCosine(0, 0.61);
        VoiceMatchState At(int people)
        {
            var library = new VoiceLibrary();
            library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
            for (var i = 1; i < people; i++)
                library.AddPerson("P" + i, [VoiceFakes.Stored(Space, VoiceFakes.Vector(8 + i % 6, 0.2, i))]);
            return VoiceMatcher.Identify([Probe("c", probe, 3)], library.People, Profile).Single().State;
        }

        Assert.Equal(VoiceMatchState.Named, At(20));      // T(20) = 0.558
        Assert.Equal(VoiceMatchState.Suggested, At(300)); // T(300) = 0.629
    }

    [Fact]
    public void Identify_ShouldHandleEightClustersAgainstThreeHundredPeopleQuickly()
    {
        var library = new VoiceLibrary();
        for (var i = 0; i < 300; i++)
            library.AddPerson("P" + i, [VoiceFakes.Stored(Space, VoiceFakes.Vector(i % 16, 0.8, i))]);
        var probes = Enumerable.Range(0, 8).Select(i => Probe("c" + i, VoiceFakes.Vector(i, 0.5, 1000 + i))).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = VoiceMatcher.Identify(probes, library.People, Profile);
        Assert.Equal(8, result.Count);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
        var names = result.Where(r => r.PersonId is not null).Select(r => r.PersonId).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Identify_ShouldReturnUnknownForAnEmptyLibrary()
    {
        var m = VoiceMatcher.Identify([Probe("c", VoiceFakes.Vector(0))], [], Profile).Single();
        Assert.Equal(VoiceMatchState.Unknown, m.State);
    }
}

public sealed class VoiceDuplicatesTests
{
    private static readonly SpeakerModelProfile Profile = VoiceFakes.Profile();
    private static readonly string Space = Profile.Space;

    private static VoiceLibrary Library()
    {
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        library.AddPerson("Mark", [VoiceFakes.Stored(Space, VoiceFakes.Vector(1))]);
        return library;
    }

    [Fact]
    public void Check_ShouldFlagTheSameVoiceUnderAnotherName()
    {
        var issues = VoiceDuplicates.Check(Library(), Profile, "Annie", VoiceFakes.AtCosine(0, 0.7));
        var issue = Assert.Single(issues);
        Assert.Equal(VoiceIssueKind.SameVoiceOtherName, issue.Kind);
        Assert.Equal("Anna", issue.Other.Name);
        Assert.Equal(0.7, issue.Score, 2);
    }

    [Fact]
    public void Check_ShouldNotFlagBelowTheDuplicateThreshold()
    {
        Assert.Empty(VoiceDuplicates.Check(Library(), Profile, "Annie", VoiceFakes.AtCosine(0, 0.55)));
    }

    [Fact]
    public void Check_ShouldFlagTheSameNameWithAClearlyDifferentVoice()
    {
        var issues = VoiceDuplicates.Check(Library(), Profile, "anna", VoiceFakes.Vector(5));
        var issue = Assert.Single(issues);
        Assert.Equal(VoiceIssueKind.SameNameDifferentVoice, issue.Kind);
        Assert.Equal("Anna", issue.Other.Name);
    }

    [Fact]
    public void Check_ShouldAcceptTheSameNameWithASimilarVoice()
    {
        Assert.Empty(VoiceDuplicates.Check(Library(), Profile, "Anna", VoiceFakes.AtCosine(0, 0.5)));   // above 0.482 (0.582 measured minus the 0.10 margin)
        Assert.Empty(VoiceDuplicates.Check(Library(), Profile, "Anna", VoiceFakes.AtCosine(0, 0.95)));
    }

    [Fact]
    public void Check_ShouldRaiseBothQuestionsWhenBothApply()
    {
        // The name "Mark" is taken by a voice this one is far from, and this voice is close to Anna.
        var issues = VoiceDuplicates.Check(Library(), Profile, "Mark", VoiceFakes.AtCosine(0, 0.9));
        Assert.Equal(new[] { VoiceIssueKind.SameVoiceOtherName, VoiceIssueKind.SameNameDifferentVoice }.AsEnumerable(), issues.Select(i => i.Kind));
    }

    [Fact]
    public void Check_ShouldNotAskAgainForPeopleTheUserCalledDifferent()
    {
        var library = Library();
        var anna = library.FindByName("Anna")!;
        var annie = library.AddPerson("Annie", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, 0.7))]);
        Assert.NotEmpty(VoiceDuplicates.Check(library, Profile, "Annie", VoiceFakes.AtCosine(0, 0.7)));
        library.MarkNotSame(annie.Id, anna.Id);
        Assert.DoesNotContain(VoiceDuplicates.Check(library, Profile, "Annie", VoiceFakes.AtCosine(0, 0.7)), i => i.Other.Id == anna.Id);
    }

    [Fact]
    public void Check_ShouldUseTheModelsOwnThresholds()
    {
        var strict = new SpeakerModelProfile("x", 1, "x", "x", VoiceFakes.Dim, SpeakerFeatureKind.ThreeDSpeaker,
            SpeakerThresholdRule.CamPlus with { DuplicateThreshold = 0.8 });
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored(strict.Space, VoiceFakes.Vector(0))]);
        Assert.Empty(VoiceDuplicates.Check(library, strict, "Annie", VoiceFakes.AtCosine(0, 0.7)));
        Assert.NotEmpty(VoiceDuplicates.Check(library, strict, "Annie", VoiceFakes.AtCosine(0, 0.85)));
    }

    [Fact]
    public void FindPairs_ShouldListPeopleWithAlikeVoices()
    {
        var library = Library();
        library.AddPerson("Anya", [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(0, 0.8))]);
        var pair = Assert.Single(VoiceDuplicates.FindPairs(library, Profile));
        Assert.Equal(new[] { "Anna", "Anya" }.AsEnumerable(), new[] { pair.A.Name, pair.B.Name }.Order());
    }
}
