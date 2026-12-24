using VoiceType.Uno.Meetings;
using Xunit;

namespace VoiceType.Uno.Tests.Meetings;

public class MeetingSettingsChoiceTests
{
    private static MeetingProgram Program(string key) => MeetingCatalog.ByKey(key)!;

    [Fact]
    public void ChoiceFor_WithNothingStored_ShouldBeAsAbove_OrOffForDiscord()
    {
        var settings = new MeetingSettings { Enabled = true };

        Assert.Null(settings.ChoiceFor(Program("zoom")));
        Assert.Equal(MeetingMode.Off, settings.ChoiceFor(Program("discord")));
        Assert.All(MeetingCatalog.All, p => Assert.Contains(settings.ChoiceFor(p), MeetingSettings.ChoicesFor(p)));
    }

    [Fact]
    public void Choose_EveryChoiceOfEveryProgram_ShouldBeShownAgainAndApply()
    {
        var settings = new MeetingSettings { Enabled = true };
        foreach (var program in MeetingCatalog.All)
        {
            foreach (var choice in MeetingSettings.ChoicesFor(program))
            {
                settings.Choose(program, choice);

                Assert.Equal(choice, settings.ChoiceFor(program));
                Assert.Equal(choice ?? MeetingMode.Offer, settings.ModeFor(program));
            }
        }
    }

    [Fact]
    public void Choose_WhatTheProgramDoesAnyway_ShouldStoreNothing()
    {
        var settings = new MeetingSettings();
        settings.Choose(Program("zoom"), MeetingMode.Off);
        settings.Choose(Program("discord"), MeetingMode.Auto);

        settings.Choose(Program("zoom"), null);
        settings.Choose(Program("discord"), MeetingMode.Off);

        Assert.Empty(settings.Programs);
    }
}
