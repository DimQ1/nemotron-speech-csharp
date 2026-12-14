using SpeechLib.Translation;

namespace VoiceType.Uno.History;

/// <summary>Where the router sends the transcript: the live translation.</summary>
public interface ITranslationFeed
{
    /// <summary>The whole transcript as plain text (what the translation was always fed).</summary>
    void Feed(string fullText);

    /// <summary>The transcript as speaker turns.</summary>
    void FeedTurns(IReadOnlyList<TranslationTurn> turns);
}

/// <summary>
/// Decides what the live translation is fed from: the plain transcript text, as always, or the speaker turns of the live labels. Turns are
/// used exactly while the transcript card shows them (<see cref="LiveSpeakerSnapshot.IsViewVisible"/>: labels on, no manual input, no text
/// injection); in every other case the translation gets the plain text and nothing else, so with the labels off it behaves as before they existed.
/// </summary>
public sealed class LiveTranslationRouter(
    ITranslationFeed feed, Func<bool> translationEnabled, Func<bool> manualInput, Func<bool> injectingText)
{
    private LiveSpeakerSnapshot _snapshot = LiveSpeakerSnapshot.Empty;

    /// <summary>Translation is on and the turns of the labels are what it follows.</summary>
    public bool UsesTurns => translationEnabled() && _snapshot.IsViewVisible(manualInput(), injectingText());

    /// <summary>The composed transcript text changed (the coordinator's text, which includes the unfinished tail).</summary>
    public void OnText(string text)
    {
        if (translationEnabled() && !UsesTurns)
            feed.Feed(text);
    }

    /// <summary>The live snapshot changed (also call it when a switch that decides <see cref="UsesTurns"/> changed).</summary>
    public void OnSnapshot(LiveSpeakerSnapshot snapshot)
    {
        _snapshot = snapshot;
        Refresh();
    }

    /// <summary>Re-evaluates after translation, manual input or injection was switched.</summary>
    public void Refresh()
    {
        if (UsesTurns)
            feed.FeedTurns(LiveTurnTranslation.ToInput(_snapshot));
    }

    /// <summary>The turns to skip / translate in one go, or null when the translation follows plain text.</summary>
    public IReadOnlyList<TranslationTurn>? CurrentTurns() => UsesTurns ? LiveTurnTranslation.ToInput(_snapshot) : null;
}
