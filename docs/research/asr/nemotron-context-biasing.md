# Nemotron: user dictionary (term bias) and the case for a language model

Status 2026-11-13, branch `feat/asr-context-biasing`. Built: the term bias (section 2). Measured: what it gives and what it does
not (section 3). Open: a language model on ONNX Runtime (section 5), which needs decisions that are not technical.

## 1. Where the idea comes from

`nvidia/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B` (34B parameters, 4.3B active, an audio encoder in front of an LLM decoder, offline
only, vLLM/CUDA) cannot run in this product: it is not streaming, has no ONNX export and does not fit a laptop or a phone. What it
shows is where an RNN-T falls behind an LLM decoder: **context**. Its model card reports contextual transcription with a prompt
of terms (Contextual Earnings22 WER 12.54 without context, 9.58 with local context; ContextASR-Bench 3.33 to 1.71) and long-form
WER (10.98 against Parakeet-TDT-0.6B-v3 13.37). A transducer takes no prompt, but we own its search loop, so the same kind of
information can enter as a score bonus (section 2) and, later, as a language model (section 5).

Not applicable: speculative decoding (MTP, DFlash2: autoregressive LLM only), the MoE/Mamba backbone, the training recipe, the
Sortformer speaker encoder (the diarizer of `SpeechLib.Diarization` is the same family already).

## 2. What was built

* `NemotronTermBiasOptions` (`Terms`, `StartBonus` 1.0, `ContinueBonus` 3.0, `MinStartLetters` 2, `FromFile`) and
  `NemotronTermBias` (`Providers/Nemotron/NemotronTermBias.cs`): a trie over the **characters** of the terms (a leading space for the
  word marker, the other case of the first letter for plain words), matched against the text of the vocabulary pieces. No tokenizer is
  needed (`vocab.txt` has no piece scores) and the model's own segmentation of a term does not matter. Per node, the pieces that can be
  consumed from it are found once and kept.
* `IRnntTokenBias` and `RnntGreedyDecoder.Bias`: the search calls `Select` at each decision (the greedy choice, or a candidate whose
  joint log-probability plus its bonus is higher), `Emitted` for every emitted token and `Reset` at the start of a stream. The state is
  one trie node, put aside per branch by the pause-state policy (`NemotronStreamState.BiasState`). Without a bias the loop is the
  unchanged GenAI-parity greedy loop, so the golden replays stay token for token (448 model-free Nemotron tests pass, 27 are new).
* Options: `NemotronRecognizerOptions.TermBias`, `RecognizerFactoryOptions.NemotronTermBias`, CLI `--terms <file>`, WerEval
  `--terms <file> [--term-start x] [--term-continue y] [--term-min-letters n]` (one term per line, `#` comments).
* **Real-time cost: none that can be measured.** No network is run for it; a decision walks a few hundred candidates. RTF with a
  948-term dictionary against none, INT4 c056, 80 clips, 4 threads, alternating on a quiet machine: 0.187 / 0.173 against 0.190 / 0.175.

Greedy search cannot take a token back, so a start that does not lead to the whole term stays. That is why the start bonus is small
and the continuation bonus larger, and why a piece with fewer than two letters cannot start a term.

## 3. Measurements

INT4 c056, `Test-Audio/cv17/en`, 250 clips, 4 threads, chunk 560 ms. Dictionaries: **in-set** = the 548 words of 6+ letters that occur
in exactly one reference (an upper bound: every rare spoken word is in it); **distractors** = the 400 most frequent words of 7+ letters
from this repository's docs that occur in no reference (a safety check: words that are never spoken). Clip `0028` is left out of
every row below: the baseline returns an empty text for it and **any** perturbation of the decoding path, including a dictionary of
unrelated words, brings text back (-8 errors that belong to no term). Runs are deterministic (the same errors on a repeat).

| run | start / continue | errors | WER | rare words found | dictionary words written that were not said |
|---|---|---|---|---|---|
| no dictionary | | 493 | 22.01 % | 406 / 549 (74.0 %) | 5 (in-set), 1 (distractors) |
| in-set | 1 / 3 | 478 | **21.34 %** | 414 / 549 (75.4 %) | 7, 1 |
| distractors | 1 / 3 | 493 | 22.01 % | 407 / 549 | 6, **2** |
| in-set | 2 / 5 | 510 | 22.77 % | 414 / 549 | 20, 2 |
| in-set | 3 / 6 | 555 | 24.78 % | 413 / 549 | 40, 1 |
| distractors | 2 / 5 | 519 | 23.17 % | 403 / 549 | 6, 12 |
| distractors | 3 / 6 | 590 | 26.34 % | 395 / 549 | 8, 28 |

What it says:

* At the defaults (1 / 3) a dictionary that holds **every** rare spoken word gives -15 errors of 2240 (-0.67 pp, -3 % relative) and a
  dictionary of words that are never spoken changes nothing (493 = 493, one extra wrong word). Of the 55 clips that changed with the
  in-set dictionary, 23 got better, 13 worse, 19 stayed equal.
* A bigger bonus does **not** find more words (75.4 % at 1 / 3 and 2 / 5, 75.2 % at 3 / 6) and writes dictionary words that were not
  said (distractors 1 -> 12 -> 28). The words that are missed are not within reach of a bonus: the audio evidence is weak or the model
  starts a different word, and greedy search cannot go back.
* So the gain is real but small, and it is for words the model is already close to. Names with strong acoustics should do better than
  common rare words, but this test set has hardly any: a set with real names and jargon (spoken, not synthesised from the docs) is
  still needed before the number is quoted as a user benefit. The distractor row is the safety result: the defaults do no harm.

## 4. How large is the part a language model could take (Russian, same model, 250 clips)

15.18 % WER (314 errors of 2068 words: 239 substitutions, 56 deletions, 19 insertions). Substitutions where the hypothesis has the same
stem as the reference and only the ending differs (a shared prefix of at least 3 letters that covers 60 % of the shorter word; a
heuristic without a morphological analyser): **90, that is 28.7 % of all errors, 4.35 WER points.** Examples: `которое` -> `которая`
(after `мощности`), `республике` -> `республики` (after `Демократической`), `цели` -> `целей`, `параметры` -> `параметре`,
`громадные` -> `громадне`. Some of these are cut endings (`сотрудничать` -> `сотруднича`), where acoustics decide, not grammar.

That is a ceiling, not a forecast: it includes errors no text model can fix (the audio is unclear) and, for a left-context model,
every ending that depends on a word not yet spoken (an adjective before its noun). The share a model recovers is unknown until
there is one.

## 5. Next: a language model on ONNX Runtime, in real time

Constraints from the maintainer (2026-11-13): real time, and every model runs through ONNX Runtime (no other runtime: not LiteRT/Gemma,
not KenLM).

Design that fits both:

* A small recurrent LM (1-2 layer LSTM/GRU, about 15-25M parameters, INT8) over **Nemotron's own vocabulary** (13,088 pieces, so its
  log-probabilities line up with the joint's). One ONNX run **per emitted token**, like the prediction network (its output depends only
  on the tokens so far), not per frame, and none for blank frames.
* Greedy shallow fusion in `IRnntTokenBias.Select`: among the joint's top few non-blank candidates, `joint + lambda * lm`, with the
  internal LM of the prediction network taken into account (lambda and an internal-LM weight are tuned like the bonuses). No beam,
  no revisions: the typed `Stable` text keeps its meaning and there is no added delay.
* A decision, not a default: a one-word delayed commit (beam of 2 to 4 with the stable prefix = what all hypotheses agree on) would
  also let the following word decide an adjective's ending. It costs about a word of delay in what is typed, so it should be a switch.
* Both biases go through one `IRnntTokenBias` (terms first, LM second) and the same per-branch state.

What is missing and is not mine to decide: the text data and the languages (Wikipedia / CC-100 / subtitles for en and ru first? the
Common Voice test sentences must be kept out of training), the training machine, and the licence of the corpora. A model of this kind
does not exist for this vocabulary. Training and export belong in `tools/` (Python), the runner and the fusion in `SpeechLib.Providers`.

Order of work: (1) a small LM on en and ru, offline experiment: perplexity per language, then the fusion in WerEval on the same sets
as section 3 and the Russian set of section 4 with WER and the ending-only share as the measures; (2) the runner and the fusion only if
(1) shows a gain that justifies the model's size on a phone; (3) the same hook for Parakeet TDT (its own vocabulary, the token part
of the `[token | duration]` logits) and an app setting for the dictionary with a live update of the recognizer.

## 6. Combining models

**Parts of two networks cannot be mixed** (the encoder of one with the decoder or joint of the other): the vocabularies differ
(Nemotron 13,088 pieces, Parakeet 8,193) and so do the feature spaces; without retraining that is garbage. What is shared already is
what is model-independent: the VAD, the diarizer, the gain control, the text layer.

**Combining outputs**, same 250 Common Voice clips per language and the same harness as the model catalog (the numbers below
reproduce the catalog's: Nemotron INT4 c056 22.46 / 15.18, fp32 18.95 / 13.97, Parakeet INT8 streaming 15.58 / 9.86), WER en / ru:

| system | en | ru |
|---|---|---|
| Nemotron INT4 c056, streaming | 22.46 | 15.18 |
| Nemotron fp32 c056, streaming | 18.95 | 13.97 |
| Parakeet INT4, offline | 9.99 | 6.04 |
| Parakeet fp32, offline | 9.99 | 5.75 |
| Parakeet INT8, offline | 14.07 | 9.67 |

* **Pick the better of two systems per clip, with an oracle that knows the reference** (a ceiling): Nemotron fp32 + Parakeet INT4
  9.23 / 4.64 against 9.99 / 6.04 for Parakeet alone (-0.76 / -1.40 pp). A weak system next to a strong one adds little, and a real
  selector without the reference would get a part of it.
* **Word vote (simplified ROVER) of three systems** (Nemotron fp32, Parakeet INT4, Qwen3-ASR 1.7B INT4), first 100 clips per language,
  against the best single system: en 9.48 against 9.70 (-0.22 pp, 2 words), ru 5.78 against 6.52 (-0.74 pp, 6 words of 813). Too few
  words to call the English result a gain; Russian is about -11 % relative. Oracle pick of the three: 7.25 / 4.06.
* **Cost:** three recognizers, RTF about 0.06 (Parakeet) + 0.29 to 0.37 (Qwen3) + 0.36 (Nemotron fp32) on 4 CPU threads (summed, as
  if run one after the other; memory not measured, but three models are loaded): a History re-processing pass at best, never the live
  path, and the gain does not yet justify it.

So no combination of the existing recognizers beats what a better single model gives: Parakeet is about twice as accurate as
Nemotron on these sets. Nemotron stays for what Parakeet does not give it (39 languages against 25, a fixed 560 / 1120 ms chunk), and
the quality work that fits real time (the dictionary of section 2, later the language model of section 5) is worth more on
Parakeet TDT, the recommended model, than on Nemotron.
