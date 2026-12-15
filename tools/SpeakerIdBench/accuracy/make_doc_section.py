"""Writes section 14 of docs/research/asr/speaker-identification-spike.md from the results JSON (tables generated, prose here).  python make_doc_section.py <out.md>"""
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parent))
import render_tables as T

TEXT = r'''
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
{{t_stage0_compact}}

ru with a one-clip enrolment is the baseline of the brief; with three clips of one session (about 13 s) the same table gives, at L = 100: clean 97.7 / 0.76, 10 dB 87.3 / 0.79, call 95.2 / 0.63, both coded 96.3 / 0.93, narrow-band 75.8 / 0.83, reverb 71.7 / 0.89, babble 81.9 / 0.75, 1 s overlap 94.0 / 0.86, 2 s clean 96.1 / 1.25 (`stage0_cv.json`).

Reading: (1) the hybrid beats CAM++ alone in every cell except **reverb** (with or without noise, 2 s and 3 s), where CAM++ is better by 2 to 9 points (TitaNet-small suffers more from reverberation); (2) a call codec at 16 kbit/s costs little (ru 3 s L = 100: 88.5 to 83.2 probe coded, 83.8 both coded; en 96.1 to 94.2), narrow-band telephony a lot (ru 60, en 72);
(3) a half-second overlap inside the window costs 2.6 (ru) and 1.1 (en) points, a second 6.6 and 5.3; (4) **rooms are the hard condition** (ru 57.9, en 76.4 at L = 100, with 10 dB noise on top 33 and 52): the simulated rooms are strong (RT60 up to 0.9 s, source up to 3 m), a real office is milder, take the shape of the loss, not the size;
(5) 2 s probes cost 5 (ru) and 2 (en) points against 3 s.

#### 14.3.1 Cross-session English, VoxCeleb1-O (hybrid, one enrolment session, shipped line)

Cell = right-name % / unknown-named % at the shipped line (hybrid, `0.455 + 0.062 log10 L`, no length bonus). Last column: the threshold at which these draws themselves name 1 % of their 20 impostor speakers (information only: **20 impostor people cannot fix a 1 % tail**).
{{t_vox_base}}

Reading: cross-session speech scores far below same-session speech: at the shipped line a 3 s probe against a 15 s enrolment from another video names 77 % at L = 20 and 65 % at L = 100 (Common Voice 97.8 / 96.1), while the line names 0.0 to 0.3 % of strangers. The strangers here are only 20 speakers, so the line cannot be lowered on this evidence,
but it shows what an honest cross-session number looks like: **the 3 s numbers of sections 11 to 13 overstate real use by 20 to 30 points at L = 100**, and listening for 8 s recovers most of it (85.6 clean).

### 14.4 Stage 1, idea 1: longer probes, quality weights and a quality gate

The live namer embeds a 3 s window every second of a channel's exclusive speech and averages the last six (hop 1 s, up to 8 s of speech); the offline job averages up to ten non-overlapping windows. So the accumulation exists; what was measured: how much longer probes give, whether the way of accumulating matters, and what the threshold must do.
ru probes of 8 to 10 s exist only for the 193 DEV / 180 TEST people with two long clips, so cells are thin (about 160 impostor probes per cell: unknown-named 0.4 to 2.2 %); the 3 s row is for the same people.
{{t_long}}

Reading: **8 s against 3 s (one-clip enrolment, ru, L = 100)**: clean 86.8 to 91.4, 10 dB 71.5 to 86.6, call 80.8 to 88.3 (L = 20: 91.5 to 94.2, 82.2 to 91.4, 90.2 to 93.8); with a 3-clip enrolment 96.7 to 98.9, 89.7 to 97.2, 95.5 to 96.5. The way of accumulating does not matter (windows every second, every 2.5 s, or one pass over 8 s are within the noise of the cells; non-overlapping windows are marginally best);
the benefit is largest in noise, where windows average the noise out. VoxCeleb1-O (shipped line, L = 20 / 100): clean 77.1 / 64.9 at 3 s, 88.9 / 78.8 at 5.5 s, 91.7 / 85.6 at 8 s; 10 dB 60.8 / 44.2, 79.8 / 64.5, 86.3 / 74.0; call 70.5 / 57.6, 83.4 / 72.9, 87.8 / 80.8 (14.3.1).
**The DEV threshold keeps rising with the probe length** (hybrid, 1 %, one-clip enrolment, L = 20 / 100 / 300): ru clean 2 s 0.521 / 0.565 / 0.591, 3 s 0.537 / 0.583 / 0.606, 5 s 0.551 / 0.602 / 0.639; en clean 0.480 / 0.527 / 0.556, 0.494 / 0.543 / 0.565, 0.508 / 0.560 / 0.578; ru 8 s on the long-probe people +0.015 to +0.033 over their own 3 s values.
Averaged over both languages, conditions and library sizes: **about +0.017 at 5 s and +0.027 at 8 s** over 3 s (the shipped rule had a flat +0.015 from 5 s on); with the measured ramp ru clean 8 s names 1.4 to 1.7 % instead of 2.0 to 2.4 % (14.5). Beyond 8 s nothing was measured (the offline job averages up to 30 s: the ramp is capped at 8 s).

**Quality-weighted pooling and a quality gate** (ru, 8 s live probe, hop 1 s; the quality of a window is the dynamic range p90 - p10 of its 10 ms frame energies in dB, which noise fills; weights `exp(beta z)`, gate thresholds at DEV quantiles of the windows):
{{t_quality}}

Reading: weights give up to +1.4 points (inside the noise of the cell) and a gate **destroys** the noisy conditions: the windows it rejects are exactly the ones a noisy speaker has, and a probe with nothing left names nobody (rejected share 30 / 63 / 87 % of the 10 dB windows at the 10 / 20 / 30 % gate, right-names 81 / 63 / 31 %). The clean and call windows are almost never rejected (1 to 4 %): the gate separates conditions, not good from bad windows.
**Not worth it.** A noise-aware threshold (a score bonus that grows with the noisiness of the probe, so that one pooled line serves all conditions) was also measured (`acc_snr_rule.py`, REF 20 to 22 dB, gamma 0.004 to 0.005 per dB, chosen on DEV): against the same pooled line without the bonus it adds 2.2 to 3.7 points at 10 dB, reverb and babble and costs 0.5 to 1.0 points clean (the pooled line names 1.6 % of clean strangers, the clean-safe one 1.1 %); not shipped (it needs the window audio in the live path for +2 to +4 points in noise).
CPU of these ideas (**offline estimate**, nothing measured in the app): the windows are already embedded by the live probe, the dynamic range of a window is a microsecond.

### 14.5 Stage 1, idea 3: one accept line per language (and what to do for auto / mixed)

The clean 3 s DEV fits (1 % unknown-named, L = 20 / 50 / 100 / 300): **ru `0.462 + 0.059 log10 L`, en `0.419 + 0.060 log10 L`**; the shipped hybrid line `0.455 + 0.062 log10 L` is the Russian one in practice (T(100) 0.579 against 0.580), English needs 0.04 less. Fits pooled over clean / 10 dB / call / reverb / babble are ru 0.432 + 0.063, en 0.388 + 0.065 (not used: they name 2.4 % of clean strangers).
TEST at L = 100, thresholds not fitted per condition, cell = right-name % / unknown-named %:
{{t_rules}}

Reading: **English wins from its own line** (3 s clean 93.7 to 96.2, 10 dB 73.4 to 86.4, call 86.0 to 92.2, babble 62.3 to 75.2, 2 s clean 86.1 to 92.9, at 1.0 to 1.1 % unknown-named in clean speech and 0.2 to 0.5 % in noise); Russian is unchanged (its line was already the shipped one).
The last column shows that **using the Russian line for English (what an "auto" language would force) gains nothing**: 93.7 again. **What the app does:** the recognition language of the recording (the manifest's detected language, else the requested one; live: the language setting) picks the line; `auto` without a detected language, a mixed or an unmeasured language
use the default line (0.455 + 0.062, the strict one), i.e. exactly today's behaviour. A recording that is half Russian and half English is judged by the line of its detected language; no per-utterance switching was measured. The probe-length rows (5.5 s and 8 s) show the ramp of 14.4 at work: the shipped flat bonus names 2.0 % (2.5 s hop, 8 s) to 2.4 % (hop 1 s) of ru clean strangers at L = 100, the language line with the ramp 1.4 to 1.7 %.

### 14.6 Stage 1, idea 2: several vectors per person, and a threshold that depends on the enrolment length

**Centroid against max and top-k** (the library keeps up to 12 vectors per person and space). ru, 3 s probe, L = 100, enrolment from 1, 2, 3 clips of one session (about 4 / 9 / 13 s):
{{t_multi}}

VoxCeleb1-O, 3 s probe, enrolment from 1, 2, 3 SESSIONS (different videos, 15 s each), shipped line, right-name %:
{{t_vox_enrol}}

Reading: **the centroid is ahead of or equal to max in 7 of the 10 Common Voice comparisons (max is ahead by 0.2 to 0.6 in the other three), ahead of top-2 in all of them, and ahead of both in every Vox cell**; max is 0 to 3 points behind on Common Voice, top-2 behind by 1.7 to 12 overall. Nothing in the data asks for a different scoring: `VoiceMatcher` keeps the centroid (a person with up to 12 vectors is a duration-weighted mean).
**The lever is the enrolment itself**: 1 to 3 clips (ru, L = 100) clean 88.5 to 97.7, 10 dB 73.4 to 87.3, call 83.2 to 95.2; 1 to 3 sessions (en, L = 20 / 100, shipped line) clean 77.1 / 64.9 to 93.6 / 88.3, 10 dB 60.8 / 44.2 to 83.9 / 74.2: enrol from every recording a person is heard in.

**A finding that changes the rule: the threshold depends on the enrolment length.** The DEV threshold for 1 % unknown-named against a 3-clip enrolment is higher than against a one-clip enrolment by (ru, 3 s, L = 20 / 100 / 300) clean 0.032 / 0.032 / 0.031, 10 dB 0.026 / 0.026 / 0.038, call 0.028 / 0.023 / 0.037, reverb 0.027 / 0.032 / 0.023, babble 0.029 / 0.028 / 0.019, overlap 0.030 / 0.029 / 0.037 (a longer
enrolment is a better model of the person and of every look-alike). Sections 11 to 13 measured the rule with one-clip enrolments, and "enrol with at least 10 to 15 s" is the rule of the app, so the app applied the one-clip line to 10 s enrolments: **ru clean 3 s, L = 20 / 100 / 300: 2.4 / 2.9 / 2.8 % of strangers named** (1 s overlap 2.0 / 2.4 / 2.0 %). TEST with the ru line plus an enrolment bonus (ru, 3 clips, 3 s probe), cell = right / unknown-named:
{{t_enrol_bonus}}

The bonus of **0.03 for an enrolment of 12 s or more** (0 up to 5 s, linear between) restores 1 % (0.88 clean at L = 100) for a loss of 0.3 points clean and 7 points at 10 dB; 0.02 would leave 1.3 % in clean speech. English has no multi-clip enrolment in Common Voice; VoxCeleb1-O points the same way (the 1 % threshold of the draws rises 0.443 to 0.456 to 0.467 from 1 to 2 to 3 sessions at L = 20) but cannot fix the size, so the ru measurement is used for both languages.
**Cost on cross-session data (VoxCeleb1-O, en line + ramp):** with the bonus right-names drop by 2 to 10 points (3 s, 3 sessions, L = 100: 92.9 to 89.0; 8 s, 3 sessions: 97.1 to 94.6; one session L = 100: 76.4 to 68.7) and stay at 0.0 to 0.2 % unknown-named, **with or without it**; that set cannot show the 1 % tail, the Common Voice one can, so the bonus is shipped, and this is the first
thing to re-measure when a cross-session set with many people exists.

**The result for the app (ru, 3-clip enrolment; today = shipped line with the flat bonus, after = ru line + ramp + enrolment bonus; cell = right / unknown-named):**
{{t_ru_final}}

Reading: clean strangers named drop from 2.6 to 3.0 % to 0.9 to 1.0 % at the same right-names (98.1 to 97.8 at L = 100; 96.2 at L = 300). **The price is paid in noise: one line for all conditions cannot hold 1 % in clean speech and keep every noisy known person** (10 dB L = 100 86.4 to 79.3, babble 82.5 to 72.5, call 95.2 to 92.6, unknown-named 0.2 to 0.3 %); with a probe of 8 s the same rule keeps 92.5 (10 dB), 96.0 (call), 97.7 (clean) with 0.4 / 0.2 / 0.9 % unknown-named.
That is the right side to err on for a feature that puts names on people.

### 14.7 Stage 1, idea 4: fusion weight at scoring time

The stored 384-d vector is `concat(a, b) / sqrt(2)`; scoring `w cos(a) + (1 - w) cos(b)` needs no new vector (halves normalised separately). ru and en, 3 s, L = 100, TEST right-name % at the per-condition DEV 1 % threshold; the last two columns are the DEV mean over the five conditions (the choice is made there):
{{t_weight}}

Reading: **w = 0.5 (what ships) is within 1.7 points of the best in every ru / en cell except reverb**; DEV picks w = 0.7 for both languages (mean +1.1 ru, +1.2 en on TEST over the five conditions, almost all of it from reverb +7.4 / +6.0; ru clean -1.4, 10 dB -1.1, call -0.5; en clean 0.0, 10 dB -0.4, call -0.6). On VoxCeleb (one session, in-sample threshold, L = 20) w = 0.7 gives clean 94.3 against 93.6, 10 dB 88.7 against 85.9, call 93.4 against 91.2. The differences are small and mixed against the primary metric (ru clean), they would need new thresholds for every rule of this document, and the
CAM++ share is a model-quality statement (TitaNet-small loses in rooms and across sessions): **not shipped**, listed under 14.10.

### 14.8 Stage 1, idea 5: adaptive s-norm

Adaptive s-norm (top-k cohort scores of the enrolment and of the probe, `0.5 ((s - mu_e) / sd_e + (s - mu_p) / sd_p)`) with a cohort of clean 2 s and 3 s windows of DEV single-clip people that appear nowhere else (en 1416 windows from 762 people, ru 348 from 197; **never TEST people**). The cohort to ship would be 348 ru + 652 en windows (1000 x 384 floats, 1.5 MB as float32), k = 200.
Per-condition DEV thresholds (L = 100, cell = right / unknown-named):
{{t_asnorm_cond}}

Under ONE rule for all conditions (the clean 1 % fit of each scoring; L = 100; mean TEST right-name over clean / 10 dB / call / reverb / babble):
{{t_asnorm}}

**On Common Voice s-norm is the biggest no-training gain of the study** (+7.6 en, +9.5 ru points on average at the safe rule; at per-condition thresholds en +1.4 clean, +5.0 at 10 dB, +2.7 call, +7.2 reverb, +5.0 babble; ru +1.2 clean, +1.7 at 10 dB) because it removes the corpus-wide offset of each condition, so one rule fits all. A cohort of mixed conditions is worse than a clean one; a cohort of both languages is as good as the language's own.
**It does not survive a change of domain.** On VoxCeleb1-O (Common Voice cohort, 3 s probe, one session, L = 20):
{{t_vox_asnorm}}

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
'''


def main():
    out = TEXT
    for name in [n for n in dir(T) if n.startswith("t_")]:
        out = out.replace("{{" + name + "}}", "\n" + getattr(T, name)() + "\n")
    assert "{{" not in out, [l for l in out.splitlines() if "{{" in l]
    Path(sys.argv[1]).write_text(out, encoding="utf-8")


if __name__ == "__main__":
    main()
