using VoiceType.Uno.Notices;
using VoiceType.Uno.Services;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

public class ThirdPartyNoticesTests
{
    [Fact]
    public void EveryDownloadableVoiceModel_ShouldHaveANotice()
    {
        foreach (var model in VoiceModelCatalog.All)
        {
            var notice = ThirdPartyNotices.For(model);
            Assert.NotNull(notice);
            Assert.Equal(NoticeKind.VoiceModel, notice!.Kind);
            Assert.Equal(model.NoticeId, notice.Id);
            Assert.Contains(model.RepoId, notice.Source);
        }
    }

    [Fact]
    public void EveryNotice_ShouldNameAuthorLicenceSourceAndCredit()
    {
        Assert.NotEmpty(ThirdPartyNotices.All);
        foreach (var n in ThirdPartyNotices.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(n.Name), n.Id);
            Assert.False(string.IsNullOrWhiteSpace(n.Author), n.Id);
            Assert.False(string.IsNullOrWhiteSpace(n.Licence), n.Id);
            Assert.False(string.IsNullOrWhiteSpace(n.Source), n.Id);
            Assert.False(string.IsNullOrWhiteSpace(n.Attribution), n.Id);
        }
        Assert.Equal(ThirdPartyNotices.All.Count, ThirdPartyNotices.All.Select(n => n.Id).Distinct().Count());
    }

    [Fact]
    public void Notices_ShouldCarryNoPlaceholdersAndNoDisputedStatements()
    {
        foreach (var n in ThirdPartyNotices.All)
        {
            var text = string.Join(' ', n.Name, n.Author, n.Licence, n.LicenceUrl, n.Source, n.Attribution, n.Changes);
            Assert.DoesNotContain("TODO", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lawyer", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("VoxCeleb", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TitaNetSmall_ShouldBeCreditedUnderTheNeMoToolkitLicenceOnly()
    {
        var n = ThirdPartyNotices.Find("titanet-small")!;
        var hybrid = ThirdPartyNotices.Find("campp-titanet-s-hybrid")!;

        Assert.Contains("NeMo Toolkit license (Apache-2.0)", n.Attribution);
        Assert.Contains("catalog.ngc.nvidia.com/orgs/nvidia/teams/nemo/models/titanet_small", n.Source);
        Assert.DoesNotContain("CC BY", string.Join(' ', n.Licence, n.Attribution, hybrid.Licence, hybrid.Attribution, hybrid.Changes), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheHybridNotice_ShouldListTheModificationsAndTheNoEndorsementLine()
    {
        var n = ThirdPartyNotices.Find("campp-titanet-s-hybrid")!;

        Assert.StartsWith("MODIFIED", n.Changes);
        Assert.Contains("opset 13 to 17", n.Changes);
        Assert.Contains("classifier head", n.Changes);
        Assert.Contains("front ends", n.Changes);
        Assert.Contains("concatenated", n.Changes);
        Assert.Contains("endorsed", n.Attribution);
    }

    [Fact]
    public void Lines_ShouldShowUnchangedForAnUnmodifiedModel_AndTheChangesOtherwise()
    {
        var cam = NoticeText.Lines(ThirdPartyNotices.Find("campplus-zh-en-advanced")!);
        var hybrid = NoticeText.Lines(ThirdPartyNotices.Find("campp-titanet-s-hybrid")!);

        Assert.Contains(cam, l => l.StartsWith("Changes: none", StringComparison.Ordinal));
        Assert.Contains(cam, l => l.StartsWith("Licence: Apache License 2.0", StringComparison.Ordinal));
        Assert.Contains(cam, l => l.StartsWith("Licence text: https://", StringComparison.Ordinal));
        Assert.Contains(hybrid, l => l.StartsWith("Changes: MODIFIED", StringComparison.Ordinal));
    }

    [Fact]
    public void Sections_ShouldGroupTheVoiceModelsExportsAndOtherModels()
    {
        Assert.Equal(5, ThirdPartyNotices.OfKind(NoticeKind.VoiceModel).Count);
        Assert.Single(ThirdPartyNotices.OfKind(NoticeKind.Export));
        Assert.NotEmpty(ThirdPartyNotices.OfKind(NoticeKind.OtherModel));
        Assert.Equal(ThirdPartyNotices.All.Count, Enum.GetValues<NoticeKind>().Sum(k => ThirdPartyNotices.OfKind(k).Count));
    }

    [Fact]
    public void InstalledNoticeText_ShouldReadTheNoticeOfTheModelFolder()
    {
        using var temp = new TempDirectory();
        var layout = new ModelStorageLayout(temp.Path);
        Assert.Null(ThirdPartyNotices.InstalledNoticeText(VoiceModelCatalog.CamPlus, layout));

        temp.Write(Path.Combine("diarization", VoiceModelCatalog.CamPlus.Folder, "NOTICE.md"), "# NOTICE\nCAM++");

        Assert.Equal("# NOTICE\nCAM++", ThirdPartyNotices.InstalledNoticeText(VoiceModelCatalog.CamPlus, layout));
        Assert.Null(ThirdPartyNotices.InstalledNoticeText(VoiceModelCatalog.Hybrid, layout));
    }
}
