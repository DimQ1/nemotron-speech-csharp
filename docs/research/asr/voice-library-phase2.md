# Voice library, phase 2: remembering people by voice (design as built)

> Changed since (2026-12-24, [redimnet2-voices.md](redimnet2-voices.md)): ReDimNet2+ is the default model (ReDimNet2 b3 on a phone), the library has no limit on people, unfamiliar
> speakers keep permanent numbers, and live checks are spaced by the state of the name. Numbers about 300 people below are from the first version.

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
| duplicate voice | centroid against centroid at or above **0.59** (centroids of 10 s and more; 0.54 for one clip) | section 12.8 (**was 0.60** in the first version of this document, section 7 / 5.5: see section 12.3 below) |
| same name, different voice | centroid against centroid below **0.482** (= the measured 0.582 for enrolments of 10 s and more minus a 0.10 cross-session margin; 0.235 for one clip) | section 12.8 (**was 0.45**, derived, not measured: see section 12.3 below) |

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

(a) the vector's centroid scores at least 0.59 (0.60 in the first version, see section 12.3) against **another** person's centroid (pairs the user already called different are skipped): a dialog with
*same person (merge)* / *different person* / cancel. Merge adds the vector to that person and the speaker in the recording takes the library name;
"different person" creates the person and stores the answer (`notSame`), so the question is not asked again.
(b) the name belongs to a library person whose centroid scores below 0.482 (0.45 in the first version, see section 12.3) against the new vector: *same person, add this voice* / *different person,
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

| GPU in the real app (section 8) | Compute = Graphics card, Parakeet INT4 on the CPU, live labels + voice names, 108 s real time: the compute row is shown (discrete adapter found), enrolment through the GPU embedder works (about 8 s with model load), live names `Mark` / `Anna` appear, runs `r1:live` and `r2:job` both record `executionProvider WebGpu`, the status line reads `Running on the graphics card: speaker detection, voice recognition (NVIDIA GeForce RTX 5070 Ti Laptop GPU).`, no crash marker left, exit code 0; the CPU run of the same file gives the same names and the line `Running on the processor.` |
| **ASR and speakers all on WebGPU in the real app** | Nemotron INT4 ASR `webgpu:hp` + diarizer + embedder on WebGPU, one process, 108 s real time: no crash, same names live and after Stop; **process CPU 0.33 cores** (34 s over 104 s) against **1.8 cores** (188 s over 104 s) with Nemotron and the speaker models on the CPU, and about 5.5 cores with Parakeet on the CPU (ASR-dominated, the 0.3 core of the diarizer is inside the noise there) |

## 10. Optimisation and GPU: tables and recommendation

Full tables, methods and caveats are in `voice-library-phase2-embedder.md` (measured on this machine, Intel Core Ultra 7 255HX + RTX 5070 Ti Laptop, ONNX Runtime 1.30, WebGPU plugin
0.4.0, **shared with other agents during the runs**, so read ratios). The numbers that decide:

**Embedder on the CPU** (CAM++, 3 s window, 1 thread unless said): fbank 1.9 to 1.1 ms with a float real FFT (1 to 3 % of the embedding, vectors identical, cosine 1.00000000);
threads 1 / 2 / 4: 42 / 33 / 26 ms p25 with 47 / 58 / 63 ms of CPU time; batching equal windows helps only with 4 threads (-22 % per window); windows under 0.5 s return null before any work.
**INT8 CAM++ rejected**: dynamic INT8 is not faster in ORT 1.30 (44 against 35 ms), cosine to fp32 0.946, EER 4.17 / 0.85 (ru / en) against 3.75 / 1.13, minDCF 0.248 / 0.095 against 0.222 / 0.075; static INT8 is broken (cosine 0.32 / 0.78). The section 11 cells at L = 100 / 300 were not run (nothing to gain).
**TitaNet** works in C# (NeMo mel port, cosine 1.0000000 to the Python reference on 9 clips, both sizes).

**Embedder on WebGPU** (p25 ms for 1 / 3 / 5 s; CPU 1 thread): CAM++ 17 / 37 / 70 on the CPU, 19 / 19.5 / 19.8 on WebGPU (flat, no gain for single windows; a batch of 8 windows 49 ms against 123 ms on 4 CPU threads);
TitaNet-small 19 / 37 / 59 against 7.3 / 8.0 / 8.8; TitaNet-large 40 / 164 / 274 against 8.4 / 10.1 / 12.5 (16x faster, 25x less CPU time).
**Diarizer on WebGPU** (fp32 graph): RTF 0.035 and 0.03 cores against 0.11 and 0.35 cores for INT8 on the CPU; the same turns (22/22/22, 26/26/26, 27/27/27 on three files, WebGPU identical to fp32 CPU at 10 ms resolution, scored DER not run).

**One process, three WebGPU users** (the maintainer's question): the old crashes are concurrent calls into the plugin's one shared Dawn context, not the number of sessions. `WebGpuScheduler` serialises every session creation, warm-up and Run behind one lock, the ASR encoder first:

| variant | runs | crashes | hangs |
|---|---|---|---|
| no synchronisation (control), unpaced 305 s | 5 | 5 (0xC0000409 x4, 0xC0000374 x1, after 2 to 3 s) | 0 |
| **serialised**, unpaced, created together, 305 s | 12 | 0 | 0 |
| serialised, diarizer + embedder created 6 s after the ASR (the live case), 204 s | 6 | 0 | 0 |
| serialised, paced 1x (102 / 204 s), together or 8 s late, helpers-only, ASR-CPU variants | 11 | 0 | 0 |
| two processes (ASR | diarizer + embedder), paced | 3 | 0 | 0 |

| paced 1x | ASR alone on WebGPU | all three, one process | helpers on the CPU (old rule) | two processes |
|---|---|---|---|---|
| ASR worst lag | 0.11 s | 0.07 to 0.32 s | 0.16 s | 0.07 to 0.08 s |
| diarizer feed p95 | | 28 to 33 ms | 123 ms (CPU INT8) | 28 ms |
| embedding p50 / p95 | | 22 to 28 / 52 to 67 ms | 46 / 57 ms | 22 / 45 to 50 ms |
| process CPU, cores per audio s | 0.13 | **0.17 to 0.22** | 0.56 | 0.16 |
| peak working set | 498 MB | 573 to 712 MB | 747 MB | 1070 MB (two processes) |

**Chosen: variant 1, serialised sharing in one process** (stable, one model load, one memory footprint, a lock). Two processes (prototype `tools/WebGpuShare host|worker`: startup 2 s,
IPC p50 0.13 ms, host 0.5 s CPU and 43 MB per 102 s, a killed worker is noticed in 0.1 s and the host keeps going) isolate a native plugin crash from the recording but double the memory and need a worker exe in every package;
it stays the plan B if serialised sharing ever crashes on another GPU or driver. MSIX / Linux / macOS feasibility of the worker is reasoned, not tried. The crash marker, the EP_FAIL fallback and the "WebGPU closed for the rest of the process after a failure" rule apply to all three users.

**Live pipeline on the CPU** (ASR + live labels + CAM++ window per second, phase 1 method): embedder busy time 0.053 to 0.063 s per audio second (phase 1: 0.056 to 0.070): the optimised embedder does not change the live cost (ASR alone 5.49 / 5.27 cores, + diarizer 6.12 / 6.08, + CAM++ 5.40 / 6.14; phase 1 A / B: 5.47 / 5.72, 6.20 / 5.57, 6.45 / 5.52; run-to-run spread of the ASR alone is larger than the embedder).

**Recommendation**

| component | default now | recommended | why |
|---|---|---|---|
| speaker compute setting | `cpu` | keep `cpu` as the stored default; offer `auto`, and flip the default to `auto` after one more GPU/driver has run the serialised sharing | all evidence is one GPU, plugin 0.4.0, ORT 1.30: 21 runs, 0 crashes is strong but not a proof |
| diarizer with `auto` / `webgpu` | INT8 CPU | fp32 on WebGPU when the 399 MB graph is installed and a discrete card exists; otherwise INT8 CPU, quietly | 0.03 against 0.35 cores, same turns |
| CAM++ and TitaNet-small | CPU | CPU even under `auto` | no gain on the GPU for single windows; the GPU only helps batches (History enrolment) |
| TitaNet-large | CPU | WebGPU under `auto` | 16x faster |
| INT8 CAM++ | - | rejected | not faster, worse EER |

## 11. Open, unmeasured, not done

- **Real mouse click regression (fix d2b5518: Record and Stop after leaving Settings) was NOT run.** The console session was locked (`LogonUI` running, `quser` idle time over 9 minutes); UI Automation `Invoke` works in a locked session, but `SetCursorPos` + `mouse_event` reach nothing (the cursor moved, even `Open menu` did not react, with and without the Settings round trip). Needs a run at an unlocked desktop (`F:\nemotron-speech\phase2\uia\s6_clicks.ps1`, `UIA_SMALL=1`).
- ~~TitaNet thresholds are placeholders~~ replaced by the measured rules of spike sections 12.8 and 13.6 (see section 12 below; `IsMeasured` is true for all four models, the UI still says so only for a model nobody measured). TitaNet-small and -large in the real app were not run (no `titanet-*-onnx` folder in the app's model root); the hybrid was.
- Cross-session / cross-device identification is still unmeasurable with Common Voice (spike 9): all accept rates are upper bounds. Probes longer than 8 s (the offline run uses up to 30 s of speech, capped at 8 s for the threshold) and the +0.015 long-probe bonus are **not evaluated**.
- "Recent people first" tier, margin rule, s-norm: not built (as decided). Libraries above 300 people are not tested (the design ceiling); 300 people load and match in tests in well under a second.
- CAM++ and the hybrid are in the app catalog and download on their own (section 13); TitaNet-small and -large have no catalog entry (found only when their folder is in `<models root>/diarization/`).
- Phones: the voice library is not offered on Android differently from the History speaker features (live names need live labels, which are desktop-only); no device test. The GPU compute row is never offered on Android or iOS.
- Voice enrolment needs the recording's audio: after the retention (30 days) or the storage cap deletes it, only the vectors already in the library remain; "Add again from History" reports the recordings without audio.
- A scored DER of the GPU diarizer; the MSIX worker; other GPU vendors (the Intel iGPU is refused by design).
- Enrolment from a speaker with under 10 s of speech was verified by unit tests, not through the UI.
- A "maybe X?" suggestion produced by the real recognition was verified by unit tests; the UIA run injected the suggestion into the manifest to test Yes and No (all three recognised speakers were above the accept threshold on the same-voice test file).

## 12. The hybrid profile (CAM++ + TitaNet-small) and measured thresholds for every model

Branch `feat/voice-hybrid-profile` (from master 0cb4c12 = voice library + spike sections 12 and 13). Inputs read, not re-measured: `speaker-identification-spike.md` sections 12 (TitaNet vs CAM++) and 13 (the hybrid),
the model folder `F:\nemotron-speech\speaker-id\hybrid\campp-titanet-s-hybrid-onnx\` (`model.onnx` 57.6 MB, sha256 `a154b1d7...`, README, NOTICE.md, licences, `profile.json`, `speaker_model.json`, `reference/`).

### 12.1 What was built

| Piece | Where |
|---|---|
| `SpeakerFeatureKind.Waveform` (no C# front end: the graph takes `waveform` float32 `[1, N]`, 16 kHz, samples in [-1, 1]; both front ends are inside) | `SpeechLib.Diarization/Embedding/SpeakerEmbeddingModel.cs`; `speaker_model.json` `"features": "waveform"` (or `raw`) |
| Profile `campp-titanet-s-hybrid` @ 1 (own vector space `campp-titanet-s-hybrid@1`, 384 dimensions; also found by the id the folder declares, `campplus-zh-en-adv+titanet-small-hybrid-v1`), `RecommendedProvider = cpu` | `SpeakerModelProfile.cs` (`SpeakerModelProfiles.Hybrid`) |
| Discovery: folder `campp-titanet-s-hybrid-onnx` under `<models root>/diarization/`, the same locator as CAM++ and TitaNet (`FindAll` lists CAM++, the hybrid, TitaNet-large, TitaNet-small) | `SpeakerEmbeddingModelLocator.HybridFolderName`; a known folder implies its front end and size even without `speaker_model.json` |
| Engine: the embedding is read **by name** (`embedding`, then `embs`, a single output whatever its name; several outputs without a known name are refused, never `Keys.First()`: TitaNet's first output is `logits`); **batch 1 only** (a list of windows is run one by one, `EmbedBatch` never feeds `[k, N]`) | `OnnxSpeakerEmbeddingEngine.OutputName`, `RunCore` |
| Threshold rule per model, all `IsMeasured = true` (section 12.2); `TitaNetPlaceholder` is gone; `SpeakerThresholdRule.Unmeasured` remains for an unknown folder | `SpeakerThresholdRule` |
| Settings: the model choice (Settings > History > Voices > Voice model) lists the hybrid when its folder exists, with one sentence under it (`Voices.Model.*.Note`, 16 languages): hybrid = "More accurate: names more speakers correctly than CAM++ in every test. Two models in one file (58 MB), about 2x the CPU of CAM++." **CAM++ stays the default**; the hybrid is chosen explicitly (`Voices.ModelId = campp-titanet-s-hybrid`); the maintainer decides when it becomes the default | `VoiceUi.ModelNote/ModelDetail`, `HistorySettingsPage` |
| Compute: `RecommendedProvider = cpu`, so `auto` keeps the hybrid on the CPU (700 ms on WebGPU against 65 to 76 ms on the CPU, spike 13.5); an explicit `webgpu` still tries it through the guarded path | profile |
| Switching models keeps the old vectors (each vector carries its space) and shows `Not usable with this model: N` and "Add again from History" (section 3) | unchanged, tested |

### 12.2 Thresholds (3 s probes of exclusive speech; spike 12.8 and 13.6; accept `T(L) = a + b log10(max(L, 20))`)

| model | a | b | suggest | T at L = 20 / 50 / 100 / 300 | duplicate voice, centroids of 10 s and more / one clip | same name, different voice: measured, 10 s and more / one clip |
|---|---|---|---|---|---|---|
| CAM++ (default) | 0.48 | 0.060 | T - 0.055 | 0.558 / 0.582 / 0.600 / 0.629 | 0.59 / 0.54 | 0.582 / 0.335 |
| **CAM++ + TitaNet-small (hybrid)** | 0.455 | 0.062 | T - 0.050 | 0.536 / 0.560 / 0.579 / 0.609 | 0.57 / 0.50 | 0.575 / 0.379 |
| TitaNet-small | 0.47 | 0.066 | T - 0.055 | 0.556 / 0.582 / 0.602 / 0.633 | 0.58 / 0.51 | 0.521 / 0.388 |
| TitaNet-large | 0.45 | 0.065 | T - 0.055 | 0.535 / 0.560 / 0.580 / 0.611 | 0.56 / 0.48 | 0.498 / 0.293 |

(Unit tests reproduce every cell: `Unit_HybridProfileTests`.) What these give on TEST people (spike 12.8): 3 s, L = 100, right names / strangers named, hybrid en 93.7 % / 0.21 %, ru with one enrolment clip 88.9 % / 1.20 %; CAM++ 90.4 % / 0.37 % and 83.9 % / 1.37 %;
10 dB noise hybrid 73.4 / 65.2 % against CAM++ 73.5 / 59.5 %; the hybrid has more right names than CAM++ in all 48 cells of the study (+0.4 to +12.0 points, median +4.7). TitaNet-large is worse than CAM++ in 47 of 48 cells (spike 12.1). **Caveat for every number: Common Voice has one session per speaker,** so
accept rates and the same-person scores are upper bounds; whether the hybrid's gain survives a change of room and microphone is unknown (spike 12.9).

### 12.3 Reconciliation with the first version of this document (0.60 and 0.45)

- **Duplicate voice: 0.60 became 0.59 (CAM++).** The first version took 0.60 from section 5.5 (15 s centroids: 100 % of same-person pairs caught, 0.00 % of different people flagged on 78 ru people, max different 0.595). Section 12.8 measured the threshold properly on the large library: the smallest 0.01 step that flags at most 0.1 % of different-person pairs on DEV is 0.59 (ru, centroid of 3 clips) and
  0.54 for one clip; on TEST 99.0 % of duplicates are caught and 0.11 % of different people flagged. The study itself says "the old value stays valid"; the difference is one resolution step, and the measured value is used now. The app enrols from at least 10 s, so the long values apply; a centroid made from less speech (cannot happen through the UI, `PrepareEnrol` demands 10 s) would get the one-clip value
  (`SpeakerThresholdRule.Duplicate(seconds)`, the shorter of the two centroids' speech decides).
- **Same name, different voice: 0.45 became 0.482 (CAM++) for long enrolments, 0.235 for one clip.** 0.45 was "derived, not measured". Section 12.8 measured the first percentile of same-person scores for a 3 s probe against the enrolment: **0.582** (10 s and more; a correct assignment falls below it in 1.8 % of the cases, a random other person in 100 %) and **0.335** for one clip. The app does not use these numbers raw:
  the study says "suggested for real use: minus 0.10" (same-session Common Voice scores are higher than real cross-session ones; with a 0.10 margin a wrong person still raises the question in 95 to 99 %, a correct assignment about 1 %, the real cross-session rate is unmeasured), so the question is asked below the measured value minus `SameNameMargin` = 0.10:
  CAM++ 0.482 (close to the old 0.45: the old value was in the right place for a long enrolment), hybrid 0.475, TitaNet-small 0.421, TitaNet-large 0.398; one clip 0.235 / 0.279 / 0.288 / 0.193. Both the measured value and the margin are stored in the rule (`SameNameThreshold`, `SameNameMargin`, `SameName(seconds)`).
- The live namer drops a held name after three rounds below the same-name question threshold for a long enrolment (0.482 for CAM++).
- Accept, suggest, the 3 s / 2 s speech minimums and the +0.015 bonus for 5 s probes are unchanged for CAM++ (section 2); the other models use the same minimums and bonus (**the +0.015 is not evaluated for any model**).

### 12.4 Parity of the C# embedder with the hybrid's reference

`E2E_HybridEmbedderTests` (skipped without the model: `SPEECHLIB_HYBRID_MODEL` or `campp-titanet-s-hybrid-onnx` under `<models>/diarization`), six reference clips committed under `tests/.../Data/hybrid/` (1, 3, 3, 5, 5 s and a -20 dB clip) against `hybrid_expected.json`
(the fused vector of the SEPARATE Python pipelines): **cosine 1.00000000 / 0.99999994 (3s_ru_0, worst), max absolute difference 1.7e-6 (1s_ru_0) to 5.3e-7**; the test demands cosine >= 0.99999 and 1e-4. Also tested: the output is read by name, `EmbedBatch` equals single runs, and the dot product of two outputs equals the mean of the two models' cosines (README claim) to 1e-4.
No-model tests: the waveform engine on a hand-made two-output ONNX graph (`logits` first, `embedding` second: the unit vector must come from `embedding`; batch of 3 = 3 runs of batch 1).

### 12.5 Live cost, CAM++ against the hybrid (phase 1 method)

`SpeakerIdBench combined` (production embedder, `--embed-folder`, CPU, 1 thread), the 101.8 s Russian 4-speaker file, Parakeet INT4 + `StreamingDiarizer` (`ncpp_v3_streaming`, 4 threads, spinning off) + one 3 s window per second, audio at real-time pace, files only,
the lock held, other processes' CPU about 0. Two repeats each (log `F:\nemotron-speech\phase3\live.log`):

| | repeat 1 | repeat 2 |
|---|---|---|
| ASR + diarizer, cores of audio (process CPU) | 5.14 | 5.11 |
| + CAM++: cores / embedder busy s per audio s / per embedding | 5.07 / 0.046 / 46.5 ms | 5.21 / 0.049 / 49.4 ms |
| + **hybrid**: cores / embedder busy s per audio s / per embedding | 5.21 / **0.097** / **98.1 ms** | 5.17 / **0.102** / **102.6 ms** |

The embedder alone costs **2.1 times** as much as CAM++ (0.046 to 0.049 against 0.097 to 0.102 busy seconds per audio second; 98 to 103 ms against 47 to 49 ms per 3 s window), as the study says (65 to 76 ms against 34 ms on an idle core). Nothing falls behind (end lag 0.0 s in every run).
The whole-process figure (cores) differs by 0.0 to 0.14 between the configurations, **inside the run-to-run spread of the ASR** (5.07 to 5.21 with the same pipeline), so the hybrid's extra 0.05 s per audio second (about 0.05 core) cannot be separated from the noise at this level: report the embedder busy time, not the total.

### 12.6 UI Automation of the real app with the hybrid

Same setup as section 9 (DEBUG head, temporary wav-source patch **not committed and reverted**, sandbox data root `F:\nemotron-speech\phase2\sandbox`, hybrid folder **copied into the sandbox models root only**; Parakeet INT4, live labels, voices on, `Voices.ModelId = campp-titanet-s-hybrid`, compute cpu). Script `F:\nemotron-speech\phase2\uia\s8_hybrid.ps1`.

| Step | Result |
|---|---|
| Recording 1 (`cv_en_01.wav`, 108 s) | `r1:live` + `r2:job` |
| Name and remember | `Anna` (30 s), `Mark` (26.5 s), `Eve` (12 s) typed, **Remember this voice** for all three: `library.json` holds each with one vector of space `campp-titanet-s-hybrid@1`, 384 floats (2048 base64 characters) |
| Recording 2 (the shuffled file, same voices) | **live headers `Mark` (from about 10 s), `Anna`, `Eve`**, unknown voices `Speaker 1` / `Speaker 3`; after Stop the three people are named by voice (`voiceAuto`) with their library links, the fourth is left alone |
| Model switch | the picker lists `3D-Speaker CAM++ (zh-en)` and `CAM++ + TitaNet-small`; under the hybrid the line says `More accurate: ... about 2x the CPU of CAM++.`; choosing CAM++ shows `The default: small (28 MB) and fast.`, `People remembered: 0. Not usable with this model: 3.` and the hint to add them again, the voices sheet still lists Anna / Eve / Mark with their seconds; choosing the hybrid again restores `People remembered: 3.`; `settings.json` ModelId follows; the library file is unchanged (nothing deleted) |

Not repeated: the duplicate dialogs, Forget and Delete all (model independent, section 9), no real mouse clicks (the console session was locked, section 11).

### 12.7 Not verified here

- Whether the hybrid beats CAM++ across sessions, rooms and microphones (Common Voice has one session per person), and the +0.015 bonus for 5 s probes (not evaluated for any model); the same-name margin of 0.10 is the study's suggestion, its real cross-session effect is unmeasured.
- TitaNet-small and -large in the real app and in C# parity on the clips of the study (TitaNet-small and -large parity from the earlier phase only); the hybrid on WebGPU (measured by the study as about 10 times slower; not retried).
- Resident memory of the hybrid session; phones; the hybrid on Android/iOS/macOS/Linux heads (only the Windows desktop head was run).
- The hybrid on the other heads is unverified (see section 13.5 for the download and the notices screen).

## 13. Download in the app (catalog, automatic fetch, notices screen)

Branch `feat/voice-models-catalog`. The two voice models are fetched by the app itself, like the diarizer; nothing has to be copied by hand any more (a hand-copied folder still works and counts as installed).

### 13.1 Catalog and checks

`VoiceType.Uno.Core/Services/Voices/VoiceModelCatalog.cs` (the repo ids live in `VoiceModelRepos`, nowhere else):

| model | repo | `model.onnx` | SHA-256 |
|---|---|---|---|
| CAM++ zh-en (default) | `DimQ1/campplus-zh-en-advanced-onnx` | 28,281,165 bytes | `53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b` (the sherpa-onnx file, unchanged) |
| CAM++ + TitaNet-small hybrid | `DimQ1/speaker-embedding-hybrid-onnx` | 57,585,403 bytes | `00918e3505c3e2c5b08db55d516aaf2ac296caf5f51ad5466e1a42a281228146` |

The hybrid repo carries no product name of a third party; the local folder (`campp-titanet-s-hybrid-onnx`) and the profile id (`campp-titanet-s-hybrid`) did not change, they are already in users' settings.
The sha above is the rebuild with the corrected `description` property inside the graph (it no longer names a licence for TitaNet-small; `tools/SpeakerIdBench/build_hybrid.py`);
the old file `a154b1d7...` is superseded. Parity of the new file: Python `verify_hybrid.py` fused max abs 5.5e-7, C# `E2E_HybridEmbedderTests` cosine >= 0.99999994 on all six reference clips.

`VoiceModelService` (over the shared `ModelDownloadManager`, no second downloader): the repo's root files and `licenses/` are downloaded (`ModelDownloadRequest.FileFilter`, never `reference/`) into
`diarization/<folder>.partial` (resumable); `AfterDownload` requires every file of `RequiredFiles` (CAM++: `NOTICE.md`, `LICENSE`; hybrid: `NOTICE.md`, `speaker_model.json`, `licenses/LICENSE-3D-Speaker-Apache-2.0.txt`,
`licenses/LICENSE-NeMo-Apache-2.0.txt`), checks size and SHA-256 of `model.onnx` (a bad file is deleted from the staging folder so the retry fetches it again), validates it with `SpeakerEmbeddingModelLocator`, and only then
moves the folder to `diarization/<folder>` in one step. A folder the locator finds is therefore always complete and checked.

### 13.2 Automatic download

`SpeakerModelAutoDownloader` (Core `Services/Speakers/`), started in `App.OnLaunched`: 20 s after start, then after 5 min, 30 min, 2 h and every 6 h, it starts through the same downloader whatever is missing, not downloading and not declined:
the diarizer INT8, CAM++ and (desktop only) the hybrid. No dialog, no block of startup or recording; progress is the quiet status of the model lists (Models > Speakers, Settings > History > Voices, the Speakers bar of a recording).
A download the app started on its own fails quietly (`LastError` stays empty; the next round tries again); one the user started reports its error.

User choice: deleting a model by hand (Models page "..." menu, Settings > History > Voices "Delete model") writes it into `History.Speakers.DeclinedModels` (`diarization` for the diarizer, the profile id for a voice model);
the automatic fetch skips it until the user presses Download again. Phones (Android, iOS) get the diarizer INT8 and CAM++ (the History speaker detection and "Remember voices" are the features a phone runs, offline); the hybrid needs about
twice the CPU of CAM++ and stays off phones; live labels are not offered on phones, so nothing for them is fetched. Everything lands in `ModelStorageLayout` (the user's models folder), nothing is written elsewhere.
DEBUG builds read `VOICETYPE_HF_BASE_URL` (a local test server instead of huggingface.co); release builds ignore it.

### 13.3 What the user sees

- Settings > History > Voices > Voice model: the choice lists CAM++ and the hybrid (and an installed TitaNet folder); a model that is not on the device says "(not downloaded)". Under it a row shows the status
  ("Downloading... 42% · 12 / 28 MB", "Downloaded · 28.3 MB", "Not downloaded · 57.6 MB") with Download / Cancel / Delete model.
- Models > Speakers: a "Voice models" block with one card per model (size, Recommended, In use / Installed, Download / Cancel / Use, "..." > Delete), same look as the speaker-detection cards.
- Settings > General: "Licences and third-party notices" (below Reset): the models the app can download and run, each with author, licence, source, changes and the credit line; for an installed voice model the `NOTICE.md` that came with it can be shown.
  The texts are one data file, `Core/Services/Notices/ThirdPartyNotices.cs`. Also a "Licences and credits" button under the voice cards.

### 13.4 Tests

`VoiceType.Uno.Tests/Voices/`: `VoiceModelServiceTests` (catalog, install, atomic folder, licence files, wrong checksum / size / missing file, cancel, delete, declined choice, quiet automatic failures, phone list),
`SpeakerModelAutoDownloaderTests` (what a round starts, retries, declined models, a fresh start downloads all three into the models root, settings round trip), `ThirdPartyNoticesTests` (every downloadable voice model has a notice,
no placeholders). `Unit_ModelDownloadManagerTests.FileFilter_SkipsTheFilesItRejects` for the filter.

### 13.5 Not verified

Android, iOS, macOS and Linux heads were not built or run for this change (the new code has no platform-specific part); the repos are not on Hugging Face yet, so the real download was checked against a local test server that serves the same
file lists (13.6).

### 13.6 Real-app check (UI Automation, sandbox)

DEBUG head, `VOICETYPE_DATA_ROOT=F:\nemotron-speech\voice-catalog\sandbox` with its own empty models root, `VOICETYPE_HF_BASE_URL=http://127.0.0.1:8765` (`hubserver.py`, a local stand-in that lists and serves the same file layout the HF repos will have, including a `reference/` folder that must not be fetched). No screenshots, no mouse, no audio.
A fresh start downloaded all three models into the models root within about 30 s with no dialog: `nemotron-3-diarization-onnx-int8`, `campplus-zh-en-advanced-onnx` (`model.onnx`, `LICENSE`, `NOTICE.md`, `README.md`), `campp-titanet-s-hybrid-onnx` (`model.onnx`, `NOTICE.md`, `speaker_model.json`, `profile.json`, `README.md`, `licenses/*`); no `.partial` folder left, no `reference/`.
Seen through UIA: Settings > General > "Licences and third-party notices" dialog (all sections, the installed model's NOTICE.md on demand); Settings > History > Voices model row ("Downloaded · 27.0 MB", Delete model with its confirmation, then "Not downloaded · 27.0 MB" and Download with live "28% · 7.4 MB / 27.0 MB" progress); Models > Speakers voice cards. Deleting CAM++ wrote `DeclinedModels: ["campplus-zh-en-advanced"]`; after a restart the hybrid (deleted on disk, not declined) came back and CAM++ did not; pressing Download cleared the choice.
## 14. Accuracy ru / en: accept line per language, probe-length ramp, enrolment bonus

Measured in `docs/research/asr/speaker-identification-spike.md` section 14 (stages 0 and 1; 2026-12-15, branch `feat/voice-accuracy-ru-en`). The vector space (`campp-titanet-s-hybrid@1`), the model and the stored vectors are unchanged; only the decision rule of the hybrid changed
(data in `SpeakerThresholdRule.Hybrid`, no new setting, no extra CPU). CAM++ and the TitaNet rules keep their values: the new fields default to "no effect" and were measured for the hybrid only.

### 14.1 What the rule does now (`SpeakerThresholdRule.Accept(people, probeSeconds, language, enrolmentSeconds)`)

`T = line(language) + length bonus(probe) + enrolment bonus(person)`, `Suggest = T - 0.05`.

| part | value | measured in the spike |
|---|---|---|
| line of the language | ru `0.462 + 0.059 log10 L`, en `0.419 + 0.060 log10 L`; auto, mixed, unknown: `0.455 + 0.062 log10 L` (the strict default) | 14.5: English gained 2.5 points clean and 13 at 10 dB at 1.1 % unknown-named; the ru line is the old one |
| probe length | 0 up to 3 s, +0.017 at 5 s, +0.027 from 8 s, linear between (`LongProbeBonus`, `LongerProbeSeconds`, `LongerProbeBonus`); other models keep the flat +0.015 from 5 s | 14.4: the flat bonus let 8 s probes name 2.0 to 2.4 % of strangers, the ramp 1.4 to 1.7 % |
| enrolment length | +0.03 against a person with 12 s of speech or more behind their vectors, 0 up to 5 s, linear between (`EnrolmentBonus`; per person, so the matcher thresholds per pair) | 14.6: the 1 % threshold is 0.03 higher against a 3-clip enrolment; without it 2.9 % of ru clean strangers got a name |

Where the language comes from: `VoiceService.IdentifyRun` takes the detected language of the recording's current transcript version, else the requested one (`VoiceService.LanguageOf`; `auto` and empty mean unknown); the live names take `AppSettings.Language`
(`MainViewModel.LiveSpeakers` -> `LiveVoiceSession.TryStart(..., language)` -> `LiveVoiceNamer(..., language)`). `VoiceMatcher.Identify(..., language)` passes it on. A language that is `auto` or not in `Languages` uses the strict default, i.e. the behaviour before this change.
The held-name rule of the live namer (`SameName`, plain cosine) and the duplicate checks are unchanged.

### 14.2 Effect (Common Voice, 3 s probe, 3-clip enrolment, ru, L = 100; right-name % / unknown-named %)

clean 98.1 / 2.97 to 97.8 / 0.88; 10 dB 86.4 / 0.72 to 79.3 / 0.18; call 95.2 / 0.66 to 92.6 / 0.25. With an 8 s probe: clean 99.5 / 5.11 to 97.7 / 0.94, 10 dB 97.2 / 1.36 to 92.5 / 0.44. English one-clip, 3 s, L = 100: clean 93.7 / 0.21 to 96.2 / 1.11, 10 dB 73.4 / 0.12 to 86.4 / 0.45.
**The price of one line for every condition:** noisy known people are named less often (the line is held where clean strangers stay at 1 %).

### 14.3 Not changed on purpose (measured, no gain or not safe)

Adaptive s-norm (+7 to +10 points on Common Voice, but 30 % of strangers named on VoxCeleb1-O with the Common Voice rule), fusion weight other than 0.5, max / top-k scoring, a quality gate or weights, a noise-aware bonus. Reasons and numbers: spike 14.4, 14.6 to 14.8.

### 14.4 Tests and what was not verified

`Unit_HybridProfileTests` (lines per language, ramp, enrolment bonus, language normalisation, other models unchanged), `VoiceMatcherTests` (the language line, the per-person enrolment threshold), `LiveVoiceNamerTests` (the recording language), `VoiceServiceTests.LanguageOf_*`.
No UI Automation run: nothing in the UI changed. Not verified: the rule against the maintainer's own cross-session voices (the History has audio for 3 named people); a recording that switches language; models other than the hybrid.
