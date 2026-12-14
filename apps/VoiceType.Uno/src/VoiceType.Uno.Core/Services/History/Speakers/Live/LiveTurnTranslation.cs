using System.Text;
using SpeechLib.Translation;

namespace VoiceType.Uno.History;

/// <summary>
/// The live translation by speaker turns: turns the live snapshot into what <see cref="LiveTranslationSession.FeedTurns"/> takes, and the
/// session's per-turn output back into the snapshot the translation card draws (the same turns, headers and numbers as the transcript card,
/// with the translated text). Pure.
/// </summary>
public static class LiveTurnTranslation
{
    /// <summary>Key of the one pending turn: phrases the diarizer has not covered yet, and the text still being recognized after them.</summary>
    public const long PendingKey = long.MaxValue;

    /// <summary>
    /// A turn is settled when its speaker is decided, or when no speaker will ever be decided for it (labels paused or failed: the text
    /// goes on as plain text, split at the turns that were already shown). Pending phrases and the recognizer's preview form ONE unsettled
    /// turn at the end: the diarizer may still cut them into several turns, so they are only a draft.
    /// </summary>
    public static IReadOnlyList<TranslationTurn> ToInput(LiveSpeakerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var turns = new List<TranslationTurn>(snapshot.Turns.Count + 1);
        var pending = new StringBuilder();
        foreach (var turn in snapshot.Turns)
        {
            if (turn.IsPending)
            {
                Append(pending, turn.Text);
                continue;
            }
            turns.Add(new TranslationTurn(turn.Key, turn.Text, IsSettled: true));
        }
        Append(pending, snapshot.Preview);
        if (pending.Length > 0)
            turns.Add(new TranslationTurn(PendingKey, pending.ToString(), IsSettled: false));
        return turns;
    }

    /// <summary>
    /// The snapshot of the translation card: every shown turn of <paramref name="snapshot"/> that has a translation, with it as its text (so
    /// the header, speaker number, colour and time are the transcript's), and the translated draft of the pending text as the preview. A turn
    /// not translated yet has no row; translations of turns that are not in the snapshot any more (cleared) are dropped.
    /// </summary>
    public static LiveSpeakerSnapshot ToView(LiveSpeakerSnapshot snapshot, IReadOnlyList<TranslatedTurn> translated)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(translated);
        var byKey = new Dictionary<long, string>();
        foreach (var t in translated)
            byKey[t.Key] = t.Text;

        var rows = new List<LiveSpeakerTurn>(snapshot.Turns.Count);
        foreach (var turn in snapshot.Turns)
        {
            if (turn.IsPending || !byKey.TryGetValue(turn.Key, out var text) || string.IsNullOrWhiteSpace(text))
                continue;
            rows.Add(turn with { Text = text.Trim() });
        }
        var preview = byKey.TryGetValue(PendingKey, out var draft) ? draft.Trim() : "";
        return snapshot with { Turns = rows, Preview = preview };
    }

    private static void Append(StringBuilder sb, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (sb.Length > 0)
            sb.Append(' ');
        sb.Append(text.Trim());
    }
}
