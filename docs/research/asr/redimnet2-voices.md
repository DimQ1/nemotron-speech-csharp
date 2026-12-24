# ReDimNet2 and ReDimNet2+ for remembered voices

Status 2026-12-24, in master for the next release after 2.2.0. What the app uses to recognise a voice, why, how the network was made about twice as fast without training, and what the
library does with any number of people. Earlier documents: `speaker-identification-spike.md` (methods, conditions), `voice-library-phase2.md` (the library),
`diarization-quality.md` (one speaker per reply).

## 1. Result

| | CAM++ + TitaNet-S (hybrid) | ReDimNet2 b3 | ReDimNet2+ (b6) |
|---|---|---|---|
| role in the app | still offered | default on a phone, choice for slow computers | **default on a desktop** |
| file | 57.6 MB | 10.5 MB (float 19.4) | 23.9 MB (float 51) |
| one core, 3 s of speech | 56 ms | 72 ms (as published 123) | 233 ms (as published 479) |
| peak memory, model and one run | | 75 MB (102) | 137 MB (345) |
| right names, clean speech | 88.5 % | 90.3 % | 93.7 % |
| right names, noise 10 dB | 73.4 % | 81.7 % | 87.9 % |
| right names, telephone | 60.2 % | 66.8 % | 89.4 % |
| right names, echo of a room | 57.9 % | 78.2 % | 85.6 % |
| right names, other voices 10 dB | 68.5 % | 82.8 % | 86.4 % |

Russian Common Voice, TEST people, 3 s of speech, one short clip per person in the library, 100 people, a threshold per condition that names 1 % of strangers.
Both networks are 192-dimensional and take the raw waveform.

Live cost: names need about 9 windows a minute in a call that has settled (section 6), i.e. 0.04 of one core with ReDimNet2+ and 0.01 with b3. Real time is not the limit of either.

## 2. What the network spends its time on

ReDimNet2 is a stack of 2D blocks (`3x3 depthwise, 1x1, ReLU, BatchNorm, 3x3 depthwise, 1x1, + input, ReLU`) over a picture `channels x frequency x time`; between the stages the
picture is folded into a 1D sequence and unfolded with fewer bands and more channels. Nine tenths of the time are the 1x1 convolutions of the first stages, where the picture is largest.
Late stages work on half or a quarter of the frames ("time pooling") and repeat their output to the full rate for the next weighted sum.

| idea | result |
|---|---|
| no repeated frames between the stages | **exact**, used (section 3) |
| BatchNorm of a block into its neighbours | **exact** with constants for the border, used |
| hidden units that never answer | **exact** where the ReLU never opens, used: 397 of 5,696 units in ReDimNet2+ |
| fewer multiplications for the same product (Strassen, Winograd for 3x3) | exact in theory; the 3x3 are depthwise (little to win), for the 1x1 the runtime's 8-bit kernel gains more than one Strassen level (at most 12.5 %) and would lose it |
| low rank of the 1x1 | rejected: 99.9 % of the energy needs about 95 % of the channels |
| dropping correlated channels with a closed-form repair of the rest | not tried: every published version is an approximation, and the 8-bit convolutions gave the wanted factor without one |
| skipping frames or bands of the first stages (perforation) and interpolating | not tried for the same reason |
| a cache of the early stages between overlapping windows | possible (the first stages see a short stretch of time), but the live schedule uses windows that do not overlap, so there is nothing to reuse |
| 8-bit convolutions | used, needs the preparation of section 4 |

## 3. The equal network

All steps are algebra; the vectors agree with the authors' PyTorch code (cosine 0.999999 and better).

1. **Rates.** A stage repeats every frame `r` times, the next one squeezes them with a strided convolution. A strided convolution over repeated frames equals the convolution with the summed
   taps over the short sequence. The frames are never repeated, only the final weighted sum sees the full rate.
2. **BatchNorm.** `n(x) = k x + b` behind the ReLU moves into the depthwise convolution (`k` into the weights, `b` through it and the 1x1 into the bias). The picture is padded with zeros of `n`,
   not of `x`: the first and last row and the first and last frame need a constant of their own (four edges, four corners). This constant must be computed **before** any unit is dropped.
3. **Silent units.** Weight decay has pushed 7 % of the hidden units of ReDimNet2+ so far down that their ReLU never opens on speech, noise, telephone, music or silence. They are left out, their constant stays.
4. **Sums** of the stage outputs without one large concatenated tensor (memory).

This alone (measured in another session): ReDimNet2+ 470 to 417 ms, b3 118 to 97 ms, peak memory 345 to 207 MB and 102 to 68 MB.

## 4. 8 bits without loss

INT8 without this preparation loses 2 to 3 points in noise, echo and on the telephone. What brought them back, all closed form:

- the BatchNorm fold above (behind the norm every channel has another zero; one 8-bit scale cannot hold that),
- one range per tensor needs channels of equal size: ReLU, depthwise convolutions and sums let a positive factor per channel through, so the factors are chosen to make the channels equal
  (the 99.99 % quantile, but no value beyond four times that: a unit that hardly ever answers has the quantile 0 and would be blown up until its one answer fills the 8 bits.
  Without this limit the result was luck: cosine 0.985 with one set of calibration windows, 0.999 with another; with it 0.9986 and 0.9987),
- ranges by the least squared error on 33 calibration windows of 33 people (clean, noise, telephone, echo, other voices), not by the largest value,
- the mean error of each block is taken out of the bias of its last convolution, block after block,
- the border constants of section 3 are added to the edge only (one scale, the inside of the picture is copied, not rounded again),
- the first spectrum convolution and the 1D parts stay float; their weights are stored in 16 bits, except the spectrum kernel.

Weights are **unsigned** 8-bit. With signed weights the multiply-add of processors without VNNI can overflow 16 bits; with unsigned ones the vectors are the same bit for bit and the speed is equal on a processor with
VNNI. (Not tested on a processor without VNNI.)

ReDimNet2+, 240 people, 1,647 windows, right names with a library of 100 / equal error rate:

| | clean | noise 10 dB | telephone | echo + noise | other voices |
|---|---|---|---|---|---|
| float | 97.8 / 0.85 | 94.4 / 1.45 | 95.3 / 0.90 | 64.0 / 2.20 | 93.6 / 1.57 |
| INT8 without the preparation | 97.4 | 92.7 | 91.9 | 61.9 | 91.5 |
| INT8 as above | 97.4 / 0.85 | 94.4 / 1.63 | 95.7 / 0.90 | 65.8 / 2.43 | 93.6 / 1.35 |

Cosine to the float vector 0.9984 on average, 0.9925 at the worst 1 % of these windows. Paired over the same people the right names differ by -0.5 to +0.5 points, inside the spread of the sample in every column.

b3, the same windows:

| | clean | noise 10 dB | telephone | echo + noise | other voices |
|---|---|---|---|---|---|
| float | 93.2 / 1.94 | 88.0 / 2.07 | 75.5 / 2.30 | 53.5 / 4.55 | 87.1 / 2.32 |
| INT8 | 93.2 / 1.81 | 89.6 / 1.72 | 65.3 / 2.27 | 55.5 / 4.81 | 89.7 / 1.91 |

The telephone column looked like a loss and was checked on other people: 480 more Russian speakers 66.9 % float, 65.8 % INT8 (paired difference -1.1 +- 1.3), 384 English speakers 78.0 % and 82.1 %. The right names at 1 % of
strangers hang on the few strangers who sound most alike, so with 240 people this column moves by 6 to 8 points between halves of the sample. No loss in any condition can be told from chance. The vectors of b3 differ
more (cosine 0.9960 on average, 0.974 at the worst 1 %) than those of ReDimNet2+.

The converter is `tools/converters/ReDimNet2/optimize.py`; `export.py` writes the float graph and the reference vectors of the tests.

## 5. Thresholds

`SpeakerThresholdRule`, fitted by `tools/SpeakerIdBench/accuracy/fit_profile.py` on the DEV people and checked on the TEST people of Common Voice (one session per speaker, so upper bounds).

| | ReDimNet2+ | ReDimNet2 b3 |
|---|---|---|
| accept, Russian and every other language | 0.311 + 0.104 log10 L | 0.482 + 0.080 log10 L |
| accept, English | 0.300 + 0.076 log10 L | 0.447 + 0.066 log10 L |
| "maybe Anna?" from | accept - 0.060 | accept - 0.052 |
| 5 s / 8 s of speech instead of 3 s | +0.010 / +0.022 | +0.015 / +0.028 |
| person remembered with 12 s and more | +0.037 | +0.030 |
| the same voice twice in the library (10 s and more / one clip) | 0.46 / 0.38 | 0.61 / 0.53 |
| a held name is given up below (10 s and more / one window) | 0.356 / 0.256 | 0.50 / 0.346 |
| replies of one recording are one person from (below) | 0.55 | 0.60 |
| a window does not belong to the voice below | 0.3 | 0.4 |

L = people in the library, at least 20. ReDimNet2+ gives lower cosines throughout, so no number of one model may be used for the other; everything that compares voices takes its line from the profile of the model.

The one rule on TEST people, right names / strangers named, 3 s of speech, one clip per person:

| library | ru clean | ru noise | ru room echo | en clean | en noise | en room echo |
|---|---|---|---|---|---|---|
| ReDimNet2+, 20 people | 95.8 / 1.16 | 93.2 / 1.10 | 92.9 / 1.00 | 99.5 / 1.00 | 98.1 / 0.96 | 97.2 / 0.90 |
| ReDimNet2+, 100 people | 93.3 / 0.60 | 85.7 / 0.46 | 82.7 / 0.57 | 98.7 / 0.86 | 95.1 / 0.83 | 92.9 / 0.73 |
| ReDimNet2+, 300 people | 87.4 / 0.81 | 75.7 / 0.47 | 72.0 / 0.44 | 98.3 / 0.69 | 91.5 / 0.66 | 88.4 / 0.63 |
| b3, 100 people | 89.6 / 0.54 | 77.5 / 0.44 | 74.5 / 0.41 | 97.1 / 0.89 | 90.8 / 0.70 | 89.6 / 0.76 |

English, a threshold per condition, 100 people (compare the Russian table of section 1):

| | clean | noise 10 dB | telephone | echo of a room | other voices |
|---|---|---|---|---|---|
| hybrid | 96.1 | 89.1 | 72.3 | 76.4 | 84.3 |
| b3 | 97.1 | 92.4 | 80.1 | 90.8 | 93.8 |
| ReDimNet2+ | 98.7 | 95.2 | 96.1 | 93.3 | 94.8 |

### Replies of a crowded recording

After a recording with many people the replies are joined by voice (`ReplyLinker`, `diarization-quality.md`). Words given to a wrong person, near and far microphones, two sets of calls, by the line from which two groups of
replies are one person:

| | 8 near | 8 far | 12 near | 12 far | 16 near | 16 far | call of 15, ru | call of 15, en | mean |
|---|---|---|---|---|---|---|---|---|---|
| ReDimNet2+, 0.40 | | 12.5 | | 12.1 | | 13.5 | 8.2 | | |
| ReDimNet2+, 0.50 | 10.8 | 11.6 | 10.4 | 11.5 | 11.1 | 11.8 | 8.2 | 4.0 | 9.9 |
| **ReDimNet2+, 0.55** | 10.8 | 11.5 | 10.4 | 11.6 | 11.2 | 12.2 | 8.2 | 4.0 | **10.0** |
| ReDimNet2+, 0.60 | 10.8 | 11.8 | 10.7 | 11.9 | 11.2 | 12.1 | 8.2 | 4.0 | 10.1 |
| b3, 0.50 | 10.7 | 11.2 | 10.6 | 10.9 | 13.1 | 11.3 | 13.8 | 3.9 | 10.7 |
| **b3, 0.60** | 10.8 | 11.6 | 10.5 | 11.0 | 11.4 | 11.3 | 8.3 | 3.9 | **9.8** |
| hybrid, 0.50 (as released in 2.2.0) | 10.6 | 11.5 | 10.3 | 10.7 | 12.8 | 11.6 | 10.9 | 3.8 | 10.3 |
| **hybrid, 0.60** | 10.6 | 11.7 | 10.4 | 11.2 | 11.2 | 11.8 | 8.5 | 3.8 | **9.9** |

So 0.55 for ReDimNet2+ and 0.60 for the others (0.50 would do for ReDimNet2+ too, but see the last paragraph). Within one recording the three models are equally good; the larger network pays for itself in noise, on the telephone and
between recordings. The lines were chosen on the same recordings the table shows.

Meetings of four people that the diarization follows well stay alone: the speech outside the main person of its channel is at most 2.6 % with ReDimNet2+ (near and far microphones), 0.6 % with b3 (near) and 2.8 % with the hybrid (near and
far); the job acts from 5 %. IS1009a (near) is the one meeting in which the diarization had really mixed two people up. The app's code (`tools/DiarizationEval --preset offline --post default --voices`) sees it with both ReDimNet2 models
(6.4 %), reads the recording again in windows, and the diarization error falls from 15.1 to 8.2 %. The research script that made the table splits the speech a little differently: there ReDimNet2+ sees the mix only from 0.55 on,
which is why 0.55 was taken.

## 6. When a live call looks at a voice

Windows of 3 s without overlap name as well as twice as many overlapping ones: three separate windows equal six at a hop of 1 s. So a channel is looked at every second of new speech until its name is
decided (a name appears after about 4 s of speech), then from time to time (`UnknownCheckSeconds`, `SettledCheckSeconds` in `LiveVoiceNamer`), and closely again as soon as one window does not fit the name.
This is about 9 windows a minute.

## 7. Permanent numbers for people without a name

An unknown voice of a recording is remembered (only while the voice library is on) and gets a number that stays: "Voice 12" in every later recording and live, until the user types a name. On the AMI meetings
(16 people, four meetings each, in random order) both models give a person who comes back the first number again in 95.2 % of the cases (98.7 % by speech), somebody else's in 2.1 %, all of it from one
recording whose diarization had mixed people. Live after 3 / 5 / 8 / 15 s of speech 90 / 92 / 93 / 95 % have it with ReDimNet2+ and 85 / 91 / 93 / 95 % with b3. An unnamed voice
stays as long as a recording shows its number; when the last one is gone it is forgotten 90 days after it was last heard.

## 8. Any number of people

There is no limit. Measured with synthetic libraries:

| people | file | load | memory | one live search |
|---|---|---|---|---|
| 1,000 | 3.5 MB | 48 ms | 2.9 MB | 1.9 ms |
| 10,000 | 34.7 MB | 64 ms | 28.8 MB | 2.4 ms |
| 50,000 | 173 MB | 474 ms | 144 MB | 12.4 ms |

Accuracy: the threshold grows with the logarithm of the number of people, so a large library names fewer people without a question. Most of the time the speakers are the few people one meets often, therefore the allowed
mistakes are divided (`VoiceCrowd`): half for the familiar voices (named, or heard in more than one recording), half for all others. With 1,000 people, 100 of them familiar:

| right names | clean | noise 10 dB | telephone |
|---|---|---|---|
| one threshold for all | 92.0 % | 76.5 % | 87.1 % |
| familiar people | 96.0 % | 88.2 % | 95.0 % |
| the other 900 | 89.3 % | 71.0 % | 83.2 % |
| strangers who get a name | 1.36 % | 0.85 % | 1.03 % |

## 9. Change of the voice model

Vectors of different models are never compared. When another model becomes active the app computes the vectors of all remembered people again from the recordings History still keeps, without a question; people without any
audio left stay in the library unused and come back with their next recording or with the old model.
