# Alloy: closed-form hybrids of ASR models

Builds one ONNX model out of several ASR models with **no gradient training and no voting**: linear maps (ridge), covariances, LDA and
copies of weights, all computed from activation statistics on a small unlabeled calibration set (CAL). The result is a normal
model folder for `ParakeetTdtRecognizer` (`tools/WerEval parakeet <folder> ...`).

Plan and decisions: `docs/research/asr/model-alloy-plan.md`; results: `docs/research/asr/model-alloy-results.md`.

## What is in the box

| Path | What |
|---|---|
| `alloy/common.py` | paths, CAL/DEV/TEST sets, WerEval-identical tokenizer + WER, per-file sign test |
| `alloy/acts.py` | activation store (`work/alloy/stats/act/<set>_<lang>_<tag>.npz`) |
| `alloy/fuse.py` | ridge, context stacking, error covariances / inverse-covariance fusion, K-means conditions, GCCA, conditional expectation (unit-tested) |
| `alloy/windows.py` | emulation of the recognizer's buffered windows (left 5 s, right 1 s, step 0.32 s) for statistics |
| `alloy/parakeet.py`, `gigaam.py`, `nemotron.py` | model adapters: run the model, give activations and the joint's input; reproduce the C# numbers |
| `alloy/onnxsurgery.py` | taps and overrides inside an ONNX graph without copying external weights |
| `alloy/hybrid_build.py` | builds the hybrid folder: preprocessor, encoder (trunk + adapter + gate + anchor upper stack), decoder/joint shim, vocab, config |
| `alloy/pipeline.py`, `alloy/__main__.py` | `python -m alloy build <config.yaml>` |
| `alloy/passports/*.yaml`, `configs/*.yaml` | model passports and hybrid configs |
| `scripts/` | experiments (stage 0..3), `build_g_hybrid.py` / `check_hybrid.py` / `compact_hybrid.py` (size recipe) / `quantize_hybrid_int4.py` (old recipe) (the steps of `build` as stand-alone scripts), `extract_win.py` (window-faithful taps), `score_dev.py` / `score_hyp.py` (DEV / TEST sign tests from `WerEval --hyp-out`), `run_test_matrix.ps1` + `measure_run.ps1` (TEST matrix with peak memory), `make_toy_geometry_model.py` (test fixture) |
| `tests/` | `python -m pytest tests` (fusion math on synthetic data, window emulation) |

## Setup

```powershell
py -3.12 -m venv work/alloy/venv
work/alloy/venv/Scripts/pip install numpy scipy onnx onnxruntime torch torchaudio safetensors omegaconf pyyaml soundfile sentencepiece onnx_ir tqdm librosa
# data: CAL = Common Voice 17 `validation`, DEV = `test` rows 400+, TEST = the first 250 rows of `test` (never used for fitting)
pwsh tools/converters/Alloy/scripts/get_data.ps1
```

Downloaded code and weights are untrusted: run Python with `-I`, and never call GigaAM's `load_model()` (it unpickles a CDN file); the
passport points at the HF safetensors and the package source instead.

## Build the shipped hybrid

```powershell
$env:ALLOY_PARAKEET_ULTRA_FP32 = "<models>/parakeet-ultra-onnx-fp32"
$env:ALLOY_GIGAAM_SRC  = "<GigaAM package source>"      # MIT
$env:ALLOY_GIGAAM_HF   = "<HF export: config.json, model.safetensors, tokenizers>"
$env:ALLOY_GIGAAM_ONNX = "<model.to_onnx() export: v4_rnnt_encoder.onnx, v4_rnnt_raw_tokenizer.model>"
work/alloy/venv/Scripts/python -m alloy build configs/alloy-pg.yaml      # run from tools/converters/Alloy (first-party code: no -I here)
dotnet run --project tools/WerEval -c Release -- parakeet <out>/fp32 Test-Audio/cv17/ru --streaming
```

## Size recipe (`output.compact` in the config, `scripts/compact_hybrid.py`)

The stock INT4 quantizer only sees MatMul nodes. The compact recipe first rewrites the 1x1 pointwise convolutions of the Conformer
conv modules (250 MB fp32) as Transpose + MatMul + Transpose (exact), then quantizes with onnxruntime `MatMulNBitsQuantizer`:
Parakeet trunk INT4 block 64, GigaAM part INT8 block 128. Measured on DEV: no quality loss against fp32 (INT4 for the GigaAM part
DOES lose: +13 en, +6 ru errors on 100 clips each). 570 MiB (598 MB) instead of 2.9 GiB.

## How the hybrid works (alloy-pg)

```
waveform -> nemo128 (128 mel) ++ GigaAM 64 log-mel (centered)  -> [1,192,T]
  Parakeet layers 0..19 (80 ms frames) --ridge adapter (3 frames of context)--> A(P19)
  GigaAM stage 0 + stage 1 layers 0..10 (80 ms)  -> G10
  mix = A(P19) + gate * (G10 - A(P19)),   gate = sigmoid(k * mean_t(w . P19_t + c))   (LDA on CAL: ru vs en)
  GigaAM end of stage 1 .. stage 2 (40 ms) .. raw-head enc projection -> [1,320,T/4]
decoder_joint = GigaAM prediction net + joint wrapped as a TDT-style graph (duration logits: advance 1 when the token is blank)
```

`ParakeetTdtRecognizer` needed only geometry from `config.json` (`encoder_frame_samples` 640, `window_align_samples` 1280) and the
widths of the graph outputs; nothing about Parakeet is hard-coded any more.

## Adding a model passport / building another hybrid

1. Write `alloy/passports/<name>.yaml`: where the weights are, which tensor is the tap of layer k (name template and layout),
   the frame step in samples, the decoder/vocab, the licence. Two kinds exist: `onnx-fastconformer` (trunk) and `gigaam-zapformer` (anchor).
2. A new **kind** = a small adapter class in `alloy/` (see `parakeet.py`, `gigaam.py`: `features`, `encode`, taps, `decode`) plus its branch
   in `pipeline.extract_missing` and `hybrid_build.build_*`. The statistics code (`fuse.py`) does not know models at all.
3. Write `configs/<hybrid>.yaml` (trunk layer, anchor layer, adapter context and lambda, gate classes) and run `python -m alloy build`.
   Extraction of CAL activations runs once per (model, layer); fits and builds reuse them.
4. Evaluate on DEV (`work/alloy/data/dev/<lang>`) with `tools/WerEval parakeet <folder> <dir> --streaming`; TEST only for the final table.

## Licences

GigaAM-v4: code and weights MIT; the Zapformer parts are Apache-2.0 adapted code, keep the attribution. Parakeet-TDT-0.6B-v3 and its
Ultra transplant: CC-BY-4.0. A hybrid contains weights of both (a copy of the Parakeet layers 0..19, the adapter fitted from them, and
GigaAM's stage 1 and 2, heads and tokenizer): ship both notices and credit both sources.

## Phase 2: one multilingual model (alloy-asr-multilingual-onnx)

`scripts/build_multi.py <phase-1 fp32 hybrid> <Ultra fp32 folder> <langid.npz> <out> --compact --acc 0 --g-acc 4` builds variant A: Parakeet Ultra layers 0..19 as the shared trunk, a
3-class language identifier (`scripts/p2_langid.py`, LDA on layer-19 frames) and an ONNX `If` between the GigaAM stack (en, ru) and Parakeet layers 20..23 + TDT head (other languages),
merged vocabulary and decoder (`alloy/multi_build.py`). `compact_hybrid.py` takes `--acc` / `--g-acc` (MatMulNBits `accuracy_level`; 4 on the INT8 GigaAM part is the speed fix: RTF 0.80 -> 0.60 in phase 1)
and `--g-ffn-bits` (mixed precision). Evaluation helpers: `p2_score.py` (per-language WER and sign tests from `WerEval --hyp-out` files), `p2_final_table.py` (the TEST table), `p2_rtf_batch.ps1`
(RTF and peak memory, idle CPU). The delivered folder keeps `model_type: nemo-conformer-tdt` so every detector finds it, and `streaming_defaults.right_context_seconds` in `config.json` is applied by
`ParakeetTdtRecognizer` when no right context is given. **Measure streaming WER only on an idle CPU, one WerEval at a time:** the recognizer never steps more often than the previous step took
(`ParakeetTdtRecognizer.Step`), so a heavy model under load gets longer steps and different text (the same Russian clips gave 44 errors with three evaluations in parallel and 55 on an idle machine). Closed branches (Cohere windows, T + CTC, C/T trunks, GCCA hub, ROVER, weight matching) are in `work/alloy/reports/phase2.md`.

## Punctuation and capitals (the e2e head), 2026-12-14

The first delivered build used GigaAM-v4's RAW head for English and Russian: lower case, no punctuation, which an app that types or shows the text cannot use (only the Parakeet branch punctuated).
GigaAM-v4 has a second head, `e2e` (punctuation, capitals, digits), on the SAME encoder: its own prediction net, joint, tokenizer and its own projection of the encoder output (`head_outputs[0]`; `[1]` is raw).
`build_g_hybrid.py <fit.npz> <out> - - e2e` builds the phase-1 folder with it (the stitch, adapter and gate are unchanged: closed form, no training).
Measured on DEV (100 clips per language): e2e for en and ru costs English 1.7 points (it writes digits, the CV references spell numbers out) and, in Russian, writes e for yo (strict WER 7.7 % against 5.3 % raw, 5.6 % with yo folded).
So the delivered build sends English to the Parakeet branch and only Russian to GigaAM's e2e head: `p2_langid.py --langs ru --rest en,de,es,fr,it,nl,pt,pl,el` (ru | rest), put into the three-class file with the `en` class unreachable
(bias -1e4; `work/fixes-2026-12-14/scripts/mk_lid3.py`), then `build_multi.py <pg-e2e fp32> <ultra fp32> <langid> <out> --compact --acc 0 --g-acc 4`.
`scripts/punct_score.py` scores WER together with sentence-mark / comma / capital F1 against the Common Voice references.

## The build of today: `int4-int8-v4` (2026-12-31)

Measurements, what changed and what was rejected: `docs/research/asr/hybrid-early-fork.md` (Russian). Everything is closed form or calibration, no gradient training. In short:

- **Early fork.** The language is decided after 12 Parakeet layers instead of 20 (`FORK` in `ParakeetTdt/cached_encoder.py`). The Russian branch is the GigaAM stack from its own mel on, without the
  adapter and the gate of phase 1; the other branch is Parakeet layers 12..23.
- **Other Parakeet weights without a new export.** `scripts/swap_parakeet.py <hybrid folder> <old.safetensors> <new.safetensors> <out>` finds every weight of the graph in the old checkpoint
  (it must match exactly) and writes the one of the new checkpoint. Used for Fluid Speech Pro (CC BY 4.0) in place of Parakeet Ultra.
- **Decoder.** `scripts/small_decoder.py`: 8-bit joint and word tables, several frames per run.
- **Russian feed-forward layers in INT4.** `scripts/calibrate_russian_int4.py`: the statistics need the ONNX Runtime of the app (`--statistics-only`), the codes a CUDA PyTorch.
- **Test models.** `scripts/make_toy_geometry_model.py --memory` and `--rnnt` write the two small graphs of `Unit_ParakeetWordMarkTests`.

Always measure with pauses, with noise and with people talking in the background as well: a change that repairs the text after a pause can make the model write down the next table, and short clean clips
show neither.
