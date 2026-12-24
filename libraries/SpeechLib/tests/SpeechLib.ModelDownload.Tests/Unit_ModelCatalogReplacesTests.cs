using SpeechLib.ModelDownload;
using Xunit;

namespace SpeechLib.ModelDownload.Tests;

/// <summary>The upgrade data of the catalog (<see cref="ModelDescriptor.Replaces"/>): the app offers what stands here, so it must be true.</summary>
public sealed class Unit_ModelCatalogReplacesTests
{
    private static readonly IReadOnlyList<(ModelDescriptor To, string From)> Pairs =
        ModelCatalog.Models.SelectMany(m => (m.Replaces ?? []).Select(f => (m, f))).ToList();

    [Fact]
    public void Replaces_ShouldNameOneSuccessorPerModel_AndNeverItself()
    {
        Assert.NotEmpty(Pairs);
        Assert.All(Pairs, p => Assert.NotEqual(p.To.SubfolderName, p.From, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(Pairs.GroupBy(p => p.From, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    /// <summary>
    /// Fewer errors on the short clips, or as many there (within a tenth, what the clips can tell apart) and fewer in long recordings.
    /// </summary>
    [Fact]
    public void Replaces_ShouldOnlyOfferModelsWithFewerMeasuredErrors()
    {
        foreach (var (to, from) in Pairs)
        {
            if (ModelCatalog.FindBySubfolder(from) is not { } old)
                continue; // a build that left the catalog
            var (now, before) = (to.Research, old.Research);
            var fewer = now.Wer!.TotalPercent < before.Wer!.TotalPercent;
            // Two builds of one model with the same encoder window: what was measured for one holds for the other.
            var longBefore = before.LongSpeechPercent ?? ModelCatalog.Retired.FirstOrDefault(m => m.RepoId == old.RepoId && m.Research.LongSpeechPercent is not null)?.Research.LongSpeechPercent;
            var equalButBetterInLong = now.Wer.TotalPercent < before.Wer.TotalPercent * 1.1 && now.LongSpeechPercent < longBefore;
            Assert.True(fewer || equalButBetterInLong, $"{from} -> {to.SubfolderName}");
        }
    }

    [Fact]
    public void Languages_ShouldBeWhatEachFamilyRecognizes()
    {
        List<int> Counts(string family) => ModelCatalog.Models.Where(m => m.RepoId.Contains(family)).Select(m => m.Languages!.Distinct().Count()).ToList();

        Assert.Equal([25, 25, 25, 25, 25], Counts("parakeet"));
        Assert.Equal([24], Counts("alloy")); // some Ukrainian still goes to its Russian branch
        Assert.Equal([21, 21], Counts("gigaam"));
        Assert.Equal([28, 28, 28, 28, 28, 28], Counts("nemotron"));
        Assert.Equal(44, ModelCatalog.Languages.Count);
    }

    [Fact]
    public void Retired_ShouldBeKnownByNameButNotOffered()
    {
        Assert.All(ModelCatalog.Retired, old =>
        {
            Assert.DoesNotContain(ModelCatalog.Models, m => m.SubfolderName == old.SubfolderName || m.Title == old.Title);
            Assert.Same(old, ModelCatalog.FindBySubfolder(old.SubfolderName));
            Assert.Contains(Pairs, p => p.From == old.SubfolderName && p.To.RepoId == old.RepoId);
            Assert.False(old.IsRecommended);
        });
        Assert.Single(ModelCatalog.Models, m => m.IsRecommended);
    }

    [Fact]
    public void ErrorsByLanguage_ShouldAgreeWithTheCard()
    {
        var detailed = ModelCatalog.Models.Where(m => m.Research.ErrorsByLanguage is not null).ToList();

        Assert.Equal(5, detailed.Count);
        Assert.All(detailed, m =>
        {
            Assert.Equal(9, m.Research.MeasuredErrors.Count);
            Assert.Equal(m.Research.Wer!.EnPercent, m.Research.MeasuredErrors["en"]);
            Assert.True(m.Research.MeasuredErrors["ru"] <= m.Research.Wer.RuPercent); // "ё" = "е"
        });
        Assert.All(ModelCatalog.Models.Where(m => m.Research.Wer is not null), m => Assert.True(m.Research.MeasuredErrors.Count >= 2));
    }
}
