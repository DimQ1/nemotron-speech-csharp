using System.Diagnostics;
using SpeechLib.Diarization;
using Xunit;
using VoiceType.Uno.History;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

/// <summary>The number of remembered voices has no limit: storage, matching and thresholds with thousands of people.</summary>
public sealed class VoiceLibraryScaleTests : IDisposable
{
    private static readonly SpeakerModelProfile Profile = SpeakerModelProfiles.Default;
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string File => VoiceLibrary.FileIn(_dir.Path);
    private string Journal => VoiceLibrary.JournalOf(File);

    private static float[] Random(int seed, int dim = 192)
    {
        var random = new Random(seed);
        return VoiceMath.Normalize(Enumerable.Range(0, dim).Select(_ => (float)(random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5)).ToArray());
    }

    private static VoiceVector Vector(int seed, double seconds = 10, string? source = null) => VoiceFakes.Stored(Profile.Space, Random(seed), seconds, source);

    private static VoicePerson Person(int i, string name = "", int vectors = 1) => new()
    {
        Id = "v" + i, Name = name, Number = name.Length == 0 ? i + 1 : null, Vectors = Enumerable.Range(0, vectors).Select(_ => Vector(i, 4)).ToList(),
    };

    /// <summary>A vector with exactly this cosine to <paramref name="v"/>.</summary>
    private static float[] Near(float[] v, double cosine, int seed)
    {
        var r = Random(seed, v.Length);
        var dot = VoiceMath.Cosine(v, r);
        var side = VoiceMath.Normalize(r.Select((x, i) => x - dot * v[i]).ToArray());
        return VoiceMath.Normalize(v.Select((x, i) => (float)(cosine * x + Math.Sqrt(1 - cosine * cosine) * side[i])).ToArray());
    }

    // ── the file ──────────────────────────────────────────────────────────

    [Fact]
    public void ALargeLibrary_ShouldAppendWhatChanged_AndReadItBack()
    {
        HistoryJson.WriteLargeAtomic(File, new VoiceLibraryDocument { People = Enumerable.Range(100, 50).Select(i => Person(i)).ToList() }, VoiceJsonContext.Default.VoiceLibraryDocument);
        var library = new VoiceLibrary(File, null, journalFrom: 1);
        var a = library.AddUnknown([Vector(1)])!;
        var written = System.IO.File.ReadAllText(File);
        var b = library.AddUnknown([Vector(2)])!;
        var c = library.AddPerson("Anna", [Vector(3)]);
        var d = library.AddUnknown([Vector(4)])!;
        library.AddVectors(b.Id, [Vector(5, 20, "r1")]);
        library.Rename(b.Id, "Mark", "r1");
        library.Heard(a.Id, DateTimeOffset.UnixEpoch.AddYears(90));
        library.MarkNotSame(b.Id, c.Id);
        library.Merge(a.Id, d.Id);

        Assert.Equal(written, System.IO.File.ReadAllText(File));     // only lines were added
        Assert.True(System.IO.File.Exists(Journal));
        Same(library, new VoiceLibrary(File));
        Assert.Equal(d.Number + 1, new VoiceLibrary(File).AddUnknown([Vector(6)])!.Number);
    }

    [Fact]
    public void WhatIsForgotten_ShouldLeaveTheDiskAtOnce()
    {
        var library = new VoiceLibrary(File, null, journalFrom: 1);
        library.AddPerson("Anna", [Vector(1)]);
        var mark = library.AddPerson("Mark", [Vector(2)]);
        Assert.Contains("Mark", System.IO.File.ReadAllText(Journal));

        library.Forget(mark.Id);
        Assert.False(System.IO.File.Exists(Journal));
        Assert.DoesNotContain("Mark", System.IO.File.ReadAllText(File));
        Assert.Equal("Anna", Assert.Single(new VoiceLibrary(File).People).Name);

        library.AddPerson("Eve", [Vector(3)]);
        library.DeleteAll();
        Assert.False(Directory.Exists(Path.GetDirectoryName(File)));
    }

    [Fact]
    public void AnUnfinishedLine_ShouldNotCostTheOthers()
    {
        var library = new VoiceLibrary(File, null, journalFrom: 1);
        library.AddPerson("Anna", [Vector(1)]);
        library.AddPerson("Mark", [Vector(2)]);
        System.IO.File.AppendAllText(Journal, "{\"person\":{\"id\":\"v1\",\"na");

        var again = new VoiceLibrary(File, null, journalFrom: 1);
        Assert.Null(again.LoadProblem);
        Assert.Equal("Anna, Mark", string.Join(", ", again.People.Select(p => p.Name)));
        again.AddPerson("Eve", [Vector(3)]);
        Assert.Equal("Anna, Mark, Eve", string.Join(", ", new VoiceLibrary(File).People.Select(p => p.Name)));
    }

    [Fact]
    public void AnOldChangesFile_ShouldBeIgnored()
    {
        var library = new VoiceLibrary(File, null, journalFrom: 1);
        library.AddPerson("Anna", [Vector(1)]);
        var mark = library.AddPerson("Mark", [Vector(2)]);
        var old = System.IO.File.ReadAllText(Journal);
        library.Forget(mark.Id);
        System.IO.File.WriteAllText(Journal, old);                   // as if it could not be deleted

        var again = new VoiceLibrary(File, null, journalFrom: 1);
        Assert.Equal("Anna", Assert.Single(again.People).Name);
        again.AddPerson("Eve", [Vector(3)]);
        Assert.Equal("Anna, Eve", string.Join(", ", new VoiceLibrary(File).People.Select(p => p.Name)));
    }

    [Fact]
    public void TheChangesFile_ShouldBeFoldedIntoTheLibraryBeforeItGrowsLarge()
    {
        var library = new VoiceLibrary(File, null, journalFrom: 20_000);
        var people = Enumerable.Range(0, 40).Select(i => library.AddUnknown([Vector(i)])!).ToList();
        var largest = 0L;
        for (var i = 0; i < 200; i++)
        {
            library.Heard(people[i % 40].Id, DateTimeOffset.UnixEpoch.AddYears(80).AddDays(i));
            largest = Math.Max(largest, System.IO.File.Exists(Journal) ? new FileInfo(Journal).Length : 0);
        }
        Assert.InRange(largest, 20_000, 60_000);
        Same(library, new VoiceLibrary(File));
    }

    [Fact]
    public void ADamagedVector_ShouldNotCostTheLibrary()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, """{ "schema": 1, "people": [ { "id": "v1", "name": "Anna", "vectors": [ { "space": "a@1", "data": "%%%", "seconds": 5 }, { "space": "a@1", "data": 7 } ] } ] }""");
        var library = new VoiceLibrary(File);
        Assert.Null(library.LoadProblem);
        Assert.Null(VoiceLibrary.CentroidOf(Assert.Single(library.People), "a@1"));
    }

    [Fact]
    public void FiveThousandPeople_ShouldLoadAndLearnFast()
    {
        var document = new VoiceLibraryDocument { People = Enumerable.Range(0, 5000).Select(i => Person(i, vectors: 3)).ToList(), NextNumber = 5001 };
        HistoryJson.WriteLargeAtomic(File, document, VoiceJsonContext.Default.VoiceLibraryDocument);
        var watch = Stopwatch.StartNew();
        var library = new VoiceLibrary(File);
        Assert.Equal(5000, library.Count);
        Assert.True(watch.ElapsedMilliseconds < 5000, $"load {watch.ElapsedMilliseconds} ms");

        var written = System.IO.File.GetLastWriteTimeUtc(File);
        watch.Restart();
        for (var i = 0; i < 20; i++)
            library.AddUnknown([Vector(9000 + i)]);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"20 new voices {watch.ElapsedMilliseconds} ms");
        Assert.Equal(written, System.IO.File.GetLastWriteTimeUtc(File));
        Assert.Equal(5020, new VoiceLibrary(File).Count);
    }

    // ── the centroid that is kept ─────────────────────────────────────────

    [Fact]
    public void Centroid_ShouldFollowTheVectors_AlsoOfCopies()
    {
        var library = new VoiceLibrary();
        var id = library.AddUnknown([Vector(1)])!.Id;
        var before = library.Find(id)!;
        Assert.Same(VoiceLibrary.CentroidOf(before, Profile.Space), VoiceLibrary.CentroidOf(library.Find(id)!, Profile.Space));
        library.AddVectors(id, [Vector(2)]);
        var after = library.Find(id)!;
        Assert.True(VoiceMath.Cosine(VoiceLibrary.CentroidOf(after, Profile.Space), Random(2)) > 0.6);
        Assert.True(VoiceMath.Cosine(VoiceLibrary.CentroidOf(before, Profile.Space), Random(1)) > 0.999);
        Assert.Null(VoiceLibrary.CentroidOf(after, "other@1"));
    }

    // ── matching ──────────────────────────────────────────────────────────

    [Fact]
    public void Identify_ShouldFindEverybodyAmongTenThousand_InTimeForLive()
    {
        var library = Enumerable.Range(0, 10_000).Select(i => Person(i)).ToList();
        var probes = Enumerable.Range(0, 12).Select(i => new VoiceProbe("p" + i, Near(Random(i * 700), 0.95, 50_000 + i), 6, 3)).ToList();
        VoiceMatcher.Identify(probes, library, Profile);             // the centroids are computed once
        var watch = Stopwatch.StartNew();
        var matches = VoiceMatcher.Identify(probes, library, Profile);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
        Assert.All(matches, (m, i) => Assert.Equal((VoiceMatchState.Named, "v" + i * 700), (m.State, m.PersonId)));
    }

    [Fact]
    public void Identify_ShouldGiveTheBestTotal_WhenManyPeopleAreClose()
    {
        // 30 people so alike that everybody passes for everybody: the result must be the assignment over ALL of them, not over a short list.
        var middle = Random(1);
        var library = Enumerable.Range(0, 30).Select(i => new VoicePerson { Id = "v" + i, Number = i, Vectors = [VoiceFakes.Stored(Profile.Space, Near(middle, 0.93, 100 + i), 4)] }).ToList();
        var probes = Enumerable.Range(0, 5).Select(i => new VoiceProbe("p" + i, Near(middle, 0.93, 200 + i), 4, 2)).ToList();
        var weight = new double[5, 30];
        for (var i = 0; i < 5; i++)
            for (var j = 0; j < 30; j++)
                weight[i, j] = VoiceMatcher.Score(probes[i], library[j], Profile)!.Value;
        var expected = HungarianAssignment.Maximize(weight).Select((j, i) => weight[i, j]).Sum();

        var matches = VoiceMatcher.Identify(probes, library, Profile);
        Assert.Equal(5, matches.Select(m => m.PersonId).Distinct().Count());
        Assert.Equal(expected, matches.Sum(m => m.Score), 5);
    }

    [Fact]
    public void Assignment_ShouldBeTheBestForAnyShape()
    {
        var random = new Random(3);
        foreach (var (rows, cols) in new[] { (1, 1), (1, 6), (3, 3), (3, 7), (5, 2), (6, 1), (4, 5) })
        {
            for (var round = 0; round < 20; round++)
            {
                var weight = new double[rows, cols];
                for (var i = 0; i < rows; i++)
                    for (var j = 0; j < cols; j++)
                        weight[i, j] = random.Next(4) == 0 ? 0 : random.NextDouble();
                var result = HungarianAssignment.Maximize(weight);
                Assert.Equal(result.Count(j => j >= 0), result.Where(j => j >= 0).Distinct().Count());
                Assert.Equal(Best(weight, 0, 0), result.Select((j, i) => j < 0 ? 0 : weight[i, j]).Sum(), 9);
            }
        }

        static double Best(double[,] w, int row, int used)
        {
            if (row == w.GetLength(0))
                return 0;
            var best = Best(w, row + 1, used);
            for (var j = 0; j < w.GetLength(1); j++)
            {
                if ((used & (1 << j)) == 0)
                    best = Math.Max(best, w[row, j] + Best(w, row + 1, used | (1 << j)));
            }
            return best;
        }
    }

    // ── how many people a voice is compared with ──────────────────────────

    [Theory]
    [InlineData(0, 50, 50, 50)]       // nobody is familiar: one crowd
    [InlineData(15, 5, 20, 20)]       // small
    [InlineData(60, 40, 100, 100)]    // mostly familiar
    [InlineData(100, 900, 200, 1800)]
    [InlineData(5, 995, 20, 1327)]
    public void Crowd_ShouldShareTheAllowedMistakes(int familiar, int others, int forFamiliar, int forOthers)
    {
        var crowd = new VoiceCrowd(familiar, others);
        Assert.Equal((forFamiliar, forOthers), (crowd.For(true), crowd.For(false)));
        // the sum of the mistakes is not larger than with one threshold for everybody
        Assert.True((double)familiar / Math.Max(20, crowd.For(true)) + (double)others / Math.Max(20, crowd.For(false)) <= 1.0001);
    }

    [Fact]
    public void AFamiliarPerson_ShouldStayEasyToRecognise_WhenManyStrangersAreRemembered()
    {
        var people = Enumerable.Range(1, 3000).Select(i => Person(i)).ToList();
        people.Add(Person(0, "Anna"));
        var rule = Profile.Thresholds;
        var score = (rule.Accept(20, 4) + rule.Accept(3001, 4)) / 2; // too low for one crowd of 3,001
        VoiceMatch Of(int person) => VoiceMatcher.Identify([new VoiceProbe("p", Near(Random(person), score, 77_000 + person), 4, 2)], people, Profile)[0];

        Assert.Equal((VoiceMatchState.Named, "v0"), (Of(0).State, Of(0).PersonId));
        Assert.NotEqual(VoiceMatchState.Named, Of(7).State);         // heard once, among thousands
        people[6] = Person(7, vectors: 2);
        Assert.Equal((VoiceMatchState.Named, "v7"), (Of(7).State, Of(7).PersonId));
    }

    private static void Same(VoiceLibrary expected, VoiceLibrary actual)
    {
        static object Row(VoicePerson p) => (p.Id, p.Name, p.Number, p.HeardAt, p.NamedIn, string.Join('|', p.Vectors.Select(v => $"{v.Seconds}:{v.Source}:{Convert.ToBase64String(v.Data)}")));
        Assert.Equal(expected.People.Select(Row).AsEnumerable(), actual.People.Select(Row).AsEnumerable());
        foreach (var a in expected.People)
            Assert.All(expected.People, b => Assert.Equal(expected.IsNotSame(a.Id, b.Id), actual.IsNotSame(a.Id, b.Id)));
    }
}
