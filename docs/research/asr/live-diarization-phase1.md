# Live diarization, phase 1 (live speaker labels) and the CAM++ foundation

Status 2026-12-14. Follows `speaker-identification-spike.md` (sections 6, 8.1) and `docs/design/voicetype-uno-history/README.md`
(10.4 to 10.8). Phase 1 shows "Speaker 1", "Speaker 2" ... while recording; no names. Phases 2 and 3 (voice library, live names) are
not built; this phase only lays the C# foundation for their embedding model (3D-Speaker CAM++ zh-en advanced).

## 1. What was built

| Piece | Where |
|---|---|
| Stage: own thread + queue, model loaded at Start / unloaded at the end, lag fallback | `VoiceType.Uno.Core/Services/History/Speakers/Live/LiveDiarizationStage.cs` |
| Phrase -> speaker (same algorithm as the saved layer), turns for display | `LiveSpeakerLabeler.cs` (`LiveSpeakerLabeler`, `LiveSpeakerTurns`) |
| One session per recording: copy of `LiveSegmentTimer` + stage + labeler | `LiveSpeakerSession.cs` |
| After Stop: run `r<N>` `source: live` + layer of v1; offline follow-up rule | `LiveRunSaver.cs` (`LiveRunSaver`, `LiveFollowUpPolicy`) |
| Defaults, options, factory interfaces | `LiveDiarizationOptions.cs` (`LiveDiarizationDefaults`), `OnnxDiarizerFactory.CreateLive` |
| App wiring | `MainViewModel.LiveSpeakers.cs`, `Services/History/CompositeRecognitionTap.cs`, `Presentation/Controls/LiveSpeakerTurnsView.cs`, `MainPage.xaml` |
| Settings | `SpeakerSettings.LiveLabels` (off), `RediarizeAfterLive` (on); main menu toggle and History settings > Speakers |
| Embedder (foundation) | `SpeechLib.Diarization/Embedding/` (`KaldiFbank`, `SpeakerEmbedder`, `SpeakerEmbeddingModelLocator`) |
| Cost probe (internal) | `LiveChannelEmbeddingProbe.cs`, env `VOICETYPE_LIVE_EMBED_PROBE=1` |

Behaviour:
- Labels only with the switch on, the diarization model installed, a desktop, 16 kHz recognizer, and not while typing into another app.
  The Core session keeps its own `LiveSegmentTimer` fed with the same input as History's, so phrases and times equal the saved v1.
- A phrase is labelled once the diarization frontier passes its end (about 1.1 s buffer plus compute); until then the line shows
  "Speaker in ~1 s". The label is the channel with the largest share of the phrase's words (`SpeakerLayerBuilder`). Preview text is never labelled.
- "Speaker N" is the place of the channel in the order of first turns, as `SpeakerDirectory.ApplyRun` numbers the people of the stored run,
  so live numbers equal History numbers (checked by UI Automation, see 4).
- Lag fallback: more than 3 s of audio waiting for the diarizer (20 s while the model loads) stops the stage for good, unloads the model, shows
  "Speaker labels paused ... added after Stop"; the offline run is queued after Stop whatever "Detect speakers after Stop" says.
- After Stop the live run is saved as a run with `source: live` plus the layer of v1 (r1 on a fresh recording); the offline run follows by default
  (`RediarizeAfterLive`), the names carry over through `SpeakerMatcher`. The full timeline is kept (about 23 MB per two hours), it is the stored run.
- The stage never throws into recognition: enqueueing is a copy and an atomic add, diarizer exceptions end the stage only.

## 2. CPU cost

Method: `tools/SpeakerIdBench combined` (C#, ORT 1.30 CPU), a 101.8 s Russian 4-speaker conversation, Parakeet TDT 0.6B v3 INT4 streaming (default
`ParakeetTdtRecognizer`), INT8 diarizer, audio fed at real-time pace, sequential runs, files only. Number = process CPU time per audio second
(cores). The machine was NOT idle: other agents' Python jobs ran. Each run logs the background Python CPU time; the log is in
`live-diarization-phase1-cpu.txt` (repeat A: background 24 to 53 CPU-s per run, repeat B: 7 to 14 CPU-s) and `live-diarization-phase1-cpu-noisy.txt`
(earlier rounds, up to 72 CPU-s). The ASR alone varied between 4.66 and 5.72 cores from run to run, which is as large as the diarizer's cost
in some pairs, so read the diarizer-alone and busy-time columns and the ranges, not single deltas.

Diarizer alone, real-time pace (cores of CPU; busy seconds per audio second):

| Preset | Threads | ORT spinning | cores | busy s/s |
|---|---|---|---|---|
| low_latency (old default) | 4 | on | 4.11 | 0.17 |
| low_latency | 4 | off | 0.64 | 0.20 |
| low_latency | 2 | off | 0.54 | 0.29 |
| ncpp_v3_streaming | 4 | on | 2.77 | 0.09 |
| **ncpp_v3_streaming** | **4** | **off** | **0.34** | 0.11 |
| ncpp_v3_streaming | 2 | off | 0.29 | 0.16 |

ASR + diarizer, real-time pace (cores; the ASR alone in the same repeat in brackets):

| Variant | repeat A (ASR 5.47) | repeat B (ASR 5.72) | earlier (ASR 4.7 to 4.9) |
|---|---|---|---|
| low_latency, 4 thr, spinning on (code before this phase) | 9.90 (+81 %) | 9.33 (+63 %) | 8.74 / 9.42 |
| low_latency, 4 thr, spinning off | 6.64 (+21 %) | 5.84 (+2 %) | 5.55 / 6.71 |
| ncpp_v3_streaming, 4 thr, spinning off (**default**) | 6.20 (+13 %) | 5.57 (-3 %) | 5.35 / 6.18 |
| ncpp_v3_streaming, 2 thr, spinning off | 6.13 (+12 %) | 5.43 (-5 %) | 5.27 / 5.61 |
| default + CAM++ probe (1 thread, one 3 s window per second) | 6.45 (+18 %) | 5.52 (-3 %) | - |

Reading:
- The +43 % of the spike was ONNX Runtime's spin-waiting in the diarizer session (`session.intra_op.allow_spinning`): with it on, four threads burn
  about four cores even though the real work is 0.17 busy seconds per audio second. Switching it off (`OrtCpuTuning.DisableThreadSpinning`) is the big win
  (old default +63 to +81 %, now at most +13 to +21 %, inside the run-to-run noise of the ASR in the clean repeat).
- `ncpp_v3_streaming` roughly halves the busy time of `low_latency` (0.11 to 0.19 against 0.20 to 0.32 s per audio s). Nothing fell behind in any run
  (end lag 0.0 to 0.2 s); the combined RTF stayed 1.000.
- Design gate (diarization adds at most 25 % CPU): met with spinning off, with the default at +13 % (A) / -3 % (B).
- The channel embedding probe costs 0.056 to 0.070 busy s per audio s (about 57 to 71 ms per 3 s window under load, 14 to 32 ms alone), as in the spike.
- Resident memory was not measured. Phones were not measured.

Choice: `ncpp_v3_streaming`, 4 threads, spinning off (`LiveDiarizationDefaults`). Two threads costs a little less CPU in total but has 1.4 to 1.5 times the busy
time per audio second, i.e. less headroom before the 3 s lag limit on a slower CPU; the offline job keeps its own (spinning) settings.

DER (`tools/converters/NemotronDiarization/README.md`, int8, raw 0.5 threshold): `ncpp_v3_streaming` 10.12 against `low_latency` 10.51 on the 12 synthetic
conversations, AMI 13.41 against 14.07; same or better, buffer 1.12 s against 1.04 s. The offline run after Stop (`offline`, 10.82 / 12.95) remains the
more exact one on real meetings (AMI 12.95 against 13.41 for the live preset, about 0.5 point).

## 3. CAM++ foundation

- `SpeakerEmbedder.Load(new SpeakerEmbedderOptions { ModelFolder })` / `Embed(float[16 kHz])` -> `SpeakerEmbedding { ModelId, Vector (192, L2-normalised), Seconds }`;
  `SpeakerEmbedding.Cosine` refuses vectors of different model ids. Fewer than 0.5 s of audio returns null.
- Kaldi fbank 80 in C# (Povey window for 3D-Speaker, Hamming for WeSpeaker), the spike's port; one ORT session with spinning off, input tensor allocated by ORT,
  one long-lived `RunOptions` per session (the spike's 0xC0000005 came from a throwaway `new RunOptions()`).
- Model folder: `<models root>/diarization/campplus-zh-en-advanced-onnx/model.onnx` (+ optional `speaker_model.json` with id/dim/features), resolved through
  `ModelStorageLayout.SpeakerEmbeddingModelPath` and `DiarizationModels.FindEmbeddingModel`. For local tests the sherpa-onnx export
  `3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx` was copied to `E:\Learn\nemotron-speech-csharp\models\diarization\campplus-zh-en-advanced-onnx\model.onnx`.
- Tests: `Unit_SpeakerEmbedderTests` (fbank, fake engine, locator), `E2E_SpeakerEmbedderTests` (skips without the model): cosine 1.0 and max difference below 1e-4 against the
  Python reference vectors in `tests/SpeechLib.Diarization.Tests/Data/` (made by `tools/SpeakerIdBench/make_reference_embedding.py`).
- The probe: when a recording runs with `VOICETYPE_LIVE_EMBED_PROBE=1`, the stage also embeds the exclusive speech of every channel (at least 1 s, up to 3 s, audio only in a RAM ring of 16 s) once per
  second on a worker task. Nothing is matched or stored. Off for users.

## 4. Verification

- Unit tests: `VoiceType.Uno.Tests/History/Live/` (stage state machine, lag fallback, load grace, failure, labeler timing and numbering, turns, session,
  run saver r1 + layer, follow-up policy, settings), Diarization tests, localization tests (16 languages, `check-ui-strings.py`).
- UI Automation on the DEBUG desktop head with a temporary wav-fed microphone (not in git) and a sandbox data root, no screenshots, no mic, no speakers: a 102 s
  4-speaker file. Headers "Speaker N · mm:ss" appeared live from about 15 s, card title "Transcript · 4 speakers"; after Stop the manifest had run `r1` (`live`, `ncpp_v3_streaming`) and `r2` (`job`,
  `offline`), layers `v1/r1` and `v1/r2`, 4 people; History showed 4 speakers with the same numbers as the live screen (Speaker 2 at 00:00, Speaker 1 at 00:15, ...).
- Real mouse clicks (SetCursorPos + mouse_event at the UIA rectangle centre) after a Settings round trip: Record, Mute, Resume and Stop work (the light-dismiss layer fix d2b5518 holds).

## 5. Open items

- Own ONNX conversion of the 3D-Speaker checkpoint from ModelScope, HF publication, `DiarizationModelCatalog` entry and download (nothing downloads the embedder yet).
- Phases 2 and 3: voice library, dedupe, live names (design in spike 8.2, 8.3); thresholds from a bigger impostor set; cross-session data.
- Phones: no device test, the switch is not offered on Android; resident memory of ASR + diarizer unmeasured; Android, iOS, macOS heads were not built here (CI).
- Repeat the CPU table on a truly idle machine (the ASR run-to-run variation hides the diarizer's delta); measure memory.
- Labels use phrase majority; a speaker change inside a phrase is shown only in History.
