using VoiceType.Uno.Localization;
using VoiceType.Uno.Tests.Localization;
using VoiceType.Uno.Voices;
using Xunit;

namespace VoiceType.Uno.Tests.Voices;

[Collection(LanguageSwitchCollection.Name)]
public sealed class VoiceUiTests
{
    [Fact]
    public void NotReadyText_ShouldRoundTheAvailableSpeechDown()
    {
        var before = Loc.Current.Code;
        try
        {
            Loc.SetLanguage("en");
            var text = VoiceUi.NotReadyText(new VoiceEnrolPreparation { Status = VoiceEnrolStatus.NotEnoughSpeech, SpeechSeconds = 9.8 });

            // 9.8 s rounded to nearest read "only 10 s ... at least 10 s are needed" (Store 2.1.1, Jeremy Cohen).
            Assert.Equal("Only 9 s of this speaker talking alone is available; at least 10 s are needed. Try a recording where they talk longer.", text);
        }
        finally
        {
            Loc.SetLanguage(before);
        }
    }
}
