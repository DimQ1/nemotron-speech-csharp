# Voice library, phase 2: remembering people by voice (design as built)

Status 2026-12-14, branch `feat/voice-library` (not merged). Follows `speaker-identification-spike.md` (sections 7, 8.2, 8.3, 11) and
`live-diarization-phase1.md` / `live-diarization-phase1b.md`. The model-level work (TitaNet front end, embedder optimisations, INT8,
WebGPU) is in `voice-library-phase2-embedder.md`; this document is the library, the History and Settings UI and the live names.

Maintainer decisions this builds on: the biometric non-goal is lifted; the feature is **opt-in and off by default**, **local only** (never
exported or synced), stores **no audio, only vectors**, and has **"Forget voice"** per person and **"Delete all voices"**. Model: CAM++ zh-en
advanced (28 MB, 192 dimensions), TitaNet as an alternative that is offered only when its folder is installed. Library: 100 people is the
aim, **300 the hard ceiling** (design and tests for L <= 300). A recording has at most 8 speakers.

## 1. What a user sees

| Where | What |
|---|---|
| Settings > History > Voices (shown with the speaker settings) | Switch **Remember voices** (off by default, the consent text is the row's detail), **Names on the live screen**, **Voice model** (the row exists only when a model folder is found; CAM++ default, TitaNet when installed), a status line (`People remembered: N.` plus `Not usable with this model: M.` after a model switch) and **Manage voices...** |
| Voices sheet | every person with their seconds of speech, **Forget voice** per person (asks), **Delete all voices** (asks), **Add again from History** (re-enrolment after a model switch), **Find duplicates** |
| History > Speakers sheet, per speaker | **Remember this voice** (a speaker with a typed name), `Voice remembered`, `Recognised by voice`, or `Maybe Anna?` with **Yes** / **No** (one click confirms and enrols) |
| Duplicate questions | (a) *This sounds like Anna*: same person (merge) / different person / cancel; (b) *Anna is already remembered with a different voice*: same person, add this voice / different person, rename / cancel; (c) a name another speaker of the same recording already has: merge the two speakers / choose another name |
| Live screen (transcript and translation cards, also the overlap header) | `Anna` instead of `Speaker 2` once recognised; `Speaker 2 · Anna?` while it is only a suggestion; unknown voices keep the number |

## 2. Thresholds (spike section 11.5) and the consistency check

`SpeakerThresholdRule` (in `SpeechLib.Diarization`, one per model, carried by `SpeakerModelProfile`):

| | value | source |
|---|---|---|
| accept | `T(L) = 0.48 + 0.06 * log10(max(L, 20))` for a probe of 3 s; 0.558 at 20 people, 0.600 at 100, 0.629 at 300 | section 11.5 item 1 (the ru DEV intercept; en needs 0.02 to 0.04 less on purpose) |
| lower bound of L | **20** | the doc's tables start at L = 20 and section 11.5 says "use 0.58 only up to about 20 people"; below 20 the rule would fall to 0.48 (outside every measured cell), so L is clamped to 20 (this is the maintainer's `max(people, 20)`) |
| suggest | `T(L) - 0.055` | section 11.5 item 2 |
| long probe | +0.015 at 5 s or more, linear from 0 at 3 s | section 11.5 item 1, **not evaluated** (the doc says so); a probe over 8 s is capped at 8 s because 10 s and longer probes were not measured (11.6) |
| minimum speech | 3 s of the speaker's exclusive speech to be named, 2 s to be suggested | section 7 |
| duplicate voice | centroid against centroid at or above **0.60** | section 7 / 5.5 |
| same name, different voice | centroid against centroid below **0.45** | section 7, derived, not measured |

Margin rule: not built (maintainer: not needed). s-norm: not built. "Recent people first": **not built** (needs a recency notion the library does
not keep; it would be one more tier behind the same rule).

**Are 0.60 and 0.45 consistent with section 11?** They are a different comparison. Section 11 measures a 2 to 5 s probe against a centroid
(accept 0.56 to 0.63 for L = 20 to 300, because every added person adds a chance for a stranger to score high). The duplicate
check compares two **centroids built from at least 10 s each**, which are much less noisy: section 5.5 measured same-person centroids of 15 s at
the 1st percentile 0.728 (ru), different people at the 99th 0.483, 99.9th 0.550, max 0.595 (78 people, about 3000 pairs); en one-clip vectors 0.395 and
max 0.631 over 293 people (43 000 pairs). So 0.60 sits above the ru different-people maximum and below its same-person 1st percentile, and it does **not**
have to grow like the accept threshold: it is asked once per enrolment against L other people, not 1 + L(L-1)/2 pairs. The honest caveats:
with 300 people and one-clip vectors a false "sounds like Anna" question must be expected now and then (en max 0.631 > 0.60), which is why it is only
a question and "different person" is remembered (`NotSame` pair); and 0.45 is below the en same-person 1st percentile (0.395 for one-clip vectors), so an
enrolment from a short or odd recording can raise the "different voice" question for the same person; that is also only a question. With enrolments of
10 s and more (what the app requires) the centroids are in the 15 s regime of the ru table.

## 3. Data

`<data root>/voices/library.json` (`VoiceLibrary.FileIn`), schema 1, written atomically (temp file + move), the only writer is `VoiceLibrary`
(thread-safe). It is outside `sessions/`, `chats/` and `jobs/`, so no export, backup or share of a recording can contain it, and
`SpeakerExportOptions` reads names only. Nothing is synced, nothing is logged.

```
{ schema, people: [ { id, name, createdAt, updatedAt,
                      vectors: [ { space, data (base64 float32, unit length), seconds, addedAt, source (recording id) } ] } ],
  notSame: [ [personId, personId] ] }
```

- **Vector space** = `SpeakerModelProfile.Space` = `<model id>@<version>` (`campplus-zh-en-advanced@1`, `titanet-large@1`...). Vectors of
  different spaces are never compared; every vector carries its space. **A model-id mismatch makes the vectors unusable**: the person stays in the
  library with their old vectors (switching back works), `VoiceLibrary.NeedingReenrol(space)` lists them, Settings says
  `Not usable with this model: N` and the Voices sheet offers **Add again from History**.
- **Bounded growth**: at most 12 vectors per person and space; beyond that the two most alike vectors are replaced by their duration-weighted mean
  (`MergeClosest`). The centroid is the duration-weighted mean of a person's vectors in the space (the "multi-clip centroid" that section 11.4d
  measured at +15 points over a single clip). No running average, no learning without the user (enrolment or a confirmed suggestion).
- Person ids are random and never reused (a recording that still links to a forgotten person cannot point at somebody else).
- A corrupt file is moved aside (`library.corrupt-<time>.json`) and the library starts empty; a file with a newer schema is read-only and never
  overwritten; unknown fields round-trip (`JsonExtensionData`). 300 people x 6 vectors load in well under a second (test).
- In the recording manifest (`manifest.speakers`) only back-references live: `person.voiceId` (library person), `person.voiceAuto` (the name came
  from recognition), `voiceSuggestions[]` (recording person, library person, name, score). **No vector is ever stored in a recording.**
  A link counts only while the speaker's name still equals the library name (a renamed speaker is somebody else).

## 4. Enrolment from History

History **keeps the audio** of a recording (Opus 48 kbps by default, WAV on "High"), until the retention (30 days by default) or the storage cap
deletes it; text is never auto-deleted. So the vectors are computed from the stored audio **when the user asks** ("Remember this voice"); the audio is
never copied: `RecordingVoiceAudio` reads pieces (seek + read, or one resampling pass for a non-16 kHz file) into memory for the length of one job.
When the audio is gone the app says so (`Voices.Remember.NoAudio`): the vectors cannot be computed from a recording without audio. (Computing vectors at
recording time was considered and rejected: it would store biometric data for people who were never asked.)

1. The run of the current speaker layer (else the newest run) gives the person's channels (`manifest.speakers.map`; a merged person has several).
2. `VoiceSpeech.ExclusiveRanges`: frames where one of the person's channels is active (0.5, the diarizer's threshold) **and no other channel is**: speech frames
   only, overlap excluded; gaps under 0.2 s bridged, ranges under 0.4 s dropped.
3. `VoiceSpeech.Windows`: 3 s windows over **all** turns (a window may span several turns); with more than 60 s the windows are spread evenly over the
   whole recording (20 windows), so a person is not enrolled from the first minute only.
4. Embed (equal-length windows in one batch), average the unit window vectors, normalise: **one enrolment vector per recording**. At least **10 s** of
   exclusive speech is required, otherwise the dialog says how many seconds there are.
5. Duplicate checks (section 5), then the user's answer, then `CommitEnrol`.

## 5. Duplicate checks (`VoiceDuplicates`, `SpeakerNaming`)

(a) the vector's centroid scores at least 0.60 against **another** person's centroid (pairs the user already called different are skipped): a dialog with
*same person (merge)* / *different person* / cancel. Merge adds the vector to that person and the speaker in the recording takes the library name;
"different person" creates the person and stores the answer (`notSame`), so the question is not asked again.
(b) the name belongs to a library person whose centroid scores below 0.45 against the new vector: *same person, add this voice* / *different person,
rename* (opens the rename dialog) / cancel. (a) and (b) can both apply.
(c) inside **one recording** no two speakers carry the same name: the rename of a speaker (Speakers sheet row or the rename dialog), the merge into a
library name and recognition all check the people of the layer being edited (`SpeakerNaming.FindConflict`; a person who exists only in an earlier run is
not on screen next to the new one). The user can merge the two speakers (the existing Merge) or choose another name.

## 6. Recognition

`VoiceMatcher.Identify`: for each speaker cluster the probe (centroid of up to 30 s of the cluster's exclusive speech after Stop, the last windows live) is scored
against every person with vectors in the model's space with `SpeakerThresholdRule` (L = number of such people). Names are assigned **uniquely** with the
Hungarian method (`HungarianAssignment`, clusters x candidate people, weight = score minus the suggest threshold, only eligible pairs), so two
speakers of one recording never get the same name and the best total wins, not whoever is asked first. States: **Named** (>= accept and >= 3 s),
**Suggested** (>= suggest and >= 2 s), **Unknown**. Names already used in the recording are not offered again. 8 clusters x 300 people run in a few ms.

- **After Stop**: the offline `r2` job (`DiarizeJob`) calls `VoiceService.IdentifyRun` once the layer is built, on the unnamed speakers only (a name the user
  typed is never touched). Named: `person.name`, `voiceId`, `voiceAuto`; Suggested: an entry in `voiceSuggestions`.
- **Confirming a suggestion** (**Yes**): rule (c) is checked, the speaker takes the name, and when the audio is still there and holds 10 s the confirmed voice
  joins the person's vectors (bounded). **No** removes the suggestion.
- **Live** (`LiveVoiceNamer`, fed by the live embedding probe, CPU, 1 thread, one 3 s window of each speaking channel per second): per channel the last 6 window
  vectors and the distinct speech seconds (capped at 8 s). A name needs 2 agreeing evaluations and 3 s; it is sticky and dropped after 3 consecutive
  evaluations below the same-name threshold; another person must win 2 evaluations to replace it; held names are excluded when the other channels are matched.
  The view reads `ILiveSpeakerNames` through `LiveSpeakerNames.Current` keyed by **channel** (stable, unlike the arrival number).
- **Same name across the live run and the offline run** (the open issue of phase 1b). After Stop the names the screen showed are written into the live run (r1,
  `ApplyLiveNames`). The offline run r2 carries names over with `SpeakerMatcher` by shared speech time (not numbers). When that matcher cannot link a person (under 60 % shared
  speech) the voice recognition of r2 finds the same library person again; instead of creating a second "Anna" it gives the channel to the **earlier
  person** who already has that library link (`AdoptEarlierPerson`): same name, same number, same colour in both runs, the fresh "Speaker N" is dropped
  (test `IdentifyRun_ShouldKeepTheSameNameAndPersonWhenTheOfflineRunCouldNotCarryThePersonOver`). If the voices do not match, a speaker whose name came from the
  live run keeps it through the carry-over as before.

## 7. Integration points for the live-labels code (kept minimal)

| File | Change |
|---|---|
| `Presentation/Controls/LiveSpeakerTurnsView.cs` (used by the transcript **and** the translation card) | the header text asks `LiveSpeakerNames.Label(channel)` (one `SpeakerName(channel, number)` local function, also for both names of an overlap header); the view re-draws when the namer's `Version` moves |
| `Presentation/MainViewModel.LiveSpeakers.cs` | `BeginLiveSpeakers`: `LiveVoiceSession.TryStart(...)` supplies the probe; `FinishLiveSpeakersAsync`: `_liveVoices?.SaveInto(recordingId, run.RunId)` after the run is saved |
| `Services/History/Speakers/Live/LiveChannelEmbeddingProbe.cs` | event `Embedded(channel, embedding, freshSeconds)` and the count of new exclusive speech per round |
| `Services/Jobs/SpeakerJobExecutors.cs`, `JobsServiceCollectionExtensions.cs` | `DiarizeJob` calls `VoiceService.IdentifyRun` after the layer; DI registrations (`VoiceLibrary`, `IVoiceEmbedderFactory`, `VoiceService`) |

Everything else is new files under `VoiceType.Uno.Core/Services/Voices/` and `Presentation/History/VoiceDialogs.cs`.

## 8. Compute of speaker detection and voices (CPU / Automatic / Graphics card)

Settings > History > Speakers has a row **Compute for speakers and voices** (stored `History.Speakers.Compute`: `cpu` default, `auto`, `webgpu`; names through
`SettingsText.SpeakerComputeOptions`, 16 languages in `SpeakerCompute.json`). It follows the ASR compute row: applied at once, or **held until Stop while a recording
runs** (`DeferredSettingsApplier`: the speaker compute is part of its heavy values, `PendingSpeakerCompute`, the "waits for Stop" caption). The row exists only on a desktop head
(never Android or iOS) where the WebGPU plugin lists a **discrete** adapter (`SpeakerComputeSupport`, cached); elsewhere the stored value is ignored and the processor is used
(`SpeakerSettings.EffectiveCompute(isPhone)`). One status line under the row (`SpeakerComputeReport.Line`) says what ran where, in the interface language: `Running on the graphics card:
speaker detection (NVIDIA ...)` or `Running on the processor: <reason>`; the reason codes (`SpeakerComputeReason`: no discrete adapter, graphics card in use, failed, crash marker, model missing,
phone) are mapped from the library's one-line reasons (`SpeakerComputeReport.ReasonOf`, unit-tested with the real strings).

What the value does: `OnnxDiarizerFactory` (offline job **and** live stage) and `VoiceEmbedderFactory` (enrolment, recognition after Stop, live probe) pass it to
`DiarizationModelOptions.ExecutionProvider` / `SpeakerEmbedderOptions.ExecutionProvider`; the diarizer additionally gets the fp32 folder WebGPU needs
(`DiarizationModelLocator.Choose`, `WebGpuModelFolder`) and falls back to the INT8 graph on the CPU, with the reason, when it is not installed (399 MB, `nemotron-3-diarization-onnx-fp32`).
`auto` = for the diarizer the same request as `webgpu` with a quiet refusal; for the voice model the profile's recommendation (CPU for CAM++ and TitaNet-small, WebGPU for TitaNet-large).

The GPU design, its measurements and the default recommendation are in `voice-library-phase2-embedder.md` (sections on the scheduler): in short, all ORT WebGPU sessions of
the process (Nemotron encoder, diarizer, embedder) run behind **one process-wide scheduler** (`WebGpuScheduler`, serialised Run, the ASR encoder first), which was crash-free in
12 of 12 unpaced 5-minute runs and 3 of 3 paced real-time runs while the unsynchronised control crashed 5 of 5 within 3 s; the crash marker, EP_FAIL fallback and "WebGPU closed for the
rest of the process after a failure" rules of AGENTS.md apply to the diarizer and the embedder too.

## 9. Verification of the real app (UI Automation)

DEBUG desktop head with the temporary wav-fed microphone patch (`work/paused/phase1-temp`, **not committed**), sandbox data root `F:\nemotron-speech\phase2\sandbox`, models by
junction, files only (no microphone, no speakers, no screenshots). Scripts and logs: `F:\nemotron-speech\phase2\uia\` (`uia-run1.log`). Test audio: `cv_en_01.wav` (4 speakers, 102 s) and
`cv_en_01_shuffled.wav` (the same voices, the file cut into 8 s pieces in another order). Parakeet INT4, CAM++, INT8 diarizer, live labels on.

| Step | Result |
|---|---|
| Settings > History > Voices | group present; **Remember voices** off by default; switch on through UIA; `Manage voices...` enabled; model row present; status `People remembered: 0.` |
| Recording 1 (cv_en_01.wav, 108 s real time) | live headers `Speaker 1..4`; after Stop runs `r1:live`, `r2:job`, 4 people, same people in both runs |
| Name in History | `Anna` (30 s), `Mark` (26 s), `Eve` (12 s) typed in the Speakers sheet; a fourth speaker with 6 s |
| Rule (c) | renaming Speaker 4 to `anna` opens *Anna is already in this recording* with **Merge with Anna** / **Choose another name** |
| Remember this voice | library: Anna 1 vector 30 s, Mark 26.5 s, Eve 12 s; rows show `Voice remembered`; enrolment from a speaker with under 10 s (here the fourth, 6 s) was **not tried in the UI** (unit test `PrepareEnrol_ShouldSayWhenNoModelOrNoAudioOrTooLittleSpeech`) |
| Recording 2 (shuffled file) | **live headers show `Mark`, `Anna`, `Eve`** from about 24 s to 36 s of audio (`Speaker 1`/`Speaker 3` while unknown); after Stop `r1:live`, `r2:job` with the same people; the three people are `voiceAuto` named by the library, the unknown speaker stays `Speaker N`; rows show `Recognised by voice` |
| Duplicate (a) | `Eve` typed for Anna's voice: dialog *This sounds like Anna* (Same person (Anna) / Different person / Cancel); "Different person" then raises (b) *Eve is already remembered with a different voice* (Same person, add this voice / Different person, rename / Cancel) |
| Merge answer | `Mark` renamed `Marcus` + Remember: *This sounds like Mark*, **Same person (Mark)** gave the speaker the name `Mark` back and Mark's library vectors 1 to 2 |
| Suggestion | a `Maybe Anna?` suggestion with **Yes, it is Anna** / **No, it is not Anna**: Yes named the speaker and consumed the suggestion, No removed it (suggestions were injected into the manifests while the app was closed; the recognition that produces them is covered by unit tests) |
| Forget / Delete all | Voices sheet: Find duplicates says `No two people have alike voices.`; **Forget the voice of Eve** asks, then 3 to 2 people, the recording's link to Eve is gone, typed names stay; **Delete all voices** asks (`All 2 remembered voices ...`), the file and the `voices/` folder are gone, voice links removed, names given by recognition removed (`Speaker N` again) |
| Real mouse click regression (d2b5518) | **not verified**: see section 11 |

