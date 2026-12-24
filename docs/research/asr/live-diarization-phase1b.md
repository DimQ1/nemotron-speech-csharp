# Live diarization, phase 1b: speaker changes inside a phrase, overlap, translation by turns

Status 2026-12-14. Follows `live-diarization-phase1.md` (live labels: one majority speaker per committed phrase, shown under "● Speaker N · mm:ss").
Request: (1) the live translation shows the same turns with the same headers as the transcript card; (2) a speaker change in the middle of a
phrase, or two people at once, is shown, not hidden behind one majority label.

## 1. What was built

| Piece | Where |
|---|---|
| Cut a phrase into speaker stretches from the per-word labels | Core `Services/History/Speakers/Live/LiveTurnSplitter.cs` (`LiveTurnSplitter`, `LiveTurnOptions`, `LivePart`) |
| One line per stretch, decided once, numbers as before | `LiveSpeakerLabeler.cs` (`LiveSpeakerLine` got `OtherChannel/OtherNumber/OtherColor/IsDecided`; `LiveSpeakerTurn` got `Key` and the overlap fields) |
| Translation session by turns | SpeechLib `Translation/LiveTranslationSession.cs`: `FeedTurns`, `StartFromTurns`, `TranslateAllTurnsAsync`, event `TurnsChanged`, records `TranslationTurn` / `TranslatedTurn` |
| Snapshot <-> translation turns | Core `LiveTurnTranslation.cs` (`ToInput`, `ToView`, `PendingKey`) |
| What the translation follows (turns or plain text) | Core `LiveTranslationRouter.cs` (+ `ITranslationFeed`, implemented by the app's `TranslationService`), `LiveSpeakerSnapshot.IsViewVisible` |
| App wiring | `MainViewModel.LiveSpeakers.cs` (router, `TranslationSnapshot`, flush after the final labels), `MainViewModel.cs`, `MainPage.xaml(.cs)` (`TranslationTurns`), `Presentation/Controls/LiveSpeakerTurnsView.cs` (overlap header) |
| Strings | `Main.Speakers.Overlap` in all 16 languages |

The algorithm that labels words is NOT new: `SpeakerAssigner.AssignWords`, the same call that builds the saved History layer (at the time of this note: mean of the diarizer
probabilities over the first 0.5 s of each word, threshold 0.5, second channel above the threshold = overlap; since 2026-12-24 the first 0.3 s and the best sequence of speakers
instead of the threshold, see `diarization-quality.md`). Phase 1b adds only the cut of those word labels into stretches.

## 2. Choices

### 2.1 Where a phrase is cut

Word labels are grouped into runs of the same state (one speaker, or a pair for overlap). A run shorter than `MinTurnSeconds` (single speaker) or
`MinOverlapSeconds` (pair) joins a neighbour, the shortest first, until none is short; the neighbour is the one that shares a speaker with it, else the longer, else the earlier.
Consequences: a backchannel ("mhm") inside a sentence, a one-word flicker of the diarizer and a one-word overlap do not cut a phrase; a change that holds
for 0.8 s does.

Threshold from data. `F:\nemotron-speech\phase1b\mid_en2.wav` (343 s, Common Voice clips of 8 speakers butted together: 14 hand-overs with 0 to 0.1 s gap, 8 interjections of
0.4 to 1.2 s cut into a sentence, 6 overlaps with offsets 0.5 to 2 s, 10 plain turns; ground truth in `mid_en2.json`), real Parakeet INT4 transcript (decoder word times), real streaming diarizer
(`ncpp_v3_streaming`, INT8), splitter run offline over the same words and probabilities (`phase1b/eval`). Counted per word boundary inside a phrase where both neighbouring words lie in exactly one reference stretch:

| MinTurnSeconds | cuts inside phrases | true changes cut | false cuts | true changes missed |
|---|---|---|---|---|
| 0 / 0.3 | 15 | 5 | 4 | 4 |
| 0.5 | 13 | 5 | 4 | 4 |
| 0.6 | 11 | 4 | 3 | 5 |
| **0.8** | **9** | 3 | 3 | 6 |
| 1.0 / 1.2 | 8 | 3 | 3 | 6 |
| 1.5 | 6 | 3 | 2 | 6 |

(overlap minimum 1.0 s; the sample is small: the recognizer already ends an utterance at most hand-overs, so only a handful of changes fall INSIDE a phrase.)
Reading the cut lists: the long true changes (2 s and more on both sides) survive every threshold; what goes between 0.5 and 0.8 is a 0.56 s interjection and a one-word tail (0.64 s) at a
boundary, and what stays are diarizer confusions (one speaker on two channels, 2 s each: no threshold removes them). So 0.8 s takes out the sub-second flicker and keeps the real turns;
below 0.5 s the cut starts to show single words. Overlap: 3 to 4 overlapped stretches, all in truly overlapped speech, at 0.5, 1.0 and 1.5 s; on three conversations without any overlap
(`cv_en_01`, `cv_en_02`, `cv_ru_00`) there was no false overlap at all. We kept the conservative 1.0 s; with more real overlap data 0.5 s would catch more.

### 2.2 How overlap is shown

One header with BOTH speakers: two colour dots, "Speaker 1 + Speaker 2 (overlap) · 00:46" (`Main.Speakers.Overlap`, 16 languages), the lower number first so the same pair always reads the same.
The text of the stretch is what the recognizer produced for the mixed audio (one stream: usually the louder speaker), it is not attributed word by word.
It does not rest on colour (the names and the word "overlap" are in the header and in the UIA name of the turn). Everything else (History, numbers) is unchanged.

### 2.3 Stability (no flicker)

- A phrase is decided once, when the diarization frontier covers its end (as in phase 1); the cut is stored as word counts per stretch and never recomputed, so a later timeline cannot move it.
  A late edit at the end of the phrase text (a closing mark that moves in) joins the last stretch.
- Until the frontier passes, the phrase is ONE pending line ("Speaker in ~1 s"); when it is decided it becomes its stretches. The decided lines before it are byte for byte the same (unit test).
- Turn keys (`LiveSpeakerTurn.Key` = start time in ms of its first line) of decided turns never change; they are what the translation maps by.
- A phrase nobody speaks in (a word flushed after the audio ended) takes the previous speaker, as the saved layer does (found in the UIA run: it showed as an empty "01:02" header before).

### 2.4 Translation by turns

`LiveTranslationSession.FeedTurns(turns)` where a `TranslationTurn` is (Key, Text, IsSettled). Rules:
- Settled = the speaker is decided (or no label will ever come: labels paused or failed). Settled turns come first. Pending phrases and the recognizer's preview are ONE unsettled turn at the end (key `PendingKey`).
- A hard boundary (a sentence never crosses it, punctuated or not) starts before every settled turn. Before the unsettled turn there is none: the same speaker may simply go on.
- Only settled words are finalized (the existing "complete sentence, a word follows, same in two feeds" rule still applies on top). The unsettled rest is only a draft (re-translated as it grows, cut at the next hard boundary).
  So the diarizer re-cutting pending text never touches a finalized sentence (stable prefix).
- Every finalized sentence and the draft carry the key of the turn that holds their first word; `TurnsChanged` reports `(key, text)` per turn. The previous finalized sentence and its translation stay the context of the next
  sentence ACROSS turns. (Sentences queued together now take the context at the moment they are translated, not when they were queued; before, a batch of finals got none.)
- `LiveTurnTranslation.ToView(snapshot, translated)` gives the translation card the transcript's own turns (same header, number, colour, time) with the translated text; a turn without a translation yet has no row;
  the translated draft of the pending text is shown as the pending row.
- A plain `Feed(text)` is untouched (no boundaries, everything settled); all earlier `LiveTranslationSession` tests pass unchanged.

When it applies (`LiveTranslationRouter`): exactly while the transcript card shows turns (`IsViewVisible`: labels on and active/paused/failed, no manual input, no text injection) and translation is on.
In every other case the translation gets the plain composed text as before this phase (labels off, manual input, injection: pinned by `LiveTurnTranslationTests`). If the labels pause for lag, the unlabelled turns are settled at once: the translation
keeps going and splits only at the turns that were already shown. At the end of a recording the translation flush waits until the final labels are in (otherwise the last phrases would be translated as one pending turn).

### 2.5 History

Unchanged. The live run is stored as run `r1` with the layer of v1 exactly as in phase 1; numbers come from the run's arrival order, which the new cut does not touch. History's translation is per saved segment (`TranslationDocument`), a separate job.
Note the offline run that follows by default (`Refine labels after Stop`) is a new diarization and can number people differently from the live screen on hard audio (see 3).

## 3. Verification

Builds and tests are listed in the report. UI Automation on the DEBUG desktop head with a temporary wav-fed microphone (not committed), a sandbox data root, Gemma 4 E2B as translation model (target Russian), no screenshots, no mic, no speakers:

- 120 s of `mid_en2.wav` (labels + translation): at every 5 s poll the translation card had the same headers as the transcript card, one behind while the translation of the last turn was running.
  After Stop (flush waited for the final labels): 19 transcript headers and 19 translation headers; every "Speaker N · mm:ss" of the transcript card appears with the same number and time on the translation card, text under it in Russian.
  A phrase cut at a diarizer change ("This was planned by Sinestro while" | "it was imprisoned in the battle room") was translated as two pieces under two headers.
- 62 s with overlaps (`mid_en2_ov.wav`): "Speaker 1 + Speaker 2 (overlap) · 00:02", "Speaker 2 + Speaker 6 (overlap) · 00:38", "Speaker 1 + Speaker 2 (overlap) · 00:46" on both cards.
- History (offline refine off, one live run): `r1:live`, layer `s1:v1/r1`; Speaker 4 at 00:18, Speaker 5 at 00:26 etc. as on the live screen; History splits inside a phrase per WORD ("● Speaker 2 At ● Speaker 1 the same time"), the live screen per stretch of at least 0.8 s.
  With the default offline refine (`r2:job:offline`) History showed the offline run: different numbers on this synthetic hard-cut audio (8 people instead of 7). That is the offline run being a different, better diarization, as in phase 1.
- Real mouse clicks (SetCursorPos + mouse_event at the UIA rectangle): see 3.1.

### 3.1 Real mouse click regression (fix d2b5518)

The phase 1 script (Settings round trip, then a real click on Record and Stop) could not run on the final build: the workstation was locked while the checks ran
(`LockScreenBackstopFrame` was the window under the cursor, `OpenInputDesktop` refused, a probe click on "Open menu" did nothing even on the unchanged phase 1 build), so the injected mouse events never
reached the app. Nothing in this phase touches the record button, the light-dismiss layer or the Settings navigation (only the translation card body and the speaker views changed). The real-click check is therefore NOT done in this phase; it must be repeated on an unlocked desktop (`F:\nemotron-speech\phase1b\ui_check.ps1 -ClicksOnly -LiveLabels`, the temporary wav hook is not in git). UIA `Invoke` on Record, Stop and the Settings round trip worked in every run above (that is not the real-click path d2b5518 fixed).

## 4. CPU

Method: the real DEBUG desktop head (the Release head cannot take the sandbox data root), wav-fed microphone at real-time pace (`mid_en2_120.wav`, 120 s, 7 speakers), Parakeet TDT 0.6B v3 INT4,
labels = INT8 `ncpp_v3_streaming`, translation = Gemma 4 E2B in-process (LiteRT-LM, CPU), target Russian. Number = CPU time of the app process per wall second (cores), the app polled every 5 s through UIA, mean
of the samples between 10 s and 115 s (21 samples; the UIA polling itself is in it, equally in every run), min to max in brackets. The machine was NOT idle (other agents, VS Code, browsers: 10 to 40 % total
load, an embedding job of another agent was asked to pause through `cpu-measure.lock`), so read the pairs and the ranges. Debug build: managed code is slower than in Release, the native engines (ONNX Runtime, LiteRT) are not.

| Run | Labels | Translation | run 1 | run 2 |
|---|---|---|---|---|
| A: ASR alone | off | off | 5.09 (4.2 to 6.2) | 5.40 (4.3 to 7.1) |
| B: ASR + labels | on | off | 5.65 (5.1 to 6.5) | 5.11 (3.7 to 6.6, the UIA poll failed at 117 s, run kept to there) |
| C: ASR + labels + translation by turns | on | on (turns) | 9.00 (7.9 to 9.6) | 9.59 (8.9 to 10.7) |
| D: ASR + translation as before | off | on (plain text) | 8.64 (8.0 to 9.4) | - |

- Labels cost about 0 to 0.6 cores on top of the ASR (B against A), as in phase 1 (inside the run-to-run noise of the ASR).
- Translation costs about 3.4 to 4.5 cores on top of ASR + labels (C against B): Gemma keeps re-translating the draft while someone talks; that is the translation itself, not the turns:
  with the labels off (D against A) it is +3.2 to +3.5. Translation by turns against plain translation (C against D) is +0.4 to +0.9 cores, about the cost of the labels.
- The labels never paused for lag: the "Speaker labels paused" banner was not seen in any of the 6 runs with labels (5 s polls; a pause is final for the recording, so a poll after it would have seen it),
  so 0 pauses in 6 recordings (3 of them with translation). Phones were not measured.
- In the polls the translation card trails the transcript card by about one turn while the last turn is translated (header counts differ by 0 to 2 between 5 s polls, equal at the end).

## 5. Open items

- Real conversations with true mid-phrase hand-overs and overlap were not available: the threshold rests on a synthetic file where the recognizer cuts most hand-overs anyway. Measure on AMI-like meetings.
- Overlapped text is not attributed per speaker (one ASR stream); a two-stream or separation model would be needed.
- The offline run after Stop can renumber speakers; carrying the live numbers into it (the matcher keeps names, not numbers) is not done.
- A sentence finalized after the next feed: with no new text for a long time the last sentence of a settled turn stays a draft (visible, translated) until the next change or Stop.
- Phones: not offered, not measured. History's own translation by turns: no change needed.
