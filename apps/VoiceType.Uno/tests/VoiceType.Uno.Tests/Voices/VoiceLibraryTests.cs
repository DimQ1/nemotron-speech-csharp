using Xunit;
using VoiceType.Uno.Voices;

namespace VoiceType.Uno.Tests.Voices;

public sealed class VoiceLibraryTests : IDisposable
{
    private const string Space = "fake-model@1";
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string File => VoiceLibrary.FileIn(_dir.Path);

    [Fact]
    public void AddPerson_ShouldPersistAndReload()
    {
        var library = new VoiceLibrary(File);
        var anna = library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0), 15, "r1")]);

        var again = new VoiceLibrary(File);
        var loaded = Assert.Single(again.People);
        Assert.Equal(anna.Id, loaded.Id);
        Assert.Equal("Anna", loaded.Name);
        Assert.Equal(15, loaded.Vectors[0].Seconds);
        Assert.Equal(VoiceFakes.Vector(0).AsEnumerable(), VoiceMath.Decode(loaded.Vectors[0].Data)!.AsEnumerable());
        Assert.Equal(VoiceLibraryDocument.CurrentSchema, 1);
    }

    [Fact]
    public void Write_ShouldBeAtomicAndLeaveNoTempFiles()
    {
        var library = new VoiceLibrary(File);
        library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        library.AddPerson("Mark", [VoiceFakes.Stored(Space, VoiceFakes.Vector(1))]);
        var files = Directory.GetFiles(Path.GetDirectoryName(File)!);
        Assert.Equal(new[] { File }, files);
    }

    [Fact]
    public void FindByName_ShouldIgnoreCaseAndSpacing()
    {
        var library = new VoiceLibrary();
        var anna = library.AddPerson("Anna  Petrova", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        Assert.Equal(anna.Id, library.FindByName("  anna petrova ")?.Id);
        Assert.Null(library.FindByName("Anna"));
        Assert.Throws<InvalidOperationException>(() => library.AddPerson("ANNA PETROVA", []));
    }

    [Fact]
    public void Vectors_ShouldStayBounded_ByMergingTheTwoMostAlike()
    {
        var library = new VoiceLibrary();
        var anna = library.AddPerson("Anna", []);
        // 12 distinct vectors, then two nearly identical ones: the count stays at the cap and the near-duplicates fold into one.
        for (var i = 0; i < VoiceLibrary.MaxVectorsPerSpace; i++)
            library.AddVectors(anna.Id, [VoiceFakes.Stored(Space, VoiceFakes.Vector(i % VoiceFakes.Dim), 10)]);
        Assert.Equal(VoiceLibrary.MaxVectorsPerSpace, library.Find(anna.Id)!.Vectors.Count);

        library.AddVectors(anna.Id, [VoiceFakes.Stored(Space, VoiceFakes.AtCosine(3, 0.999, 14), 10)]);
        var vectors = library.Find(anna.Id)!.Vectors;
        Assert.Equal(VoiceLibrary.MaxVectorsPerSpace, vectors.Count);
        Assert.Equal(130, vectors.Sum(v => v.Seconds), 6); // 13 x 10 s: nothing is lost, merged vectors add up
        Assert.Contains(vectors, v => v.Seconds == 20);
    }

    [Fact]
    public void Vectors_ShouldBeBoundedPerSpace_NotAcrossSpaces()
    {
        var library = new VoiceLibrary();
        var anna = library.AddPerson("Anna", []);
        for (var i = 0; i < VoiceLibrary.MaxVectorsPerSpace; i++)
        {
            library.AddVectors(anna.Id, [VoiceFakes.Stored("a@1", VoiceFakes.Vector(i))]);
            library.AddVectors(anna.Id, [VoiceFakes.Stored("b@1", VoiceFakes.Vector(i))]);
        }
        Assert.Equal(2 * VoiceLibrary.MaxVectorsPerSpace, library.Find(anna.Id)!.Vectors.Count);
    }

    [Fact]
    public void CountUsable_AndNeedingReenrol_ShouldFollowTheSpace()
    {
        var library = new VoiceLibrary();
        library.AddPerson("Anna", [VoiceFakes.Stored("a@1", VoiceFakes.Vector(0))]);
        library.AddPerson("Mark", [VoiceFakes.Stored("a@1", VoiceFakes.Vector(1)), VoiceFakes.Stored("b@1", VoiceFakes.Vector(1))]);
        library.AddPerson("Eve", [VoiceFakes.Stored("b@1", VoiceFakes.Vector(2))]);

        Assert.Equal(2, library.CountUsable("a@1"));
        Assert.Equal(new[] { "Eve" }.AsEnumerable(), library.NeedingReenrol("a@1").Select(p => p.Name));
        Assert.Equal(new[] { "Anna" }.AsEnumerable(), library.NeedingReenrol("b@1").Select(p => p.Name));
        Assert.Equal(new[] { "a@1", "b@1" }.AsEnumerable(), library.Spaces().Order());
    }

    [Fact]
    public void Centroid_ShouldBeDurationWeightedAndUnit()
    {
        var library = new VoiceLibrary();
        var p = library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0), 30), VoiceFakes.Stored(Space, VoiceFakes.Vector(1), 10)]);
        var c = VoiceLibrary.CentroidOf(p, Space)!;
        Assert.Equal(1.0, Math.Sqrt(c.Sum(x => (double)x * x)), 5);
        Assert.True(c[0] > c[1] * 2.5);
        Assert.Equal(40, VoiceLibrary.SecondsOf(p, Space));
        Assert.Null(VoiceLibrary.CentroidOf(p, "other@1"));
    }

    [Fact]
    public void Forget_ShouldDeleteThePersonAndHerVectorsOnDisk()
    {
        var library = new VoiceLibrary(File);
        var anna = library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        var mark = library.AddPerson("Mark", [VoiceFakes.Stored(Space, VoiceFakes.Vector(1))]);
        library.MarkNotSame(anna.Id, mark.Id);

        Assert.True(library.Forget(anna.Id));
        Assert.False(library.Forget(anna.Id));
        Assert.DoesNotContain("Anna", System.IO.File.ReadAllText(File));
        Assert.False(library.IsNotSame(anna.Id, mark.Id));
        Assert.Equal(new[] { "Mark" }.AsEnumerable(), new VoiceLibrary(File).People.Select(p => p.Name));
    }

    [Fact]
    public void DeleteAll_ShouldRemoveTheFileAndTheFolder()
    {
        var library = new VoiceLibrary(File);
        library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        library.AddPerson("Mark", [VoiceFakes.Stored(Space, VoiceFakes.Vector(1))]);

        Assert.Equal(2, library.DeleteAll());
        Assert.Equal(0, library.Count);
        Assert.False(System.IO.File.Exists(File));
        Assert.False(Directory.Exists(Path.GetDirectoryName(File)));
        // and the library works again afterwards
        library.AddPerson("Eve", [VoiceFakes.Stored(Space, VoiceFakes.Vector(2))]);
        Assert.True(System.IO.File.Exists(File));
    }

    [Fact]
    public void Ids_ShouldNeverBeReusedAfterForget()
    {
        var library = new VoiceLibrary();
        var ids = new HashSet<string>();
        for (var i = 0; i < 20; i++)
        {
            var p = library.AddPerson("P" + i, []);
            Assert.True(ids.Add(p.Id));
            library.Forget(p.Id);
        }
    }

    [Fact]
    public void CorruptFile_ShouldBeMovedAsideAndTheLibraryStartEmpty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, "{ not json");
        var library = new VoiceLibrary(File);
        Assert.NotNull(library.LoadProblem);
        Assert.Equal(0, library.Count);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(File)!, "library.corrupt-*.json"));
        library.AddPerson("Anna", []); // usable again
    }

    [Fact]
    public void NewerSchema_ShouldBeReadOnlyAndNeverOverwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, """{ "schema": 99, "people": [ { "id": "v1", "name": "Anna", "vectors": [], "future": 1 } ] }""");
        var library = new VoiceLibrary(File);
        Assert.True(library.IsReadOnly);
        Assert.Equal("Anna", Assert.Single(library.People).Name);
        Assert.Throws<InvalidOperationException>(() => library.AddPerson("Mark", []));
        Assert.Contains("\"schema\": 99", System.IO.File.ReadAllText(File));
    }

    [Fact]
    public void UnknownFields_ShouldRoundTrip()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, """{ "schema": 1, "people": [ { "id": "v1", "name": "Anna", "vectors": [], "nickname": "An" } ] }""");
        var library = new VoiceLibrary(File);
        library.Rename("v1", "Anna K");
        Assert.Contains("nickname", System.IO.File.ReadAllText(File));
    }

    [Fact]
    public void Merge_ShouldFoldVectorsIntoTheKeptPerson()
    {
        var library = new VoiceLibrary();
        var a = library.AddPerson("Anna", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0), 10)]);
        var b = library.AddPerson("Ann", [VoiceFakes.Stored(Space, VoiceFakes.Vector(0), 12)]);
        Assert.True(library.Merge(a.Id, b.Id));
        Assert.Equal(new[] { "Anna" }.AsEnumerable(), library.People.Select(p => p.Name));
        Assert.Equal(22, VoiceLibrary.SecondsOf(library.Find(a.Id)!, Space));
    }

    [Fact]
    public void Rename_ShouldRefuseATakenName()
    {
        var library = new VoiceLibrary();
        library.AddPerson("Anna", []);
        var mark = library.AddPerson("Mark", []);
        Assert.False(library.Rename(mark.Id, "anna"));
        Assert.True(library.Rename(mark.Id, "Marcus"));
    }

    [Fact]
    public void Changed_ShouldFireOnEveryWrite()
    {
        var library = new VoiceLibrary();
        var n = 0;
        library.Changed += () => n++;
        var p = library.AddPerson("Anna", []);
        library.AddVectors(p.Id, [VoiceFakes.Stored(Space, VoiceFakes.Vector(0))]);
        library.Forget(p.Id);
        Assert.Equal(3, n);
    }

    [Fact]
    public void ThreeHundredPeople_ShouldSaveAndReloadQuickly()
    {
        var library = new VoiceLibrary(File);
        for (var i = 0; i < 300; i++)
            library.AddPerson("Person " + i, Enumerable.Range(0, 6).Select(k => VoiceFakes.Stored(Space, VoiceFakes.Vector((i + k) % 16, 0.3, i * 7 + k))));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var again = new VoiceLibrary(File);
        Assert.Equal(300, again.Count);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
    }
}
