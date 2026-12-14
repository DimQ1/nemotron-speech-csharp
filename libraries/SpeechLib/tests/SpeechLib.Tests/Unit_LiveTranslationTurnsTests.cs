using System.Runtime.CompilerServices;
using SpeechLib.Translation;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>Speaker turns in the live translation (<see cref="LiveTranslationSession.FeedTurns"/>).</summary>
public sealed class Unit_LiveTranslationTurnsTests
{
    private sealed class FakeTranslator : ITextTranslator
    {
        public List<TranslationRequest> Requests { get; } = new();

        public Task<string?> TranslateAsync(string text, string targetLang, string? sourceLang = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(text.ToUpperInvariant());

        public async IAsyncEnumerable<string> TranslateStreamAsync(
            TranslationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(request);
            await Task.Yield();
            foreach (var word in request.Text.ToUpperInvariant().Split(' '))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return word + " ";
            }
        }

        public void Dispose() { }
    }

    private static (LiveTranslationSession Session, FakeTranslator Translator) Create()
    {
        var translator = new FakeTranslator();
        var session = new LiveTranslationSession(
            _ => Task.FromResult<ITextTranslator>(translator), new LiveTranslationOptions { DraftDebounceMs = 5 })
        {
            TargetLanguage = "Russian",
        };
        return (session, translator);
    }

    private static TranslationTurn Settled(long key, string text) => new(key, text, true);

    private static TranslationTurn Unsettled(long key, string text) => new(key, text, false);

    private static Dictionary<long, string> ByKey(IReadOnlyList<TranslatedTurn> turns) => turns.ToDictionary(t => t.Key, t => t.Text);

    private static async Task<IReadOnlyList<TranslatedTurn>> WaitFor(LiveTranslationSession session, Func<IReadOnlyList<TranslatedTurn>, bool> done)
    {
        IReadOnlyList<TranslatedTurn> latest = [];
        session.TurnsChanged += t => latest = t;
        for (var i = 0; i < 400 && !done(latest); i++)
            await Task.Delay(10);
        return latest;
    }

    [Fact]
    public async Task FeedTurns_ShouldTranslateASentenceCutBySpeakerChangeAsTwoPieces()
    {
        var (session, translator) = Create();
        await using (session)
        {
            // Speaker 1 starts a sentence that speaker 2 finishes; speaker 2 goes on.
            var turns = new[] { Settled(1000, "I think that"), Settled(2500, "we should go. Then we wait") };
            session.FeedTurns(turns);
            session.FeedTurns([turns[0], Settled(2500, "we should go. Then we wait now")]);
            await session.FlushAsync();

            Assert.DoesNotContain(translator.Requests, r => r.Text.Contains("that we"));
            Assert.Contains(translator.Requests, r => r.Text == "I think that");
            Assert.Contains(translator.Requests, r => r.Text == "we should go.");
            Assert.Contains(translator.Requests, r => r.Text == "Then we wait now");
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldMapEachTranslationToItsTurn()
    {
        var (session, _) = Create();
        IReadOnlyList<TranslatedTurn> latest = [];
        session.TurnsChanged += t => latest = t;
        await using (session)
        {
            session.FeedTurns([Settled(10, "Hello there."), Settled(20, "General Kenobi."), Settled(30, "You are a bold one")]);
            session.FeedTurns([Settled(10, "Hello there."), Settled(20, "General Kenobi."), Settled(30, "You are a bold one!")]);
            await session.FlushAsync();

            var map = ByKey(latest);
            Assert.Equal("HELLO THERE.", map[10]);
            Assert.Equal("GENERAL KENOBI.", map[20]);
            Assert.Equal("YOU ARE A BOLD ONE!", map[30]);
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldKeepTheMeaningContextAcrossTurns()
    {
        var (session, translator) = Create();
        await using (session)
        {
            session.FeedTurns([Settled(1, "How are you?"), Settled(2, "Fine thanks")]);
            session.FeedTurns([Settled(1, "How are you?"), Settled(2, "Fine thanks, and you")]);
            await session.FlushAsync();

            var second = translator.Requests.Single(r => r.Text == "Fine thanks, and you");
            Assert.Equal("How are you?", second.PreviousSource);
            Assert.Equal("HOW ARE YOU?", second.PreviousTranslation);
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldOnlyDraftUnsettledTextAndNeverFinalizeIt()
    {
        var (session, translator) = Create();
        await using (session)
        {
            session.FeedTurns([Settled(1, "Hello there."), Unsettled(long.MaxValue, "Next sentence. And more")]);
            session.FeedTurns([Settled(1, "Hello there."), Unsettled(long.MaxValue, "Next sentence. And more words")]);
            var latest = await WaitFor(session, t => t.Count > 0 && ByKey(t).ContainsKey(long.MaxValue));

            // The unsettled text is shown as a draft under the pending key; "Next sentence." is not final yet, so no request translates it alone.
            Assert.Contains("NEXT SENTENCE", ByKey(latest)[long.MaxValue]);
            Assert.DoesNotContain(translator.Requests, r => r.Text == "Next sentence.");
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldFinalizeBySettledPrefixOnlyAndKeepTheStablePrefixWhenTheDiarizerSplitsTheRestLater()
    {
        var (session, _) = Create();
        IReadOnlyList<TranslatedTurn> latest = [];
        session.TurnsChanged += t => latest = t;
        await using (session)
        {
            // Speaker 1 is settled; the rest is pending (its speaker is unknown yet).
            session.FeedTurns([Settled(1, "Good morning everyone."), Unsettled(long.MaxValue, "Thanks for coming. Let us start now")]);
            session.FeedTurns([Settled(1, "Good morning everyone."), Unsettled(long.MaxValue, "Thanks for coming. Let us start now please")]);
            await WaitFor(session, t => ByKey(t).TryGetValue(1, out var s) && s.Contains("GOOD MORNING"));
            var before = ByKey(latest)[1];

            // The diarizer arrives: the pending text is two turns (a speaker change after "Thanks for coming.").
            var turns = new[]
            {
                Settled(1, "Good morning everyone."), Settled(5, "Thanks for coming."), Settled(9, "Let us start now please"),
            };
            session.FeedTurns(turns);
            session.FeedTurns([turns[0], turns[1], Settled(9, "Let us start now please!")]);
            await session.FlushAsync();

            var map = ByKey(latest);
            Assert.Equal(before, map[1]);                 // the stable prefix did not move
            Assert.Equal("THANKS FOR COMING.", map[5]);
            Assert.Equal("LET US START NOW PLEASE!", map[9]);
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldSplitTheUnsettledTextOnlyOnceItsSpeakersAreKnown()
    {
        var (session, translator) = Create();
        await using (session)
        {
            session.FeedTurns([Settled(1, "Yes, I see what you mean"), Unsettled(long.MaxValue, "and then")]);
            session.FeedTurns([Settled(1, "Yes, I see what you mean"), Unsettled(long.MaxValue, "and then we")]);
            await Task.Delay(100);

            // "Yes, I see what you mean" has no sentence end and nothing after it is settled: nothing is finalized, the same speaker may go on.
            Assert.DoesNotContain(translator.Requests, r => r.Text == "Yes, I see what you mean" && r.PreviousSource is not null);
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldGiveTheSameTranslationAsAPlainFeedOfOneTurn()
    {
        var (plain, _) = Create();
        var (turned, _) = Create();
        await using (plain)
        await using (turned)
        {
            const string first = "First one. Second one is here. Third";
            const string second = "First one. Second one is here. Third one";
            plain.Feed(first);
            plain.Feed(second);
            await plain.FlushAsync();
            turned.FeedTurns([Settled(1, first)]);
            turned.FeedTurns([Settled(1, second)]);
            await turned.FlushAsync();

            Assert.Equal(plain.DisplayText, turned.DisplayText);
        }
    }

    [Fact]
    public async Task Feed_ShouldReportASingleTurnWithKeyZero()
    {
        var (session, _) = Create();
        IReadOnlyList<TranslatedTurn> latest = [];
        session.TurnsChanged += t => latest = t;
        await using (session)
        {
            session.Feed("Hello world. Then");
            session.Feed("Hello world. Then more");
            await session.FlushAsync();

            var only = Assert.Single(latest);
            Assert.Equal(0, only.Key);
            Assert.Equal(session.DisplayText, only.Text);
        }
    }

    [Fact]
    public async Task FeedTurns_ShouldForceTheEndOfALongUnpunctuatedTurnAtTheTurnBoundary()
    {
        var (session, translator) = Create();
        await using (session)
        {
            var longTurn = string.Join(' ', Enumerable.Range(0, 60).Select(i => "word" + i));
            session.FeedTurns([Settled(1, longTurn), Settled(2, "short reply")]);
            session.FeedTurns([Settled(1, longTurn), Settled(2, "short reply here")]);
            await session.FlushAsync();

            // No request mixes the two speakers' words.
            Assert.All(translator.Requests, r => Assert.False(r.Text.Contains("word") && r.Text.Contains("short")));
            Assert.Contains(translator.Requests, r => r.Text.StartsWith("short reply", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task StartFromTurns_ShouldSkipWhatIsAlreadyThere()
    {
        var (session, translator) = Create();
        await using (session)
        {
            session.StartFromTurns([Settled(1, "Old words."), Settled(2, "More old words.")]);
            session.FeedTurns([Settled(1, "Old words."), Settled(2, "More old words."), Settled(3, "New speech.")]);
            session.FeedTurns([Settled(1, "Old words."), Settled(2, "More old words."), Settled(3, "New speech."), Settled(4, "Reply")]);
            await session.FlushAsync();

            Assert.DoesNotContain(translator.Requests, r => r.Text.Contains("Old"));
            Assert.Contains(translator.Requests, r => r.Text == "New speech.");
        }
    }
}
