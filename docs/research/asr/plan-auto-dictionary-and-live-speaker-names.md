# Plan: a self-filling dictionary for recognition, and naming speakers in the live window

Status 2026-12-16: a plan, nothing of it is in the app. Two independent parts.

## Part A. A dictionary that fills itself (term bias)

### What exists

`docs/research/asr/nemotron-context-biasing.md` (this folder) describes the term bias that was built for Nemotron on the branch
`feat/asr-context-biasing` and measured on 2026-11-13: a character trie over the terms, a score bonus (start 1.0, continue 3.0 nats)
added to the joint score of a vocabulary piece that begins or continues a term, no extra network run (RTF unchanged).

Measured (CV17 en, 250 clips, Nemotron INT4):

| Dictionary | WER change |
|---|---|
| every rare word that is actually spoken in the clips | -0.67 pp |
| words that are not spoken | 0.00 pp (no harm) |
| bigger bonuses | worse: unspoken terms get inserted |

The code was NOT merged. It was not kept in git either; a copy of the uncommitted work is in
`F:\nemotron-speech\archive\asr-context-biasing-uncommitted-20261216\` on the maintainer's machine (patch + new files), and the
measurement document above is in the repository.

### Decisions already taken (maintainer, 2026-12-12)

* Automatic first: a gain must reach users without settings. User involvement (a manual dictionary, learning from corrections) comes
  later.
* The text of the focused window is approved as a source: ON by default, in memory only (never in History, logs or settings), only
  rare words and names, a bounded list, a switch to turn it off.
* Bonuses stay at the measured defaults.

### Why it is not worth building now

The gain is small even with a perfect dictionary (-0.67 pp), and only Nemotron has the hook while the recommended model is
Parakeet Ultra. The work pays off only with all three steps below.

### Steps, in order

1. **Port the hook to Parakeet TDT** (the recommended model; vocabulary 8,193 SentencePiece pieces, the TDT greedy loop in
   `ParakeetTdtRecognizer`). Same trie over characters, the bonus added to the token logits before the argmax, the trie node kept in
   the decoder state (fresh state after a pause = the node is reset). Measure with WerEval `--terms` on CV17 en/ru 250 clips with a
   fixed step (see the run-to-run noise note in the idle-CPU work: compare with `EVAL_FIXED_STEP=1` or several paired runs).
2. **Automatic sources, no settings:**
   * focused-window text (Windows UI Automation / X11 window title and accessible text; macOS later): words that are rare for the
     language (frequency list per language), capitalised names, identifiers; at most a few hundred terms, refreshed when the focused
     window changes;
   * History: names of people in the voice library and speaker names, words the user typed into the transcript editor.
   Each source is a provider of terms; the recognizer gets the union through a live update (no reload).
3. **Measure on realistic material before turning it on:** a set of clips where the window text really contains the spoken terms
   (meeting notes, code review, a document being dictated), plus a set where it does not (no harm). Default ON only when the first
   set improves and the second does not get worse beyond noise.
4. Later, by the maintainer's word: a manual dictionary in Settings, learning from corrections in History, a language model on ONNX
   Runtime (needs corpora, languages and licences; see section 5 of the measurement document).

## Part B. Naming speakers in the live window and remembering their voices

### What exists

* Live speaker labels (`Speakers.LiveLabels`, desktop only): the transcript and the translation are split into turns with a header
  "● Speaker N · mm:ss" (`LiveSpeakerTurnsView`).
* Live names (`LiveVoiceSession` + `LiveVoiceNamer`, through `ILiveSpeakerNames`, keyed by the diarizer CHANNEL): when the voice
  library knows a voice, the header shows the name. After Stop the shown names go into the saved live run (`LiveRunSaver`).
* Naming and remembering exist only in History (`SpeakersSheet`, `VoiceDialogs`, `VoiceService.PrepareEnrol` / `CommitEnrol`, at least
  `VoiceService.MinEnrolSeconds` = 10 s of exclusive speech, duplicate-voice and same-name questions through `SpeakerNaming` /
  `VoiceDuplicates`).

### What the user gets

While recording, a click on a speaker header opens a small panel: a name box and "Remember this voice". The new name shows at once in
every turn of that speaker, in the transcript and in the translation. "Remember" is done when there is enough speech; until then
the panel says how much is still needed.

### Design

1. **Names during the recording.** A user name per channel in the live session (a new `LiveSpeakerNames` layer above the voice
   names: user name > recognised voice > "Speaker N"). It works without the voice library (naming does not need it). The view and the
   translation turns read it through `ILiveSpeakerNames` as they do now. `SpeakerNaming` rules apply (no two speakers with one name;
   a conflict asks through a dialog, shown OUTSIDE any open sheet: nested ContentDialogs fail silently in the Store head, see
   `SpeakersSheet.RunOutside`).
2. **Into the saved recording.** `LiveRunSaver` writes the user names into the live run layer (v1) as the person names; the offline
   follow-up run maps them over by the same overlap rule that `SpeakerDirectory.ApplyRun` uses, so History shows the names.
3. **Remembering the voice.** Two ways, the first one first:
   * after Stop: the remember request is kept with the recording and runs when the offline follow-up run has finished, through the
     existing `PrepareEnrol` / `CommitEnrol` on the saved audio (the same 10 s rule, the same duplicate-voice question, shown as a
     notification on the main screen, not a blocking dialog);
   * during the recording (later, only if the first is too slow for users): from the vectors the live probe already computes
     (`LiveChannelEmbeddingProbe`, one window per second of exclusive speech) once the channel has 10 s; stores vectors only, never
     audio, as the library does today.
   The voice library switch stays the gate (off = the "Remember" item is hidden; naming still works).
4. **Phones:** live labels are not offered there, so neither is this.

### Tests and checks

* Core: name layer precedence, conflict rule, saving into the run, mapping onto the offline run, the deferred enrol (fake embedder
  and audio, as in `VoiceType.Uno.Tests/Voices/`).
* UI through UIA only (never screenshots, never live audio: the DEBUG file-audio hook feeds a file), in a `-Preview` MSIX as well as
  on the Skia desktop head, because dialogs behave differently in the Store head.
* Strings in all 16 interface languages (`python tools/scripts/check-ui-strings.py`).

### Open questions for the maintainer

* Should a name typed live also be offered for the next recordings (a voice the library does not know yet), or only after
  "Remember"?
* Merge two channels that turn out to be one person ("these two are the same speaker") in the live window, or leave that to History?
