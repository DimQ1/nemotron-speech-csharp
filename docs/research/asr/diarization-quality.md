# Speaker diarization: where the errors are, and what was changed (2026-12-24)

Question: can VoiceType tell speakers apart better without a bigger model or more memory? Short answer: the model is close to what it can give; two rules of
ours after the model were not. They are changed. Nothing in sections 1 to 5 needs a download, a setting or more CPU time.
With more people than the model has channels it does break down; section 6 describes how the voice of every reply repairs that.

| 16 AMI test meetings, 9 hours, 4 speakers each | before | after |
|---|---:|---:|
| Diarization error rate (DER), job after the recording | 9.76 % | **9.21 %** |
| DER, live labels | 10.18 % | **9.64 %** |
| Words with a wrong speaker, job after the recording | 10.18 % | **9.46 %** |
| The same, only words during which one person speaks | 0.68 % | **0.37 %** |
| DER, far microphone (not used for any choice) | 11.72 % | **11.22 %** |
| Words with a wrong speaker, far microphone | 10.74 % | **10.09 %** |
| Recognized words (Parakeet times) with a wrong speaker | 3.59 % | **2.88 %** |

DER counts overlapped speech and uses no collar around the turns, which is the strict form of the measure.

## 1. How it was measured

- **Recordings.** The AMI corpus (CC BY 4.0), the 16 meetings of the test split, once as the headset mix and once from one far microphone of the table array.
  The model card of Nemotron-3-Diarization names the AMI training and development parts as training data, so only the test part is an honest test. References: the forced
  alignment the model card uses for DER, the word layer of the AMI annotations (88,826 words) for the word measure.
- **Model.** The shipped Nemotron-3-Diarization weights in a PyTorch port that agrees with our ONNX graph to 1e-4, with the same speaker cache as
  `StreamingDiarizer`; "offline" is the geometry of the History job, "live" is `ncpp_v3_streaming`, the default of the live labels.
- **Word measure.** Every reference word gets a channel by the rule under test; channels are mapped to people once per meeting; a word is wrong when its channel belongs
  to somebody else. For recognized words, the transcript of Parakeet Ultra `int4-v2` of minutes 5 to 10 of each meeting was aligned to the reference words, and the recognizer's
  own word times were used.

## 2. The model is not the limit

DER of the app's post-processing, headset mix:

| Geometry | DER | missed | false alarm | confusion | speakers counted right |
|---|---:|---:|---:|---:|---:|
| offline (History job) | 9.76 % | 5.27 | 3.62 | 0.87 | 16 of 16 |
| live, `ncpp_v3_streaming` | 10.18 % | 5.58 | 3.65 | 0.95 | 16 of 16 |
| live, rows corrected while they are still in the FIFO | 9.97 % | 5.33 | 3.74 | 0.89 | 16 of 16 |
| second pass over the recording with a cache built from all of it | 9.73 % | 5.30 | 3.62 | 0.82 | 16 of 16 |
| two such passes | 9.72 % | 5.30 | 3.66 | 0.75 | 16 of 16 |

Confusion, the error that puts words under the wrong name, is below one point. What is left is short answers and overlapped speech at the edges of turns. A second pass doubles the
work and gains 0.03 to 0.04 points: not worth it. With a tolerance of 0.25 s around the turns the error is 3.33 %.

The far microphone is harder: 11.72 % offline (confusion 1.23) and 13.78 % live (confusion 2.69). The live figure comes from two meetings in which two people changed places and stayed so: TS3003c (confusion
17.3 % live, 0.4 % offline) and ES2004a (8.6 % and 2.0 %); on the headset mix it is IS1009a (7.2 % live). The job after the recording repairs this in History; the live cards show the wrong number until
then. The number of speakers is right in 14 of 16 far-microphone meetings, one too many in the other two.

## 3. Change 1: short turns are kept

`TurnBuilder` dropped turns under 0.25 s. People do answer in 0.1 to 0.25 s ("yeah", "mm"). A grid over threshold, hysteresis, padding, gap and minimum length, chosen on three
of the four meeting groups and measured on the fourth, always came back to the same place: threshold 0.5, no padding, no hysteresis, no or a very small minimum length (held-out total 9.20 % against 9.76 %).
We take **0.1 s minimum, 0.2 s gap**: 9.21 % offline, 9.64 % live. The number of turns in four meetings grows from 5,395 to about 6,240. On the far microphone the same values give 11.72 → 11.22 % (live
13.78 → 13.26 %), and a grid of its own finds nothing better than 11.21 %.

What the user sees hardly changes: the transcript is cut by words, not by these turns, and the live cards keep their own minimum of 0.8 s.

## 4. Change 2: the speaker of a word

**Before.** The word took the strongest channel over its first 0.5 s if the channel's mean probability was at least 0.5, otherwise the speaker of the previous word. At a change of speakers the first word of
the new speaker often has 0.3 to 0.5, so it went to the old one.

**Now** (`SpeakerAssigner.AssignWords`, algorithm version 2). The evidence of a word is the mean probability of each channel over its first 0.3 s, as log-odds. The labels of all words are the sequence with the most evidence when a
change of speakers costs 1.0 (Viterbi); the cost falls with the pause between the words as `exp(-pause / 0.5 s)`. Only a word in which no channel reaches 0.1 follows the previous word.

| Rule, headset mix, offline | all words | one person speaks | meetings better / worse |
|---|---:|---:|---:|
| before | 10.18 % | 0.68 % | |
| 0.3 s, strongest channel, no cost | 9.39 % | 0.39 % | 16 / 0 |
| 0.3 s, cost 0.5 | 9.38 % | 0.38 % | 16 / 0 |
| **0.3 s, cost 1.0** | **9.46 %** | **0.37 %** | 16 / 0 |
| 0.3 s, cost 2.0 | 9.72 % | 0.37 % | 13 / 2 |
| the whole word, cost 1.0 | 10.44 % | 0.37 % | 3 / 13 |

The live geometry gives the same picture (10.36 → 9.64 %, 16 / 0). The far microphone, which was not used for any choice, too:
10.74 → 10.09 % (15 / 1), with one person speaking 1.21 → 0.86 % (16 / 0); live 12.24 → 11.54 % (16 / 0).

**Why a cost at all.** On exact reference times the strongest channel alone is as good. Real word times are not exact, and then it breaks down: with starts 0.2 s early and a jitter of 0.05 s
the old rule has 15.04 % wrong words, no cost 14.39 %, cost 0.5 12.79 %, cost 1.0 12.67 %. On the words the recognizer really produced (its starts are 0.04 s late in the median, 0.10 s early to 0.15 s late for the middle 80 %):

| Recognized words, 16 meetings, 10,189 words | offline | live |
|---|---:|---:|
| before | 3.59 % | 3.45 % |
| cost 0.5 | 3.07 % | 2.83 % |
| **cost 1.0** | **2.88 %** | **2.64 %** |
| cost 2.0 | 2.59 % | 2.47 % |

With the cost of 1.0 the job after the recording is better in 13 meetings and worse in 2, the live labels in 13 and 1; on words during which one person speaks the errors fall from
1.33 to 0.98 % and from 1.26 to 0.93 %. These figures are lower than those of the reference words because a word spoken under another voice is often not recognized at all.

A cost of 2 is better still on this sample and worse on the reference words of both microphones, so the value between the two was taken.

Of the words spoken while two or more people talk, about a third (32.4 %) still go to the other speaker. That is not a rule that can be tuned: both people are active, and the recognizer
writes one stream of text.

## 5. Tried, not used

- A second and third pass with a cache of the whole recording, and passes at shifted chunk borders averaged together: 0.02 to 0.04 points (section 2).
- Correcting rows of the live diarizer while they are still in the FIFO: 0.21 points of DER, 0.13 points of words. The live view would have to move words that are already shown; not worth it.
- Hysteresis and padding of the turns: worse than none.
- Smaller steps for the live labels: `low_latency` has 10.07 %, `eco_2s` 10.17 % against 10.18 %, so the default stays.

## 6. Many people: every reply gets its speaker by its own voice

The model has 8 channels. In a call with 15 people it puts several of them into one channel, and nothing in its output says so. With a far microphone this starts earlier: 8 people end up in 4 to 7 channels.
A name given to such a channel is then wrong for everybody else in it.

**What the job does now** (`VoiceDiarizer`, `ReplyLinker`; needs a voice model, CAM++ or the hybrid, which the app downloads by itself):

1. The model follows the whole recording, as before. It stops as soon as all 8 channels have 5 s of speech.
2. If it gets to the end, the recording is read once more in pieces of 30 s and every reply gets a voice vector from the frames in which nobody else talks (0.3 s are enough). The replies are put together by voice. When at least
   5 % of the speech, and at least 10 s of it, belongs to somebody else than the main person of its channel, the channels are not people.
3. In both cases the recording is diarized again in windows of 30 s that know nothing of each other; nobody has more than 8 speakers in 30 s. The channels of the windows are joined by the cosine of their voices (0.5 here, today a line per model, see `redimnet2-voices.md` section 5; two channels of one
   window are never one person), then every reply goes to the person its **own** voice is closest to. The channel only counts for 0.1 next to the voice, so it decides short replies and close calls.
4. Otherwise the channels are the people, and the voices have the last word (since 2.3.0, see "Short talks" below): two clearly different voices in one channel are two people, the same voice in two channels is one, and a single
   reply moves to another person when its voice (1 s or more) is closer to that person by 0.15 than to the other replies of its own.

The number of people has no fixed limit (the run format allows 64).

| Words with a wrong speaker | recordings | whole run (before) | now |
|---|---:|---:|---:|
| 8 people, headset mix | 8 | 11.69 % | 10.6 % |
| 12 people, headset mix | 4 | 23.48 % | 10.4 % |
| 16 people, headset mix | 4 | 42.57 % | 11.1 % |
| 8 people, far microphone | 8 | 31.42 % | **11.43 %** |
| 12 people, far microphone | 4 | 30.82 % | **10.96 %** |
| 16 people, far microphone | 4 | 38.28 % | **11.97 %** |
| call of 15 people, Russian (single clean voices, little overlap) | 4 | 46.12 % | **11.6 %** |
| call of 15 people, English (the same) | 2 | 47.95 % | **4.4 %** |
| meetings of 4 people, headset mix | 16 | 9.46 % | 9.28 % |
| meetings of 4 people, far microphone | 16 | 10.09 % | 10.09 % |

The far-microphone, call and 4-people rows are the shipped C# code with the INT8 model and CAM++; the "before" column and the headset rows of 8 to 16 people come from the research harness, which agrees with the C# code to 0.1 points where both were
run. Most of what is left is overlapped speech, as in section 4: a word spoken under another voice goes to one of the two.

- **People found:** 14 or 15 of 16, 10 to 12 of 12. Somebody with less than 5 s in the whole recording is not counted as a person.
- **Meetings of 4 people are left alone.** The speech outside the main person of its channel is 0 to 2.2 % in 31 of the 32 recordings of 4 people, and 6.7 to 27 % in the far-microphone recordings of 8 (the eighth of them used all channels). The one meeting above
  the limit, IS1009a on the headset mix with 6.4 %, is one the model had really confused: 16.5 % wrong words as a whole, 11.7 % in windows. In the other 31, single replies moved: 0 to 5 per recording.
- **Cost.** 0.02 to 0.045 s per second of audio with 4 threads, 10 to 30 s of it per recording for the voices. The worst case is a recording that is followed to the end and then diarized again.
- **CAM++ is enough.** The hybrid voice model gives the same words within 0.3 points here: replies of one recording are compared with each other, not with a recording of another day.
- **Full chain.** Ogg Opus file, Parakeet, job queue, labels: three recordings with 15, 8 and 15 people, the number of people right in all three, 97.3 % of the recognized words with the right speaker.

**How sure is the voice of a reply?** Among 8 to 16 people the voice of a single reply names the right one in 88 % of the replies under 0.6 s, 97 % at 0.6 to 1 s, 99 % at 1 to 1.5 s and 99.7 % at 2 to 3 s. Below 0.6 s the channel is the better witness (93 %), which is why
it still has a small say.

**Names from the voice library** (people enrolled in another meeting):

| | right name, before | right name, now | wrong name, before | wrong name, now |
|---|---:|---:|---:|---:|
| 8 people | 86.8 % | 88.4 % | 10.7 % | 10.0 % |
| 12 people | 74.8 % | 88.0 % | 23.0 % | 10.0 % |
| 16 people | 55.3 % | **87.8 %** | 43.2 % | **10.7 %** |

With only half of the people in the library the others stay unnamed (5 % of the words get a wrong name). Matching every reply with the library on its own, without putting the replies of a person together first, is far worse: 68 % right, 26 % without a name.

### Short talks: several people in one channel

In a talk of a minute or two the model has heard little of everybody, and it sometimes puts two or three similar voices into one channel for the whole talk, or gives somebody who comes back another channel. Found with a made-up
meeting of three people that came out as one person (2026-12-24). The old step 4 could not repair it: the "voice of the channel" it compared a reply with contained that same reply, and a channel with less than 5 s was never a target. Now:

- **The voices of a channel are told apart first.** Its replies of 1 s and more are grouped by cosine; groups further apart than the one-person line of the voice model minus 0.05 (0.50 for ReDimNet2+) and with 2 s of speech are different people.
  Inside a piece of 30 s only replies that are alike beyond doubt (the line plus 0.1) are put together first; that keeps a recording of hours cheap and does not decide anything.
- **Then the same voice in several channels is joined** (the one-person line, and 0.1 more for two channels the model kept apart all the time).
- **A person nobody had a channel for** needs 3 s of speech, and 1 % of all speech up to 10 s: in a long meeting a few seconds of noise or whispering are not a participant.
- **Short replies** of a channel with several people go by their own voice, without one by the reply next to them.
- **Speech the model cannot attribute is no longer lost.** For a whole reply it can give every channel a share, 0.46 + 0.27 + 0.25: somebody talks for sure, but no channel reaches 0.5 and the reply had no speaker at all. Stretches of 0.3 s and
  more with a sum of 0.8 become a reply of the strongest channel, and the voice decides. On the 32 AMI recordings this changes DER from 11.22 to 11.18 % (far) and from 9.21 to 9.20 %.

| 73 talks of 20 to 95 s, 2 to 5 people, ReDimNet2+ | before | now |
|---|---:|---:|
| speech under a wrong speaker, 48 talks of LibriSpeech readers | 1.28 % | **0.24 %** |
| speech under a wrong speaker, 25 talks of synthetic voices | 13.52 % | **0.00 %** |
| number of people right | 60 | **71** |

**Voices that are alike.** The first line was minus 0.15. It is as good on the 73 talks above, but two women's voices of a speech synthesizer came out as one person in another talk. So 40 more talks were made from the LibriSpeech readers whose
voices are closest to each other, and the line was chosen on them (the long meetings do not depend on it):

| 40 talks between people with similar voices | speech under a wrong speaker | number of people right |
|---|---:|---:|
| before (2.2.0), ReDimNet2+ | 16.78 % | 18 |
| **now, ReDimNet2+** (computers) | **1.82 %** | **38** |
| now, ReDimNet2 b3 (phones) | 4.56 % | 34 |
| now, CAM++ | 3.12 % | 36 |

The 40 talks chose the line, so they are not an independent test of it. ReDimNet2 b3 would like a higher line still (0.60); one rule for all models was kept.

Long meetings of 4 people do not suffer. The rules on the saved replies of 14 AMI recordings: 12 stay within 0.02 points; in the far-microphone EN2002c the speech in replies of a wrong person goes from 23.4 to 21.3 %, in IS1009a (headset) from 29.3 to
25.0 % (the job diarizes that one again in windows anyway). In these numbers overlapped speech counts as wrong, which is most of them. The shipped code on ES2004a, TS3003a and EN2002c (far, no collar): DER 14.14 -> 12.38 %, the same with each of the three voice models
(16.0 -> 15.2, 12.2 -> 12.1 and 14.2 -> 11.7 %).

**Not covered.** The live labels still use the 8 channels as they are; the job after Stop repairs them. The recordings with 8 to 16 people are mixed from AMI meetings of four groups in different rooms, which makes people easier to tell apart
than 16 people in one room. The dialogues of the calls are assembled from read sentences.

## 7. Reproduce

The harness is outside the repository, `F:\nemotron-speech\diar-boost\harness` on the maintainer's computer (`get_ami.py`, `run.py`, `score.py`, `words_rules.py`, `words_jitter.py`, `asr_words.py`, `post_grid.py`; section 6: `make_many.py`, `make_call.py`, `run_win.py`, `emb_turns.py`, `link.py`, `names.py`, `trigger.py`, `cs_score.py`); it needs a CUDA card
and 2 GB of audio. The rules themselves are covered by `Unit_SpeakerAssignerTests`, `Unit_PostProcessingTests` and `LiveTurnSplitTests`, section 6 by `Unit_VoiceDiarizerTests`; `tools/DiarizationEval --voices <voice model folder>` runs it on a folder of WAV files.
