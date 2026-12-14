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
- TitaNet-small in C# (no feature port; Python-side timing only), Parakeet Ultra INT4 weights themselves, the ONNX
  conversion of the 3D-Speaker checkpoint by us (the file measured is the sherpa-onnx export).
- Identical weights of the pyannote copy of WeSpeaker ResNet34-LM vs the official ONNX (stated by the card, not checked here:
  the `.bin` was not opened).
- Score normalisation (cohort / s-norm), a margin rule beyond the simple one, PLDA.
- The 90 % right-name rate at 1 s and the 3 to 6 % false-name rate of the DEV-chosen thresholds (5.3): thresholds must come
  from a bigger impostor set.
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
