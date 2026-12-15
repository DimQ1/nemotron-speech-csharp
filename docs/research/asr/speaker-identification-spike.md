# Speaker identification spike (phase 0): live labels, named speakers, a voice library

Status: spike, 2026-12-14. Branch `worktree-agent-a2dd1c7dd3b6e56f1`, not merged. Everything here is measured on this
machine (Intel Core Ultra 7 255HX, 8P + 12E, Windows 11, CPU only, ONNX Runtime 1.30 in C#, 1.27 in Python) unless it
says **unmeasured**.

Maintainer decisions of 2026-12-14 that this spike builds on: the History design non-goal "no cross-recording voice
recognition (biometrics)" is lifted; the voiceprints come from a **separate speaker-embedding model**; privacy is
opt-in and off by default, local only, never exported, no audio stored for it, "Forget voice" per person and "Delete
all voices".

## 1. Result in ten lines

1. A separate embedding model works and is cheap. Best candidate: **3D-Speaker CAM++ zh-en "advanced"** (28 MB, 192-d,
   1 thread: 14 ms per 1 s of audio, 32 ms per 3 s, 53 ms per 5 s). Close second: **TitaNet-small** (40 MB, 192-d).
   WeSpeaker ResNet34 is clearly worse on short or noisy speech and 2 to 3 times slower.
2. Sortformer's own 512-d frame embeddings (comparison point B) are **not usable**: 97 % channel identification on clean
   audio but 27 to 38 % (ru) and 7 % (en, among 20 people) when the conversation has 10 dB of noise and the enrollment is
   clean. They encode the recording channel, not the voice. Drop B.
3. Identification on Common Voice clips, CAM++ zh-en, library of 8 people: 99 % after 1 s, 100 % after 2 s and more.
   The honest number is the **open-set** one (an unknown person must not get a name): with an accept threshold of
   0.58 on cosine, an enrolled person is named correctly in 97 % of 3 s windows (ru + en) while a person who is not
   enrolled gets a name in 0.8 % of the cases. Noise at 10 dB lowers the right-name rate to 85 % at 3 s and 96 % at 5 s,
   the false-name rate stays at 0.1 % / 0.6 %.
4. On 4-speaker conversations through the live `StreamingDiarizer` path, the diarizer channels are 99.5 to 99.8 % pure and
   enrollment from other clips names them: 100 % right at 3 s with CAM++ (clean), 98 % at 3 s and 100 % at 5 s with
   10 dB pink noise.
5. Proposed thresholds (CAM++ zh-en, cosine): **accept 0.58, suggest 0.50, duplicate-voice 0.60**; minimum speech
   **3 s** before a name is shown (2 s for a "maybe Anna?" suggestion). See section 7.
6. Cost: one 3 s embedding per second of audio for the speaking channel adds 0.03 s of busy time per audio second (1 thread).
   Parakeet INT4 (graph identical to Ultra INT4) + `StreamingDiarizer` + embedding run at **combined RTF 0.49** unpaced
   (gate of section 10.7 of the History design: 0.5) and keep up at real-time pace, but total CPU time rises from
   4.6 to 6.6 cores per audio second (+43 %), so the "diarization adds at most 25 % CPU" part of that gate is **not met**
   by that definition (section 6.4).
7. Licences: no model is blocked outright; each has a data-provenance question that only the maintainer can weigh
   (section 2). **Decision needed** before Phase 2 ships a model.
8. Biggest caveat of the whole measurement: Common Voice clips of one client are recorded in one session with one
   microphone. Same-session trials are easier than the real case (a person enrolled in one meeting and heard in another
   room or on another device). The numbers are an upper bound for the accept rates. A cross-session test needs real
   recordings with consent (section 9).
9. Found on the way (affects Phase 1 code): a throwaway `new RunOptions()` passed to `InferenceSession.Run` crashes
   the process (0xC0000005) when the GC finalizes it during the run and other threads allocate. Keep one `RunOptions` per
   session. `SpeakerEmbedder` in the spike does.
10. Not implemented, as asked: VBx. Design note in section 8.2.
11. **Update 2026-12-15:** NVIDIA TitaNet-large and -small were evaluated against CAM++ (section 12): CAM++ stays the default, CAM++ + TitaNet-small as a score-level fusion is the best variant, and section 13 packs it into one ONNX model.

**Update 2026-12-15:** accuracy for ru / en with the hybrid, a realistic test set (calls, rooms, babble, overlap, cross-session VoxCeleb1-O) and no-training improvements are in section 14; the rule of the hybrid changed (one line per language, a probe-length ramp, an enrolment bonus).

## 2. Candidates, licences, sizes, input features

Primary sources were read on 2026-12-14. No pickled checkpoint was loaded; all models run from ONNX files.

| Model (short name used below) | Source of the ONNX file | Licence (primary source) | Size, dim | Input features | Training data |
|---|---|---|---|---|---|
| **3D-Speaker CAM++ zh-en advanced** (`campplus_zh_en_adv`) | `3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx` from the k2-fsa/sherpa-onnx release `speaker-recongition-models` (SHA-256 checked against the release `checksum.txt`; the ONNX metadata names `iic/speech_campplus_sv_zh_en_16k-common_advanced`) | ModelScope model card field: "Apache License 2.0"; code repo modelscope/3D-Speaker LICENSE: Apache 2.0 | 28.3 MB, 192 | Kaldi fbank 80, 25/10 ms, povey window, samples in [-1, 1], per-utterance mean removal | "large-scale Chinese and English speaker datasets", not enumerated; the card reports 1.16 % EER Vox1-O |
| 3D-Speaker CAM++ en voxceleb (`campplus_en_voxceleb`) | same release | same (card: Apache 2.0) | 29.6 MB, 512 | same | VoxCeleb |
| **TitaNet-small** (`titanet_small`) | `nemo_en_titanet_small.onnx` from the same sherpa-onnx release (an export of NGC `nvidia/nemo/titanet_small` 1.19.0; ONNX metadata points at the NGC page; SHA-256 checked) | NGC card: "License to use this model is covered by the license of the NeMo Toolkit"; NeMo LICENSE: Apache 2.0. The HF page of the large model says CC-BY-4.0, the small one is not on HF | 40.3 MB, 192 | NeMo log-mel 80 (25/10 ms, Hann 400 in a 512 FFT, pre-emphasis 0.97, slaney mel, ln(x + 2^-24), per-feature mean/variance); graph takes `audio_signal [1,80,T]` and `length` | VoxCeleb 1 + 2 dev, Fisher, Switchboard, LibriSpeech, RIR noise (the card text is partly copied from the large model) |
| **WeSpeaker ResNet34** (`wespeaker_resnet34`) | official: `Wespeaker/wespeaker-voxceleb-resnet34`, `voxceleb_resnet34.onnx` | HF card metadata apache-2.0; code repo wenet-e2e/wespeaker LICENSE Apache 2.0 | 26.5 MB, 256 | Kaldi fbank 80, hamming window, samples x 32768, per-utterance mean removal | VoxCeleb2 dev (5994 speakers) |
| WeSpeaker ResNet34-LM (`wespeaker_resnet34_LM`) | official: `Wespeaker/wespeaker-voxceleb-resnet34-LM`, `voxceleb_resnet34_LM.onnx` | HF card metadata cc-by-4.0 | 26.5 MB, 256 | same | VoxCeleb2 dev, large-margin fine-tune |
| WeSpeaker CAM++ (`wespeaker_campplus`) | the official HF ONNX `Wespeaker/wespeaker-voxceleb-campplus` gave 36 % EER on a sanity subset with the correct features (reason not investigated); the sherpa-onnx export of the same model (`wespeaker_en_voxceleb_CAM++.onnx`, metadata URL = the WeSpeaker bucket) works and is the one measured | HF card metadata apache-2.0 | 29.3 MB, 512 | as WeSpeaker | VoxCeleb |
| **pyannote/wespeaker-voxceleb-resnet34-LM** (added on request) | HF repo has only `pytorch_model.bin` (a pickle) + `config.yaml`; **not loaded, not unpickled**. Its card says it wraps the WeSpeaker `wespeaker-voxceleb-resnet34-LM` weights. The same weights exist as ONNX in the official WeSpeaker repo above, which is what was measured | HF card metadata cc-by-4.0, not gated (API: `gated: false`); there is no LICENSE file in the repo, the licence is the card field only | n/a | n/a | VoxCeleb |

What the licences leave open (not a legal opinion):

- All three families are Apache-2.0 or CC-BY-4.0 on paper, so shipping in the Store and republishing on HF is allowed
  with attribution (CC-BY needs the attribution text, Apache needs the licence and NOTICE).
- **Data provenance is the open question.** WeSpeaker and the CAM++ voxceleb model are trained on VoxCeleb (YouTube
  speech, released for research; the annotations are CC-BY-4.0). TitaNet-small additionally on Fisher and Switchboard
  (LDC corpora). The CAM++ zh-en "advanced" model names no data at all. None of this blocks the licence of the weights,
  but a maintainer who wants no doubt about commercial use of derived biometrics should decide it, not this spike.
- Attribution/NOTICE text, the HF repo for the converted file (we would republish the sherpa-onnx export of a 3D-Speaker
  model, i.e. a conversion by a third party; better to convert ourselves from the ModelScope checkpoint, which ships as a
  pickle and needs a reviewed conversion script) and the model card are Phase 2 work items.

I did not stop any branch on licence grounds: no licence forbids the use.

## 3. What was measured and how (data, splits, caveats)

**Data.** `Test-Audio/cv17/{en,ru}` has 250 clips per language and **no repeated speaker in English** (250 clients) and
only 18 of 230 clients with 2 or 3 clips in Russian, because the downloader saved the first rows of a test split that is
sorted by `client_id` and never kept the id. The `client_id` was recovered from the datasets-server API for those rows
(`tools/SpeakerIdBench/fetch_cv_clients.py`, metadata only), which proved the set useless for speaker trials. A metadata
scan of the full CV17 test splits (16393 en rows, 10203 ru rows; `scan_cv_clients.py`) found: English has at most 3 clips
per client (43 clients with 3, 4479 with 2, 7306 with 1); Russian has 441 clients with at least 8 clips; 24 clients exist
in both languages. I then downloaded only the audio of a selected subset (`download_cv_selected.py`, about 316 MB under
`F:\nemotron-speech\speaker-id\cv`, the existing audio was not downloaded again):

- ru: 100 random clients with at least 8 clips, 8 clips each;
- en: all 43 three-clip clients and 357 random two-clip clients;
- cross-language: the 24 clients present in both configs (all their en clips, up to 8 ru clips).

Client ids are kept as 16-hex prefixes and stay in `F:`; no audio or id leaves the machine (the API calls carried only
public dataset coordinates).

**Splits.** Clients are split deterministically by hash into DEV (about 30 %: used for the score centring mean and the
thresholds) and TEST (about 70 %: ru 78 clients, en 293 clients with at least two clips). Every number marked TEST below
comes from TEST clients only. The operating curves of section 7 (`op_curve.py`) are tuned on TEST on purpose, to show
what threshold a given false-name rate needs; the DEV-chosen thresholds with their TEST result are in `ident.json`
and discussed in section 5.3.

**Caveats that matter.**

1. One CV client = one session and one microphone. Same-speaker trials are therefore easier than the real use (another
   day, room, device). Treat accept rates as upper bounds. Not measurable with this data.
2. English identification has an enrollment of one clip (about 5 s); Russian has three clips (about 15 s).
3. Clips are 3 to 8 s. "N seconds of speech" is N seconds of energy-VAD-active frames cut from the concatenation of a
   client's non-enrollment clips, at most 6 windows per client and N.
4. Conversations are synthetic (`make_testset.build`: turns of 1 to 3 clips, pauses, 15 % overlapping turn changes,
   each speaker normalised to the same RMS). The conversation uses only clips that are not enrollment clips (ru: clips 4 to
   8, en: the second clip, reused). 8 ru + 4 en conversations of about 100 s: 48 channels. Small numbers: 1 channel is 2 %.
5. The live diarizer was run with the Python ONNX driver of `tools/converters/NemotronDiarization` (`low_latency`,
   INT8 step graph, the preset and graph of the app). Its README records parity with the C# port of about 4e-6. The
   C# `StreamingDiarizer` itself was used only for the cost measurements.
6. Only Parakeet v3 INT4 is in the models root; Parakeet Ultra INT4 uses the same graphs ("same graphs and runtime" in
   `ModelCatalog`), so speed is the same, the Ultra weights were not measured here.

## 4. Verification (EER and minDCF), TEST clients

EER % / minDCF (P_target 0.01), cosine on L2-normalised whole-clip embeddings of the speech-only frames. "centred" subtracts
the mean embedding of DEV clients (cheap domain adaptation). Trials: all pairs of different clips; targets = same client.
Counts: ru 2184 target / 192192 non-target; en 355 / 189681; cross-language (an en clip against a ru clip, 24 clients)
178 targets / 400000 sampled non-targets.

| model | ru raw | ru centred | en raw | en centred | cross en-ru raw | cross en-ru centred |
|---|---|---|---|---|---|---|
| campplus_zh_en_adv | 3.75 / 0.222 | 3.62 / 0.215 | 1.13 / 0.075 | 1.13 / 0.066 | 2.81 / 0.227 | 2.35 / 0.222 |
| titanet_small | 2.84 / 0.200 | 2.38 / 0.186 | 1.41 / 0.088 | 1.13 / 0.065 | 2.25 / 0.204 | 2.24 / 0.201 |
| wespeaker_resnet34 | 3.43 / 0.256 | 3.16 / 0.247 | 1.09 / 0.101 | 0.85 / 0.095 | 2.25 / 0.195 | 2.25 / 0.195 |
| wespeaker_resnet34_LM | 4.12 / 0.301 | 3.94 / 0.292 | 0.90 / 0.099 | 0.85 / 0.096 | 2.25 / 0.199 | 1.71 / 0.202 |
| wespeaker_campplus (sherpa export) | 5.59 / 0.318 | 5.54 / 0.315 | 1.13 / 0.107 | 1.13 / 0.107 | 2.81 / 0.212 | 2.81 / 0.212 |
| campplus_en_voxceleb | 6.09 / 0.353 | 6.04 / 0.350 | 1.66 / 0.096 | 1.64 / 0.095 | 3.29 / 0.266 | 3.26 / 0.262 |

Reading: the differences between the top four are within what 178 to 2184 target trials can resolve (a few tenths of a
percent EER); the English EER is low because two clips of one client are from one session. The cross-language trials
(same client, other language) work as well as same-language ones: voice identity carries over languages. The English-only
VoxCeleb CAM++ is worst on Russian. These EERs are not comparable with VoxCeleb benchmark numbers (short clips, one
session, small trial lists).

## 5. Identification after 1, 2, 3, 5 s of speech

### 5.1 Closed set, TEST (top-1 among all enrolled test clients / among a random library of 8)

Russian (78 enrolled, enrollment 3 clips):

| model | 1 s | 2 s | 3 s | 5 s |
|---|---|---|---|---|
| campplus_zh_en_adv | 97.0 / 99.3 | 99.5 / 100 | 100 / 100 | 100 / 100 |
| titanet_small | 98.1 / 99.5 | 100 / 100 | 100 / 100 | 100 / 100 |
| wespeaker_resnet34 | 96.8 / 99.0 | 99.8 / 99.9 | 99.7 / 100 | 100 / 100 |
| wespeaker_resnet34_LM | 95.3 / 98.5 | 99.1 / 99.9 | 99.7 / 100 | 100 / 100 |
| wespeaker_campplus | 95.5 / 98.9 | 99.5 / 100 | 99.7 / 100 | 100 / 100 |
| campplus_en_voxceleb | 96.6 / 99.3 | 99.5 / 99.9 | 99.7 / 100 | 100 / 100 |

English (293 enrolled, enrollment 1 clip):

| model | 1 s | 2 s | 3 s | 5 s |
|---|---|---|---|---|
| campplus_zh_en_adv | 92.2 / 98.5 | 98.3 / 99.6 | 98.0 / 99.5 | 98.7 / 99.0 |
| titanet_small | 89.9 / 97.5 | 97.6 / 99.7 | 98.8 / 99.4 | 98.7 / 99.7 |
| wespeaker_resnet34 | 87.9 / 97.8 | 95.7 / 99.4 | 98.0 / 99.2 | 98.7 / 98.8 |
| wespeaker_resnet34_LM | 84.3 / 96.8 | 94.3 / 99.2 | 97.2 / 98.9 | 98.7 / 98.7 |
| wespeaker_campplus | 84.3 / 96.8 | 96.3 / 99.4 | 98.0 / 99.1 | 98.7 / 98.8 |
| campplus_en_voxceleb | 83.2 / 96.5 | 94.8 / 99.4 | 98.0 / 99.1 | 98.7 / 99.0 |

The closed-set rate is saturated by 3 s even with 293 candidates. It says how well the best match is the right person, not
whether a stranger gets a name. English at 5 s is capped at about 98.7 % by clips shorter than 5 s (windows that do not fit
are dropped, so fewer speakers).

### 5.2 With noise (10 dB SNR pink noise on the probe, enrollment clean)

Closed set, ru then en (all / random 8):

| model | ru 1 s | ru 3 s | ru 5 s | en 1 s | en 3 s | en 5 s |
|---|---|---|---|---|---|---|
| campplus_zh_en_adv | 91.5 / 98.1 | 99.7 / 100 | 100 / 100 | 83.0 / 96.6 | 96.9 / 99.4 | 98.7 / 98.7 |
| titanet_small | 92.5 / 98.1 | 99.2 / 99.8 | 99.6 / 99.9 | 76.4 / 95.1 | 96.5 / 98.9 | 97.5 / 99.8 |
| wespeaker_resnet34 | 85.7 / 95.9 | 98.7 / 99.8 | 99.6 / 100 | 71.0 / 94.5 | 92.5 / 98.4 | 93.7 / 98.1 |
| wespeaker_resnet34_LM | 82.5 / 95.0 | 98.7 / 99.8 | 99.6 / 100 | 66.2 / 93.2 | 91.7 / 98.4 | 98.7 / 98.7 |
| wespeaker_campplus | 82.5 / 94.8 | 98.7 / 99.8 | 99.6 / 99.9 | 68.0 / 93.2 | 91.7 / 98.5 | 97.5 / 98.9 |
| campplus_en_voxceleb | 82.0 / 95.3 | 98.1 / 99.7 | 99.6 / 100 | 67.3 / 93.1 | 91.3 / 98.6 | 98.7 / 98.6 |

CAM++ zh-en and TitaNet-small degrade least; the VoxCeleb-only models lose 10 to 15 points at 1 s.

### 5.3 Open set with thresholds chosen on DEV (what an honest deployment would get)

The accept threshold is the 99th percentile of the best-wrong-person score on DEV clients (ru + en pooled: half of the
DEV clients enrolled, the other half unknown, 50 random splits); suggest = 95th percentile. TEST result, random libraries
of half the TEST clients, 100 splits. "Unknown named" = an enrolled-nobody speaker given a name. The DEV set is small
(about 22 ru and about 130 en clients), and **the 1 % false-name target was missed** on TEST: 3 to 7 % for CAM++ and TitaNet-small (0.5 to 2 % for ResNet34).

| model | lang | N | accept / suggest thr | enrolled: right name | wrong name | suggested | unknown named |
|---|---|---|---|---|---|---|---|
| campplus_zh_en_adv | ru | 1 | 0.494 / 0.456 | 90.6 % | 0.2 | 3.1 | 4.0 % |
| campplus_zh_en_adv | ru | 3 | 0.527 / 0.489 | 99.7 % | 0.0 | 0.0 | 4.6 % |
| campplus_zh_en_adv | en | 3 | 0.527 / 0.489 | 97.8 % | 0.0 | 0.9 | 6.4 % |
| campplus_zh_en_adv | en | 5 | 0.554 / 0.503 | 98.7 % | 0.0 | 0.0 | 2.9 % |
| titanet_small | ru | 3 | 0.547 / 0.497 | 100 % | 0.0 | 0.0 | 4.5 % |
| titanet_small | en | 3 | 0.547 / 0.497 | 94.2 % | 0.0 | 2.2 | 3.3 % |
| wespeaker_resnet34 | ru | 3 | 0.553 / 0.457 | 98.6 % | 0.1 | 1.0 | 1.8 % |
| wespeaker_resnet34 | en | 3 | 0.553 / 0.457 | 90.5 % | 0.0 | 5.6 | 0.8 % |

(Full tables of every model and N are produced by `report_tables.py`; section 7 uses the TEST-tuned curve.)
Conclusion: a threshold learned on a small DEV set under-covers the impostor tail; **the threshold must be set from a
larger impostor set** (section 7) and the app needs a safety margin. The wrong-name rate (the enrolled person gets
someone else's name) is tiny (0 to 0.2 %) for every model and N: errors are almost always "no name", which is the safe
failure.

### 5.4 Live diarizer channels, 4-speaker conversations (48 channels)

Channel = diarizer output speaker, "exclusive speech" = frames where only that channel is above 0.5. Ground truth = the
reference speaker owning most of the channel's exclusive frames. Purity (share of a channel's exclusive speech belonging to
that speaker): ru 0.997, en 0.998 on clean audio; ru 0.995, en 0.969 with 10 dB noise. Top-1 among the 4 people of the
conversation / among 20 enrolled people (the 4 + 16 others), by seconds of the channel's exclusive speech:

Clean (ru, 32 channels):

| model | 1 s | 2 s | 3 s | 5 s | 10 s |
|---|---|---|---|---|---|
| campplus_zh_en_adv | 100 / 100 | 100 / 100 | 100 / 100 | 100 / 100 | 100 / 100 |
| titanet_small | 100 / 100 | 100 / 100 | 100 / 100 | 100 / 100 | 100 / 100 |
| wespeaker_resnet34 | 100 / 97 | 100 / 97 | 100 / 100 | 100 / 100 | 100 / 100 |
| **sortformer512 (B)** | 100 / 88 | 100 / 94 | 100 / 97 | 100 / 97 | 100 / 97 |

Clean (en, 16 channels): the separate models are 100 / 94..100 from 1 s on; **sortformer512 81 / 69 (1 s), 88 / 81 (2 s),
100 / 81 (3 s), 100 / 100 (5 s)**.

Conversation with 10 dB pink noise, enrollment clean (ru 32 channels, en 15 channels):

| model | ru 1 s | ru 3 s | ru 10 s | en 1 s | en 3 s | en 10 s |
|---|---|---|---|---|---|---|
| campplus_zh_en_adv | 100 / 100 | 100 / 100 | 100 / 100 | 93 / 87 | 100 / 100 | 100 / 100 |
| titanet_small | 100 / 97 | 100 / 97 | 100 / 100 | 93 / 93 | 100 / 100 | 100 / 100 |
| wespeaker_resnet34 | 100 / 97 | 100 / 100 | 100 / 100 | 87 / 80 | 100 / 100 | 100 / 100 |
| **sortformer512 (B)** | 56 / 38 | 56 / 34 | 43 / 27 | 47 / 7 | 47 / 7 | 46 / 8 |

Comparison point B (Sortformer's 512-d chunk embeddings averaged per channel with the probability as weight, enrollment
built by running the enrollment clips through the diarizer alone, library-mean subtracted) looks fine on clean audio and
**falls to chance (4 candidates: 25 %) under noise**: these vectors are the input-layer projection of the log-mel frames
(the `chunk_embeds` output of `diar_step.onnx`; the encoder output is not exposed), so they carry recording conditions.
Verdict: no new model is not an option. (A different tap inside the encoder was not tried: **unmeasured**.)

With the open-set rule at the pooled thresholds of section 5.3 (accept = FA 1 % target), per channel for CAM++ zh-en, clean:
right name 90 % at 1 s, 98 % at 2 s, 100 % at 3 s and later; wrong name 0 %; a channel of a person who is not in the
library is given a name in 2 to 8 % of channels (n = 44 to 48, i.e. 1 to 4 channels). With 10 dB noise: 74 %, 91 %, 98 %,
100 % at 1, 2, 3, 5 s; wrong name 0 %; not-enrolled given a name 0 to 2 %.

### 5.5 Library duplicates: same voice vs different voice (TEST)

Cosine between two vectors of the same person built from disjoint clips, versus vectors of different people. ru: centroid
of clips 1 to 3 against centroid of clips 4 to 6 (about 15 s each, 78 people); en: one clip against one clip (293 people).

| model | lang | same person, 1st / 5th / 50th percentile | different people, 99th / 99.9th / max | duplicate caught at 0.60 | different people flagged at 0.60 |
|---|---|---|---|---|---|
| campplus_zh_en_adv | ru | 0.728 / 0.744 / 0.877 | 0.483 / 0.550 / 0.595 | 100 % | 0.00 % |
| campplus_zh_en_adv | en | 0.395 / 0.537 / 0.747 | 0.412 / 0.504 / 0.631 | 91.1 % | 0.00 % |
| titanet_small | ru | 0.742 / 0.758 / 0.880 | 0.485 / 0.577 / 0.647 | 100 % | 0.07 % |
| titanet_small | en | 0.327 / 0.523 / 0.750 | 0.408 / 0.506 / 0.657 | 89.1 % | 0.00 % |

A vector from 15 s of speech separates people cleanly (0.60 catches all duplicates, flags none); a vector from one 5 s clip
catches 91 %.

## 6. Cost

### 6.1 Speaker-embedding models (C#, ORT 1.30, idle CPU, sequential, median of 20, ms)

`SpeakerIdBench cost`: Kaldi fbank in C# (parity with the Python reference: max feature difference 5e-4 / 1.9e-3, embedding
max difference 3.9e-6 / 7.3e-6, cosine 1.0000000) plus the graph. 1 thread / 2 threads.

| model | 1 s | 3 s | 5 s | 10 s |
|---|---|---|---|---|
| campplus_zh_en_adv | 13.7 / 11.7 | 32.2 / 24.0 | 52.6 / 37.0 | 106.7 / 68.7 |
| wespeaker_campplus | 13.6 / 12.3 | 32.1 / 24.1 | 51.9 / 37.0 | 105.3 / 68.2 |
| wespeaker_resnet34 | 31.9 / 17.5 | 95.3 / 50.1 | 155.3 / 83.1 | 311.9 / 163.4 |
| titanet_small (Python ORT incl. numpy features; the C# feature port was not done) | 10.6 / 7.4 | 29.1 / 19.6 | 47.1 / 32.0 | n/a |

Features take 0.5 to 5 ms of it. Python ORT gives the same graph times as C# (CAM++ 3 s: 33.4 vs 32.2 ms).

### 6.2 Streaming ASR + diarizer + embedding (desktop, C# `SpeakerIdBench combined`)

Workload: a 104.8 s Russian 4-speaker conversation. ASR = Parakeet TDT 0.6B v3 INT4 streaming (default
`ParakeetTdtRecognizer`, all 20 logical cores); diarizer = `StreamingDiarizer`, INT8, `LowLatency`, 4 threads; embedder =
CAM++ zh-en, 1 thread, one embedding of the last 3 s per second of audio. CPU was idle during these runs (no WerEval, no
other jobs).

| run | wall RTF | busy seconds per audio second (asr / diar / embed) | CPU seconds per audio second |
|---|---|---|---|
| ASR alone | 0.412 | 0.412 / - / - | 4.63 |
| diarizer alone | 0.136 | - / 0.136 / - | 0.94 |
| embedder alone | 0.032 | - / - / 0.032 | 1.0 (one thread) |
| ASR + diarizer, unpaced, concurrent | 0.460 | 0.460 / 0.367 / - | 6.43 |
| **all three, unpaced, concurrent** | **0.486** | 0.486 / 0.396 / 0.093 | 6.62 |
| all three, real-time pace (audio fed at 1x) | 1.002 (keeps up, lag at end 0.0 to 0.2 s) | 0.518 / 0.276 / 0.062 | 8.96 (averaged over 105 s, includes ORT thread spin-wait) |
| ASR + diarizer, real-time pace | 1.002 (lag 0.2 to 0.3 s) | 0.565 / 0.292 / - | 9.08 |
| ASR alone, real-time pace | 1.001 | 0.429 | 4.32 |

Reading: everything keeps up at real-time pace with 3 s windows embedded every second. The embedder is 0.03 to 0.09 busy
seconds per audio second depending on contention (32 ms alone, 36 to 93 ms per 3 s window concurrently). Adding the
diarizer slows the ASR by about 12 to 18 % (0.412 to 0.460 / 0.486 busy seconds per audio second). Resident memory was
**not measured**. Phone numbers: **unmeasured** (no device attached; the diarizer README already estimates that live
diarization next to streaming ASR is not realistic on a Kirin 980).

### 6.3 What the History design gate (section 10.7) says

Gate: RTF(streaming Parakeet INT4 + diarization) at most 0.5 on desktop; diarization adds at most 25 % CPU and 300 MB RSS.
Measured: combined RTF 0.486 (0.460 without the embedder): met, narrowly. CPU time per audio second rose from 4.63 to
6.62 (+43 %): not met by that definition, but ORT's default intra-op spinning in the diarizer session inflates CPU time
(`OrtCpuTuning.DisableThreadSpinning` is used for Parakeet and was not applied to the diarizer in the app code; I did not
try it: **unmeasured**). RSS: unmeasured.

### 6.4 Reliability finding

Calling `InferenceSession.Run(new RunOptions(), ...)` crashed the process with 0xC0000005 in every unpaced run where another ORT
session was running on another thread (5 of 5) and twice in the sequential `cost` run (a session change with a larger input), always with the GC active (a throwaway `RunOptions` is finalized while its native handle
is in use). Fix: one `RunOptions` per session, kept alive and disposed with the session; after it, all combined runs
passed. An unpinned tensor over a managed array was also replaced by an ORT-allocated tensor (not proven to be a cause).
Any new Core code that calls `Run` with a fresh `RunOptions` should be checked.

## 7. Proposed thresholds and minimum speech (CAM++ zh-en, cosine on L2-normalised 192-d vectors)

> **Update 2026-12-14:** the 0.58 / 0.50 pair below holds for libraries of up to about 20 people only. For larger libraries see section 11 (the accept threshold must grow with the library size).

Operating curves (`op_curve.py`, TEST clients, ru and en weighted equally, random half-enrolled / half-unknown libraries,
200 splits). Tuned on TEST by design. "Right" = enrolled person named correctly, "unknown named" = a not-enrolled person
given a name. Clean / with 10 dB noise on the probe.

| N | thr | right (clean) | wrong | unknown named | right (10 dB) | unknown named (10 dB) |
|---|---|---|---|---|---|---|
| 2 s | 0.54 | 95.5 % | 0.0 | 2.2 % | 79.3 % | 0.7 % |
| 2 s | 0.58 | 91.6 % | 0.0 | 0.2 % | 65.6 % | 0.0 % |
| 3 s | 0.54 | 98.3 % | 0.0 | 3.5 % | 92.7 % | 1.6 % |
| 3 s | 0.58 | 97.1 % | 0.0 | 0.8 % | 85.3 % | 0.1 % |
| 3 s | 0.60 | 96.1 % | 0.0 | 0.3 % | 79.7 % | 0.1 % |
| 5 s | 0.58 | 99.3 % | 0.0 | 0.9 % | 95.8 % | 0.6 % |
| 5 s | 0.60 | 98.7 % | 0.0 | 0.1 % | 93.8 % | 0.5 % |

For TitaNet-small the same false-name rates need thresholds about 0.02 to 0.04 higher (3 s: 0.60 gives 92.9 % right, 0.5 %
unknown named). A margin rule (best minus second best at least 0.05) removes about 1 point of false names at the cost of
about 0.2 points of right names: small, optional.

Proposal (to be re-verified on real cross-session recordings before it ships):

| Setting | Value | Basis |
|---|---|---|
| Accept (name shown without a question) | cosine at least **0.58** on a window of at least 3 s, in 2 consecutive 1 s windows | 97 % right, 0.8 % unknown named (clean); 85 % / 0.1 % at 10 dB |
| Suggest ("Anna?" with a tap to confirm) | cosine at least **0.50** on at least 2 s | about 7 to 13 % of unknown speakers reach this level (section 7 curve at 0.50), so it must stay a question, never a label |
| Unknown | below 0.50 or less than 2 s of speech | |
| Minimum speech before an accept | **3 s** of the channel's exclusive speech (2 s for a suggestion) | 1 s: 90 % right with 4 % false names; 3 s is where right-names pass 97 % |
| Duplicate voice in the library (same voice under two names) | cosine of centroids at least **0.60** | 100 % of same-person centroids (15 s) caught, 0.00 % of different people flagged; 91 % with one-clip vectors |
| "Same name, different voice" question | centroid cosine below **0.45** | **derived, not measured** (different-person 99th percentile is 0.41 to 0.48; no same-name-different-person trial data exists) |
| Library vector | mean of L2-normalised vectors of 2 to 3 s windows over at least 10 s of exclusive speech, at least 2 recordings if possible | the ru enrollment (15 s) had 100 % duplicate catch; the en one-clip enrollment 91 % |

Language note: with a single set of thresholds the English one-clip enrollment is 2 to 3 points worse than the Russian
three-clip one at 1 to 2 s; scores differ between languages by a few hundredths (the DEV percentile thresholds of ru and en
differed by up to 0.2 in the first run that estimated them per language, ResNet34-LM at 5 s: 0.62 for ru against 0.42 for en), which is why thresholds were pooled over both. Cohort/score normalisation was not tried
(**unmeasured**) and is the first thing to test if real-world scores shift between devices.

## 8. Design for phases 1 to 3

Fits the existing code: `SpeechLib.Diarization` (`StreamingDiarizer`, `DiarizationUpdate`, `SpeakerTurn`),
`VoiceType.Uno.Core/Services/History/Speakers` (`SpeakerDirectory`, `SpeakerMatcher`, `DiarizeJobWorker`,
`SpeakerLayerBuilder`, `DiarizationSources.Live`, `SpeakerPersonInfo`, `SpeakerSettings`), the recognition tap
`IRecognitionTap.OnAudio` (`VoiceType.Uno/Services/RecognitionService.cs`) and the single settings writer.

### 8.1 Phase 1: live labels (no names)

- **`LiveDiarizationStage`** (Core, `Services/History/Speakers/Live/`; the app wires it as an `IRecognitionTap`): `OnAudio`
  copies the batch (16 kHz mono float) into a bounded `Channel<float[]>`; its own thread calls `StreamingDiarizer.Feed`
  (`StreamingDiarizer.Create(new DiarizationModelOptions { ModelFolder, Threads = SpeakerSettings.DesktopThreads })`,
  `Preset = LowLatency`, `MaxRetainedSeconds` set so a long meeting does not grow the timeline). Output:
  `DiarizationUpdate.NewTurns` -> `RunTurn`s of a run with `Source = DiarizationSources.Live`.
- **Labels on phrases**: when the ASR commits a phrase, the label is the channel with the largest share of the phrase's time
  range in `Timeline` once the frontier has passed it (about 1 s buffer + compute, as in section 10.7 of the History design).
  A phrase is shown unlabelled until then. No labels while injecting text into another app (existing rule).
- **Fall-behind rule** unchanged from 10.7: queue longer than 3 s -> stop the stage, show "Speaker labels paused", run the
  offline `DiarizeJobWorker` after Stop. Measured here: no lag at real-time pace on this desktop with the ASR running (6.2).
- **After Stop**: save the live run as `r1`, enqueue the offline run `r2` (`Speakers.RediarizeAfterLive`), and
  `SpeakerMatcher.Match(r1, r2)` carries names across, as today.
- Open item from the measurements: apply `OrtCpuTuning`-style spin-wait disabling to the diarizer session and re-measure CPU
  time (6.3); keep one `RunOptions` per session (6.4). No new model, no new setting beyond the existing `Speakers.LiveLabels`.

### 8.2 Phase 2: voice library and dedupe (opt-in)

New Core code under `Services/Speakers/Voices/` (no UI types):

- **`SpeakerEmbedder`** (the spike class, productionised): `KaldiFbank` (done, parity measured) + one ORT session
  (`SessionOptions` with spinning disabled, one `RunOptions` kept alive), model id and version in the output so vectors of
  an old model are never compared with a new one. Model folder under `<models root>/diarization/` next to the diarizer
  (`ModelStorageLayout`, never hand-built paths), catalog entry in `DiarizationModelCatalog`, download through
  `ModelDownloadManager`. About 28 MB for CAM++ zh-en.
- **`VoiceLibrary`** (Core, owned by the single settings-style writer): persons `{ id, name, aliases[], vectors[]
  { modelId, dim, float[], speechSeconds, addedAt, sourceRecordingId } }`. Stored as its own file in the app data root
  (`voices/library.json` + a binary float file), **outside** the History recording folders and outside
  `SpeakerExportOptions`, so no export, backup of a recording or share can contain it. No audio is stored: vectors only; the
  `sourceRecordingId` is a back-reference for the user's own "where did this come from" view and is dropped on Forget.
- **`VoiceMatcher`**: person score = cosine of the query to the person's centroid (mean of the stored unit vectors),
  max over a person's vectors as a second opinion; applies the thresholds of section 7; returns
  `Named(person, score) | Suggest(person, score) | Unknown`.
- **Enrollment** only on a user action in History: when the user names a speaker (`SpeakerDirectory.Rename`) the sheet
  offers "Remember this voice" (consent text, off by default, a switch in Settings > Speakers > Voices). A job
  (`VoiceEnrollWorker`, same queue and conditions as `DiarizeJobWorker`) reads the recording's audio **already in History**,
  takes the exclusive speech of the person's channels from the run turns, builds windows of 2 to 3 s, embeds them, stores the
  centroid vectors, and the audio is not copied. Needs at least 10 s of exclusive speech, otherwise it says so.
- **Dedupe rules** (the user is always asked, nothing is merged silently):
  1. *One voice, two names*: before saving, match the new vector to every person; centroid cosine at least 0.60 ->
     "This sounds like Anna. Add to Anna, or keep as a separate person?"; if the user keeps it separate it is remembered
     (a pair flagged `notSame`) so it is not asked again.
  2. *One name, two voices*: names are compared after normalisation (trim, case-fold, aliases). The same name with a vector below
     0.45 against the existing centroid -> "A different voice called Anna? Add as a second voice of Anna / separate person /
     cancel". A person may hold several voice clusters (an old and a new microphone), each its own centroid; the library
     reports duplicates between persons on demand ("Find duplicates").
  3. Library **never learns by itself**: a vector is added only by the user's "Remember" or by confirming a live suggestion;
     no running average (drift and pollution).
- **Privacy surface**: switch off by default; consent text; "Forget voice" (deletes a person's vectors; the name remains in the
  recordings where it was typed); "Delete all voices" (deletes the files); the library file excluded from update/export
  code paths; nothing leaves the machine (no telemetry, no sync); wording in the 16 interface languages through `Loc`.
- **VBx note (answer to the coordinator's question; not implemented, not measured)**: pyannote `community-1` runs VBx over
  WeSpeaker embeddings (a Bayesian HMM over a sequence of x-vectors, with PLDA parameters; per its model card and the VBx paper).
  For us it would matter only to **link Sortformer channels beyond 8 speakers or across a very long recording** (the arrival-order
  cache of the streaming diarizer forgets and may re-use a channel; also useful after a pause/resume). VBx needs a PLDA model
  trained on speaker data (no ready ONNX/PLDA files for a 192-d CAM++, and training data of our own is not available), and the
  repository has no clustering code. A much simpler thing is enough for the spike's scale: cosine agglomerative clustering of the
  per-window embeddings of each channel with a merge threshold of about 0.60 (the duplicate threshold of section 7), done
  offline after Stop (`DiarizeJobWorker` r2) and optionally on a rolling window live. Worth building only if the 8-speaker
  limit or channel swaps turn out to matter in real use; to measure: channel swaps on a one-hour recording, **unmeasured**.

### 8.3 Phase 3: live names

- Inside `LiveDiarizationStage`: a **`LiveVoiceNamer`** with a per-channel ring buffer of the channel's exclusive speech (audio
  kept only in memory, at most 10 s per channel, dropped on Stop; never written to disk). Every 1 s it embeds the last
  `min(accumulated, 5 s)` of a channel that spoke in the last second (one embedding per second in a one-speaker
  stretch: 0.03 busy seconds per audio second measured; overlapping speakers: one per speaking channel).
- Per-channel state machine with hysteresis: **Unknown** (less than 2 s) -> **Suggested** (0.50, at least 2 s) -> **Named**
  (0.58 in 2 consecutive windows, at least 3 s). Named is sticky; it is dropped to Unknown only after 3 consecutive windows
  below 0.45 (channel reassigned by the diarizer). A different library person with a higher score in 2 consecutive
  windows replaces a name.
- A name becomes a **recording-local person** (`SpeakerPersonInfo.Name` = library name, with a back-reference to the library
  person in `ExtensionData`) mapped by the run's channel map (`SpeakerDirectory.ApplyRun`), so the existing Transcript, filter,
  export and chat features just see a named person. Earlier phrases of that channel are relabelled when the name is reached
  (the labels are by time, so this is a map change, not a rewrite).
- A "Name this voice" prompt for a Named-less long speaker (more than 20 s of speech) leads to the Phase 2 enrollment (consent
  already given), at most once per speaker per recording.
- After Stop: the offline run `r2` channels are matched against the library with their full exclusive speech (more audio, better
  scores) and names are carried from `r1` by `SpeakerMatcher`; conflicts (a name in `r1`, another in `r2`) are shown, not resolved.
- Settings: `Speakers.VoiceLibrary.Enabled` (default false), `Speakers.VoiceLibrary.LiveNames` (default true once enabled, off on
  phones until a device test passes, as the History design does for live labels).

## 9. Unmeasured and risks

- **Cross-session / cross-device identification**: not measurable with Common Voice (one session per client). The largest
  risk to the accept rates. A small opt-in recorded set with consent (the maintainer's own voice in several rooms/devices) or an
  AMI-style multi-meeting set is needed before thresholds are frozen.
- Real meetings: overlap, far field, laughter, one speaker with changing distance. The conversations here are synthetic,
  loudness-normalised, 15 % overlap turn changes.
- Phone CPU/RAM, resident memory of embedder + diarizer + ASR, battery.
- More than 8 speakers, channel swaps in an hour-long recording, VBx (8.2).
- TitaNet-small in C# (no feature port at the time; measured in section 12.7), Parakeet Ultra INT4 weights themselves, the ONNX
  conversion of the 3D-Speaker checkpoint by us (the file measured is the sherpa-onnx export).
- Identical weights of the pyannote copy of WeSpeaker ResNet34-LM vs the official ONNX (stated by the card, not checked here:
  the `.bin` was not opened).
- PLDA. (Score normalisation, margin rules and a larger impostor set were measured in section 11.)
- The 90 % right-name rate at 1 s. (The 3 to 6 % false-name rate of the DEV-chosen thresholds (5.3) was re-measured with 1400 to 2200 DEV
  impostors in section 11: 0.3 to 1.4 % at a 1 % target for 2 s and 3 s probes.)
- Legal/provenance questions of the training data and biometric-data rules (GDPR "special category" for voice used to identify a
  person): the opt-in, local-only design is the mitigation, a legal read is a maintainer decision.

## 10. Reproduction (everything heavy lives in `F:\nemotron-speech\speaker-id\`, not in git)

```
# models (ONNX only): sherpa-onnx release speaker-recongition-models and the official WeSpeaker HF repos -> F:\...\models
pip install --target F:\...\pylib kaldi-native-fbank
python tools/SpeakerIdBench/fetch_cv_clients.py --audio Test-Audio/cv17 --out F:\...\meta   # proves CV17 audio has no repeats
python tools/SpeakerIdBench/scan_cv_clients.py --lang en --out F:\...\meta ; ... --lang ru     # metadata of the full test splits
python tools/SpeakerIdBench/download_cv_selected.py --root F:\...                              # the audio subset (316 MB)
python tools/SpeakerIdBench/embed_clips.py                                                     # clip embeddings, all models
python tools/SpeakerIdBench/eval_verification.py ; eval_ident.py [--snr 10] ; op_curve.py ; dedupe_curve.py
python tools/SpeakerIdBench/conv_ident.py [--snr 10]            # conversations -> live diarizer channels -> identification
python tools/SpeakerIdBench/report_tables.py F:\...             # markdown tables
dotnet build tools/SpeakerIdBench -c Release -o F:\...\bin
dotnet F:\...\bin\SpeakerIdBench.dll parity|cost|combined ...   # C# features, ms per embedding, ASR + diarizer + embedder
python tools/SpeakerIdBench/compare_parity.py <model> <wav> F:\...\bin
```

`tools/SpeakerIdBench` is standalone (not in `NemotronSpeech.slnx`), like `tools/DiarBench`. Raw results
(`verification.json`, `ident*.json`, `conv_ident*.json`, `opcurve.txt`, `combined*.log`) are in the F: folder.

## 11. Large libraries (20 to 1000 people)

Status: measured 2026-12-14 (branch `worktree-agent-a475ed5b8bc8fd8a8`, not merged), CAM++ zh-en advanced only, cosine on
L2-normalised 192-d vectors. Section 7's accept threshold of 0.58 was measured with libraries of about 8 to 150 people and
tuned on TEST. This section measures the open-set behaviour as the library grows, with thresholds picked on DEV only and
every number below taken from TEST people.

**Short answer.** A fixed accept threshold does not survive a growing library. At 0.58 and a 3 s clean probe the share of
not-enrolled people who get a name is 0.14 % at 20 people, 0.75 % at 100, 2.0 % at 300 and 5.4 % at 1000 (en); the wrong-name
rate for enrolled people grows from 0.04 % to 0.9 %. The right-name rate does not change with the library size (92 %). The
threshold that keeps unknown-named at 1 % rises by about 0.06 per decade of library size (3 s en: 0.528 at 20 people, 0.644 at
1000), and it costs right-names (97.5 % at 20, 83.6 % at 1000, clean). Everything below is about how to pay that cost
back.

### 11.1 Data and method

- **Source**: Common Voice 17 (`fixie-ai/common_voice_17_0` through the datasets-server, metadata scan + only the needed
  audio, sequential with back-off). en: test split (clients with 2 to 3 clips can be enrolled, clients with 1 clip are
  impostors only); ru: test + validation splits (clients with at least 5 clips can be enrolled; 400 ru impostors per side
  with 1 to 4 clips, first clip only). Clients present in two splits were dropped. Client ids are 16-hex prefixes on `F:` only.
- **Pools** (split by client, crc32 parity, so nobody is on both sides): en DEV 1100 enrollable + 1438 impostor-only people,
  TEST 1100 + 2200; ru DEV 500 + 203, TEST 500 + 400. A slice of the DEV impostor-only people (en 762, ru 197) is reserved as
  the s-norm cohort and is never evaluated. Data: 8824 en and 5800 ru clips (1.3 GB flac), embeddings 47 MB.
- **Enrolment**: the speech-only frames of the person's first clip (about 3 to 5 s) = one vector; for ru additionally the first
  3 clips (about 12 to 15 s) for the multi-clip variants (11.4d). **Probe** = a window of exactly 2, 3 or 5 s of speech
  (energy-VAD frames, as in section 3) cut from the person's other clip(s) (en: clip 2 or 2 to 3; ru: clips 4 to 5; impostor-only
  people: their only clip), at most 2 non-overlapping windows per length; clean, or with 10 dB pink noise on the probe
  (enrolment stays clean, the recipe of 5.2).
- **Libraries**: L people drawn at random from the enrollable pool of one side; 150 draws for L = 20, 50, 100, 100 for 300, 60 for 1000.
  Known probe = its owner is in the library; impostor probe = its owner is not (other enrollable people plus impostor-only
  people). Per draw the best score decides: accept (name given) if it is at least T and, where stated, the margin to the second
  best is at least m; "maybe" (a name only suggested) if it is below T but at least the suggest threshold (0.50 fixed, or the DEV
  threshold at which 5 % of impostors score at least that); else unknown. **right** / **wrong** are shares of known
  probes; **unknown-named** is the share of impostor probes that get a name (the figure that must stay near 1 %).
- **DEV picks, TEST reports**: every threshold ("DEV 1 %") is the smallest T for which at most 1 % (or 0.5 %) of DEV impostor
  probes, pooled over all DEV draws of the same probe length, library size and noise condition, are accepted; it is then
  applied to the TEST draws. Rules fitted on DEV (11.4a) are checked on TEST draws.
- **Statistics, so you can judge the noise**: probes per side (en / ru): 2 s: DEV 3119 / 1167, TEST 3939 / 1375; 3 s: DEV 1798 / 940,
  TEST 2192 / 1058; 5 s: DEV 444 / 509, TEST 561 / 543 (people with a probe of the length: en 3 s 714 TEST owners, en 5 s 238).
  The English **5 s cells are thin** (about 320 impostor probes), the TEST unknown-named of a DEV-1 % threshold there runs 1.0
  to 1.7 %. Libraries of 1000 are drawn from 1100 people and libraries of 300 (ru) from 500, so draws overlap heavily: the
  quoted spread underestimates the true uncertainty. Across draws the right-name rate of a 3 s en cell has a standard
  deviation of 0.5 points (L = 1000) to 3.9 points (L = 20, 14 known probes per draw); the unknown-named rate 0.07 to 0.5 points.
- **Common Voice has one session per client, so every accept/right rate here is an upper bound** for real use (another day,
  room or microphone lowers same-person scores; impostors do not get easier). The recommended rule below should be re-checked
  on recordings of the same person across sessions before it is frozen. A real library is also not a random sample of a
  language community: relatives or similar voices in one library would score higher than random pairs (**unmeasured**).

### 11.2 Fixed thresholds (accept 0.58, suggest 0.50), TEST

| lang | probe | library | clean: right | wrong | maybe | unknown-named | unknown-maybe | 10 dB: right | wrong | unknown-named |
|---|---|---|---|---|---|---|---|---|---|---|
| en | 2 s | 20 | 85.4 | 0.03 | 9.9 | 0.08 | 1.3 | 58.9 | 0.03 | 0.04 |
| en | 2 s | 50 | 84.8 | 0.02 | 10.2 | 0.21 | 3.1 | 60.3 | 0.04 | 0.11 |
| en | 2 s | 100 | 84.9 | 0.09 | 10.0 | 0.43 | 5.9 | 60.2 | 0.10 | 0.24 |
| en | 2 s | 300 | 84.9 | 0.14 | 10.1 | 1.19 | 14.0 | 59.8 | 0.28 | 0.63 |
| en | 2 s | 1000 | 84.6 | 0.56 | 10.6 | 3.42 | 29.8 | 59.3 | 1.01 | 1.80 |
| en | 3 s | 20 | 92.6 | 0.04 | 6.0 | 0.14 | 2.1 | 77.1 | 0.13 | 0.10 |
| en | 3 s | 50 | 92.4 | 0.03 | 5.5 | 0.36 | 4.8 | 78.5 | 0.11 | 0.23 |
| en | 3 s | 100 | 92.2 | 0.17 | 5.7 | 0.75 | 8.9 | 78.4 | 0.20 | 0.48 |
| en | 3 s | 300 | 92.6 | 0.30 | 5.2 | 2.00 | 19.8 | 78.6 | 0.32 | 1.28 |
| en | 3 s | 1000 | 92.1 | 0.92 | 5.6 | 5.43 | 36.1 | 78.1 | 0.88 | 3.57 |
| en | 5 s | 20 | 96.2 | 0.00 | 1.2 | 0.40 | 3.4 | 90.1 | 0.00 | 0.28 |
| en | 5 s | 50 | 96.1 | 0.00 | 2.4 | 1.05 | 7.8 | 89.6 | 0.00 | 0.68 |
| en | 5 s | 100 | 95.7 | 0.00 | 2.6 | 2.00 | 13.6 | 89.0 | 0.15 | 1.39 |
| en | 5 s | 300 | 95.6 | 0.00 | 2.7 | 5.30 | 27.0 | 88.5 | 0.20 | 3.65 |
| en | 5 s | 1000 | 95.5 | 0.00 | 3.6 | 13.81 | 40.6 | 88.2 | 0.73 | 9.48 |
| ru | 2 s | 20 | 77.0 | 0.04 | 13.5 | 0.30 | 3.5 | 47.3 | 0.05 | 0.10 |
| ru | 2 s | 50 | 77.7 | 0.16 | 13.8 | 0.80 | 7.8 | 47.9 | 0.12 | 0.24 |
| ru | 2 s | 100 | 77.3 | 0.27 | 14.3 | 1.50 | 14.1 | 48.1 | 0.22 | 0.49 |
| ru | 2 s | 300 | 77.0 | 0.90 | 15.4 | 3.88 | 28.6 | 47.8 | 0.82 | 1.30 |
| ru | 3 s | 20 | 86.6 | 0.08 | 6.9 | 0.49 | 5.5 | 65.6 | 0.02 | 0.15 |
| ru | 3 s | 50 | 87.5 | 0.09 | 6.8 | 1.30 | 12.1 | 66.1 | 0.14 | 0.39 |
| ru | 3 s | 100 | 87.3 | 0.27 | 7.1 | 2.56 | 20.7 | 66.0 | 0.27 | 0.79 |
| ru | 3 s | 300 | 87.2 | 0.97 | 8.0 | 6.76 | 38.3 | 66.0 | 0.89 | 1.96 |
| ru | 5 s | 20 | 89.9 | 0.10 | 6.3 | 0.92 | 8.0 | 79.8 | 0.04 | 0.29 |
| ru | 5 s | 50 | 91.4 | 0.21 | 5.4 | 2.31 | 17.3 | 81.3 | 0.11 | 0.71 |
| ru | 5 s | 100 | 90.6 | 0.43 | 6.3 | 4.48 | 28.3 | 80.9 | 0.18 | 1.42 |
| ru | 5 s | 300 | 90.7 | 1.60 | 5.9 | 10.96 | 47.2 | 80.9 | 0.80 | 3.64 |

Reading: right-names are flat in L (en 3 s: 92 % clean, 78 % at 10 dB; ru, one enrolment clip: 87 % / 66 %); only the
false rates grow. At 1000 people (en) 0.58 names 5.4 % of strangers (3 s) and 13.8 % (5 s: longer probes raise impostor
scores too), 1.8 % (2 s) to 9.5 % (5 s) at 10 dB. The 0.50 suggest threshold turns into a noise generator: the share of strangers that
receive a suggestion is 2 % at 20 people and 36 % (3 s en) at 1000. Section 7's 0.58 / 0.50 pair is only valid up to roughly
20 people (at 20 people en 0.1 to 0.4 %, ru 0.3 to 0.9 %).

### 11.3 Thresholds picked on DEV for unknown-named 1 % and 0.5 %, TEST result

| lang | probe | library | clean 1 %: T | right | wrong | maybe | unknown-named | clean 0.5 %: T | right | unknown-named | 10 dB 1 %: T | right | wrong | unknown-named | 10 dB 0.5 %: T | right | unknown-named |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| en | 2 s | 20 | 0.511 | 94.4 | 0.08 | 3.1 | 0.97 | 0.533 | 92.8 | 0.48 | 0.494 | 84.9 | 0.37 | 1.01 | 0.517 | 78.9 | 0.49 |
| en | 2 s | 50 | 0.539 | 91.1 | 0.03 | 5.0 | 0.98 | 0.558 | 88.1 | 0.52 | 0.521 | 79.0 | 0.21 | 1.02 | 0.539 | 74.3 | 0.55 |
| en | 2 s | 100 | 0.558 | 88.1 | 0.12 | 6.0 | 1.05 | 0.577 | 85.8 | 0.49 | 0.541 | 73.5 | 0.36 | 1.06 | 0.560 | 67.8 | 0.51 |
| en | 2 s | 300 | 0.587 | 83.9 | 0.10 | 7.4 | 0.93 | 0.604 | 81.1 | 0.41 | 0.569 | 64.1 | 0.38 | 1.00 | 0.584 | 58.3 | 0.56 |
| en | 2 s | 1000 | 0.620 | 76.7 | 0.17 | 9.5 | 0.52 | 0.646 | 67.7 | 0.17 | 0.595 | 52.8 | 0.76 | 0.94 | 0.607 | 48.2 | 0.59 |
| en | 3 s | 20 | 0.528 | 97.5 | 0.13 | 1.3 | 0.99 | 0.550 | 95.6 | 0.46 | 0.513 | 90.0 | 0.44 | 0.98 | 0.535 | 87.2 | 0.49 |
| en | 3 s | 50 | 0.555 | 95.0 | 0.07 | 3.0 | 1.01 | 0.575 | 93.2 | 0.44 | 0.538 | 86.9 | 0.15 | 1.02 | 0.557 | 83.4 | 0.51 |
| en | 3 s | 100 | 0.577 | 92.6 | 0.17 | 4.7 | 0.85 | 0.594 | 90.9 | 0.45 | 0.560 | 83.2 | 0.26 | 0.96 | 0.582 | 78.2 | 0.44 |
| en | 3 s | 300 | 0.600 | 90.7 | 0.16 | 4.5 | 1.03 | 0.619 | 88.4 | 0.49 | 0.591 | 76.1 | 0.20 | 0.75 | 0.604 | 72.2 | 0.52 |
| en | 3 s | 1000 | 0.644 | 83.6 | 0.00 | 7.9 | 0.30 | 0.664 | 78.9 | 0.15 | 0.621 | 62.2 | 0.32 | 0.78 | 0.642 | 53.6 | 0.22 |
| en | 5 s | 20 | 0.547 | 96.6 | 0.00 | 0.8 | 1.06 | 0.570 | 96.2 | 0.57 | 0.537 | 94.0 | 0.00 | 1.07 | 0.556 | 92.3 | 0.47 |
| en | 5 s | 50 | 0.577 | 96.1 | 0.00 | 2.0 | 1.16 | 0.596 | 95.7 | 0.59 | 0.560 | 92.1 | 0.05 | 1.05 | 0.580 | 89.6 | 0.68 |
| en | 5 s | 100 | 0.599 | 95.2 | 0.00 | 1.5 | 0.98 | 0.612 | 94.9 | 0.65 | 0.584 | 88.3 | 0.15 | 1.21 | 0.603 | 85.5 | 0.68 |
| en | 5 s | 300 | 0.618 | 94.2 | 0.00 | 0.9 | 1.67 | 0.631 | 93.3 | 1.09 | 0.605 | 83.1 | 0.20 | 1.68 | 0.612 | 80.0 | 1.27 |
| en | 5 s | 1000 | 0.649 | 92.2 | 0.00 | 2.4 | 1.69 | 0.663 | 89.7 | 0.87 | 0.624 | 78.3 | 0.00 | 2.30 | 0.629 | 77.5 | 2.01 |
| ru | 2 s | 20 | 0.547 | 84.3 | 0.14 | 7.4 | 0.88 | 0.570 | 79.3 | 0.43 | 0.519 | 69.0 | 0.20 | 0.83 | 0.538 | 62.8 | 0.44 |
| ru | 2 s | 50 | 0.576 | 78.8 | 0.16 | 10.1 | 0.92 | 0.598 | 72.7 | 0.50 | 0.542 | 61.1 | 0.27 | 0.93 | 0.557 | 57.4 | 0.55 |
| ru | 2 s | 100 | 0.596 | 73.2 | 0.22 | 12.7 | 0.97 | 0.612 | 69.1 | 0.68 | 0.557 | 57.4 | 0.34 | 1.07 | 0.570 | 52.3 | 0.62 |
| ru | 2 s | 300 | 0.621 | 65.2 | 0.38 | 13.6 | 1.19 | 0.640 | 59.5 | 0.63 | 0.577 | 49.3 | 0.82 | 1.39 | 0.598 | 40.5 | 0.69 |
| ru | 3 s | 20 | 0.563 | 88.6 | 0.12 | 4.5 | 0.89 | 0.586 | 85.7 | 0.38 | 0.537 | 76.8 | 0.10 | 0.83 | 0.556 | 72.9 | 0.41 |
| ru | 3 s | 50 | 0.591 | 85.7 | 0.06 | 6.3 | 0.85 | 0.607 | 82.8 | 0.52 | 0.559 | 72.9 | 0.20 | 0.90 | 0.577 | 68.0 | 0.43 |
| ru | 3 s | 100 | 0.606 | 82.6 | 0.11 | 7.3 | 1.13 | 0.628 | 78.7 | 0.52 | 0.576 | 67.8 | 0.27 | 0.89 | 0.596 | 61.1 | 0.43 |
| ru | 3 s | 300 | 0.635 | 76.2 | 0.29 | 9.8 | 1.13 | 0.646 | 73.7 | 0.59 | 0.601 | 59.2 | 0.52 | 0.92 | 0.616 | 53.7 | 0.53 |
| ru | 5 s | 20 | 0.578 | 90.2 | 0.10 | 5.2 | 0.97 | 0.602 | 87.9 | 0.46 | 0.552 | 85.7 | 0.10 | 0.94 | 0.575 | 80.8 | 0.40 |
| ru | 5 s | 50 | 0.606 | 88.6 | 0.15 | 4.9 | 0.93 | 0.629 | 87.2 | 0.44 | 0.580 | 81.3 | 0.11 | 0.69 | 0.603 | 76.8 | 0.27 |
| ru | 5 s | 100 | 0.624 | 87.0 | 0.16 | 4.3 | 1.07 | 0.650 | 84.8 | 0.60 | 0.600 | 76.5 | 0.05 | 0.59 | 0.619 | 71.8 | 0.27 |
| ru | 5 s | 300 | 0.653 | 84.4 | 0.66 | 4.0 | 1.73 | 0.722 | 66.5 | 0.22 | 0.627 | 68.8 | 0.37 | 0.57 | 0.637 | 65.6 | 0.27 |

Reading: the DEV-picked threshold transfers: over the 36 cells of 2 s and 3 s probes (en, ru, clean, 10 dB, all library sizes)
the TEST unknown-named of the 1 % threshold is 0.30 to 1.39 %, 26 of the 36 within 0.75 to 1.05 % (lowest 0.30 % at en 3 s
L = 1000, where the DEV estimate rests on about 20 events; highest 1.39 % at ru 2 s L = 300 with noise); for the 0.5 % target
it is 0.15 to 0.69 %. The 5 s cells overshoot at large L (en L = 1000: 1.7 % clean, 2.3 % at 10 dB; ru L = 300: 1.7 %), where the
impostor set is thin.
This answers the open point of 5.3 (3 to 7 % false names from DEV thresholds): with about 1500 to 2200 DEV impostor
people instead of a few dozen the DEV threshold is within about +0.4 / -0.7 points of the target (2 s and 3 s). The price is visible in
the right-name column: for 3 s en it falls from 97.5 % (20 people) to 83.6 % (1000), for ru (one enrolment clip) from 88.6 %
to 76.2 % (300), with 10 dB noise from 90.0 % to 62.2 % (en). The threshold also depends on the noise: the 10 dB
threshold is 0.009 to 0.044 lower than the clean one at the same target (mean 0.023), because noisy impostors score lower too, but an
app cannot tell which one applies, so use the clean (higher) one or the pooled one in 11.4a.

Suggest tier: the DEV threshold at which 5 % of impostors score at least that is 0.03 to 0.06 below the accept
threshold (usually 0.05 to 0.06) (en 3 s: 0.468 at 20 people, 0.593 at 1000; ru 3 s: 0.505 at 20, 0.589 at 300); with it, 2.7 to 4.5 % of the
impostors get a suggestion and the suggestion for a known person names the right one in 91 to 100 % of the cases (`maybe` vs `of which right`):

| lang | probe | library | T_accept | T_suggest | clean: maybe | of which right | impostors that get a suggestion |
|---|---|---|---|---|---|---|---|
| en | 2 s | 20 | 0.511 | 0.452 | 3.1 | 3.0 | 4.1 |
| en | 2 s | 50 | 0.539 | 0.486 | 5.0 | 4.9 | 4.0 |
| en | 2 s | 100 | 0.558 | 0.509 | 6.0 | 5.9 | 3.8 |
| en | 2 s | 300 | 0.587 | 0.540 | 7.4 | 7.2 | 3.9 |
| en | 2 s | 1000 | 0.620 | 0.574 | 9.5 | 9.0 | 3.7 |
| en | 3 s | 20 | 0.528 | 0.468 | 1.3 | 1.3 | 4.0 |
| en | 3 s | 50 | 0.555 | 0.502 | 3.0 | 2.8 | 3.9 |
| en | 3 s | 100 | 0.577 | 0.525 | 4.7 | 4.6 | 4.2 |
| en | 3 s | 300 | 0.600 | 0.558 | 4.5 | 4.2 | 3.8 |
| en | 3 s | 1000 | 0.644 | 0.593 | 7.9 | 7.2 | 3.4 |
| en | 5 s | 20 | 0.547 | 0.489 | 0.8 | 0.8 | 3.9 |
| en | 5 s | 50 | 0.577 | 0.524 | 2.0 | 2.0 | 3.8 |
| en | 5 s | 100 | 0.599 | 0.547 | 1.5 | 1.5 | 4.1 |
| en | 5 s | 300 | 0.618 | 0.584 | 0.9 | 0.9 | 2.7 |
| en | 5 s | 1000 | 0.649 | 0.615 | 2.4 | 2.4 | 3.4 |
| ru | 2 s | 20 | 0.547 | 0.489 | 7.4 | 7.1 | 4.3 |
| ru | 2 s | 50 | 0.576 | 0.522 | 10.1 | 9.7 | 3.7 |
| ru | 2 s | 100 | 0.596 | 0.544 | 12.7 | 12.1 | 3.6 |
| ru | 2 s | 300 | 0.621 | 0.577 | 13.6 | 13.0 | 3.3 |
| ru | 3 s | 20 | 0.563 | 0.505 | 4.5 | 4.3 | 4.5 |
| ru | 3 s | 50 | 0.591 | 0.538 | 6.3 | 6.1 | 4.3 |
| ru | 3 s | 100 | 0.606 | 0.559 | 7.3 | 7.0 | 3.9 |
| ru | 3 s | 300 | 0.635 | 0.589 | 9.8 | 9.4 | 3.6 |
| ru | 5 s | 20 | 0.578 | 0.520 | 5.2 | 5.0 | 4.4 |
| ru | 5 s | 50 | 0.606 | 0.554 | 4.9 | 4.8 | 4.2 |
| ru | 5 s | 100 | 0.624 | 0.576 | 4.3 | 4.0 | 4.0 |
| ru | 5 s | 300 | 0.653 | 0.607 | 4.0 | 3.6 | 2.9 |

### 11.4 The mitigations

**a. Threshold that grows with the library size.** Fit T(L) = a + b * log10(L) on the DEV thresholds of the library
sizes, using clean and 10 dB DEV impostors pooled, then apply on TEST. The fit reproduces the DEV thresholds to within about
0.01 and its TEST behaviour is in the table. The slope is the same for all probe lengths and both languages (b = 0.054 to
0.066 for the 1 % target, 0.055 to 0.069 for 0.5 %); the intercept is 0.43 to 0.50. With the pooled threshold the clean probes
see 0.65 to 1.5 % unknown-named in en (2 s and 3 s; 5 s up to 2.4 %) and 1.1 to 2.1 % in ru, the 10 dB probes 0.3 to 0.8 % (en 5 s up to 1.4 %, ru up to 0.55 %): the pooled
target is a compromise between the two conditions.

| lang | probe | target | a | b | L | T(DEV exact) | T(rule) | clean: right | unknown-named | 10 dB: right | unknown-named |
|---|---|---|---|---|---|---|---|---|---|---|---|
| en | 2 s | 1 % | 0.427 | 0.060 | 20 | 0.504 | 0.506 | 94.9 | 1.13 | 81.8 | 0.71 |
| en | 2 s | 1 % | 0.427 | 0.060 | 50 | 0.531 | 0.530 | 92.5 | 1.31 | 76.6 | 0.74 |
| en | 2 s | 1 % | 0.427 | 0.060 | 100 | 0.551 | 0.548 | 89.8 | 1.47 | 71.8 | 0.77 |
| en | 2 s | 1 % | 0.427 | 0.060 | 300 | 0.579 | 0.577 | 85.9 | 1.36 | 61.0 | 0.71 |
| en | 2 s | 1 % | 0.427 | 0.060 | 1000 | 0.606 | 0.609 | 79.6 | 0.93 | 47.6 | 0.56 |
| en | 2 s | 0.5 % | 0.449 | 0.060 | 20 | 0.525 | 0.526 | 93.5 | 0.59 | 76.2 | 0.36 |
| en | 2 s | 0.5 % | 0.449 | 0.060 | 50 | 0.550 | 0.550 | 89.3 | 0.68 | 71.1 | 0.35 |
| en | 2 s | 0.5 % | 0.449 | 0.060 | 100 | 0.570 | 0.568 | 86.7 | 0.70 | 64.6 | 0.38 |
| en | 2 s | 0.5 % | 0.449 | 0.060 | 300 | 0.597 | 0.596 | 82.3 | 0.59 | 51.9 | 0.34 |
| en | 2 s | 0.5 % | 0.449 | 0.060 | 1000 | 0.627 | 0.628 | 74.1 | 0.38 | 39.9 | 0.31 |
| en | 3 s | 1 % | 0.435 | 0.066 | 20 | 0.521 | 0.521 | 97.5 | 1.22 | 89.0 | 0.76 |
| en | 3 s | 1 % | 0.435 | 0.066 | 50 | 0.547 | 0.548 | 95.6 | 1.27 | 85.5 | 0.76 |
| en | 3 s | 1 % | 0.435 | 0.066 | 100 | 0.570 | 0.568 | 93.8 | 1.25 | 81.5 | 0.76 |
| en | 3 s | 1 % | 0.435 | 0.066 | 300 | 0.597 | 0.599 | 90.7 | 1.06 | 73.9 | 0.61 |
| en | 3 s | 1 % | 0.435 | 0.066 | 1000 | 0.635 | 0.634 | 85.1 | 0.65 | 58.1 | 0.54 |
| en | 3 s | 0.5 % | 0.461 | 0.063 | 20 | 0.543 | 0.543 | 96.1 | 0.59 | 85.3 | 0.37 |
| en | 3 s | 0.5 % | 0.461 | 0.063 | 50 | 0.568 | 0.568 | 93.9 | 0.60 | 81.7 | 0.37 |
| en | 3 s | 0.5 % | 0.461 | 0.063 | 100 | 0.590 | 0.587 | 91.2 | 0.61 | 76.6 | 0.36 |
| en | 3 s | 0.5 % | 0.461 | 0.063 | 300 | 0.611 | 0.617 | 89.0 | 0.53 | 65.4 | 0.31 |
| en | 3 s | 0.5 % | 0.461 | 0.063 | 1000 | 0.652 | 0.649 | 82.7 | 0.24 | 50.4 | 0.21 |
| en | 5 s | 1 % | 0.476 | 0.054 | 20 | 0.542 | 0.547 | 96.6 | 1.06 | 93.5 | 0.74 |
| en | 5 s | 1 % | 0.476 | 0.054 | 50 | 0.568 | 0.568 | 96.4 | 1.51 | 90.1 | 0.85 |
| en | 5 s | 1 % | 0.476 | 0.054 | 100 | 0.594 | 0.585 | 95.2 | 1.64 | 88.3 | 1.19 |
| en | 5 s | 1 % | 0.476 | 0.054 | 300 | 0.612 | 0.611 | 94.6 | 2.00 | 80.3 | 1.27 |
| en | 5 s | 1 % | 0.476 | 0.054 | 1000 | 0.634 | 0.639 | 93.4 | 2.38 | 74.7 | 1.38 |
| en | 5 s | 0.5 % | 0.494 | 0.055 | 20 | 0.565 | 0.566 | 96.2 | 0.63 | 90.8 | 0.36 |
| en | 5 s | 0.5 % | 0.494 | 0.055 | 50 | 0.591 | 0.588 | 95.7 | 0.77 | 87.8 | 0.54 |
| en | 5 s | 0.5 % | 0.494 | 0.055 | 100 | 0.606 | 0.605 | 95.2 | 0.76 | 83.6 | 0.64 |
| en | 5 s | 0.5 % | 0.494 | 0.055 | 300 | 0.624 | 0.631 | 93.3 | 1.09 | 77.6 | 0.67 |
| en | 5 s | 0.5 % | 0.494 | 0.055 | 1000 | 0.663 | 0.660 | 89.7 | 1.16 | 69.3 | 0.80 |
| ru | 2 s | 1 % | 0.460 | 0.059 | 20 | 0.536 | 0.537 | 86.1 | 1.25 | 63.1 | 0.45 |
| ru | 2 s | 1 % | 0.460 | 0.059 | 50 | 0.561 | 0.561 | 82.0 | 1.55 | 56.1 | 0.45 |
| ru | 2 s | 1 % | 0.460 | 0.059 | 100 | 0.581 | 0.579 | 77.5 | 1.61 | 49.0 | 0.51 |
| ru | 2 s | 1 % | 0.460 | 0.059 | 300 | 0.606 | 0.607 | 69.4 | 2.09 | 37.8 | 0.55 |
| ru | 2 s | 0.5 % | 0.474 | 0.063 | 20 | 0.557 | 0.556 | 82.5 | 0.70 | 57.2 | 0.21 |
| ru | 2 s | 0.5 % | 0.474 | 0.063 | 50 | 0.581 | 0.582 | 77.1 | 0.77 | 47.3 | 0.22 |
| ru | 2 s | 0.5 % | 0.474 | 0.063 | 100 | 0.599 | 0.601 | 72.3 | 0.92 | 39.7 | 0.23 |
| ru | 2 s | 0.5 % | 0.474 | 0.063 | 300 | 0.631 | 0.631 | 63.0 | 0.77 | 28.6 | 0.08 |
| ru | 3 s | 1 % | 0.480 | 0.057 | 20 | 0.552 | 0.554 | 90.0 | 1.20 | 73.6 | 0.45 |
| ru | 3 s | 1 % | 0.480 | 0.057 | 50 | 0.577 | 0.576 | 87.8 | 1.50 | 68.1 | 0.45 |
| ru | 3 s | 1 % | 0.480 | 0.057 | 100 | 0.597 | 0.593 | 85.0 | 1.59 | 62.4 | 0.50 |
| ru | 3 s | 1 % | 0.480 | 0.057 | 300 | 0.618 | 0.620 | 79.9 | 1.89 | 52.9 | 0.35 |
| ru | 3 s | 0.5 % | 0.500 | 0.057 | 20 | 0.572 | 0.574 | 87.4 | 0.64 | 68.3 | 0.17 |
| ru | 3 s | 0.5 % | 0.500 | 0.057 | 50 | 0.599 | 0.596 | 85.0 | 0.72 | 61.6 | 0.21 |
| ru | 3 s | 0.5 % | 0.500 | 0.057 | 100 | 0.612 | 0.613 | 81.1 | 0.82 | 54.4 | 0.21 |
| ru | 3 s | 0.5 % | 0.500 | 0.057 | 300 | 0.640 | 0.640 | 75.0 | 0.94 | 45.4 | 0.17 |
| ru | 5 s | 1 % | 0.495 | 0.059 | 20 | 0.570 | 0.572 | 90.4 | 1.13 | 81.2 | 0.47 |
| ru | 5 s | 1 % | 0.495 | 0.059 | 50 | 0.597 | 0.595 | 89.6 | 1.55 | 78.9 | 0.37 |
| ru | 5 s | 1 % | 0.495 | 0.059 | 100 | 0.614 | 0.613 | 87.3 | 1.53 | 73.4 | 0.35 |
| ru | 5 s | 1 % | 0.495 | 0.059 | 300 | 0.639 | 0.641 | 85.0 | 1.94 | 64.0 | 0.27 |
| ru | 5 s | 0.5 % | 0.500 | 0.069 | 20 | 0.590 | 0.590 | 88.7 | 0.70 | 78.1 | 0.18 |
| ru | 5 s | 0.5 % | 0.500 | 0.069 | 50 | 0.619 | 0.617 | 87.5 | 0.61 | 72.9 | 0.16 |
| ru | 5 s | 0.5 % | 0.500 | 0.069 | 100 | 0.633 | 0.638 | 85.6 | 0.77 | 65.1 | 0.08 |
| ru | 5 s | 0.5 % | 0.500 | 0.069 | 300 | 0.673 | 0.671 | 81.5 | 1.22 | 54.7 | 0.09 |

**b. Margin rule (best minus second best at least 0.05 or 0.08), 3 s probes.** On its own at 0.58 it only cuts the false
names, it does not fix them: en 3 s clean L = 1000: unknown-named 5.43 % to 3.03 % (m 0.05) to 1.61 % (m 0.08), right 92.1 % to 91.1 % to
89.3 %; ru L = 300: 6.76 % to 4.53 % to 2.87 %, right 87.2 % to 85.6 % to 83.1 %. Combined with a threshold re-picked on DEV the
margin buys little (right-name change from -1.5 to +2.0 points over the 3 s cells with L up to 300, both languages and conditions; at L = 1000 en +3.6 clean and +7.8 at 10 dB with
m 0.08, but there the unknown-named rate also rises from 0.30 to 0.84 % clean, so it is partly the DEV estimate, not the margin):
**an L-dependent threshold does the job, the margin is a small optional extra.**

| lang | probe | cond | library | 0.58: right / unk-named | +m 0.05: right / unk-named | +m 0.08: right / unk-named | DEV-1 %: T, right / unk-named | DEV-1 % + m 0.05: T, right / unk-named | DEV-1 % + m 0.08: T, right / unk-named |
|---|---|---|---|---|---|---|---|---|---|
| en | 3 s | clean | 20 | 92.6 / 0.14 | 92.6 / 0.13 | 92.6 / 0.13 | 0.528, 97.5 / 0.99 | 0.525, 97.3 / 0.98 | 0.523, 97.0 / 0.99 |
| en | 3 s | clean | 50 | 92.4 / 0.36 | 92.4 / 0.35 | 92.3 / 0.32 | 0.555, 95.0 / 1.01 | 0.551, 95.0 / 1.03 | 0.547, 95.3 / 1.03 |
| en | 3 s | clean | 100 | 92.2 / 0.75 | 92.0 / 0.68 | 91.8 / 0.60 | 0.577, 92.6 / 0.85 | 0.573, 92.8 / 0.90 | 0.565, 93.4 / 1.00 |
| en | 3 s | clean | 300 | 92.6 / 2.00 | 92.2 / 1.59 | 91.7 / 1.20 | 0.600, 90.7 / 1.03 | 0.597, 90.8 / 0.96 | 0.589, 90.8 / 0.99 |
| en | 3 s | clean | 1000 | 92.1 / 5.43 | 91.1 / 3.03 | 89.3 / 1.61 | 0.644, 83.6 / 0.30 | 0.641, 83.9 / 0.26 | 0.608, 87.2 / 0.84 |
| en | 3 s | snr10 | 20 | 77.1 / 0.10 | 77.0 / 0.09 | 77.0 / 0.09 | 0.513, 90.0 / 0.98 | 0.511, 89.8 / 0.97 | 0.508, 90.3 / 0.96 |
| en | 3 s | snr10 | 50 | 78.5 / 0.23 | 78.4 / 0.22 | 78.3 / 0.20 | 0.538, 86.9 / 1.02 | 0.535, 87.7 / 1.02 | 0.531, 87.7 / 1.03 |
| en | 3 s | snr10 | 100 | 78.4 / 0.48 | 78.2 / 0.44 | 77.9 / 0.38 | 0.560, 83.2 / 0.96 | 0.556, 83.2 / 0.99 | 0.549, 84.5 / 1.02 |
| en | 3 s | snr10 | 300 | 78.6 / 1.28 | 78.1 / 1.06 | 77.1 / 0.81 | 0.591, 76.1 / 0.75 | 0.585, 76.8 / 0.90 | 0.578, 77.5 / 0.89 |
| en | 3 s | snr10 | 1000 | 78.1 / 3.57 | 76.6 / 2.49 | 73.6 / 1.50 | 0.621, 62.2 / 0.78 | 0.606, 69.7 / 1.22 | 0.599, 70.0 / 0.92 |
| ru | 3 s | clean | 20 | 86.6 / 0.49 | 86.5 / 0.47 | 86.3 / 0.44 | 0.563, 88.6 / 0.89 | 0.561, 88.8 / 0.90 | 0.559, 88.7 / 0.89 |
| ru | 3 s | clean | 50 | 87.5 / 1.30 | 87.2 / 1.20 | 86.9 / 1.07 | 0.591, 85.7 / 0.85 | 0.590, 85.7 / 0.84 | 0.588, 85.5 / 0.84 |
| ru | 3 s | clean | 100 | 87.3 / 2.56 | 86.6 / 2.17 | 85.7 / 1.76 | 0.606, 82.6 / 1.13 | 0.604, 82.5 / 1.11 | 0.602, 82.2 / 1.00 |
| ru | 3 s | clean | 300 | 87.2 / 6.76 | 85.6 / 4.53 | 83.1 / 2.87 | 0.635, 76.2 / 1.13 | 0.624, 78.2 / 1.61 | 0.615, 78.0 / 1.28 |
| ru | 3 s | snr10 | 20 | 65.6 / 0.15 | 65.5 / 0.14 | 65.4 / 0.14 | 0.537, 76.8 / 0.83 | 0.536, 76.8 / 0.82 | 0.534, 76.7 / 0.85 |
| ru | 3 s | snr10 | 50 | 66.1 / 0.39 | 65.9 / 0.38 | 65.5 / 0.36 | 0.559, 72.9 / 0.90 | 0.557, 72.9 / 0.96 | 0.555, 72.6 / 0.94 |
| ru | 3 s | snr10 | 100 | 66.0 / 0.79 | 65.4 / 0.73 | 64.7 / 0.66 | 0.576, 67.8 / 0.89 | 0.572, 68.0 / 0.91 | 0.570, 67.8 / 0.80 |
| ru | 3 s | snr10 | 300 | 66.0 / 1.96 | 64.6 / 1.63 | 62.6 / 1.31 | 0.601, 59.2 / 0.92 | 0.601, 58.5 / 0.87 | 0.600, 57.7 / 0.69 |

**c. "Recent people first" tier** (the 10 most recent people use T_r, everybody else a stricter T_o; 3 s probes, the 10
recent people are a random 10 of the library, T_o picked on DEV so that the total unknown-named stays at 1 %). Two variants: A
keeps T_r = 0.58, B uses T_r = the DEV-1 % threshold of a 20-person library (the "normal" threshold). TEST, right-name rate for a
probe of a recent person / of an older person / unknown-named. Variant B: for en clean L = 1000 the recent people get 98.4 % instead
of 83.6 % (+14.8), the older ones 80.0 % instead of 83.6 % (-3.6); ru clean L = 300 +12.1 / -2.4; en 10 dB L = 1000 +25.0 / -9.3. So the
tier wins whenever more than a fraction p of the speech comes from the recent 10, with p = cost / (gain + cost): 0.20 (en clean
L = 1000), 0.32 (en clean L = 100: +4.1 / -1.9), 0.17 (ru clean L = 300). Real "who speaks" statistics are **unmeasured** (the
simulation draws the 10 recent people at random, and the 10 dB cases are worse than clean ones: p = 0.27). Variant A (T_r fixed at 0.58) is a pure gain only for large libraries (en clean L = 1000: recent 92.3 % / older 83.5 % against
83.6 % / 83.6 % with one threshold; ru L = 300: 86.6 / 73.8 against 76.2 / 76.2) and a loss for recent people in small ones
(en 3 s L = 20: 92.1 % against 97.7 %), because 0.58 is stricter than the single threshold there; B is better for the recent
people at every L. The unknown-named stays at 0.64 to 1.23 % in variant B.

| lang | cond | library | single threshold: T, recent / old / unk-named | tier A (recent 0.58, rest T_o): T_o, recent / old / unk-named | tier B (recent = T(20), rest T_o): T_r, T_o, recent / old / unk-named |
|---|---|---|---|---|---|
| en | clean | 20 | 0.528, 97.7 / 97.1 / 0.99 | 0.510, 92.1 / 97.8 / 0.95 | - |
| en | clean | 50 | 0.555, 94.7 / 95.0 / 1.01 | 0.555, 91.7 / 95.0 / 0.89 | 0.528, 0.570, 97.2 / 93.9 / 0.93 |
| en | clean | 100 | 0.577, 93.4 / 92.5 / 0.85 | 0.580, 93.1 / 92.1 / 0.75 | 0.528, 0.595, 97.5 / 90.6 / 0.89 |
| en | clean | 300 | 0.600, 89.6 / 90.7 / 1.03 | 0.605, 91.0 / 90.3 / 0.89 | 0.528, 0.615, 96.4 / 89.0 / 1.04 |
| en | clean | 1000 | 0.644, 83.6 / 83.6 / 0.30 | 0.645, 92.3 / 83.5 / 0.30 | 0.528, 0.660, 98.4 / 80.0 / 0.64 |
| en | snr10 | 20 | 0.513, 89.6 / 90.1 / 0.98 | 0.495, 76.7 / 91.9 / 0.91 | - |
| en | snr10 | 50 | 0.538, 86.2 / 87.1 / 1.02 | 0.535, 77.9 / 88.2 / 0.97 | 0.513, 0.555, 90.9 / 84.0 / 0.91 |
| en | snr10 | 100 | 0.560, 85.5 / 82.9 / 0.96 | 0.560, 79.9 / 82.9 / 0.93 | 0.513, 0.580, 92.3 / 78.3 / 0.88 |
| en | snr10 | 300 | 0.591, 76.7 / 76.1 / 0.75 | 0.595, 79.2 / 75.1 / 0.67 | 0.513, 0.605, 89.1 / 71.2 / 0.95 |
| en | snr10 | 1000 | 0.621, 65.8 / 62.2 / 0.78 | 0.625, 78.8 / 61.2 / 0.68 | 0.513, 0.645, 90.8 / 52.9 / 0.64 |
| ru | clean | 20 | 0.563, 88.4 / 88.7 / 0.89 | 0.555, 86.3 / 89.7 / 0.83 | - |
| ru | clean | 50 | 0.591, 85.7 / 85.7 / 0.85 | 0.600, 87.7 / 84.4 / 0.78 | 0.563, 0.605, 89.7 / 83.1 / 0.90 |
| ru | clean | 100 | 0.606, 80.8 / 82.8 / 1.13 | 0.615, 85.6 / 80.8 / 0.97 | 0.563, 0.620, 87.7 / 80.0 / 1.09 |
| ru | clean | 300 | 0.635, 76.2 / 76.2 / 1.13 | 0.645, 86.6 / 73.8 / 0.99 | 0.563, 0.645, 88.3 / 73.8 / 1.23 |
| ru | snr10 | 20 | 0.537, 76.5 / 77.1 / 0.83 | 0.515, 65.2 / 81.6 / 0.96 | - |
| ru | snr10 | 50 | 0.559, 73.1 / 72.9 / 0.90 | 0.560, 66.7 / 72.4 / 0.75 | 0.537, 0.575, 77.4 / 68.4 / 0.76 |
| ru | snr10 | 100 | 0.576, 66.0 / 68.0 / 0.89 | 0.580, 64.4 / 66.1 / 0.79 | 0.537, 0.595, 75.5 / 61.7 / 0.87 |
| ru | snr10 | 300 | 0.601, 58.5 / 59.2 / 0.92 | 0.605, 64.8 / 58.1 / 0.80 | 0.537, 0.615, 75.1 / 54.2 / 0.96 |

**d. Several vectors per person** (ru only, the only data with at least 4 clips per person). Enrolment from the first 3
clips (12 to 15 s), compared with the 1-clip enrolment of the rest of this section, all at the DEV-1 % threshold of the
scoring (TEST right / unknown-named): 3 s clean L = 100: 1 clip 82.6 / 1.13, centroid of 3 clips 96.1 / 0.75, max over the 3
clip vectors 94.4 / 0.70; L = 300: 76.2, 94.2, 92.1; with 10 dB noise at 3 s, L = 300: 59.2, 74.3, 72.0. The **centroid
beats max-over-vectors by 0.1 to 7 points in every ru cell**. The big gain is therefore "enrol with about 15 s instead of 4 s"
(+11 to +23 points of right-names at L >= 100, +8 to +23 over all ru cells, median +15), not the multiple-vectors idea; the clips of one client are of one
session, so what clusters would capture (different rooms and devices) cannot be tested with Common Voice (**unmeasured**).

**e. Adaptive s-norm** against a cohort of DEV impostors (the 2 s windows of people who appear nowhere else; the top 100 (en)
or top 28 (ru) scores of the enrolment vector and of the probe form mean and standard deviation,
0.5 * ((s - mu_e) / sd_e + (s - mu_p) / sd_p)). A first run used the DEV people themselves as the cohort and was thrown away: the DEV
threshold was too lenient and TEST unknown-named reached 1.3 to 6.9 %. With a separate cohort the DEV threshold carries over
(TEST unknown-named 0.76 to 2.0 %, 0.7 points lower to 1.3 points higher than the plain score at the same DEV target). **en**
(cohort of 762 people, 905 windows): right-names change by -3.3 to +12.8 points; for 3 s clean they gain +0.8 / +1.4 / +2.7 /
+2.5 / +4.5 points at L = 20 / 50 / 100 / 300 / 1000 (98.3 / 96.4 / 95.3 / 93.2 / 88.2 % against 97.5 / 95.0 / 92.6 / 90.7 / 83.6 %),
for 3 s at 10 dB +5.0 to +12.8 (L = 1000: 75.0 against 62.2 %); at 5 s clean and L >= 300 it is not better (L = 1000: -3.3). **ru**
(cohort of 197 people, 224 windows): -12.6 to +3.7 points, losing from L = 100 on (3 s clean: +0.8 / -0.1 / -2.6 / -4.7 at L = 20 / 50 /
100 / 300). Conclusion: s-norm needs a large cohort; with one it is worth about +1 to +5 points (clean) and +5 to +13 (10 dB, 3 s) in
en and costs a shipped cohort (905 x 192 floats = 0.7 MB) and two matrix products per probe (time **unmeasured**). A cohort size
between or beyond the two tested, and a cohort from another language or device, are **unmeasured**. It is not worth building before
the threshold rule and the longer enrolment.

en

| probe | cond | library | cos, clip 1 | asnorm |
|---|---|---|---|---|
| 2 s | clean | 20 | 94.4 / 0.97 | 96.6 / 1.08 |
| 2 s | clean | 50 | 91.1 / 0.98 | 94.4 / 1.22 |
| 2 s | clean | 100 | 88.1 / 1.05 | 92.2 / 1.18 |
| 2 s | clean | 300 | 83.9 / 0.93 | 88.9 / 1.23 |
| 2 s | clean | 1000 | 76.7 / 0.52 | 81.3 / 0.76 |
| 2 s | snr10 | 20 | 84.9 / 1.01 | 89.6 / 1.09 |
| 2 s | snr10 | 50 | 79.0 / 1.02 | 85.7 / 1.09 |
| 2 s | snr10 | 100 | 73.5 / 1.06 | 80.8 / 1.04 |
| 2 s | snr10 | 300 | 64.1 / 1.00 | 71.5 / 1.02 |
| 2 s | snr10 | 1000 | 52.8 / 0.94 | 62.0 / 1.34 |
| 3 s | clean | 20 | 97.5 / 0.99 | 98.3 / 1.11 |
| 3 s | clean | 50 | 95.0 / 1.01 | 96.4 / 1.16 |
| 3 s | clean | 100 | 92.6 / 0.85 | 95.3 / 1.15 |
| 3 s | clean | 300 | 90.7 / 1.03 | 93.2 / 1.35 |
| 3 s | clean | 1000 | 83.6 / 0.30 | 88.2 / 1.60 |
| 3 s | snr10 | 20 | 90.0 / 0.98 | 95.0 / 1.11 |
| 3 s | snr10 | 50 | 86.9 / 1.02 | 91.8 / 1.08 |
| 3 s | snr10 | 100 | 83.2 / 0.96 | 88.8 / 1.19 |
| 3 s | snr10 | 300 | 76.1 / 0.75 | 82.8 / 1.55 |
| 3 s | snr10 | 1000 | 62.2 / 0.78 | 75.0 / 1.82 |
| 5 s | clean | 20 | 96.6 / 1.06 | 97.4 / 1.10 |
| 5 s | clean | 50 | 96.1 / 1.16 | 97.8 / 1.10 |
| 5 s | clean | 100 | 95.2 / 0.98 | 95.5 / 1.09 |
| 5 s | clean | 300 | 94.2 / 1.67 | 93.7 / 1.13 |
| 5 s | clean | 1000 | 92.2 / 1.69 | 88.9 / 1.11 |
| 5 s | snr10 | 20 | 94.0 / 1.07 | 95.3 / 1.00 |
| 5 s | snr10 | 50 | 92.1 / 1.05 | 94.4 / 1.20 |
| 5 s | snr10 | 100 | 88.3 / 1.21 | 91.2 / 1.01 |
| 5 s | snr10 | 300 | 83.1 / 1.68 | 85.6 / 0.99 |
| 5 s | snr10 | 1000 | 78.3 / 2.30 | 81.5 / 2.00 |

ru

| probe | cond | library | cos, clip 1 | asnorm | cent3 | max3 |
|---|---|---|---|---|---|---|
| 2 s | clean | 20 | 84.3 / 0.88 | 85.0 / 0.96 | 96.4 / 0.94 | 94.6 / 0.78 |
| 2 s | clean | 50 | 78.8 / 0.92 | 78.2 / 1.01 | 94.6 / 1.04 | 91.5 / 0.96 |
| 2 s | clean | 100 | 73.2 / 0.97 | 70.9 / 1.21 | 91.8 / 1.01 | 88.2 / 0.96 |
| 2 s | clean | 300 | 65.2 / 1.19 | 58.1 / 1.55 | 88.2 / 1.40 | 82.3 / 1.35 |
| 2 s | snr10 | 20 | 69.0 / 0.83 | 72.7 / 0.91 | 86.4 / 0.89 | 82.6 / 0.75 |
| 2 s | snr10 | 50 | 61.1 / 0.93 | 63.2 / 0.89 | 81.2 / 0.95 | 76.6 / 0.92 |
| 2 s | snr10 | 100 | 57.4 / 1.07 | 55.0 / 1.00 | 75.6 / 1.22 | 71.0 / 1.06 |
| 2 s | snr10 | 300 | 49.3 / 1.39 | 40.9 / 1.09 | 68.5 / 1.22 | 61.4 / 0.99 |
| 3 s | clean | 20 | 88.6 / 0.89 | 89.4 / 1.00 | 97.8 / 0.93 | 97.0 / 0.86 |
| 3 s | clean | 50 | 85.7 / 0.85 | 85.6 / 1.29 | 97.2 / 0.79 | 96.0 / 0.83 |
| 3 s | clean | 100 | 82.6 / 1.13 | 80.0 / 1.31 | 96.1 / 0.75 | 94.4 / 0.70 |
| 3 s | clean | 300 | 76.2 / 1.13 | 71.6 / 1.84 | 94.2 / 0.85 | 92.1 / 0.89 |
| 3 s | snr10 | 20 | 76.8 / 0.83 | 80.1 / 1.11 | 91.3 / 0.85 | 90.9 / 0.81 |
| 3 s | snr10 | 50 | 72.9 / 0.90 | 73.3 / 1.26 | 88.6 / 0.84 | 87.5 / 0.90 |
| 3 s | snr10 | 100 | 67.8 / 0.89 | 65.2 / 1.38 | 84.6 / 0.78 | 81.3 / 0.84 |
| 3 s | snr10 | 300 | 59.2 / 0.92 | 54.2 / 1.72 | 74.3 / 0.40 | 72.0 / 0.81 |
| 5 s | clean | 20 | 90.2 / 0.97 | 91.6 / 0.88 | 98.6 / 0.96 | 98.5 / 0.91 |
| 5 s | clean | 50 | 88.6 / 0.93 | 87.1 / 1.13 | 98.9 / 0.91 | 98.3 / 0.94 |
| 5 s | clean | 100 | 87.0 / 1.07 | 82.1 / 1.24 | 98.4 / 0.76 | 97.6 / 1.19 |
| 5 s | clean | 300 | 84.4 / 1.73 | 71.8 / 1.71 | 96.9 / 1.28 | 93.3 / 1.08 |
| 5 s | snr10 | 20 | 85.7 / 0.94 | 85.5 / 1.10 | 96.8 / 0.82 | 96.2 / 0.80 |
| 5 s | snr10 | 50 | 81.3 / 0.69 | 79.6 / 1.19 | 96.2 / 0.72 | 94.1 / 0.74 |
| 5 s | snr10 | 100 | 76.5 / 0.59 | 72.0 / 1.40 | 93.3 / 0.74 | 91.4 / 0.73 |
| 5 s | snr10 | 300 | 68.8 / 0.57 | 63.7 / 1.67 | 90.1 / 1.25 | 87.1 / 0.92 |

### 11.5 Recommended rule for the app

1. **Accept threshold grows with the library**: `T(L) = 0.48 + 0.06 * log10(L)` on cosine (CAM++ zh-en), for probes of 3 s of
   the channel's exclusive speech: 0.56 at 20 people, 0.60 at 100, 0.63 at 300, 0.66 at 1000. This is the intercept of the ru DEV fit
   (0.48 + 0.057 log10 L); the en fit is 0.435 + 0.066 log10 L, so this rule is about 0.02 to 0.04 stricter than en needs, on purpose: ru
   with a one-clip enrolment is the harder case, and Common Voice has one session per person (11.1), so a real deployment should not be more
   lenient. Measured on TEST (T9): 3 s, clean, unknown-named 0.15 to 0.37 % (en) and 1.05 to 1.37 % (ru), at 10 dB 0.1 to 0.4 %; right-names (en) 95.1 / 92.3 / 90.4 / 86.9 / 80.0 % at
   L = 20 / 50 / 100 / 300 / 1000, (ru, one enrolment clip) 89.4 / 87.4 / 83.9 / 78.0 % at L = 20 / 50 / 100 / 300; at 10 dB (en) 82.4 / 78.3 / 73.5 / 60.8 / 46.7 %. The rules
   `0.46 + 0.06 log10 L` and `0.47 + 0.06 log10 L` were also measured (3 s clean ru unknown-named 2.1 to 2.6 % and 1.5 to 1.9 %). A 5 s probe
   has a higher DEV intercept (en 0.476, ru 0.495 against 0.435 / 0.48 at 3 s); with this rule 5 s clean gives 0.8 to 1.2 % (en) and 1.8 to 2.6 % (ru) unknown-named, so add about 0.015 for 5 s or more (**not
   evaluated**). Use 0.58 only for libraries up to about 20 people.
2. **Suggest threshold** = `T(L) - 0.055` (2.7 to 4.5 % of strangers get a "Anna?" question, the suggestion is right in 91 to
   100 % of the cases for known people); never the fixed 0.50 for libraries above about 20 people (36 % of strangers at 1000).
3. **Enrol with at least 10 to 15 s of speech** and use the centroid of the clip vectors: +8 to +23 points of right-names (median +15) at the
   same false-name rate (11.4d). This is the strongest lever measured.
4. **Recent people first** is worth adding once the app knows recency (variant B: T(20) for the 10 most recently heard people, a second
   threshold for the rest chosen so that the total unknown-named stays at the target): +4 to +25 points for recent people, -2 to -9 for the
   rest, better overall when more than about 17 to 32 % of the speech is by the recent people (assumption, 11.4c).
5. **Margin** (0.05 to 0.08) optional and small; **s-norm** not before a cohort of at least about a thousand windows exists.
6. Libraries above about 300 people are an edge case for a personal app; at 1000 people with 3 s probes expect 20 % of clean and
   more than half of 10 dB probes of known people not to be named (only suggested or unknown), so keep the correction one tap away and let
   a confirmed segment improve the enrolment (**unmeasured**).

| lang | probe | library | T | clean: right | wrong | maybe | unknown-named | unknown-maybe | 10 dB: right | maybe | unknown-named |
|---|---|---|---|---|---|---|---|---|---|---|---|
| en | 2 s | 20 | 0.558 | 88.8 | 0.05 | 6.4 | 0.21 | 1.0 | 67.0 | 16.5 | 0.10 |
| en | 2 s | 50 | 0.582 | 84.5 | 0.01 | 8.1 | 0.19 | 1.2 | 59.5 | 18.3 | 0.11 |
| en | 2 s | 100 | 0.600 | 81.6 | 0.02 | 9.2 | 0.19 | 1.5 | 50.8 | 22.1 | 0.12 |
| en | 2 s | 300 | 0.629 | 74.0 | 0.02 | 12.3 | 0.14 | 1.4 | 40.0 | 22.6 | 0.12 |
| en | 2 s | 1000 | 0.660 | 63.1 | 0.05 | 17.9 | 0.05 | 1.0 | 26.1 | 22.9 | 0.11 |
| en | 3 s | 20 | 0.558 | 95.1 | 0.08 | 3.5 | 0.35 | 1.7 | 82.4 | 9.3 | 0.21 |
| en | 3 s | 50 | 0.582 | 92.3 | 0.03 | 5.1 | 0.35 | 2.1 | 78.3 | 10.6 | 0.21 |
| en | 3 s | 100 | 0.600 | 90.4 | 0.08 | 5.5 | 0.37 | 2.3 | 73.5 | 12.6 | 0.20 |
| en | 3 s | 300 | 0.629 | 86.9 | 0.00 | 6.5 | 0.30 | 2.3 | 60.8 | 19.8 | 0.23 |
| en | 3 s | 1000 | 0.660 | 80.0 | 0.00 | 10.4 | 0.15 | 2.2 | 46.7 | 24.3 | 0.13 |
| en | 5 s | 20 | 0.558 | 96.2 | 0.00 | 1.2 | 0.79 | 2.7 | 92.3 | 3.8 | 0.46 |
| en | 5 s | 50 | 0.582 | 96.1 | 0.00 | 2.0 | 0.94 | 3.6 | 88.9 | 4.5 | 0.64 |
| en | 5 s | 100 | 0.600 | 95.2 | 0.00 | 1.5 | 0.84 | 4.4 | 85.8 | 6.6 | 0.70 |
| en | 5 s | 300 | 0.629 | 93.3 | 0.00 | 2.3 | 1.13 | 5.3 | 78.0 | 11.0 | 0.75 |
| en | 5 s | 1000 | 0.660 | 89.7 | 0.00 | 5.3 | 1.16 | 4.7 | 69.3 | 14.2 | 0.80 |
| ru | 2 s | 20 | 0.558 | 82.0 | 0.11 | 8.2 | 0.65 | 2.8 | 56.5 | 16.8 | 0.19 |
| ru | 2 s | 50 | 0.582 | 77.0 | 0.16 | 11.0 | 0.76 | 3.2 | 47.1 | 19.7 | 0.22 |
| ru | 2 s | 100 | 0.600 | 72.4 | 0.22 | 13.1 | 0.93 | 3.5 | 40.2 | 20.0 | 0.23 |
| ru | 2 s | 300 | 0.629 | 63.3 | 0.38 | 16.1 | 0.77 | 4.0 | 29.5 | 22.5 | 0.08 |
| ru | 3 s | 20 | 0.558 | 89.4 | 0.12 | 3.8 | 1.05 | 4.5 | 72.3 | 11.3 | 0.37 |
| ru | 3 s | 50 | 0.582 | 87.4 | 0.09 | 5.5 | 1.22 | 5.8 | 65.6 | 14.1 | 0.36 |
| ru | 3 s | 100 | 0.600 | 83.9 | 0.17 | 7.1 | 1.37 | 6.4 | 59.5 | 16.3 | 0.41 |
| ru | 3 s | 300 | 0.629 | 78.0 | 0.29 | 10.6 | 1.33 | 7.2 | 50.4 | 18.8 | 0.30 |
| ru | 5 s | 20 | 0.558 | 92.0 | 0.14 | 4.0 | 1.75 | 6.6 | 83.9 | 6.7 | 0.78 |
| ru | 5 s | 50 | 0.582 | 91.3 | 0.18 | 4.8 | 2.21 | 8.6 | 81.1 | 8.4 | 0.58 |
| ru | 5 s | 100 | 0.600 | 88.6 | 0.21 | 6.7 | 2.62 | 9.3 | 76.5 | 10.7 | 0.59 |
| ru | 5 s | 300 | 0.629 | 86.6 | 0.80 | 5.4 | 2.34 | 10.7 | 67.4 | 14.8 | 0.46 |

### 11.6 What was not measured

Cross-session and cross-device identification (Common Voice has one session per client), libraries of one language community
with relatives, probes mixing speakers (the live diarizer channel's impurity, 5.4: use the rates of 3 s clean as the best
case), speech of 10 s and longer as a probe, the margin, recent-first and s-norm rules combined with one another, the s-norm cohort size
beyond 224 and 905 windows, any cost in milliseconds of the extra scoring, libraries above 1000 (en) or above 300 (ru),
and ru libraries of 1000 (the ru pool has 500 enrollable people per side). The 5 s en cells rest on 238 TEST owners
and 320 impostor probes.

### 11.7 Reproduction

```
python tools/SpeakerIdBench/scan_cv_split.py --lang ru --split validation --out F:\...\big\meta
python tools/SpeakerIdBench/download_cv_big.py                       # selected.json + the audio (sequential, backs off on 429)
python tools/SpeakerIdBench/download_cv_big.py --extra-en-single 1500 ; --extra-ru-single 400   # more impostor-only people
python tools/SpeakerIdBench/embed_big.py --shard 0 --shards 3        # 3 processes, 1 ORT thread each -> big\emb\*.npz
python tools/SpeakerIdBench/large_library.py --out F:\...\big\results.json --langs en,ru     # all analyses (a few minutes)
python tools/SpeakerIdBench/report_large.py F:\...\big\results.json   # every table of every cell
python tools/SpeakerIdBench/doc_tables.py F:\...\big\results.json     # the tables of this section
```

All of it lives in `F:\nemotron-speech\speaker-id\big\` (1.3 GB audio, 47 MB embeddings, `results.json`). Code:
`large_library_core.py` (pools, score variants, random libraries, metrics), `large_library.py` (analyses),
`embed_big.py` (CAM++ windows with and without noise), `download_cv_big.py`.

## 12. NVIDIA TitaNet (large / small) vs CAM++ zh-en

Status: measured 2026-12-14/15 (branch `research/titanet-eval`, not merged), same machine and tools as the rest of this document
(Intel Core Ultra 7 255HX, CPU only; ORT 1.27 in Python, 1.30 in C#). Scope decided by the maintainer: a voice library of **100
people (ideal), 300 at most**, at most 8 speakers per recording; the tables therefore show L = 20, 50, 100, 300 (L = 1000 is shown
where it was computed anyway and does not drive any conclusion). Everything uses **ONNX files only**; no `.nemo` / `.ckpt` was
downloaded, opened or unpickled. Thresholds and rules are fitted on DEV people, every number in a results table is TEST.

### 12.1 Recommendation

1. **Do not replace CAM++ by TitaNet.** TitaNet-large is *worse* than CAM++ zh-en in nearly every cell that matters for a 100 to 300 person
   library (it beats CAM++ in 1 of the 48 cells {2, 3, 5 s} x {en, ru} x {clean, 10 dB} x L {20, 50, 100, 300}; threshold picked on DEV for 1 %
   strangers named). At 3 s and L = 100: en 89.6 % right-names against 92.6 % for CAM++ (10 dB: 77.6 against 83.2), ru with one enrolment
   clip 78.2 against 82.6 (10 dB: 60.2 against 67.8). It is 3.6 times the size of CAM++ and about 3 times slower (section 12.7). TitaNet-small
   alone is about equal to CAM++ on clean Russian (ru, 3 s, L = 20 / 50 / 100 / 300: +1.1 / +1.6 / -0.5 / +1.6 points) but worse in noise (ru 10 dB:
   -2.6 / -5.4 / -4.0 / -1.2) and on English, and it is better than CAM++ in 9 of the 48 cells. "TitaNet for Russian only" is therefore not supported by
   the numbers.
2. **If one extra model is acceptable, use both as a score-level fusion: CAM++ + TitaNet-small** (average of the two cosines, one
   threshold). It has more right-names than CAM++ alone, than TitaNet-small alone, and than TitaNet-large alone in **all 48 cells**
   (gain over CAM++: +0.4 to +12.0 points, median +4.7; at 3 s +0.4 to +9.7, median +5.3), at a share of strangers named of 0.6 to 2.2 % (3 s: 0.8 to 1.4 %;
   the 5 s probes run up to 2.2 %, the DEV estimate is thin there, as in section 11). Examples (3 s, L = 100): en 96.1 % right-names (CAM++
   92.6), 10 dB 89.1 (83.2); ru one clip 88.5 (82.6), 10 dB 73.4 (67.8); at L = 300: en 94.7 (90.7) and 85.7 (76.1), ru 83.9 (76.2) and 67.3 (59.2); ru
   with a 3-clip enrolment centroid at L = 300: 96.4 (94.2) and 79.4 (74.3). Cost: +40 MB, about +30 to 40 ms per 3 s probe on one core (section 13.4),
   a NeMo mel front end in C# (small, section 12.7) and a CC-BY-4.0 attribution. CAM++ + TitaNet-**large** is slightly worse than CAM++ + TitaNet-small
   (47 of 48 cells better than either alone, but small + CAM++ is at least as good in 45 of 48) and costs 2.5 times as much: no reason to take it.
3. **TitaNet is an optional second model, not the default.** CAM++ stays the default (Apache-2.0 on a primary source, 28 MB, Chinese + English
   training data); the hybrid CAM++ + TitaNet-small (one ONNX file, section 13) is the "better, bigger" choice.
4. Everything here is Common Voice, one session per person: it cannot say whether the +3 to +8 points of the fusion survive a change
   of room and microphone (section 12.9).


### 12.2 Models, sourcing, licences (primary sources read 2026-12-14)

| | CAM++ zh-en advanced | TitaNet-small | TitaNet-large |
|---|---|---|---|
| ONNX file used | `3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx` (sherpa-onnx release `speaker-recongition-models`) | `nemo_en_titanet_small.onnx` (same release) | `nemo_en_titanet_large.onnx` (same release) |
| SHA-256 | `53cab20b...a4574b` (release checksum) | `ad4a1802485d8b34c722d2a9d04249662f2ece5d28a7a039063ca22f515a789e` | `d51abcf31717ef28162f26acb9d44dd4127c3d44c9b8624f699f3425daca8e77` |
| Checked against | release `checksum.txt` | release `checksum.txt` (equal) | release `checksum.txt` (equal) |
| Size, embedding | 28.3 MB, 192, 6.9 M parameters | 40.3 MB, 192, 10.0 M parameters in the file (6.8 M network + a 192 x 16681 classifier head the app never needs; without it 27.5 MB) | 101.4 MB, 192, 25.3 M in the file (22.1 M network + the same head; the card says 23 M) |
| Licence (primary source) | ModelScope model field `License: Apache License 2.0` (API); code repo modelscope/3D-Speaker `LICENSE` = Apache 2.0 | **No Hugging Face repo.** NGC card: the licence is that of the NeMo toolkit; NeMo `LICENSE` (read) = Apache 2.0. Not an explicit weights licence | Hugging Face `nvidia/speakerverification_en_titanet_large`: card metadata `license: cc-by-4.0`, `gated: false` (API read). CC-BY-4.0 = commercial use and redistribution with attribution (name NVIDIA, link the licence, state changes: the ONNX is a conversion) |
| Training data | "large-scale Chinese and English speaker datasets", not enumerated | VoxCeleb1 + 2, Fisher, Switchboard, LibriSpeech, RIR/noise (card text partly copied from the large model); **English** | same list, 16681 training speakers (the classifier head), **English** |
| Front end | Kaldi fbank 80, Povey, per-utterance mean removal (C#: `KaldiFbank`) | NeMo log-mel 80 (below) | same |
| Reported (card) | 1.16 % EER VoxCeleb1-O | not on a card with numbers | 0.66 % EER VoxCeleb1-O (cleaned trials) |

The ONNX files are third-party conversions (k2-fsa/sherpa-onnx, PyTorch 2.1 export of the NGC checkpoints, opset 17; the metadata names the NGC
pages). Publishing them on our Hugging Face needs attribution to NVIDIA (CC-BY-4.0 for large; for small the NeMo Apache-2.0 NOTICE and the NGC card) and a
statement that the file is a conversion; converting ourselves would need the pickled checkpoint (a reviewed conversion script), which this study did not
do. **TitaNet-small's licence is the weaker one** (no explicit weights licence); this is one more reason to prefer a CAM++-only default.

**Newer NVIDIA speaker-embedding models?** Searched the `nvidia` organisation on Hugging Face (API, terms speaker, titanet, ecapa, embedding, diar, sortformer,
nest, speakernet, verification) and the NVIDIA/NeMo-Speech.cpp README on 2026-12-14. Result: `speakerverification_en_titanet_large` (created 2022-07) is still the only
speaker-verification model; NVIDIA's 2024 to 2026 releases are diarizers (`diar_sortformer_4spk-v1`, `diar_streaming_sortformer_4spk-v2` / `v2.1`,
`Nemotron-3-Diarization`, 2026-09, licence OpenMDW-1.1: already used by the app, its frame embeddings are comparison point B of section 5.4, which did not work)
and the self-supervised NEST encoders (`ssl_en_nest_large_v1.0` / `xlarge`, 2024: pre-trained encoders that need a fine-tuned speaker head, not an embedding
model). NGC also has `speakerverification_speakernet` (an older model; a sherpa-onnx export `nemo_en_speakerverification_speakernet.onnx`, 23 MB, exists): **not
measured**. A web search found no TitaNet successor.

**Verification of the exports and of the front end** (`titanet_parity.py`, no pickle). The ONNX metadata (`feature_normalize_type = per_feature`, 80 features,
25 / 10 ms, Hann) matches NVIDIA's `titanet-large.yaml` / `titanet-small.yaml` preprocessor block (n_fft 512, window 400 / hop 160 samples, Hann, 80 mel,
`per_feature`, dither 1e-5 = training only, `frame_splicing` 1; the two yaml files differ only in the network and augmentation). The numpy port of the NeMo front end
(`spkid_common._titanet_features`) was compared with NVIDIA's own `FilterbankFeatures` (current NeMo `main`, `features.py` as text, run with torch and stubbed imports): on 26
real inputs of 1.5 s to a whole clip the largest difference of a normalised feature is 3.1e-4 (median 3.7e-5) and the embedding cosine between the numpy features and the NeMo
features, through the same ONNX file, is 0.99999988 or better, for both models. What could not be verified: the PyTorch weights against the ONNX graph (would need the pickle;
the published VoxCeleb1-O EER of 0.66 % was not reproduced, there is no VoxCeleb on this machine) and the sherpa-onnx wheel as a second reference (its bundled ONNX Runtime
1.17 loses to `C:\Windows\System32\onnxruntime.dll` and the process dies with 0xC0000005). The exports are therefore verified as "the weights that run through the NeMo front end
give working speaker embeddings" (sections 12.3 and 12.4), not as "bit-identical to the checkpoint". The front-end recipe, the graph interface and a parity reference
(wavs + vectors) are in `F:\nemotron-speech\speaker-id\titanet\models\README.md` and `...\titanet\reference\`.

One behaviour to know: the embedding depends slightly on the input level (the log guard 2^-24 and the pre-emphasis): the same 3 s clip scaled by 0.1 (-20 dB)
has cosine 0.965 (large) / 0.978 (small) to the original. The app's AGC / gain handling therefore matters a little more than for CAM++ (not measured for CAM++).


### 12.3 The spike benchmarks again, with TitaNet-large (same scripts, same data, TEST clients)

`eval_verification.py`, `eval_ident.py [--snr 10]`, `op_curve.py`, `dedupe_curve.py`, `conv_ident.py --no-b`; the CAM++ and TitaNet-small rows reproduce
sections 4 to 5.5 exactly (checked: EER, closed-set, op curve and live-channel numbers are identical to those tables), TitaNet-large is new. Features of TitaNet: the numpy NeMo front end
(12.2); embeddings in `F:\nemotron-speech\speaker-id\titanet\emb_spike`.

**Verification, raw cosine (EER % / minDCF 0.01)**

| model | ru | en | cross en-ru |
|---|---|---|---|
| CAM++ zh-en advanced | 3.75 / 0.222 | 1.13 / 0.075 | 2.81 / 0.225 |
| TitaNet-small | 2.84 / 0.200 | 1.41 / 0.088 | 2.25 / 0.208 |
| TitaNet-large | 3.66 / 0.247 | 1.13 / 0.092 | 2.81 / 0.257 |

(Counts as in section 4: 2184 / 355 / 178 target trials; the differences between the three are within what these trials can resolve, except that large has the worst minDCF everywhere.
With DEV-mean centring TitaNet-large gets worse, ru 4.67 / 0.280, while the other two improve.) TitaNet-small has the best ru EER, as in section 4, and nothing here makes the 2.5 times larger model better.

**Closed set, library of all TEST speakers / of 8 random people (top-1 %)**

| model | ru 1 s | ru 3 s | en 1 s | en 3 s | en 5 s | ru 1 s, 10 dB | en 1 s, 10 dB | en 3 s, 10 dB |
|---|---|---|---|---|---|---|---|---|
| CAM++ | 97.0 / 99.3 | 100 / 100 | 92.2 / 98.4 | 98.0 / 99.6 | 98.7 / 99.0 | 91.5 / 98.1 | 83.0 / 96.6 | 96.9 / 99.4 |
| TitaNet-small | 98.1 / 99.5 | 100 / 100 | 89.9 / 97.6 | 98.8 / 99.3 | 98.7 / 99.7 | 92.5 / 98.1 | 76.4 / 95.1 | 96.5 / 98.9 |
| TitaNet-large | 97.4 / 99.2 | 100 / 100 | 89.3 / 97.3 | 97.6 / 99.7 | 98.7 / 99.4 | 91.2 / 97.5 | 76.9 / 95.5 | 97.2 / 99.4 |

(2 s, 5 s and the ru / en 10 dB cells not shown are in `report_tables.py` output; ru 2 s, 3 s and 5 s are 100 % for TitaNet-small and TitaNet-large and 99.5 / 100 / 100 for CAM++ clean; at 10 dB ru 3 s is 99.7 / 99.2 / 99.7.) Closed-set top-1 is saturated from 3 s and says little about strangers.

**Open set, operating curve of section 7 (TEST-tuned, ru + en pooled, random half-enrolled libraries, 3 s probe): right-name % / unknown-named %, clean | 10 dB**

| threshold | CAM++ | TitaNet-small | TitaNet-large |
|---|---|---|---|
| 0.54 | 98.3 / 3.5 \| 92.7 / 1.6 | 97.7 / 4.5 \| 83.8 / 1.5 | 94.6 / 1.2 \| 81.1 / 0.6 |
| 0.58 | 97.1 / 0.8 \| 85.3 / 0.1 | 94.0 / 1.6 \| 71.6 / 0.2 | 90.7 / 0.1 \| 72.6 / 0.1 |
| 0.60 | 96.1 / 0.3 \| 79.7 / 0.1 | 92.9 / 0.5 \| 65.3 / 0.1 | 88.1 / 0.1 \| 67.8 / 0.1 |

At roughly 1 % strangers named, clean: CAM++ 97.1 % right-names (threshold 0.58, 0.8 % strangers), TitaNet-small 94.0 % (0.58, 1.6 %), TitaNet-large 94.6 % (0.54, 1.2 %).
The score scales differ (TitaNet-large's impostor scores are lower, its same-person scores too), which is why every model needs its own threshold rule (12.8).

**Live diarizer channels (48 channels clean, 47 with 10 dB noise), top-1 among the 4 people / among 20 enrolled**: purity 0.997 / 0.998; ru 100 / 100 at every length for all three models;
en 1 s: CAM++ 100 / 94, TitaNet-small 100 / 100, TitaNet-large 100 / 94, all 100 / 100 from 2 s. With 10 dB noise: ru 1 s 100 / 100 (CAM++), 100 / 97 (small), 97 / 97 (large), all 100 / 100 at 10 s; en 1 s 93 / 87, 93 / 93, 93 / 80.
At the section 5.3 thresholds (accept = 1 %) a channel is named correctly after 3 s in 100 % (CAM++), 98 % (small), 96 % (large) of the channels, after 5 s in 100 / 98 / 98 %; a not-enrolled speaker is given a name in 0 to 8 % of the channels (n = 44 to 48: 1 to 3 channels), no wrong names. Four-person channels are too easy to separate the models.

**Duplicate voice (section 5.5, small TEST set: ru centroid of 3 clips against centroid of 3 other clips, en one clip against one clip)**: at cosine 0.60 CAM++ catches 100 % (ru) / 91.1 % (en) with 0.00 % different people flagged;
TitaNet-small 100 % / 89.1 % with 0.07 % / 0.00 %; TitaNet-large 100 % / 81.6 % with 0.00 % / 0.00 % (its same-person scores are lower, so 0.60 is too high for it; thresholds per model: 12.8).


### 12.4 The large-library study (section 11) for TitaNet-large, TitaNet-small and the fusions

Same data, pools, DEV / TEST split, draws, probes (2, 3, 5 s of speech, clean and 10 dB pink noise) and code as section 11 (`large_library.py` with
`--emb-dir`; the CAM++ run was repeated with the current code and reproduces section 11 to the last digit). New embeddings: 47,448 windows per model with
`embed_big.py --model titanet_large|titanet_small` (47,448 keys, identical to the CAM++ set) in `F:\nemotron-speech\speaker-id\titanet\emb\<model>`; fusions
= concatenation of the two L2-normalised vectors / sqrt(2) (`make_fused_emb.py`: the dot product of two such vectors is exactly the average of the two cosines; for the ru
3-clip centroid the concatenated centroid is used). Threshold per cell = smallest T that names at most 1 % of DEV strangers (clean and 10 dB each their own); cell = TEST right-name % / unknown-named % (threshold).
Model columns: CAM++ | TitaNet-S | TitaNet-L | the fusions CAM++ + TitaNet-L and CAM++ + TitaNet-S. The English L = 1000 rows are for completeness only.

**3 s probe, clean** (DEV 1 % threshold; cell = right-name % / unknown-named % (T))

| lang | L | CAM++ | TitaNet-S | TitaNet-L | CAM++ + TitaNet-L | CAM++ + TitaNet-S |
|---|---|---|---|---|---|---|
| en | 20 | 97.5 / 0.99 (0.528) | 95.2 / 1.15 (0.525) | 94.3 / 0.97 (0.479) | 97.6 / 0.99 (0.477) | 97.8 / 1.07 (0.494) |
| en | 50 | 95.0 / 1.01 (0.555) | 92.4 / 1.01 (0.559) | 92.9 / 1.02 (0.511) | 96.4 / 0.99 (0.505) | 97.0 / 0.94 (0.525) |
| en | 100 | 92.6 / 0.85 (0.577) | 90.5 / 1.06 (0.577) | 89.6 / 1.09 (0.531) | 95.5 / 0.97 (0.525) | 96.1 / 0.98 (0.543) |
| en | 300 | 90.7 / 1.03 (0.600) | 87.2 / 1.03 (0.609) | 84.8 / 1.10 (0.564) | 93.2 / 0.86 (0.554) | 94.7 / 1.05 (0.565) |
| en | 1000 | 83.6 / 0.30 (0.644) | 77.0 / 0.44 (0.658) | 78.5 / 1.28 (0.591) | 89.5 / 0.75 (0.583) | 91.3 / 0.92 (0.596) |
| ru | 20 | 88.6 / 0.89 (0.563) | 89.6 / 1.07 (0.557) | 86.2 / 0.97 (0.537) | 89.9 / 0.94 (0.525) | 91.7 / 1.01 (0.537) |
| ru | 50 | 85.7 / 0.85 (0.591) | 87.3 / 0.89 (0.590) | 82.3 / 0.81 (0.570) | 87.7 / 0.88 (0.552) | 90.4 / 0.92 (0.563) |
| ru | 100 | 82.6 / 1.13 (0.606) | 82.1 / 0.95 (0.614) | 78.2 / 0.86 (0.593) | 86.4 / 0.92 (0.569) | 88.5 / 1.11 (0.583) |
| ru | 300 | 76.2 / 1.13 (0.635) | 77.8 / 0.89 (0.636) | 71.5 / 0.86 (0.619) | 80.8 / 1.04 (0.602) | 83.9 / 1.40 (0.606) |

**3 s probe, 10 dB pink noise** (DEV 1 % threshold; cell = right-name % / unknown-named % (T))

| lang | L | CAM++ | TitaNet-S | TitaNet-L | CAM++ + TitaNet-L | CAM++ + TitaNet-S |
|---|---|---|---|---|---|---|
| en | 20 | 90.0 / 0.98 (0.513) | 88.1 / 1.15 (0.488) | 86.3 / 1.02 (0.461) | 93.8 / 0.96 (0.460) | 94.3 / 1.01 (0.469) |
| en | 50 | 86.9 / 1.02 (0.538) | 82.8 / 0.99 (0.518) | 83.1 / 1.03 (0.491) | 90.8 / 1.03 (0.488) | 92.2 / 1.04 (0.499) |
| en | 100 | 83.2 / 0.96 (0.560) | 78.6 / 0.96 (0.539) | 77.6 / 1.12 (0.514) | 87.3 / 0.98 (0.508) | 89.1 / 0.92 (0.518) |
| en | 300 | 76.1 / 0.75 (0.591) | 68.1 / 0.69 (0.572) | 68.9 / 1.17 (0.543) | 84.0 / 1.18 (0.534) | 85.7 / 1.10 (0.542) |
| en | 1000 | 62.2 / 0.78 (0.621) | 57.0 / 0.71 (0.598) | 57.6 / 0.78 (0.581) | 77.4 / 1.31 (0.560) | 80.1 / 1.03 (0.563) |
| ru | 20 | 76.8 / 0.83 (0.537) | 74.2 / 1.18 (0.517) | 71.0 / 0.92 (0.526) | 80.9 / 0.75 (0.509) | 82.2 / 0.96 (0.504) |
| ru | 50 | 72.9 / 0.90 (0.559) | 67.5 / 0.85 (0.549) | 64.9 / 0.77 (0.558) | 76.3 / 0.76 (0.534) | 77.6 / 0.84 (0.530) |
| ru | 100 | 67.8 / 0.89 (0.576) | 63.9 / 1.03 (0.564) | 60.2 / 0.66 (0.577) | 73.4 / 1.01 (0.547) | 73.4 / 0.76 (0.549) |
| ru | 300 | 59.2 / 0.92 (0.601) | 58.0 / 1.80 (0.581) | 55.0 / 1.11 (0.593) | 66.0 / 0.99 (0.570) | 67.3 / 0.79 (0.568) |

Reading (3 s, L = 20 / 50 / 100 / 300, right-name points against CAM++ at the same DEV-1 % rule): **TitaNet-large** en clean -3.1 / -2.1 / -3.0 / -5.9, en 10 dB -3.7 / -3.9 / -5.5 / -7.1,
ru clean -2.4 / -3.4 / -4.4 / -4.7, ru 10 dB -5.8 / -8.0 / -7.7 / -4.2. **TitaNet-small** en clean -2.2 / -2.6 / -2.0 / -3.5, en 10 dB -1.9 / -4.1 / -4.6 / -8.0, ru clean +1.1 / +1.6 / -0.5 / +1.6,
ru 10 dB -2.6 / -5.4 / -4.0 / -1.2. **CAM++ + TitaNet-small** en clean +0.4 / +2.0 / +3.6 / +4.1, en 10 dB +4.3 / +5.3 / +6.0 / +9.7, ru clean +3.1 / +4.7 / +5.9 / +7.7, ru 10 dB +5.4 / +4.6 / +5.6 / +8.1.
The share of strangers named is 0.8 to 1.4 % in all 3 s cells. The gain of the fusion grows with the library size and with noise; the two networks make different mistakes (different training data, loss and front end), which is what a score average needs.

**2 s and 5 s probes.** Same picture. Fusion with TitaNet-small over CAM++, all of en and ru at L = 20 to 300: 2 s +1.9 to +12.0 points clean and +4.7 to +11.8 at 10 dB; 5 s +0.6 to +4.3 clean and +0.7 to +7.7 at 10 dB. The 5 s cells overshoot the 1 % target (up to 2.2 %, the DEV impostor set is thin there, as in section 11).
All three lengths, every model: `F:\nemotron-speech\speaker-id\titanet\results\titanet_tables.md`.

**ru, enrolment from 3 clips (centroid, about 12 to 15 s) against one clip, 3 s probe, DEV-1 % threshold** (right-name % / unknown-named %; clean; 10 dB):

| variant | L | CAM++ | TitaNet-S | TitaNet-L | CAM++ + TitaNet-L | CAM++ + TitaNet-S |
|---|---|---|---|---|---|---|
| 1 clip | 20 | 88.6 / 0.89; 10 dB 76.8 / 0.83 | 89.6 / 1.07; 10 dB 74.2 / 1.18 | 86.2 / 0.97; 10 dB 71.0 / 0.92 | 89.9 / 0.94; 10 dB 80.9 / 0.75 | 91.7 / 1.01; 10 dB 82.2 / 0.96 |
| 1 clip | 50 | 85.7 / 0.85; 10 dB 72.9 / 0.90 | 87.3 / 0.89; 10 dB 67.5 / 0.85 | 82.3 / 0.81; 10 dB 64.9 / 0.77 | 87.7 / 0.88; 10 dB 76.3 / 0.76 | 90.4 / 0.92; 10 dB 77.6 / 0.84 |
| 1 clip | 100 | 82.6 / 1.13; 10 dB 67.8 / 0.89 | 82.1 / 0.95; 10 dB 63.9 / 1.03 | 78.2 / 0.86; 10 dB 60.2 / 0.66 | 86.4 / 0.92; 10 dB 73.4 / 1.01 | 88.5 / 1.11; 10 dB 73.4 / 0.76 |
| 1 clip | 300 | 76.2 / 1.13; 10 dB 59.2 / 0.92 | 77.8 / 0.89; 10 dB 58.0 / 1.80 | 71.5 / 0.86; 10 dB 55.0 / 1.11 | 80.8 / 1.04; 10 dB 66.0 / 0.99 | 83.9 / 1.40; 10 dB 67.3 / 0.79 |
| 3-clip centroid | 20 | 97.8 / 0.93; 10 dB 91.3 / 0.85 | 97.4 / 0.98; 10 dB 86.7 / 1.06 | 97.4 / 0.88; 10 dB 89.0 / 0.86 | 98.3 / 0.88; 10 dB 94.4 / 0.81 | 98.1 / 0.95; 10 dB 94.4 / 1.00 |
| 3-clip centroid | 50 | 97.2 / 0.79; 10 dB 88.6 / 0.84 | 96.5 / 0.93; 10 dB 83.4 / 1.15 | 94.8 / 0.70; 10 dB 83.5 / 0.61 | 97.5 / 0.77; 10 dB 91.2 / 0.52 | 98.0 / 0.82; 10 dB 90.2 / 0.80 |
| 3-clip centroid | 100 | 96.1 / 0.75; 10 dB 84.6 / 0.78 | 95.3 / 1.00; 10 dB 81.5 / 1.62 | 93.6 / 0.86; 10 dB 78.1 / 0.52 | 96.9 / 0.89; 10 dB 88.7 / 0.61 | 97.7 / 0.76; 10 dB 87.3 / 0.79 |
| 3-clip centroid | 300 | 94.2 / 0.85; 10 dB 74.3 / 0.40 | 93.4 / 1.34; 10 dB 72.0 / 1.18 | 88.2 / 0.82; 10 dB 71.2 / 1.01 | 95.2 / 0.91; 10 dB 77.9 / 0.57 | 96.4 / 0.95; 10 dB 79.4 / 0.78 |

The strongest lever of section 11 (enrol with 10 to 15 s) works for all of them. With a 3-clip centroid TitaNet-small is slightly below CAM++ clean (-0.4 / -0.7 / -0.9 / -0.7 points at L = 20 / 50 / 100 / 300; 10 dB -4.6 / -5.2 / -3.2 / -2.3), TitaNet-large further below (clean -0.4 / -2.5 / -2.5 / -6.0), and the fusion with TitaNet-small is above CAM++ by +0.3 / +0.7 / +1.6 / +2.2 (clean) and +3.1 / +1.6 / +2.6 / +5.2 (10 dB): with a long enrolment CAM++ is already at 94 to 98 % and the fusion has less to add in clean speech, but it still adds in noise.


### 12.5 Russian (neither model was trained for it): what was measured

Training data: CAM++ zh-en "advanced" names no data but says Chinese + English; both TitaNet models are English-only (VoxCeleb, Fisher, Switchboard, LibriSpeech). Nothing here is trained on Russian speech. What the Russian Common Voice people give (TEST):

- Verification, ru, raw cosine: EER 3.75 % (CAM++), 2.84 % (TitaNet-small), 3.66 % (TitaNet-large); English 1.13 / 1.41 / 1.13 %. Russian is about 2.5 to 3 times worse than English for every model, and the cross-language trials (same person, en clip against ru clip) are as good as same-language ones (2.8 / 2.25 / 2.8 %): voice identity carries over languages.
- Closed set: ru 3 s and longer 100 % for all three; at 1 s 97.0 / 98.1 / 97.4 %.
- Open set (12.4, 3 s, DEV-1 % rule, one enrolment clip, L = 100): CAM++ 82.6 % right-names, TitaNet-small 82.1 %, TitaNet-large 78.2 %; 10 dB 67.8 / 63.9 / 60.2 %. With a 3-clip centroid L = 100: 96.1 / 95.3 / 93.6 %.
- Russian scores sit higher than English ones, and the shift is model dependent (DEV intercept of the 3 s rule, ru minus en): CAM++ +0.045, TitaNet-small +0.036, **TitaNet-large +0.072**, fusion with TitaNet-small +0.033. A single threshold across languages is therefore least safe for TitaNet-large, which is why section 11.5 (and 12.8) take the Russian fit.
- Caveat: the ru pool enrols with one clip in these comparisons, the en pool with one clip too, but the ru clients' clips are longer and the 2 to 3 clip structure differs, so ru-against-en is not a clean language effect; the comparison between models within a language is.

### 12.6 Fusion

The score is the mean of the two cosines (equal weights, nothing tuned: a weight fitted on DEV and a per-model score normalisation before averaging are **unmeasured**). It is exactly the cosine of `concat(a, b) / sqrt(2)`, so the fusion needs no
change in the matching code, only a 384-d vector (section 13 puts that into one ONNX model). The fusion helps because the two networks make different errors: of the 48 cells it wins all (12.1). It helps most where the single models are weakest: small enrolment, noise, large libraries. CAM++ + TitaNet-large is slightly
below CAM++ + TitaNet-small in 45 of 48 cells, i.e. the bigger TitaNet adds nothing. Thresholds of the fusion: 12.8.


### 12.7 Cost: CPU time per probe, size, and a C# port

Measured 2026-12-15 on the same laptop (Core Ultra 7 255HX, ORT 1.30 C# / ORT 1.27 Python, CPU only, `session.intra_op.allow_spinning = 0` in C#). **How loaded the machine was**: the CPU lock of the other agent was absent and the total CPU load was 10 to 19 % before and 9 to 13 % after each run (`quiet_run.sh` discards a run when the lock appears or the load is above 20 %), so these are *not* idle-machine numbers: the same
CAM++ graph that section 6.1 measured at 13.7 / 32.2 / 52.6 ms (idle, 1 thread) measures 15.6 / 34.0 / 59.0 ms here (graph + C# fbank). Medians of 20 to 30 runs; compare models with each other, not with section 6.1.

| model (embedding dim) | file | 1 s, 1 thread | 3 s, 1 thread | 5 s, 1 thread | 1 s, 4 threads | 3 s, 4 threads | 5 s, 4 threads |
|---|---|---|---|---|---|---|---|
| CAM++ zh-en (192): C# fbank + graph | 28.3 MB | 15.6 ms | 34.0 | 59.0 | 12.4 | 23.6 | 33.7 |
| TitaNet-small (192): C# NeMo mel + graph | 40.3 MB (27.5 without the classifier head) | 13.7 | 31.4 | 55.6 | 7.5 | 16.9 | 30.1 |
| TitaNet-large (192): numpy mel + graph, Python ORT (wall) | 101.4 MB | 56.6 | 166.6 | 212.8 | 20.2 | 51.1 | 82.7 |
| (same harness, TitaNet-small, for the ratio) | | 19.0 | 50.0 | 83.0 | 11.4 | 29.1 | 40.0 |

TitaNet-large takes **3.0 / 3.3 / 2.6 times** the time of TitaNet-small at 1 / 3 / 5 s on one thread (1.8 / 1.8 / 2.1 times on 4 threads) in the same harness; with the C# numbers of TitaNet-small that is an estimate of about 90 to 100 ms per 3 s probe on one core in C#. It has 2.5 times the file size and 3.2
times the parameters of TitaNet-small (22.1 M against 6.8 M without the classifier) and is the worse model (12.4): there is no cost argument for it either. Process CPU time at 4 threads is 2 to 3 times the one-thread time (ORT intra-op threads, in the Python harness with spinning on), so one thread is the right setting for a background embedding stage, as in section 6.
Embedding a 3 s window once per second of audio costs about 0.034 CPU seconds per audio second (CAM++) and 0.07 with both networks (hybrid, 13.4), against 4.6 CPU seconds per audio second for the streaming ASR alone (section 6.2).

**What a C# port of TitaNet needs (read from the code, then checked).** Today `SpeechLib.Diarization/Embedding` has `KaldiFbank` (159 lines: Complex radix-2 FFT, Kaldi mel, per-utterance mean),
`SpeakerEmbeddingModel.cs` (`SpeakerFeatureKind { ThreeDSpeaker, WeSpeaker }`, `speaker_model.json` with `id`, `dim`, `features`) and `SpeakerEmbedder` (one input `[1, T, 80]`, first output; `OnnxSpeakerEmbeddingEngine` picks `OutputMetadata.Keys.First()`).
TitaNet differs in four things:

1. **Front end.** The NeMo log-mel (pre-emphasis without DC removal, *symmetric* Hann 400 in a 512 FFT, centre padding, Slaney mel, `ln(x + 2^-24)`, per-feature mean / unbiased std normalisation over the valid frames) is **not** the Kaldi fbank, but the repo already has
   almost all of it: `SpeechLib.Providers/Nemotron/NemotronStreamingMel.cs` (287 lines, internal) is the same NeMo mel without the normalisation (its header says: pre-emphasis with a carried sample, 256-sample overlap, symmetric Hann, 512-point power spectrum, Slaney filterbank, `ln(x + 2^-24)`),
   with a float32 KISS FFT (`DlibKissRealFft`, 216 lines) and `CreateMelFilterbank` = librosa's `htk=False, norm='slaney'`. One call of `Process` over a whole probe (zero overlap and the 56-zero tail of "faithful mode" are exactly NeMo's constant zero padding; it returns `(N - 144) / 160 + 1 >= N / 160` frames, TitaNet wants the first `N / 160`) followed by
   about 15 lines of per-feature normalisation and a transpose to `[80, T]` is the NeMo front end. Checked two ways: a numpy emulation of that framing against the numpy port gives a maximum feature difference of 1.3e-6, and the C# code itself (the two source files linked into `tools/SpeakerIdBench`, `HybridBench.NemoMel`) runs inside the benchmark below
   (0.3 to 2.0 ms per probe on one core, about as much as `KaldiFbank`). So the reusable part is made visible to `SpeechLib.Diarization` with `InternalsVisibleTo` (or a public wrapper): **no new FFT, no new mel code**. A standalone `NemoMel` class modelled on `KaldiFbank` would be about 110 lines instead.
2. **Graph interface.** Two inputs, `audio_signal` float `[1, 80, T]` (channels first) and `length` int64 `[1]`; two outputs, `logits` (the classifier, 16681 floats) and `embs` (the embedding). The engine must take the output by name (`embs`), not `Keys.First()` (that would silently return the classifier: 16681 floats, which `Finish` would
   reject only because of the length check), and run only `embs` (ORT then skips the classifier). About 40 lines: a `SpeakerFeatureKind.NeMo` value, the `speaker_model.json` value `"nemo"`, an engine variant.
3. **Dimension and id**: 192, id from the folder / json; the DB already stores `ModelId` with every vector (vectors of different ids are never compared), so a second model needs no migration.
4. **Tests**: parity of features and vectors against the reference files of `F:\nemotron-speech\speaker-id\titanet\reference` (cosine >= 0.999 asked; the Python numbers agree with NeMo's own featurizer to 0.99999988).

Total new code for TitaNet alone: roughly 60 to 80 lines plus tests, **half a day**, because the mel exists. For the hybrid of section 13 the front ends can even live inside the ONNX graph (no C# front end at all), at the price of a graph that is only valid for batch 1.


### 12.8 Thresholds per model (same form as section 11.5, 3 s probes of the channel's exclusive speech)

Scores are not comparable between models (TitaNet-large's same-person and impostor cosines are both lower than CAM++'s), so each model gets its own rule. The rule is the
DEV fit T(L) = a + b log10(L) of 12.4 (`a` and `b` for 3 s, 1 % target, clean + 10 dB impostors pooled), moved up a little on purpose, as in section 11.5, so that the
harder case (ru, one enrolment clip) is not above about 1.4 % strangers named. Candidate rules were evaluated on TEST (`rule_*.json`); the chosen one is in bold.

| model | DEV fit en (1 % / 0.5 %) | DEV fit ru (1 % / 0.5 %) | **recommended accept rule** | T at L = 20 / 50 / 100 / 300 | suggest rule | TEST, ru clean: strangers named | TEST, en clean: strangers named |
|---|---|---|---|---|---|---|---|
| CAM++ (section 11.5) | 0.435 + 0.066 log10 L / 0.461 + 0.063 | 0.480 + 0.057 / 0.500 + 0.057 | **0.48 + 0.06 log10 L** | 0.558 / 0.582 / 0.600 / 0.629 | T - 0.055 | 1.05 to 1.37 % | 0.30 to 0.37 % |
| TitaNet-small | 0.423 + 0.069 / 0.442 + 0.071 | 0.459 + 0.066 / 0.485 + 0.063 | **0.47 + 0.066 log10 L** | 0.556 / 0.582 / 0.602 / 0.633 | T - 0.055 | 1.08 to 1.35 % | 0.39 to 0.48 % |
| TitaNet-large | 0.382 + 0.070 / 0.406 + 0.069 | 0.454 + 0.063 / 0.486 + 0.056 | **0.45 + 0.065 log10 L** | 0.535 / 0.560 / 0.580 / 0.611 | T - 0.055 | 1.03 to 1.34 % | 0.18 to 0.23 % |
| CAM++ + TitaNet-small (fusion = the hybrid of section 13) | 0.411 + 0.059 / 0.430 + 0.059 | 0.444 + 0.062 / 0.475 + 0.055 | **0.455 + 0.062 log10 L** | 0.536 / 0.560 / 0.579 / 0.609 | T - 0.05 | 1.02 to 1.20 % | 0.21 to 0.30 % |

Suggest offsets measured on DEV (T_accept minus the threshold that 5 % of strangers reach, 3 s, clean, mean over L = 20 to 300 / range): CAM++ 0.051 (0.042 to 0.060 en, 0.046 to 0.058 ru), TitaNet-small 0.055 to 0.059, TitaNet-large 0.056 to 0.057,
fusion 0.048 to 0.049; with it 3.8 to 4.2 % of strangers get a "Maybe Anna?" question (as for CAM++, 3.9 to 4.0 %). The DEV fits for 2 s and 5 s probes are in the rule table of 12.4 (`titanet_tables.md`); 5 s and 2 s rules were not evaluated on TEST.

**What the recommended rules give on TEST (3 s; right-name % / strangers named %; clean | 10 dB)**

| model | lang | L = 20 | L = 50 | L = 100 | L = 300 |
|---|---|---|---|---|---|
| CAM++ | en | 95.1 / 0.35 \| 82.4 / 0.21 | 92.3 / 0.35 \| 78.3 / 0.21 | 90.4 / 0.37 \| 73.5 / 0.20 | 86.9 / 0.30 \| 60.8 / 0.23 |
| CAM++ | ru | 89.4 / 1.05 \| 72.3 / 0.37 | 87.4 / 1.22 \| 65.6 / 0.36 | 83.9 / 1.37 \| 59.5 / 0.41 | 78.0 / 1.33 \| 50.4 / 0.30 |
| TitaNet-small | en | 92.4 / 0.48 \| 73.6 / 0.10 | 89.3 / 0.44 \| 63.1 / 0.10 | 87.4 / 0.46 \| 56.1 / 0.12 | 83.2 / 0.39 \| 41.9 / 0.14 |
| TitaNet-small | ru | 90.0 / 1.14 \| 64.7 / 0.27 | 88.0 / 1.16 \| 58.1 / 0.26 | 85.2 / 1.35 \| 52.4 / 0.24 | 78.2 / 1.08 \| 39.8 / 0.16 |
| TitaNet-large | en | 89.2 / 0.19 \| 70.5 / 0.11 | 85.6 / 0.23 \| 65.4 / 0.11 | 81.1 / 0.19 \| 58.7 / 0.09 | 73.7 / 0.18 \| 48.0 / 0.12 |
| TitaNet-large | ru | 86.3 / 1.03 \| 69.7 / 0.73 | 83.9 / 1.17 \| 64.1 / 0.66 | 80.7 / 1.34 \| 59.6 / 0.61 | 74.8 / 1.06 \| 50.1 / 0.69 |
| CAM++ + TitaNet-small | en | 96.1 / 0.28 \| 86.4 / 0.10 | 94.8 / 0.25 \| 81.4 / 0.10 | 93.7 / 0.21 \| 73.4 / 0.12 | 89.7 / 0.30 \| 61.1 / 0.10 |
| CAM++ + TitaNet-small | ru | 91.7 / 1.05 \| 74.9 / 0.30 | 90.6 / 1.02 \| 70.0 / 0.23 | 88.9 / 1.20 \| 65.2 / 0.13 | 83.0 / 1.18 \| 51.6 / 0.11 |

(The fusion rule above is the 0.455 one; with its own DEV fit (a = 0.444) the ru right-names are 0.8 to 2.3 points higher at 1.5 to 1.9 % strangers named; the recommended rules are deliberately
stricter, like section 11.5, because Common Voice has one session per person and real same-person scores will be lower.)

**Duplicate voice and "same name, different voice"** (`dedupe_big.py`, the people of the large-library study, thresholds picked on DEV, TEST numbers). Duplicate: the same person enrolled twice from DISJOINT speech (A = the enrolment vector, ru the centroid of 3 clips (12 to 15 s), en one clip (3 to 5 s); B = the mean of the person's 5 s windows from other clips, 5 to 10 s);
T_dup = smallest 0.01 step that flags at most 0.1 % of different-person pairs on DEV. Question: a 3 s probe assigned by the user to an existing person; T_q = 1st percentile of the DEV same-person scores (1 % of correct assignments raise a needless question).

| model | enrolment | T_dup | duplicates caught (TEST) | different people flagged (TEST) | T_q | correct assignment raises the question | a random other person raises it |
|---|---|---|---|---|---|---|---|
| CAM++ | ru, centroid of 3 clips | 0.59 | 99.0 % | 0.11 % | 0.582 | 1.8 % | 100.0 % |
| CAM++ | en, one clip | 0.54 | 96.6 % | 0.12 % | 0.335 | 0.6 % | 96.4 % |
| TitaNet-small | ru | 0.58 | 98.7 % | 0.10 % | 0.521 | 1.8 % | 99.1 % |
| TitaNet-small | en | 0.51 | 96.6 % | 0.22 % | 0.388 | 1.0 % | 98.8 % |
| TitaNet-large | ru | 0.56 | 99.0 % | 0.08 % | 0.498 | 1.4 % | 100.0 % |
| TitaNet-large | en | 0.48 | 96.2 % | 0.15 % | 0.293 | 0.6 % | 97.7 % |
| **CAM++ + TitaNet-small** | ru | **0.57** | 99.0 % | 0.10 % | **0.575** | 1.8 % | 100.0 % |
| **CAM++ + TitaNet-small** | en | **0.50** | 97.9 % | 0.15 % | **0.379** | 0.7 % | 98.4 % |

Use the ru row (vectors of at least 10 s of speech: the enrolment length section 11 recommends); the en row is for one-clip vectors, and a one-clip vector is a weaker duplicate test. These measured values replace the
"derived, not measured" 0.45 of section 7 for CAM++ (it was far below the measured 0.58 for a long enrolment) and 0.60 for the duplicate threshold (0.59 measured on DEV for 15 s centroids; the old value stays valid). Because
Common Voice is one session per person, real same-person scores are lower: a margin of 0.10 below T_q still lets a wrong person raise the question in 95 to 99 % (ru, TitaNet-small / -large / CAM++ / fusion: 95.4 / 97.0 / 98.5 / 99.0 %)
while a correct assignment raises it 0.8 to 1.1 % (measured, same-session data: the real rate across sessions is **unmeasured**).


### 12.9 What was not measured

- Cross-session / cross-device identification (Common Voice has one session per person): every right-name rate here is an upper bound, and whether the +3 to +8 points of the fusion survive a change of room and microphone is **unknown**; the TitaNet models were trained with
  noise and RIR augmentation (their configs, especially small: impulse responses), CAM++ with its own, which could favour either.
- Real meetings (overlap, far field), phones (CPU, RAM, battery, ORT mobile builds: the in-graph STFT variant needs the STFT op, the Conv variant does not), resident memory of two networks.
- The sherpa-onnx exports against the NVIDIA checkpoints (needs the pickle: refused); VoxCeleb1-O EER of the exports; `nemo_en_speakerverification_speakernet.onnx`; INT8 / fp16 versions of any of the three networks.
- A fusion weight other than 0.5, score normalisation before averaging, s-norm with a TitaNet cohort, margin rules for the fusion (section 11's other mitigations were not repeated for TitaNet).
- Libraries of 1000 for ru, and the 5 s / 2 s threshold rules of the TitaNet models on TEST.
- Live-diarizer conversations with the fusion (conv_ident ran for the three single models: their 4-person channels are too easy to separate them, so a fusion run would not have shown anything).
- TitaNet-large and TitaNet-small in C# end to end (the cost numbers use the Python numpy front end for TitaNet-large; the C# mel exists in the repo and was measured for TitaNet-small).
- Legal read of the training-data provenance (VoxCeleb research-only audio, LDC corpora) of any model; whether CC-BY-4.0 / Apache-2.0 attribution is satisfied by the about screen text proposed in `NOTICE.md`.

### 12.10 Reproduction (everything heavy in `F:\nemotron-speech\speaker-id\titanet\`)

```
# models: sherpa-onnx release speaker-recongition-models -> titanet\models (sha256 in 12.2); reference parity wavs: titanet\reference
python -I tools/SpeakerIdBench/titanet_parity.py --features F:/.../titanet/ref/features.py    # front end vs NVIDIA's FilterbankFeatures (features.py from GitHub, text only)
python -I tools/SpeakerIdBench/titanet_reference.py                                          # wavs + expected vectors for a C# parity test
SPKID_EMB=F:/.../titanet/emb_spike python -I tools/SpeakerIdBench/embed_clips.py --models titanet_large
SPKID_EMB=... python -I eval_verification.py|eval_ident.py [--snr 10]|op_curve.py [--snr 10]|dedupe_curve.py|conv_ident.py --no-b --models campplus_zh_en_adv,titanet_small,titanet_large
tools/SpeakerIdBench/run_when_free.sh <lock> <done> -- tools/SpeakerIdBench/embed_shards.sh titanet_large F:/.../titanet/emb/titanet_large 4   # embed_big.py in 4 shards, pauses while the CPU lock exists
python -I make_fused_emb.py --a F:/.../big/emb --b F:/.../titanet/emb/titanet_small --out F:/.../titanet/emb/fuse_campplus_titanet_small
python -I large_library.py --emb-dir <dir> --out <results.json> [--check-rules 'a,b;a,b']   # section 11 analyses for one embedding set
python -I dedupe_big.py --emb-dir <dir> --label <name> --out <json>                          # duplicate / "same name, different voice" thresholds
python -I titanet_tables.py F:/.../titanet/results > titanet_tables.md                       # every table of this section
python -I bench_cost.py --wav ... --models campplus_zh_en_adv,titanet_small,titanet_large      # ms per probe, Python ORT
```

## 13. Hybrid CAM++ + TitaNet-small (one model)

Status: built and verified 2026-12-15 (branch `research/titanet-eval`, not merged, nothing uploaded). The maintainer decision (TitaNet comes into the app as an alternative embedding model, CAM++ stays the default)
and the best variant of section 12 (CAM++ + TitaNet-small, average of the two cosines) lead to **one ONNX file, one session, one `Run`, one 384-d unit vector, one threshold**.

### 13.1 The model

`F:\nemotron-speech\speaker-id\hybrid\campp-titanet-s-hybrid-onnx\` (not in git, not on Hugging Face yet; the main session uploads after review): `model.onnx` (57,585,272 bytes, SHA-256 `a154b1d7cc29f8a7a73af241c0011ebe1ec600326d17fcfe86ad94f5faf11743`), `README.md`, `NOTICE.md`, `licenses/`, `profile.json` (the thresholds of 13.6), `speaker_model.json`, `reference/` (9 wavs, expected vectors, expected features).

| | |
|---|---|
| input | `waveform` float32 `[1, N]`: 16 kHz mono PCM as float in [-1, 1] (PCM16 / 32768), N >= 400 samples (the app's minimum is 8000 = 0.5 s); **batch 1 only** |
| output | `embedding` float32 `[1, 384]`: `concat(a, b) / sqrt(2)`, a = L2-normalised CAM++ vector, b = L2-normalised TitaNet-small vector; unit length; **the cosine of two outputs is exactly the mean of the two model cosines** (the fusion score of section 12) |
| contents | CAM++ zh-en advanced (opset 13 -> 17 by `onnx.version_converter`, names prefixed `cam/`) + TitaNet-small (names `tn/`, classifier head `logits` and its 12.8 MB of weights dropped) + two front ends + the fusion head; one opset (17), IR 8, 3534 nodes, 57.6 MB (28.3 + 27.5 + 1.6 front-end kernels) |
| front end 1 (CAM++) | Kaldi fbank 80, Povey window (Hann^0.85, symmetric), 25 / 10 ms, snip-edges, per-frame DC removal, pre-emphasis 0.97 (`frame[0] -= 0.97 frame[0]`), 512-point power spectrum (256 bins), Kaldi mel 20 Hz to 8 kHz, `ln(max(x, 1.1920929e-7))`, no dither, then the per-utterance mean removal that `SpeakerEmbedder` applies (all in the graph) |
| front end 2 (TitaNet) | NeMo log-mel: pre-emphasis 0.97 (`y[0] = x[0]`), constant zero padding 200 + 200 (= NeMo's 256 + 256 around a 400 window in a 512 FFT; `|X|^2` is shift invariant), symmetric Hann 400, power spectrum (257 bins), Slaney mel 80, `ln(x + 2^-24)`, first `N / 160` frames, per-feature mean / unbiased std (+ 1e-5), `length = N / 160` (all in the graph) |

### 13.2 How it is built and why the front ends are in the graph

`tools/SpeakerIdBench/build_hybrid.py` (reads only the two published ONNX files; no pickle, no torch).

- **Merge**: every node, initializer and tensor of each network is renamed with a prefix, only the part that feeds the wanted output is kept (this removes the TitaNet classifier), the two graphs get their inputs from the front ends and their outputs go to the fusion head (`ReduceSum`, `Sqrt`, `Div`, `Concat`, `Mul`).
- **Why in-graph front ends work with plain ops**: every step of both front ends up to the power spectrum is linear, so *framing + (CAM++: per-frame DC removal + pre-emphasis) + window + DFT* is **one `Conv1d` per front end** (kernel 400, stride 160, 512 = 256 cos + 256 sin filters for CAM++, 514 = 257 + 257 for NeMo); the weights are composed in float64
  (`window x DFT x pre-emphasis x (I - 1/400)`) and stored as float32. The rest is `Mul`, `Add`, `MatMul` (mel), `Log`, `ReduceMean`, `Sqrt`, `Div`, `Slice`, `Pad`. No STFT, DFT or MelWeightMatrix op is needed, so the graph is valid for any N and for every ONNX Runtime build and
  uses only ops the WebGPU plugin implements (13.5).
- **Variants built and compared** (`--variant`, `--stft`): `waveform` (Conv DFT, **chosen**), `waveform --stft` (the ONNX `STFT` op; the DC removal becomes `STFT(z) - 0.03 mean(x) DFT(window)`, valid because the Povey window is 0 at sample 0), `features` (the fallback: inputs `fbank [1, T, 80]` (mean-normalised Kaldi fbank), `mel [1, 80, T2]`, `length int64 [1]`; the C# front ends fill them).

### 13.3 Parity with the separate pipelines (`verify_hybrid.py`, `HybridBench hybrid-parity`)

Reference = the separate pipelines (kaldi-native-fbank + CAM++ graph, numpy NeMo front end + TitaNet-small graph, which the earlier sections checked against Kaldi / NeMo's own featurizer); 9 reference wavs (1, 2, 3, 5 s, a whole 7 s clip, a clip at -20 dB), debug build with the component vectors as extra outputs.

| check | Conv variant (chosen) | STFT variant |
|---|---|---|
| CAM++ vector, cosine to the separate pipeline (worst of 9) | 0.99999994 | 0.99999994 |
| TitaNet-small vector, same | 0.99999976 | 0.99999988 |
| fbank features in the graph vs kaldi-native-fbank, max abs diff | 1.4e-3 (features span about -15 to +15; the C# KaldiFbank port was 2e-3) | 1.3e-3 |
| NeMo mel in the graph vs the numpy port, max abs diff | 6.5e-5 | 1.3e-4 |
| fused 384-d vector vs `concat(l2n(cam), l2n(tn)) / sqrt(2)` of the separate pipelines, max abs | 1.9e-6, norm 1.0000000 | 1.9e-6 |
| cosine of every pair of the 9 clips, hybrid vs mean of the two separate cosines, max abs diff | **8.3e-7** | 6.9e-7 |
| C# ONNX Runtime 1.30.0, `hybrid-parity` (9 wavs read as PCM16): worst cosine / max abs vs the reference JSON | 1.00000000 / 2.0e-6 | 1.00000000 / 1.9e-6 |
| silence (zeros), 880 to 16000 samples | finite, norm 1 | - |

The parity requirements (>= 0.9999 per component, fused cosine within 1e-6 of the study's fusion score, ORT 1.30 CPU) are met with a margin of two to three orders of magnitude.
Of the section 12 numbers: the hybrid's output on 600 windows of the large-library study equals the fused vectors the tables were computed from (538 vectors, 13.6), so the
12.4 fusion tables **are** the hybrid's tables.


### 13.4 Cost: the hybrid against the two separate sessions (C#, ORT 1.30, `HybridBench hybrid-cost`)

Wall median in ms (process CPU ms per embedding in brackets), 30 runs each, machine load 17 to 19 % before and 9 to 12 % after the run (not idle, see 12.7). "Separate" = what the app would do with two models: C# `KaldiFbank` + CAM++ session, then the C# NeMo mel
(`NemotronStreamingMel` + normalisation) + TitaNet-small session, sequentially. "Hybrid, features" = the fallback graph with the two C# front ends feeding one session.

| 1 thread | 1 s | 3 s | 5 s | | 4 threads | 1 s | 3 s | 5 s |
|---|---|---|---|---|---|---|---|---|
| CAM++ alone (fbank + graph) | 15.6 | 34.0 | 59.0 | | CAM++ alone | 12.4 | 23.6 | 33.7 |
| two separate sessions | 28.3 (29.7) | 65.6 (71.4) | 117.6 (113.0) | | two separate sessions | 20.5 (45.8) | 38.6 (100.5) | 68.2 (168.8) |
| **hybrid, waveform in, Conv front ends (chosen)** | **26.9 (28.1)** | **75.7 (76.6)** | **119.6 (118.2)** | | hybrid, waveform | 19.1 (48.4) | 38.1 (96.9) | 60.6 (148.4) |
| hybrid, waveform in, `STFT` op | 27.1 (28.6) | 64.9 (69.8) | 118.8 (111.5) | | hybrid, STFT | 20.4 (47.9) | 42.3 (98.4) | 64.3 (147.9) |
| hybrid, features in + C# front ends | 26.3 (27.6) | 69.1 (70.3) | 111.4 (105.7) | | hybrid, features | 19.7 (51.0) | 38.8 (89.1) | 61.2 (153.6) |
| hybrid, waveform, parallel execution mode, inter-op 2 | 26.6 (56.2) | 68.2 (133.3) | 109.6 (219.3) | | parallel, waveform | 21.3 (68.2) | 37.3 (141.1) | 59.1 (218.2) |

Honest reading:

- **The hybrid costs what the two networks cost.** It is within the run-to-run noise (about +-10 %: the 3 s one-thread cells of an earlier run read 80.7 for separate against 64.0 for the hybrid, this run 65.6 against 75.7) of the two separate sessions at every length and thread count. The merge saves one session, one `Run` (about 0.1 to 0.3 ms of overhead, invisible here), one front-end pass when shared,
  one vector and one threshold; it does **not** save FLOPs: the 1 s to 5 s times are the sum of the two graphs (14.9 + 11.8, 32.5 + 30.6, 56.6 + 54.2 ms at one thread).
- Against CAM++ alone the hybrid adds **30 to 42 ms per 3 s probe on one core** (about +120 % at 3 s: 34 -> 65 to 76 ms); on 4 threads +14 to +15 ms.
- **The in-graph front ends are not slower than the C# front ends.** The two Conv DFTs add about 0.12 G multiply-adds per 3 s probe, small next to the two networks (30 ms each), and the C# `KaldiFbank` + NeMo mel need 0.5 to 4 ms; hybrid waveform (Conv) against hybrid features + C# fronts: 26.9 / 75.7 / 119.6 against 26.3 / 69.1 / 111.4 ms (1 thread) and
  19.1 / 38.1 / 60.6 against 19.7 / 38.8 / 61.2 (4 threads): equal at four threads, up to 10 % (inside the noise) slower at one. The STFT variant is not faster either (the FFT work is small next to the networks), so the plain-ops Conv variant wins on portability.
- **Parallel branches do not help.** `ExecutionMode.ORT_PARALLEL` with 2 inter-op threads (the two networks are independent branches) gives the same wall time at 3 s and 5 s and a slightly worse one at 1 s, and doubles the CPU time (spinning in the second pool): the two networks already saturate the intra-op threads, and at one intra-op thread the second inter-op thread
  would only help on a machine with idle cores, which the app should leave to the ASR. Keep sequential execution, 1 intra-op thread for a background embedder (4 intra-op threads give 1.4 / 2.0 / 2.0 times the speed for 1.7 / 1.3 / 1.3 times the CPU time at 1 / 3 / 5 s).
- Session creation of the 57.6 MB graph (3534 nodes): 0.72 s in Python ORT. Memory: **unmeasured**.

### 13.5 WebGPU plugin EP (child process, time limit, lock absent)

`HybridBench hybrid-webgpu` in a child process (`timeout 150`), the plugin registered through `SpeechLib.WebGpuExecutionProvider.TryApply` with the default request (the plugin's default adapter; discrete adapter policy of the app not applied), verbose placement log.
The graph **loads, runs and is correct** on the plugin (cosine 1.0000000 and max abs 4.8e-7 against the CPU session for the Conv variant, 5.2e-7 for the STFT variant) but is not useful: 1292 nodes are placed on WebGPU and 895 stay on the CPU (the shape arithmetic of CAM++'s dynamic export: `Gather`, `Unsqueeze`, `Squeeze`, `Concat`, `Equal`, `Where`),
54 host-device copies are inserted, and one 3 s embedding takes **700 ms** (STFT variant 530 ms) against 65 to 76 ms on the CPU. The front-end ops are supported (all `fe/` nodes of the Conv variant are on WebGPU except three scalar shape nodes: `Gather`, `Div`, `Cast`; the 225 + 28 convolutions of both networks as well);
in the STFT variant the two `STFT` nodes fall back to the CPU. Verdict: run the embedder on the CPU (as the app already does for everything except the Nemotron encoder); no need for a WebGPU profile. No crash, no device loss.

### 13.6 Thresholds of the hybrid (own output, same form as section 11.5)

**The hybrid's own output reproduces the study's vectors.** 538 vectors (enrolment clips and 2, 3, 5 s windows, clean and with the study's 10 dB noise, 30 en + 30 ru people sampled from the large-library pools, `verify_hybrid_big.py`) were embedded by `model.onnx` and compared with the fused vectors of
`make_fused_emb.py` that the section 12 tables used: **minimum cosine 0.99999988, maximum absolute difference 1.1e-5** (the larger value than on the 9 reference wavs comes from quiet bins of the Kaldi mel in the float32 Conv path; it moves a score by well under 1e-4). The tables of 12.4 for "CAM++ + TitaNet-S" are therefore the hybrid's tables;
re-running all 47,448 windows through the hybrid would repeat them to the third decimal (not done: about 35 minutes of 4 cores for no new information). Numbers, from 12.8 (3 s probe, CAM++ + TitaNet-small column):

| | rule / value | measured (TEST) |
|---|---|---|
| accept | **T(L) = 0.455 + 0.062 log10 L** (DEV fit en 0.411 + 0.059, ru 0.444 + 0.062, 1 %); L = 20 / 50 / 100 / 300: 0.536 / 0.560 / 0.579 / 0.609 | right-name en 96.1 / 94.8 / 93.7 / 89.7 %, ru (one clip) 91.7 / 90.6 / 88.9 / 83.0 %; strangers named en 0.21 to 0.30 %, ru 1.02 to 1.20 %; 10 dB: en 86.4 / 81.4 / 73.4 / 61.1 %, ru 74.9 / 70.0 / 65.2 / 51.6 % |
| suggest | T(L) - 0.05 (measured DEV offset 0.048 to 0.049) | 3.8 to 4.1 % of strangers get a suggestion |
| duplicate voice | **0.57** (vectors of at least 10 s), **0.50** (one 3 to 5 s clip) | 99.0 % / 97.9 % of duplicates caught, 0.10 % / 0.15 % of different people flagged |
| same name, different voice (question) | measured **0.575** (enrolment of at least 10 s), 0.38 (one clip); suggested for real use: minus 0.10 | 1.8 % / 0.7 % of correct assignments below it; 100 % / 98.4 % of random other people; with the 0.10 margin 1.1 % / 0.4 % and 99.0 % / 93.4 % |
| enrolment | at least 10 to 15 s of speech, centroid of the clip vectors | ru 3-clip centroid at L = 100 / 300: 97.7 / 96.4 % right-names (clean), 87.3 / 79.4 % (10 dB) at the DEV-1 % threshold |

All as machine-readable JSON in `profile.json` next to the model. Common-Voice caveat of section 11.1 applies: one session per person.

### 13.7 Assessment (not done): distilling one student network into the fused embedding

Idea: train a single small network (6 to 10 M parameters, CAM++-small / ECAPA class) to output the 384-d fused vector (or the 192-d one that reproduces the fused *cosines*), so the app runs one network, about 30 ms per 3 s probe, instead of two.

- **Data.** Teacher outputs need audio, not labels: many hours of speech from many different speakers, in the target languages, with noise and room augmentation (10 dB pink noise and RIRs matter; section 12 shows the fusion gains most there). Common Voice (CC0) is usable and legally clean, has tens of thousands of speakers in en and ru
  (client ids give pseudo-speaker labels for a contrastive term) but is one-session-per-person read speech, the domain the study already flags. **VoxCeleb is released for research use only** (YouTube audio; the metadata is CC-BY): a model trained or distilled on it for a shipped app is a legal risk the maintainer should not take
  unasked, and the TitaNet teachers were trained on it, so the student is a derivative of both teachers' behaviour (attribution stays; a legal read is needed). LibriSpeech (CC-BY-4.0) and MUSAN / OpenSLR RIRs (CC-BY-4.0 / Apache-2.0) are fine.
- **GPU time (estimate, nothing run).** Precomputing teacher vectors for about 500 to 1000 h of audio with augmentation on the RTX 5070 Ti is minutes to an hour. Training a 6 to 10 M parameter student on 80-dim fbank for a few dozen passes over that data is on the order of **0.5 to 2 days** on one such GPU (ECAPA-class models take about a day or two per
  full VoxCeleb2 schedule on one modern GPU; this data is 2 to 5 times smaller), plus the evaluation pass of section 11 (an hour on the CPU), plus 2 to 3 rounds of tuning. Total effort: one to two weeks of a person including the evaluation and the C# / ONNX export.
- **Risk.** (1) The fusion wins because two *independently trained* networks err differently; a student trained to reproduce their average may keep only part of that diversity, and the gap would show up exactly in the hard cells (noise, large libraries, little enrolment). Whether it lands at CAM++ level (no gain) or at fusion level is **unknown until trained**.
  (2) The teachers are English-heavy and CAM++ zh-en: a student can only be as good as the teacher on Russian, no better. (3) A new model of ours is a new thing to maintain, version (vectors of different model ids are never compared: every user's library would have to be re-enrolled) and publish. (4) The gain is the CPU cost of one network instead of two:
  about -30 to -40 ms per 3 s probe on a desktop core (13.4), which with the combined RTF of section 6 is **not** a bottleneck on desktop; the phones are **unmeasured**.
- **Recommendation: do not do it now.** Ship the hybrid (13.1) as the optional "better" model and measure it on real cross-session recordings first (section 12.9); consider distillation only if (a) the hybrid's gain survives that test and (b) on-device measurements on a phone show that two networks are too slow while one is not.
  A cheaper intermediate step with the same one-network goal would be INT8 quantisation of the two existing networks (unmeasured here).

### 13.8 Decision on the front end, and the fallback

**Chosen: raw waveform in, both front ends inside the graph, composed from `Conv1d` (variant `waveform`).** The three acceptance conditions of the task: (1) parity to the separate pipelines >= 0.9999 per component vector: 0.99999976 or better (13.3); (2) ONNX Runtime 1.30 CPU runs it: yes, C#, results identical to the Python run to 2e-6;
(3) speed not worse than the C# front ends: equal within noise (13.4: 26.9 / 75.7 / 119.6 ms against 26.3 / 69.1 / 111.4 ms for the same networks fed by the C# front ends at one thread; 19.1 / 38.1 / 60.6 against 19.7 / 38.8 / 61.2 at four). The plain ops also run on the WebGPU plugin (13.5), and there is
no C# front end to port or to keep in step. **Fallback, built and checked** (`build_hybrid.py --variant features`; the same two networks, inputs `fbank [1, T, 80]`, `mel [1, 80, T2]`, `length int64 [1]`; embedding cosine to the waveform variant 1.0000000, max abs 1.8e-6 on 4 reference wavs): use it if a future platform's ORT cannot run the Conv front ends
efficiently (for example an accelerator that dislikes the 400-tap convolutions); the C# side then needs `KaldiFbank` (exists) and the NeMo mel (exists in `NemotronStreamingMel`, 12.7).
Limits of the chosen graph: batch 1 only; N >= 400 samples; the front ends are fixed to 16 kHz; the graph holds both networks' weights in float32 (57.6 MB).

### 13.9 Reproduction

```
python -I tools/SpeakerIdBench/build_hybrid.py --out F:/.../hybrid/campp-titanet-s-hybrid-onnx/model.onnx           # the chosen model
python -I tools/SpeakerIdBench/build_hybrid.py --out ...dbg.onnx --debug-outputs                                     # + component vectors and features, for verify_hybrid.py
python -I tools/SpeakerIdBench/build_hybrid.py --stft|--variant features --out ...                                   # the two other variants
python -I tools/SpeakerIdBench/verify_hybrid.py --model ...dbg.onnx                                                    # parity against the separate pipelines on the reference wavs
python -I tools/SpeakerIdBench/hybrid_reference.py --out F:/.../campp-titanet-s-hybrid-onnx/reference                 # wavs + expected 384-d vectors for a C# test
python -I tools/SpeakerIdBench/verify_hybrid_big.py --model ...model.onnx --fused F:/.../titanet/emb/fuse_campplus_titanet_small
dotnet build tools/SpeakerIdBench -c Release -o F:/.../hybrid/bin
dotnet F:/.../hybrid/bin/SpeakerIdBench.dll hybrid-parity --model m.onnx --wavs <reference> --expected <reference>/hybrid_expected.json
tools/SpeakerIdBench/quiet_run.sh <lock> <out> dotnet ...SpeakerIdBench.dll hybrid-cost --waveform ... --stft ... --features ... --cam ... --tn ... --wav ...
dotnet ...SpeakerIdBench.dll hybrid-webgpu --model m.onnx --wav x.wav        # only in a child process with a time limit
```

## 14. Accuracy ru / en for the hybrid, stages 0 and 1 (no network is trained)

Status: measured 2026-12-15 (branch `feat/voice-accuracy-ru-en`), same machine and tools as above; every number is TEST unless it says DEV or in-sample. Scripts: `tools/SpeakerIdBench/accuracy/`
(section 14.12). Scope given by the maintainer: improve identification for Russian and English with the CAM++ + TitaNet-small hybrid **without training or changing any network**
(the vector space and the remembered voices stay valid), no new settings, at most +10 % CPU of the embedder, one ONNX model.

### 14.1 Short answer

1. **The baseline of the brief reproduces to the digit** (hybrid, 3 s, L = 100: en 96.1 / 89.1 %, ru one clip 88.5 / 73.4 % at clean / 10 dB). It is an upper bound, and stage 0 measures by how much: a **call** (Opus 16 kbit/s on the probe) costs ru 5 and en 2 points,
   a **room** (simulated reverberation, RT60 0.2 to 0.9 s) ru 31 and en 20 points, **babble** at 10 dB ru 20 and en 12 points (5 more than pink noise), and **cross-session** speech (VoxCeleb1-O, 40 people, one video = one session) names 65 % (en, 3 s, one session, L = 100, shipped threshold) instead of 96 %.
2. **What wins (all shipped in the app, no new setting, no extra CPU):**
   a. **One accept line per language** (14.5). The shipped line was fitted on the stricter Russian scores: English lost 2.5 points clean and 13 points at 10 dB (3 s, L = 100: en 93.7 to 96.2 clean, 73.4 to 86.4 at 10 dB, 86.0 to 92.2 call) at 1.1 % unknown-named. Russian keeps its line (88.9 to 88.7).
   b. **A threshold that grows with the probe length up to 8 s** (14.4). The flat 0.015 bonus from 5 s let 8 s probes name 2.0 to 2.4 % of strangers (ru clean, L = 100); the measured ramp (0.017 at 5 s, 0.027 from 8 s) brings it to 1.4 to 1.7 %.
   c. **A threshold that grows with the enrolment length** (14.6, a new finding): against a person enrolled with 3 clips (about 13 s; the app enrols with at least 10 s) the DEV threshold for 1 % is **0.03 higher** than against a one-clip enrolment (0.019 to 0.038 in every condition and library size), so the
      rule measured on one-clip enrolments named **2.9 % of strangers** (ru clean 3 s, L = 100) instead of 1 %; with the bonus 0.88 %, right-names stay 97.8 %.
3. **What does not win:** a quality gate or quality weights (14.4), multi-vector scoring (max, top-k) instead of the centroid (14.6), a fusion weight other than 0.5 (14.7), and **adaptive s-norm: +7.6 (en) / +9.5 (ru) points on average over five conditions on Common Voice, but it breaks on cross-session data** (14.8: with the Common Voice rule 30 % of strangers get a name on VoxCeleb), so it is **not shipped**.
4. **The strongest levers are not scoring tricks**: enrol from several recordings (ru clean 88.5 to 97.7, 10 dB 73.4 to 87.3 with 3 clips; VoxCeleb 1 to 3 sessions 77 to 94 % at L = 20) and listen longer (ru 3 s to 8 s: clean 86.8 to 91.4, 10 dB 71.5 to 86.6, call 80.8 to 88.3 at L = 100). The live namer already accumulates up to 8 s per channel; only its thresholds did not follow.
5. **Targets of the maintainer** (ru, L = 100, 3 s, one-clip enrolment: clean 88.5 to at least 93, 10 dB 73.4 to at least 80; en not below 96; unknown-named at most 1 %): **not reached on the 3 s probe with one enrolment clip by any no-training measure** (best 3 s result 89.7 / 75.1 with s-norm, which is not shipped).
   They are reached with the two real levers: **8 s probe, one clip**: clean 91.4 (not 93), **10 dB 86.6 (yes)**; **3 s probe, 3-clip enrolment**: **clean 97.7 (yes)**, 10 dB 87.3 at the per-condition threshold and 79.3 at the single shipped line (14.6: the price of keeping clean strangers at 1 %).
   en stays at 96.1 (96.2 / 1.1 % unknown-named at the language line, where the shipped line gave 93.7). Unknown-named is 0.9 to 1.1 % at the per-condition thresholds; **a single line cannot hold 1 % in every condition** (it is 0.1 to 0.4 % in the noisy ones, which costs right-names there, 14.6).

### 14.2 Stage 0: the test sets and conditions

All sets keep the section 11 protocol (people split by client into DEV and TEST, thresholds chosen on DEV for 1 % unknown-named, libraries of L = 20 / 100 / 300 drawn at random, 150 draws, one hybrid run per window; ru and en separately).

| set | what | size |
|---|---|---|
| Common Voice 17 (the study of section 11) | one session per person; en one enrolment clip, ru one or three; probes of 2, 3, 5 s | en TEST 1099 + 2200 people, ru 500 + 400 |
| Conditions on the 3 s / 2 s probes (enrolment clean unless it says "both") | **call**: Opus 16 kbit/s, VoIP mode, 16 kHz (ffmpeg in a child process; 100 windows per encode, 0.5 s of silence between); **call narrow-band**: 8 kHz band-limit, Opus 12 kbit/s; **both coded**: the enrolment clips go through the codec too; **reverb**: 300 simulated shoebox rooms (image method, pyroomacoustics), source 0.5 to 3 m, RT60 0.2 to 0.9 s, direct path kept, level restored; **reverb + 10 dB pink**; **babble 10 dB**: four other Common Voice speakers; **overlap**: a second speaker at 0 dB over the first or last 0.5 s or 1 s of the window (a diarizer window that touches an overlap region; the real conversation set was not used); **2 s probes** | the same windows as the clean ones |
| VoxCeleb1-O (cross-session en) | the 40 test speakers of VoxCeleb1 (test part only, 1.3 GB parquet of the Hugging Face mirror `asahi417/voxceleb1-test-split`, research use); sessions = YouTube videos with at least 12 s of speech (median 11.5 per speaker); enrolment from the first 1, 2 or 3 sessions (15 s each, window vectors averaged), probes from the **other** sessions; 560 probe stretches of 8 s | 40 people; libraries of 20 of them (no fillers), and 100 / 300 by adding Common Voice people enrolled with one clip as fillers (**easier impostors than same-domain ones: optimistic**). The 20 impostor speakers make the 1 % tail uncertain: thresholds are **never** fitted here, the shipped / Common Voice ones are applied, the in-sample 1 % threshold is shown as information |
| History of the maintainer (ru, cross-session) | READ-ONLY, in place, vectors and pseudonyms only | see 14.2.1 |

#### 14.2.1 The History set is too small to measure anything

55 recordings, 9.2 h. Ground truth = people the maintainer NAMED in the manifests or linked to a library voice: **12 distinct people in 9 recordings, 4 of them in 2 or more recordings** (P1 in 4, P2 in 4, P3 in 3, P4 in 2). **Only 27 of the 55 recordings still have their audio on disk**, 14 have a usable diarization run, so audio exists for **3 people with 3 to 4 recordings each (P1, P2, P3)**
and for one more (P12) in one recording: below the 5 people with 2+ recordings that a measurement needs, so nothing was fitted on it. Illustration only (windows of 3 s of exclusive speech against the centroid of another recording of the same person, centroids of at least 4 windows):
**same person across recordings 0.79 on average** (5th percentile 0.69, 173 windows), **different people 0.32** (95th percentile 0.51, 99th 0.56, 805 windows); at 0.579 (the shipped line at L = 100) 98.8 % of the same-person windows and 0.25 % of the different-person windows pass. The recordings were made with the same
machine and microphone, which is why these scores sit far above Common Voice cross-clip scores: **it says nothing about a change of device**. To make the set usable the maintainer should keep the audio of and name **at least 5 people who occur in 2 or more recordings with 30 s or more of their own speech each** (the 14 recordings with a diarization run and audio now hold 15 speakers with 20 s or more, 7 of them named).

### 14.3 Stage 0: the baseline of the hybrid (and CAM++ alone) on every condition

Cell = TEST right-name % / unknown-named % at the DEV threshold for 1 % unknown-named **of the same condition** (as in sections 11 and 12). Last column: the same condition at the **single shipped line** `0.455 + 0.062 log10 L` (3 s line, no length bonus), which is what the app applied to all conditions: it shows the calibration gap
(clean strangers are what the line is fitted on; noisy strangers score lower, so noisy known people are missed).


**ru**

| condition | hybrid L=20 | hybrid L=100 | hybrid L=300 | CAM++ alone L=100 | hybrid L=100, shipped line (3 s) |
|---|---|---|---|---|---|
| 3 s clean | 91.7 / 1.01 | 88.5 / 1.11 | 83.9 / 1.40 | 82.6 / 1.13 | 88.9 / 1.20 |
| 3 s 10 dB pink | 82.2 / 0.96 | 73.4 / 0.76 | 67.3 / 0.79 | 67.8 / 0.89 | 65.2 / 0.13 |
| 3 s call (probe coded) | 89.1 / 0.90 | 83.2 / 0.59 | 78.5 / 0.66 | 73.6 / 0.95 | 78.6 / 0.21 |
| 3 s call (both coded) | 89.7 / 0.85 | 83.8 / 1.18 | 78.8 / 0.63 | 78.9 / 1.20 | 84.1 / 1.35 |
| 3 s call narrow-band | 74.5 / 0.92 | 60.2 / 1.06 | 49.4 / 1.37 | 47.3 / 0.75 | 27.0 / 0.02 |
| 3 s reverb | 71.2 / 1.30 | 57.9 / 1.17 | 48.3 / 0.88 | 66.3 / 1.49 | 39.1 / 0.03 |
| 3 s reverb + 10 dB | 48.8 / 1.15 | 33.4 / 0.93 | 25.9 / 0.87 | 42.8 / 1.22 | 10.7 / 0.00 |
| 3 s babble 10 dB | 78.2 / 1.00 | 68.5 / 0.84 | 56.3 / 0.46 | 64.5 / 0.82 | 59.2 / 0.22 |
| 3 s, 0.5 s overlap | 90.8 / 1.00 | 85.9 / 1.17 | 81.8 / 1.58 | 79.3 / 1.30 | 85.3 / 1.08 |
| 3 s, 1 s overlap | 88.3 / 0.99 | 81.9 / 1.04 | 76.2 / 1.34 | 70.4 / 0.67 | 81.1 / 0.87 |
| 2 s clean | 89.6 / 0.93 | 83.4 / 1.03 | 77.1 / 1.17 | 73.2 / 0.97 | 81.0 / 0.68 |
| 2 s 10 dB pink | 76.7 / 0.97 | 67.2 / 1.00 | 54.7 / 0.93 | 57.4 / 1.07 | 45.8 / 0.11 |
| 2 s call | 86.6 / 0.77 | 79.2 / 0.82 | 73.0 / 1.20 | 62.7 / 0.66 | 67.0 / 0.19 |
| 2 s reverb | 59.2 / 0.99 | 43.0 / 1.01 | 35.7 / 1.49 | 48.9 / 0.89 | 21.0 / 0.03 |
| 5 s clean | 93.5 / 0.96 | 88.6 / 0.97 | 85.5 / 1.09 | 87.0 / 1.07 | 92.6 / 2.32 |
| 5 s 10 dB pink | 88.5 / 0.95 | 81.0 / 0.59 | 73.5 / 0.95 | 76.5 / 0.59 | 77.1 / 0.45 |

**en**

| condition | hybrid L=20 | hybrid L=100 | hybrid L=300 | CAM++ alone L=100 | hybrid L=100, shipped line (3 s) |
|---|---|---|---|---|---|
| 3 s clean | 97.8 / 1.07 | 96.1 / 0.98 | 94.8 / 1.05 | 93.0 / 0.88 | 93.7 / 0.21 |
| 3 s 10 dB pink | 94.3 / 1.01 | 89.1 / 0.92 | 85.7 / 1.10 | 83.0 / 0.94 | 73.4 / 0.12 |
| 3 s call (probe coded) | 97.2 / 0.96 | 94.2 / 0.91 | 92.4 / 0.92 | 87.8 / 0.81 | 86.0 / 0.07 |
| 3 s call (both coded) | 98.1 / 0.97 | 95.4 / 1.09 | 93.0 / 1.17 | 91.7 / 0.96 | 91.9 / 0.20 |
| 3 s call narrow-band | 85.1 / 0.79 | 72.3 / 0.68 | 56.9 / 0.55 | 58.2 / 0.88 | 31.9 / 0.04 |
| 3 s reverb | 87.1 / 1.08 | 76.4 / 1.11 | 66.2 / 0.92 | 80.9 / 0.99 | 48.5 / 0.04 |
| 3 s reverb + 10 dB | 66.5 / 1.04 | 51.5 / 1.14 | 38.3 / 0.99 | 58.0 / 1.02 | 14.7 / 0.02 |
| 3 s babble 10 dB | 91.2 / 1.07 | 84.3 / 1.16 | 77.5 / 1.04 | 80.7 / 1.21 | 62.3 / 0.05 |
| 3 s, 0.5 s overlap | 97.3 / 1.05 | 95.0 / 1.08 | 92.5 / 0.94 | 91.0 / 1.01 | 90.7 / 0.21 |
| 3 s, 1 s overlap | 95.3 / 1.10 | 90.8 / 1.04 | 87.3 / 0.92 | 86.1 / 0.98 | 82.7 / 0.13 |
| 2 s clean | 96.4 / 1.06 | 94.4 / 1.07 | 90.3 / 0.87 | 88.1 / 1.05 | 86.1 / 0.13 |
| 2 s 10 dB pink | 89.6 / 1.17 | 82.9 / 1.11 | 75.9 / 1.26 | 73.4 / 1.07 | 54.5 / 0.06 |
| 2 s call | 95.1 / 1.06 | 90.5 / 0.87 | 86.1 / 0.87 | 81.0 / 0.88 | 73.5 / 0.04 |
| 2 s reverb | 80.6 / 1.07 | 66.8 / 1.12 | 55.7 / 1.13 | 68.7 / 0.86 | 31.2 / 0.03 |
| 5 s clean | 97.9 / 1.17 | 96.7 / 1.27 | 96.5 / 2.21 | 95.3 / 1.03 | 96.5 / 0.70 |
| 5 s 10 dB pink | 94.7 / 0.98 | 92.5 / 1.07 | 90.8 / 1.08 | 88.3 / 1.17 | 84.9 / 0.17 |


ru with a one-clip enrolment is the baseline of the brief; with three clips of one session (about 13 s) the same table gives, at L = 100: clean 97.7 / 0.76, 10 dB 87.3 / 0.79, call 95.2 / 0.63, both coded 96.3 / 0.93, narrow-band 75.8 / 0.83, reverb 71.7 / 0.89, babble 81.9 / 0.75, 1 s overlap 94.0 / 0.86, 2 s clean 96.1 / 1.25 (`stage0_cv.json`).

Reading: (1) the hybrid beats CAM++ alone in every cell except **reverb** (with or without noise, 2 s and 3 s), where CAM++ is better by 2 to 9 points (TitaNet-small suffers more from reverberation); (2) a call codec at 16 kbit/s costs little (ru 3 s L = 100: 88.5 to 83.2 probe coded, 83.8 both coded; en 96.1 to 94.2), narrow-band telephony a lot (ru 60, en 72);
(3) a half-second overlap inside the window costs 2.6 (ru) and 1.1 (en) points, a second 6.6 and 5.3; (4) **rooms are the hard condition** (ru 57.9, en 76.4 at L = 100, with 10 dB noise on top 33 and 52): the simulated rooms are strong (RT60 up to 0.9 s, source up to 3 m), a real office is milder, take the shape of the loss, not the size;
(5) 2 s probes cost 5 (ru) and 2 (en) points against 3 s.

#### 14.3.1 Cross-session English, VoxCeleb1-O (hybrid, one enrolment session, shipped line)

Cell = right-name % / unknown-named % at the shipped line (hybrid, `0.455 + 0.062 log10 L`, no length bonus). Last column: the threshold at which these draws themselves name 1 % of their 20 impostor speakers (information only: **20 impostor people cannot fix a 1 % tail**).

| condition | probe | L=20 | L=100 | L=300 | T at 1 % in these draws (L=20 / 100) |
|---|---|---|---|---|---|
| clean | 2 s | 62.7 / 0.1 | 50.1 / 0.0 | 38.6 / 0.0 | 0.4378 / 0.4382 |
| clean | 3 s | 77.1 / 0.0 | 64.9 / 0.0 | 54.2 / 0.0 | 0.4429 / 0.4499 |
| clean | 5.5 s | 88.9 / 0.0 | 78.8 / 0.0 | 69.3 / 0.0 | 0.4546 / 0.4549 |
| clean | 8 s | 91.7 / 0.1 | 85.6 / 0.0 | 77.1 / 0.0 | 0.4502 / 0.4522 |
| 10 dB | 3 s | 60.8 / 0.1 | 44.2 / 0.0 | 33.7 / 0.0 | 0.454 / 0.454 |
| 10 dB | 5.5 s | 79.8 / 0.1 | 64.5 / 0.1 | 52.9 / 0.0 | 0.457 / 0.4615 |
| 10 dB | 8 s | 86.3 / 0.1 | 74.0 / 0.0 | 65.5 / 0.0 | 0.4614 / 0.462 |
| call | 2 s | 55.0 / 0.0 | 40.8 / 0.0 | 29.4 / 0.0 | 0.4181 / 0.4224 |
| call | 3 s | 70.5 / 0.0 | 57.6 / 0.0 | 45.4 / 0.0 | 0.4373 / 0.4412 |
| call | 5.5 s | 83.4 / 0.1 | 72.9 / 0.0 | 63.7 / 0.0 | 0.4456 / 0.4456 |
| call | 8 s | 87.8 / 0.0 | 80.8 / 0.0 | 71.5 / 0.0 | 0.4485 / 0.4563 |
| call both coded | 2 s | 61.0 / 0.1 | 46.0 / 0.0 | 35.8 / 0.0 | 0.4444 / 0.4444 |
| call both coded | 3 s | 75.7 / 0.2 | 64.8 / 0.0 | 53.8 / 0.0 | 0.4599 / 0.4577 |
| call both coded | 5.5 s | 87.8 / 0.3 | 78.5 / 0.1 | 69.1 / 0.0 | 0.4794 / 0.4794 |
| call both coded | 8 s | 90.7 / 0.1 | 85.1 / 0.0 | 78.0 / 0.0 | 0.4804 / 0.4804 |


Reading: cross-session speech scores far below same-session speech: at the shipped line a 3 s probe against a 15 s enrolment from another video names 77 % at L = 20 and 65 % at L = 100 (Common Voice 97.8 / 96.1), while the line names 0.0 to 0.3 % of strangers. The strangers here are only 20 speakers, so the line cannot be lowered on this evidence,
but it shows what an honest cross-session number looks like: **the 3 s numbers of sections 11 to 13 overstate real use by 20 to 30 points at L = 100**, and listening for 8 s recovers most of it (85.6 clean).

### 14.4 Stage 1, idea 1: longer probes, quality weights and a quality gate

The live namer embeds a 3 s window every second of a channel's exclusive speech and averages the last six (hop 1 s, up to 8 s of speech); the offline job averages up to ten non-overlapping windows. So the accumulation exists; what was measured: how much longer probes give, whether the way of accumulating matters, and what the threshold must do.
ru probes of 8 to 10 s exist only for the 193 DEV / 180 TEST people with two long clips, so cells are thin (about 160 impostor probes per cell: unknown-named 0.4 to 2.2 %); the 3 s row is for the same people.

| probe (ru, one-clip enrolment) | clean L=20 | clean L=100 | 10 dB L=20 | 10 dB L=100 | call L=20 | call L=100 |
|---|---|---|---|---|---|---|
| 3 s | 91.5 / 1.06 | 86.8 / 1.46 | 82.2 / 1.18 | 71.5 / 1.04 | 90.2 / 0.66 | 80.8 / 0.92 |
| live hop 1 s, 5 s (3 windows) | 93.0 / 0.80 | 90.6 / 1.96 | 90.0 / 0.83 | 79.0 / 1.65 | 90.7 / 0.61 | 84.7 / 1.07 |
| 2.5 s hop, 5.5 s (2 windows) | 93.4 / 0.85 | 90.9 / 1.82 | 88.6 / 1.16 | 79.6 / 0.62 | 93.1 / 0.80 | 87.1 / 1.48 |
| one pass 5 s | 93.5 / 0.93 | 89.6 / 2.20 | 87.8 / 0.75 | 80.1 / 1.36 | 91.3 / 0.79 | 85.5 / 1.08 |
| live hop 1 s, 8 s (6 windows) | 94.2 / 0.97 | 90.3 / 1.43 | 91.5 / 0.92 | 85.5 / 1.06 | 93.8 / 1.01 | 87.0 / 0.89 |
| 2.5 s hop, 8 s (3 windows) | 94.2 / 1.01 | 91.4 / 1.36 | 91.4 / 0.86 | 86.6 / 0.83 | 93.8 / 0.98 | 88.3 / 0.98 |
| one pass 8 s | 94.2 / 0.88 | 90.9 / 1.53 | 90.6 / 1.05 | 83.8 / 0.85 | 93.1 / 0.79 | 86.8 / 0.75 |
| **enrolment from 3 clips** | | | | | | |
| 3 s | 96.7 / 1.21 | 96.7 / 1.08 | 92.1 / 0.86 | 89.7 / 1.40 | 95.5 / 0.84 | 95.5 / 0.61 |
| live hop 1 s, 5 s (3 windows) | 96.7 / 1.19 | 96.2 / 0.63 | 95.5 / 1.13 | 93.5 / 1.15 | 95.5 / 1.00 | 95.1 / 0.46 |
| 2.5 s hop, 5.5 s (2 windows) | 97.3 / 1.24 | 96.1 / 0.42 | 96.9 / 1.00 | 93.2 / 1.13 | 96.3 / 0.99 | 95.1 / 0.46 |
| one pass 5 s | 97.3 / 1.23 | 95.6 / 0.62 | 96.9 / 1.11 | 92.2 / 0.96 | 95.8 / 0.76 | 95.5 / 0.56 |
| live hop 1 s, 8 s (6 windows) | 99.7 / 1.08 | 97.7 / 0.83 | 97.6 / 1.30 | 96.6 / 0.54 | 97.0 / 0.90 | 96.0 / 0.36 |
| 2.5 s hop, 8 s (3 windows) | 99.7 / 1.18 | 98.9 / 0.96 | 97.6 / 1.02 | 97.2 / 0.90 | 99.1 / 0.84 | 96.5 / 0.72 |
| one pass 8 s | 98.1 / 0.94 | 98.2 / 0.77 | 96.9 / 1.12 | 96.4 / 0.75 | 97.6 / 0.63 | 96.5 / 0.57 |


Reading: **8 s against 3 s (one-clip enrolment, ru, L = 100)**: clean 86.8 to 91.4, 10 dB 71.5 to 86.6, call 80.8 to 88.3 (L = 20: 91.5 to 94.2, 82.2 to 91.4, 90.2 to 93.8); with a 3-clip enrolment 96.7 to 98.9, 89.7 to 97.2, 95.5 to 96.5. The way of accumulating does not matter (windows every second, every 2.5 s, or one pass over 8 s are within the noise of the cells; non-overlapping windows are marginally best);
the benefit is largest in noise, where windows average the noise out. VoxCeleb1-O (shipped line, L = 20 / 100): clean 77.1 / 64.9 at 3 s, 88.9 / 78.8 at 5.5 s, 91.7 / 85.6 at 8 s; 10 dB 60.8 / 44.2, 79.8 / 64.5, 86.3 / 74.0; call 70.5 / 57.6, 83.4 / 72.9, 87.8 / 80.8 (14.3.1).
**The DEV threshold keeps rising with the probe length** (hybrid, 1 %, one-clip enrolment, L = 20 / 100 / 300): ru clean 2 s 0.521 / 0.565 / 0.591, 3 s 0.537 / 0.583 / 0.606, 5 s 0.551 / 0.602 / 0.639; en clean 0.480 / 0.527 / 0.556, 0.494 / 0.543 / 0.565, 0.508 / 0.560 / 0.578; ru 8 s on the long-probe people +0.015 to +0.033 over their own 3 s values.
Averaged over both languages, conditions and library sizes: **about +0.017 at 5 s and +0.027 at 8 s** over 3 s (the shipped rule had a flat +0.015 from 5 s on); with the measured ramp ru clean 8 s names 1.4 to 1.7 % instead of 2.0 to 2.4 % (14.5). Beyond 8 s nothing was measured (the offline job averages up to 30 s: the ramp is capped at 8 s).

**Quality-weighted pooling and a quality gate** (ru, 8 s live probe, hop 1 s; the quality of a window is the dynamic range p90 - p10 of its 10 ms frame energies in dB, which noise fills; weights `exp(beta z)`, gate thresholds at DEV quantiles of the windows):

| ru, 8 s live probe (6 windows), L=100, one-clip enrolment | clean | 10 dB | call | windows rejected clean / 10 dB / call (%) |
|---|---|---|---|---|
| mean of 6 | 90.3 / 1.43 | 85.5 / 1.06 | 87.0 / 0.89 | 0 / 0 / 0 |
| weight exp(0.5 z) | 90.3 / 1.21 | 86.8 / 1.06 | 87.5 / 1.00 | 0 / 0 / 0 |
| weight exp(1.0 z) | 91.7 / 1.36 | 86.3 / 1.06 | 87.5 / 1.00 | 0 / 0 / 0 |
| weight exp(2.0 z) | 91.7 / 1.55 | 85.2 / 0.84 | 87.0 / 1.00 | 0 / 0 / 0 |
| gate dyn >= 13.8 dB (DEV q10) | 90.3 / 1.43 | 81.3 / 0.98 | 87.0 / 0.89 | 2 / 30 / 1 |
| gate dyn >= 14.8 dB (DEV q20) | 90.3 / 1.43 | 63.4 / 0.67 | 87.0 / 0.89 | 3 / 63 / 2 |
| gate dyn >= 15.9 dB (DEV q30) | 90.3 / 1.43 | 30.7 / 0.70 | 87.0 / 0.89 | 4 / 87 / 3 |
| gate q20 + weight exp(1 z) | 91.7 / 1.36 | 62.0 / 0.67 | 87.5 / 1.00 | 3 / 63 / 2 |


Reading: weights give up to +1.4 points (inside the noise of the cell) and a gate **destroys** the noisy conditions: the windows it rejects are exactly the ones a noisy speaker has, and a probe with nothing left names nobody (rejected share 30 / 63 / 87 % of the 10 dB windows at the 10 / 20 / 30 % gate, right-names 81 / 63 / 31 %). The clean and call windows are almost never rejected (1 to 4 %): the gate separates conditions, not good from bad windows.
**Not worth it.** A noise-aware threshold (a score bonus that grows with the noisiness of the probe, so that one pooled line serves all conditions) was also measured (`acc_snr_rule.py`, REF 20 to 22 dB, gamma 0.004 to 0.005 per dB, chosen on DEV): against the same pooled line without the bonus it adds 2.2 to 3.7 points at 10 dB, reverb and babble and costs 0.5 to 1.0 points clean (the pooled line names 1.6 % of clean strangers, the clean-safe one 1.1 %); not shipped (it needs the window audio in the live path for +2 to +4 points in noise).
CPU of these ideas (**offline estimate**, nothing measured in the app): the windows are already embedded by the live probe, the dynamic range of a window is a microsecond.

### 14.5 Stage 1, idea 3: one accept line per language (and what to do for auto / mixed)

The clean 3 s DEV fits (1 % unknown-named, L = 20 / 50 / 100 / 300): **ru `0.462 + 0.059 log10 L`, en `0.419 + 0.060 log10 L`**; the shipped hybrid line `0.455 + 0.062 log10 L` is the Russian one in practice (T(100) 0.579 against 0.580), English needs 0.04 less. Fits pooled over clean / 10 dB / call / reverb / babble are ru 0.432 + 0.063, en 0.388 + 0.065 (not used: they name 2.4 % of clean strangers).
TEST at L = 100, thresholds not fitted per condition, cell = right-name % / unknown-named %:


**ru**, L=100 (TEST right % / unknown-named %), thresholds NOT fitted per condition

| probe | shipped line (0.455 + 0.062 log10 L, flat 5 s bonus) | the language's line + new length ramp | ru line for every language (what 'auto' would be) |
|---|---|---|---|
| 3 s clean | 88.9 / 1.20 | 88.7 / 1.18 | 88.7 / 1.18 |
| 3 s 10 dB pink | 65.2 / 0.13 | 64.6 / 0.13 | 64.6 / 0.13 |
| 3 s call (probe coded) | 78.6 / 0.21 | 78.4 / 0.21 | 78.4 / 0.21 |
| 3 s call (both coded) | 84.1 / 1.35 | 84.0 / 1.30 | 84.0 / 1.30 |
| 3 s call narrow-band | 27.0 / 0.02 | 26.3 / 0.02 | 26.3 / 0.02 |
| 3 s reverb | 39.1 / 0.03 | 38.7 / 0.03 | 38.7 / 0.03 |
| 3 s reverb + 10 dB | 10.7 / 0.00 | 10.7 / 0.00 | 10.7 / 0.00 |
| 3 s babble 10 dB | 59.2 / 0.22 | 58.9 / 0.22 | 58.9 / 0.22 |
| 3 s, 0.5 s overlap | 85.3 / 1.08 | 85.2 / 1.03 | 85.2 / 1.03 |
| 3 s, 1 s overlap | 81.1 / 0.87 | 80.8 / 0.85 | 80.8 / 0.85 |
| 2 s clean | 81.0 / 0.68 | 80.7 / 0.65 | 80.7 / 0.65 |
| 2 s 10 dB pink | 45.8 / 0.11 | 45.1 / 0.11 | 45.1 / 0.11 |
| 2 s call | 67.0 / 0.19 | 66.2 / 0.17 | 66.2 / 0.17 |
| 2 s reverb | 21.0 / 0.03 | 20.8 / 0.03 | 20.8 / 0.03 |
| 5 s clean | 89.9 / 1.30 | 89.2 / 1.18 | 89.2 / 1.18 |
| 5 s 10 dB pink | 72.3 / 0.25 | 70.9 / 0.25 | 70.9 / 0.25 |
| 2.5 s hop, 5.5 s (2 windows) clean | 89.8 / 1.56 | 89.8 / 1.31 | 89.8 / 1.31 |
| 2.5 s hop, 8 s (3 windows) clean | 94.0 / 1.98 | 91.4 / 1.36 | 91.4 / 1.36 |
| live hop 1 s, 8 s (6 windows) clean | 93.4 / 2.41 | 91.1 / 1.71 | 91.1 / 1.71 |
| 2.5 s hop, 5.5 s (2 windows) snr10 | 70.8 / 0.22 | 69.2 / 0.22 | 69.2 / 0.22 |
| 2.5 s hop, 8 s (3 windows) snr10 | 79.6 / 0.50 | 77.5 / 0.20 | 77.5 / 0.20 |
| live hop 1 s, 8 s (6 windows) snr10 | 81.5 / 0.50 | 80.3 / 0.27 | 80.3 / 0.27 |
| 2.5 s hop, 5.5 s (2 windows) call_wb | 83.8 / 0.33 | 82.7 / 0.20 | 82.7 / 0.20 |
| 2.5 s hop, 8 s (3 windows) call_wb | 87.3 / 0.65 | 86.4 / 0.51 | 86.4 / 0.51 |
| live hop 1 s, 8 s (6 windows) call_wb | 86.4 / 0.75 | 85.9 / 0.51 | 85.9 / 0.51 |

**en**, L=100 (TEST right % / unknown-named %), thresholds NOT fitted per condition

| probe | shipped line (0.455 + 0.062 log10 L, flat 5 s bonus) | the language's line + new length ramp | ru line for every language (what 'auto' would be) |
|---|---|---|---|
| 3 s clean | 93.7 / 0.21 | 96.2 / 1.11 | 93.7 / 0.21 |
| 3 s 10 dB pink | 73.4 / 0.12 | 86.4 / 0.45 | 72.7 / 0.11 |
| 3 s call (probe coded) | 86.0 / 0.07 | 92.2 / 0.36 | 85.9 / 0.07 |
| 3 s call (both coded) | 91.9 / 0.20 | 95.3 / 1.04 | 91.8 / 0.19 |
| 3 s call narrow-band | 31.9 / 0.04 | 52.2 / 0.12 | 31.1 / 0.04 |
| 3 s reverb | 48.5 / 0.04 | 63.1 / 0.22 | 47.9 / 0.04 |
| 3 s reverb + 10 dB | 14.7 / 0.02 | 26.6 / 0.06 | 14.6 / 0.02 |
| 3 s babble 10 dB | 62.3 / 0.05 | 75.2 / 0.32 | 62.1 / 0.05 |
| 3 s, 0.5 s overlap | 90.7 / 0.21 | 94.9 / 1.01 | 90.3 / 0.20 |
| 3 s, 1 s overlap | 82.7 / 0.13 | 89.8 / 0.83 | 82.4 / 0.11 |
| 2 s clean | 86.1 / 0.13 | 92.9 / 0.64 | 85.7 / 0.13 |
| 2 s 10 dB pink | 54.5 / 0.06 | 71.0 / 0.26 | 54.2 / 0.05 |
| 2 s call | 73.5 / 0.04 | 83.5 / 0.20 | 73.2 / 0.04 |
| 2 s reverb | 31.2 / 0.03 | 46.5 / 0.15 | 30.6 / 0.03 |
| 5 s clean | 96.0 / 0.40 | 96.7 / 1.40 | 96.0 / 0.39 |
| 5 s 10 dB pink | 81.9 / 0.12 | 90.6 / 0.39 | 81.7 / 0.12 |


Reading: **English wins from its own line** (3 s clean 93.7 to 96.2, 10 dB 73.4 to 86.4, call 86.0 to 92.2, babble 62.3 to 75.2, 2 s clean 86.1 to 92.9, at 1.0 to 1.1 % unknown-named in clean speech and 0.2 to 0.5 % in noise); Russian is unchanged (its line was already the shipped one).
The last column shows that **using the Russian line for English (what an "auto" language would force) gains nothing**: 93.7 again. **What the app does:** the recognition language of the recording (the manifest's detected language, else the requested one; live: the language setting) picks the line; `auto` without a detected language, a mixed or an unmeasured language
use the default line (0.455 + 0.062, the strict one), i.e. exactly today's behaviour. A recording that is half Russian and half English is judged by the line of its detected language; no per-utterance switching was measured. The probe-length rows (5.5 s and 8 s) show the ramp of 14.4 at work: the shipped flat bonus names 2.0 % (2.5 s hop, 8 s) to 2.4 % (hop 1 s) of ru clean strangers at L = 100, the language line with the ramp 1.4 to 1.7 %.

### 14.6 Stage 1, idea 2: several vectors per person, and a threshold that depends on the enrolment length

**Centroid against max and top-k** (the library keeps up to 12 vectors per person and space). ru, 3 s probe, L = 100, enrolment from 1, 2, 3 clips of one session (about 4 / 9 / 13 s):

| ru, 3 s probe, L=100 | clean | snr10 | call_wb | reverb | babble10 |
|---|---|---|---|---|---|
| cent m=1 | 88.5 / 1.11 | 73.4 / 0.76 | 83.2 / 0.59 | 57.9 / 1.17 | 68.5 / 0.84 |
| cent m=2 | 95.3 / 0.92 | 85.0 / 0.96 | 92.9 / 0.67 | 64.2 / 0.61 | 77.6 / 0.66 |
| cent m=3 | 97.7 / 0.76 | 87.3 / 0.79 | 95.2 / 0.63 | 71.7 / 0.89 | 81.9 / 0.75 |
| max m=2 | 94.5 / 0.99 | 83.5 / 0.90 | 93.2 / 0.96 | 64.8 / 0.83 | 76.1 / 0.84 |
| max m=3 | 96.3 / 0.94 | 87.5 / 0.88 | 94.5 / 0.65 | 68.9 / 0.82 | 78.9 / 0.65 |
| top2 m=3 | 95.4 / 0.67 | 85.4 / 0.91 | 93.2 / 0.63 | 70.0 / 1.04 | 77.5 / 0.54 |
| top2 m=2 | 92.2 / 0.67 | 78.3 / 0.59 | 89.1 / 0.55 | 61.4 / 0.70 | 72.0 / 0.64 |


VoxCeleb1-O, 3 s probe, enrolment from 1, 2, 3 SESSIONS (different videos, 15 s each), shipped line, right-name %:

| enrolment | clean L=20 | clean L=100 | 10 dB L=20 | 10 dB L=100 | call L=20 | call L=100 |
|---|---|---|---|---|---|---|
|  sessions cent | 77.1 | 64.9 | 60.8 | 44.2 | 70.5 | 57.6 |
|  sessions cent | 91.9 | 85.2 | 80.4 | 66.1 | 88.2 | 76.4 |
|  sessions max | 89.2 | 80.8 | 77.2 | 59.9 | 84.7 | 73.7 |
|  sessions topk2 | 82.4 | 68.9 | 62.7 | 43.4 | 74.4 | 57.1 |
|  sessions cent | 93.6 | 88.3 | 83.9 | 74.2 | 90.1 | 83.6 |
|  sessions max | 91.2 | 84.8 | 82.8 | 69.1 | 87.2 | 77.9 |
|  sessions topk2 | 88.1 | 77.8 | 74.8 | 56.9 | 82.9 | 68.9 |


Reading: **the centroid is ahead of or equal to max in 7 of the 10 Common Voice comparisons (max is ahead by 0.2 to 0.6 in the other three), ahead of top-2 in all of them, and ahead of both in every Vox cell**; max is 0 to 3 points behind on Common Voice, top-2 behind by 1.7 to 12 overall. Nothing in the data asks for a different scoring: `VoiceMatcher` keeps the centroid (a person with up to 12 vectors is a duration-weighted mean).
**The lever is the enrolment itself**: 1 to 3 clips (ru, L = 100) clean 88.5 to 97.7, 10 dB 73.4 to 87.3, call 83.2 to 95.2; 1 to 3 sessions (en, L = 20 / 100, shipped line) clean 77.1 / 64.9 to 93.6 / 88.3, 10 dB 60.8 / 44.2 to 83.9 / 74.2: enrol from every recording a person is heard in.

**A finding that changes the rule: the threshold depends on the enrolment length.** The DEV threshold for 1 % unknown-named against a 3-clip enrolment is higher than against a one-clip enrolment by (ru, 3 s, L = 20 / 100 / 300) clean 0.032 / 0.032 / 0.031, 10 dB 0.026 / 0.026 / 0.038, call 0.028 / 0.023 / 0.037, reverb 0.027 / 0.032 / 0.023, babble 0.029 / 0.028 / 0.019, overlap 0.030 / 0.029 / 0.037 (a longer
enrolment is a better model of the person and of every look-alike). Sections 11 to 13 measured the rule with one-clip enrolments, and "enrol with at least 10 to 15 s" is the rule of the app, so the app applied the one-clip line to 10 s enrolments: **ru clean 3 s, L = 20 / 100 / 300: 2.4 / 2.9 / 2.8 % of strangers named** (1 s overlap 2.0 / 2.4 / 2.0 %). TEST with the ru line plus an enrolment bonus (ru, 3 clips, 3 s probe), cell = right / unknown-named:

| enrolment bonus | clean | 10 dB | call | reverb | babble | 1 s overlap | clean L=20 | clean L=300 |
|---|---|---|---|---|---|---|---|---|
| +0.0 | 98.1 / 2.90 | 86.4 / 0.70 | 95.2 / 0.63 | 60.5 / 0.24 | 82.1 / 0.75 | 95.7 / 2.33 | 98.1 / 2.36 | 97.8 / 2.84 |
| +0.02 | 97.9 / 1.26 | 81.9 / 0.34 | 93.8 / 0.35 | 54.6 / 0.11 | 75.4 / 0.39 | 94.4 / 1.00 | 98.1 / 1.27 | 96.5 / 1.33 |
| +0.03 | 97.8 / 0.88 | 79.3 / 0.18 | 92.6 / 0.25 | 50.3 / 0.09 | 72.5 / 0.33 | 93.4 / 0.70 | 98.1 / 0.95 | 96.2 / 0.95 |
| +0.04 | 97.6 / 0.58 | 76.3 / 0.11 | 90.7 / 0.21 | 45.2 / 0.02 | 69.8 / 0.27 | 92.0 / 0.49 | 98.0 / 0.63 | 95.1 / 0.81 |


The bonus of **0.03 for an enrolment of 12 s or more** (0 up to 5 s, linear between) restores 1 % (0.88 clean at L = 100) for a loss of 0.3 points clean and 7 points at 10 dB; 0.02 would leave 1.3 % in clean speech. English has no multi-clip enrolment in Common Voice; VoxCeleb1-O points the same way (the 1 % threshold of the draws rises 0.443 to 0.456 to 0.467 from 1 to 2 to 3 sessions at L = 20) but cannot fix the size, so the ru measurement is used for both languages.
**Cost on cross-session data (VoxCeleb1-O, en line + ramp):** with the bonus right-names drop by 2 to 10 points (3 s, 3 sessions, L = 100: 92.9 to 89.0; 8 s, 3 sessions: 97.1 to 94.6; one session L = 100: 76.4 to 68.7) and stay at 0.0 to 0.2 % unknown-named, **with or without it**; that set cannot show the 1 % tail, the Common Voice one can, so the bonus is shipped, and this is the first
thing to re-measure when a cross-session set with many people exists.

**The result for the app (ru, 3-clip enrolment; today = shipped line with the flat bonus, after = ru line + ramp + enrolment bonus; cell = right / unknown-named):**

| ru, 3-clip enrolment, 3 s probe | today (shipped line, flat bonus) L=20 | L=100 | L=300 | after (ru line + ramp + 0.03) L=20 | L=100 | L=300 |
|---|---|---|---|---|---|---|
| clean | 98.3 / 2.59 | 98.1 / 2.97 | 97.8 / 2.74 | 98.1 / 0.95 | 97.8 / 0.88 | 96.2 / 0.95 |
| 10 dB | 93.5 / 0.82 | 86.4 / 0.72 | 79.2 / 0.69 | 88.7 / 0.27 | 79.3 / 0.18 | 69.2 / 0.18 |
| call | 96.9 / 0.79 | 95.2 / 0.66 | 92.8 / 0.74 | 95.5 / 0.22 | 92.6 / 0.25 | 88.5 / 0.24 |
| reverb | 76.3 / 0.37 | 61.2 / 0.24 | 50.5 / 0.26 | 64.1 / 0.09 | 50.3 / 0.09 | 37.1 / 0.04 |
| babble 10 dB | 91.1 / 0.87 | 82.5 / 0.80 | 72.3 / 0.97 | 84.6 / 0.23 | 72.5 / 0.33 | 63.8 / 0.29 |
| 1 s overlap | 96.8 / 2.06 | 95.7 / 2.41 | 93.3 / 2.03 | 95.8 / 0.73 | 93.4 / 0.70 | 89.3 / 0.69 |

| ru, 8 s probe (6 windows, hop 1 s), persons with 8 s of probe speech | today L=20 | L=100 | after L=20 | L=100 |
|---|---|---|---|---|
| clean, enrolment 1 clip(s) | 94.8 / 1.29 | 93.4 / 2.41 | 94.2 / 0.83 | 91.1 / 1.71 |
| 10 dB, enrolment 1 clip(s) | 89.9 / 0.55 | 81.5 / 0.50 | 87.5 / 0.36 | 80.3 / 0.27 |
| call, enrolment 1 clip(s) | 89.7 / 0.35 | 86.4 / 0.75 | 89.2 / 0.19 | 85.9 / 0.51 |
| clean, enrolment 3 clip(s) | 99.7 / 3.85 | 99.5 / 5.11 | 99.7 / 1.06 | 97.7 / 0.94 |
| 10 dB, enrolment 3 clip(s) | 97.6 / 1.61 | 97.2 / 1.36 | 96.6 / 0.32 | 92.5 / 0.44 |
| call, enrolment 3 clip(s) | 97.0 / 1.30 | 97.7 / 0.71 | 96.7 / 0.15 | 96.0 / 0.21 |


Reading: clean strangers named drop from 2.6 to 3.0 % to 0.9 to 1.0 % at the same right-names (98.1 to 97.8 at L = 100; 96.2 at L = 300). **The price is paid in noise: one line for all conditions cannot hold 1 % in clean speech and keep every noisy known person** (10 dB L = 100 86.4 to 79.3, babble 82.5 to 72.5, call 95.2 to 92.6, unknown-named 0.2 to 0.3 %); with a probe of 8 s the same rule keeps 92.5 (10 dB), 96.0 (call), 97.7 (clean) with 0.4 / 0.2 / 0.9 % unknown-named.
That is the right side to err on for a feature that puts names on people.

### 14.7 Stage 1, idea 4: fusion weight at scoring time

The stored 384-d vector is `concat(a, b) / sqrt(2)`; scoring `w cos(a) + (1 - w) cos(b)` needs no new vector (halves normalised separately). ru and en, 3 s, L = 100, TEST right-name % at the per-condition DEV 1 % threshold; the last two columns are the DEV mean over the five conditions (the choice is made there):

| w (CAM++ share) | ru clean | ru snr10 | ru call_wb | ru reverb | ru babble10 | en clean | en snr10 | en call_wb | en reverb | en babble10 | ru DEV mean | en DEV mean |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 0.0 | 82.1 | 63.9 | 79.0 | 32.1 | 49.0 | 90.5 | 79.0 | 89.8 | 38.4 | 65.4 | 62.4 | 70.5 |
| 0.2 | 86.6 | 68.2 | 81.4 | 42.8 | 60.1 | 94.2 | 85.4 | 94.0 | 56.5 | 74.9 | 69.2 | 78.2 |
| 0.3 | 87.0 | 70.1 | 82.8 | 48.2 | 62.8 | 95.2 | 87.4 | 94.6 | 63.1 | 78.8 | 72.2 | 81.7 |
| 0.4 | 87.8 | 71.9 | 83.4 | 53.2 | 64.8 | 96.0 | 88.3 | 94.1 | 70.0 | 82.9 | 73.7 | 84.6 |
| 0.5 | 88.5 | 73.4 | 83.2 | 57.9 | 68.5 | 96.1 | 89.1 | 94.2 | 76.4 | 84.3 | 75.2 | 86.5 |
| 0.6 | 88.0 | 73.0 | 83.3 | 62.0 | 69.3 | 96.4 | 88.9 | 93.8 | 80.0 | 86.0 | 76.5 | 88.0 |
| 0.7 | 87.1 | 72.3 | 82.7 | 65.3 | 69.7 | 96.2 | 88.7 | 93.5 | 82.4 | 84.9 | 77.3 | 88.3 |
| 0.8 | 86.3 | 71.3 | 80.4 | 66.1 | 68.5 | 95.7 | 87.4 | 92.3 | 83.2 | 84.6 | 76.7 | 88.1 |
| 1.0 | 82.6 | 67.8 | 73.6 | 66.3 | 64.5 | 93.0 | 83.0 | 87.8 | 80.9 | 80.7 | 73.3 | 84.6 |


Reading: **w = 0.5 (what ships) is within 1.7 points of the best in every ru / en cell except reverb**; DEV picks w = 0.7 for both languages (mean +1.1 ru, +1.2 en on TEST over the five conditions, almost all of it from reverb +7.4 / +6.0; ru clean -1.4, 10 dB -1.1, call -0.5; en clean 0.0, 10 dB -0.4, call -0.6). On VoxCeleb (one session, in-sample threshold, L = 20) w = 0.7 gives clean 94.3 against 93.6, 10 dB 88.7 against 85.9, call 93.4 against 91.2. The differences are small and mixed against the primary metric (ru clean), they would need new thresholds for every rule of this document, and the
CAM++ share is a model-quality statement (TitaNet-small loses in rooms and across sessions): **not shipped**, listed under 14.10.

### 14.8 Stage 1, idea 5: adaptive s-norm

Adaptive s-norm (top-k cohort scores of the enrolment and of the probe, `0.5 ((s - mu_e) / sd_e + (s - mu_p) / sd_p)`) with a cohort of clean 2 s and 3 s windows of DEV single-clip people that appear nowhere else (en 1416 windows from 762 people, ru 348 from 197; **never TEST people**). The cohort to ship would be 348 ru + 652 en windows (1000 x 384 floats, 1.5 MB as float32), k = 200.
Per-condition DEV thresholds (L = 100, cell = right / unknown-named):


**ru** (L=100, per-condition DEV threshold, cell = right / unknown-named)

| condition | no norm | clean cohort k=100 | clean cohort k=200 | mixed-condition cohort k=200 |
|---|---|---|---|---|
| clean | 88.5 / 1.11 | 88.7 / 1.08 | 89.7 / 1.08 | 88.6 / 1.19 |
| snr10 | 73.4 / 0.76 | 75.5 / 1.06 | 75.1 / 1.07 | 75.1 / 1.11 |
| call_wb | 83.2 / 0.59 | 84.6 / 0.68 | 85.2 / 0.85 | 84.4 / 0.72 |
| reverb | 57.9 / 1.17 | 64.2 / 0.97 | 60.8 / 0.94 | 63.4 / 1.02 |
| babble10 | 68.5 / 0.84 | 72.1 / 1.21 | 72.4 / 1.30 | 71.9 / 1.30 |

**en** (L=100, per-condition DEV threshold, cell = right / unknown-named)

| condition | no norm | clean cohort k=100 | clean cohort k=200 | mixed-condition cohort k=200 |
|---|---|---|---|---|
| clean | 96.1 / 0.98 | 97.5 / 1.16 | 97.5 / 1.17 | 97.3 / 1.15 |
| snr10 | 89.1 / 0.92 | 93.9 / 1.17 | 94.1 / 1.13 | 92.8 / 1.09 |
| call_wb | 94.2 / 0.91 | 96.9 / 1.10 | 96.9 / 1.13 | 96.7 / 1.11 |
| reverb | 76.4 / 1.11 | 82.8 / 0.92 | 83.6 / 0.94 | 82.2 / 0.85 |
| babble10 | 84.3 / 1.16 | 89.3 / 1.12 | 89.1 / 1.04 | 88.3 / 1.16 |


Under ONE rule for all conditions (the clean 1 % fit of each scoring; L = 100; mean TEST right-name over clean / 10 dB / call / reverb / babble):

| language | scoring | rule fitted on the clean DEV impostors (a, b) | mean right over clean / 10 dB / call / reverb / babble at L=100 | highest unknown-named of the five |
|---|---|---|---|---|
| ru | dot | 0.462, 0.059 | 66.0 | 1.18 |
| ru | asnorm own cohort (all) k=100 | 2.868, 1.360 | 71.8 | 1.13 |
| ru | asnorm shipped cohort n=1000 k=50 | 2.097, 1.935 | 69.9 | 0.91 |
| ru | asnorm shipped cohort n=1000 k=100 | 2.768, 1.465 | 74.0 | 1.08 |
| ru | asnorm shipped cohort n=1000 k=200 | 3.244, 1.208 | 75.5 | 0.95 |
| en | dot | 0.419, 0.060 | 82.5 | 1.09 |
| en | asnorm own cohort (all) k=100 | 1.558, 1.624 | 89.9 | 1.16 |
| en | asnorm shipped cohort n=1000 k=50 | 1.419, 1.817 | 88.2 | 1.18 |
| en | asnorm shipped cohort n=1000 k=100 | 2.114, 1.505 | 89.4 | 1.20 |
| en | asnorm shipped cohort n=1000 k=200 | 2.627, 1.318 | 90.1 | 1.20 |


**On Common Voice s-norm is the biggest no-training gain of the study** (+7.6 en, +9.5 ru points on average at the safe rule; at per-condition thresholds en +1.4 clean, +5.0 at 10 dB, +2.7 call, +7.2 reverb, +5.0 babble; ru +1.2 clean, +1.7 at 10 dB) because it removes the corpus-wide offset of each condition, so one rule fits all. A cohort of mixed conditions is worse than a clean one; a cohort of both languages is as good as the language's own.
**It does not survive a change of domain.** On VoxCeleb1-O (Common Voice cohort, 3 s probe, one session, L = 20):

| condition (3 s probe, one session) | dot product, T at 1 % in-sample: right % (T) | adaptive s-norm, shipped cohort k=200, T at 1 % in-sample: right % (T) | s-norm with the Common Voice rule: right % / unknown-named % |
|---|---|---|---|
| clean, L=20 | 93.6 (0.4429) | 89.1 (8.3723) | 99.2 / 32.1 |
| 10 dB, L=20 | 85.9 (0.454) | 78.5 (8.4066) | 98.3 / 29.9 |
| call, L=20 | 91.2 (0.4373) | 88.4 (7.9905) | 99.0 / 32.1 |


The score scale is set by the cohort: for YouTube speech the 1 % threshold of the draws is about 8 against 4.8 on Common Voice, **the Common Voice threshold names 30 to 32 % of strangers**, and even with a threshold fitted on the draws the right-names are below those of the plain cosine (89.1 against 93.6 clean). On the maintainer's History the z-scores are in range (same person 9.1, different people 1.4 on average, 95th percentile 4.4 against the rule's 4.8 at L = 20), which is encouraging but is 3 people.
**Verdict: do not ship.** The gain is real inside one corpus and the risk is a calibration that silently fails on the user's own audio; revisit when a cross-session ru / en set of the maintainer's own voices exists (the cohort could then be built from it), and see 14.11 for the learned projection that would do the same job properly. CPU of s-norm (**offline estimate**): 1000 x 384 multiply-adds per probe and per library person, 0.02 % of an embedder run.

### 14.9 Stage 1, idea 6: a speech-enhancement front end (not done)

A denoiser in front of the embedder needs a second ONNX model (the brief allows one), a child process or a second session, and its own licence read; the effect on a network that was trained with noise is known to be small or negative (artefacts), and the cheap evidence available here points the same way (the noise-aware threshold of 14.4 gains 2 to 4 points in noise; the windows are not
unusable, they are shifted). More than a day of work for an expected small gain: **skipped, not measured**.

### 14.10 The combination, the targets, what is shipped, what is not

**Shipped (all data in `SpeakerThresholdRule.Hybrid`, no setting, no extra CPU):** the accept line of the language (ru 0.462 + 0.059, en 0.419 + 0.060, default 0.455 + 0.062 for auto / other), the probe-length ramp (0.017 at 5 s, 0.027 from 8 s), the enrolment bonus (0.03 from 12 s of enrolment speech); the language reaches the matcher from the manifest (offline) and from the language setting (live).
**Not shipped:** s-norm (14.8), fusion weight (14.7), quality gate / weights / noise-aware bonus (14.4), max / top-k scoring (14.6), denoising (14.9). The same-name and duplicate thresholds are unchanged (they use the plain cosine of centroids). The other models (CAM++, TitaNet) keep their rules (nothing of this was measured for them; the new fields default to "no effect").

Right-name % / unknown-named % after the change, hybrid, 3 s probe, TEST: Common Voice ru, 3-clip enrolment, L = 20 / 100 / 300: **clean 98.1 / 0.95, 97.8 / 0.88, 96.2 / 0.95**; 10 dB 88.7 / 0.27, 79.3 / 0.18, 69.2 / 0.18; call 95.5 / 0.22, 92.6 / 0.25, 88.5 / 0.24; with an 8 s probe (L = 20 / 100) clean 99.7 / 1.06, 97.7 / 0.94, 10 dB 96.6 / 0.32, 92.5 / 0.44, call 96.7 / 0.15, 96.0 / 0.21.
en, language line (one-clip enrolment, the only one Common Voice has), L = 100: clean 96.2 / 1.11, 10 dB 86.4 / 0.45, call 92.2 / 0.36, 5 s clean 96.7 / 1.4. VoxCeleb1-O (en line + ramp + enrolment bonus, 3 sessions, L = 20 / 100 / 300): 3 s clean 94.1 / 89.0 / 86.0 % at 0.0 % unknown-named, 8 s clean 97.3 / 94.6 / 93.8 %, 8 s 10 dB 95.6 / 90.8 / 86.0 %, 8 s call 96.3 / 93.7 / 90.8 %.

**Targets of the maintainer, honestly:** ru L = 100, 3 s, one-clip enrolment, clean 88.5 to at least 93: **not reached** (88.7 at the language line; s-norm 89.7 is not shipped; 8 s one clip 91.4; **3 s with the 3-clip enrolment the app really uses: 97.8, reached**). 10 dB 73.4 to at least 80: **not reached at 3 s, one clip (65.2 at the shipped line, 73.4 at its own threshold); reached at 8 s (86.6 at its own threshold, 80.3 at the line) and with
a 3-clip enrolment (87.3 at its own threshold, 79.3 at the line: borderline)**. en not below 96: **kept** (96.1 at the own threshold, 96.2 at the language line, where it was 93.7 at the shipped one). Unknown-named at most 1 %: **met on ru clean with the enrolment bonus (0.88 to 0.95) and on every noisy condition (0.1 to 0.4)**, 1.1 % on en clean at the language line, not met on ru clean with one-clip enrolments (1.2 to 1.5 %; not how the app enrols) and in the thin 8 s one-clip cells (1.7 %).

### 14.11 CPU, complexity, what was not measured, stage 2

| idea | CPU (offline estimate) | complexity in the app | verdict |
|---|---|---|---|
| longer probes | none: the live probe already embeds one 3 s window per second per channel (about 70 ms of one core for the hybrid, section 13.4); offline: up to 10 windows (0.7 s) | a threshold ramp (data in the rule) | **shipped** |
| quality weights / gate | microseconds per window | window audio in the live path | no gain, gate harmful |
| multi-vector max / top-k | 12 dot products per person | `VoiceMatcher` | no gain over the centroid |
| per-language lines | none | rule data + language to `Identify` / `LiveVoiceNamer` | **shipped** |
| enrolment bonus | none | per-person threshold in `VoiceMatcher` | **shipped** |
| fusion weight | none | split scoring, refit of every rule | small, mixed |
| s-norm | 0.02 % of an embedder run | a 1.5 MB cohort file per model, per-language rules | in-domain only: not shipped |
| denoise | unmeasured | second model | skipped |

Not measured or not verified: a real cross-session ru set (the History has 3 people with audio); impostor tails on cross-session data (40 speakers); English multi-clip enrolment on Common Voice (one clip per person); phones and other microphones; real rooms (the rooms are simulated); the 5 s and 8 s en cells on Common Voice (the clips are 4 to 6 s); the effect of the language line on a recording that switches language; the app change was checked with unit tests (fakes) only,
no UI Automation run was needed (no UI changed).

**Stage 2 (a learned projection on top of the 384-d vectors, no change of the networks).** Worth a try, in this order: (1) LDA / WCCN or a small linear projection trained on Common Voice people that are in neither DEV nor TEST (several thousand ru / en people with several clips), which does in a principled way what s-norm did by cohort: removes the corpus and channel offset, tied to the hybrid's space version;
(2) the same with PLDA scoring. **Expected gain** (an estimate from the s-norm result, nothing trained): +4 to +8 points of right-names on Common Voice noisy conditions at the same 1 %, and a smaller or zero gain across domains; **the decision rule: it ships only if it does not lose to the plain cosine on VoxCeleb1-O and on a cross-session ru set of the maintainer's voices**, because s-norm failed exactly there.
A linear map can be applied at scoring time to the stored vectors, which keeps old vectors valid (no new `Space`). Effort: one to two days including the evaluation; the expensive part is the cross-session ru set, not the training.

### 14.12 Reproduction

```
python tools/SpeakerIdBench/accuracy/embed_acc.py --lang ru --shard 0 --shards 3 --plan main      # call / reverb / babble / overlap windows, coded enrolments (plans: main, chain, live)
python tools/SpeakerIdBench/accuracy/embed_vox.py --shard 0 --shards 2 [--plan live]                # VoxCeleb1-O windows (parquet files under F:\nemotron-speech\speaker-id\accuracy\vox)
python tools/SpeakerIdBench/accuracy/quality_base.py --lang ru                                      # quality features of the original clean / 10 dB windows
python tools/SpeakerIdBench/accuracy/acc_exp_cv.py stage0|weight|thr|multi|asnorm|long|quality|final --langs ru,en
python tools/SpeakerIdBench/accuracy/acc_exp_vox.py ; acc_rule_eval.py ; acc_snr_rule.py ; acc_final_params.py
python tools/SpeakerIdBench/accuracy/history_scan.py --root "%LOCALAPPDATA%\VoiceType\sessions" --out F:\...\accuracy\history ; history_embed.py ...   # READ-ONLY, pseudonyms only
python tools/SpeakerIdBench/accuracy/render_tables.py t_stage0_compact t_long ... ; make_doc_section.py out.md     # the tables of this section
```
Everything heavy is in `F:\nemotron-speech\speaker-id\accuracy\` (embeddings 0.25 GB, results JSON, logs); the History files hold vectors and pseudonyms only (the private name map is under `history\private`).
