# GigaAM-Multilingual-v2 streaming ONNX export

Turns [`ai-sage/GigaAM-Multilingual-v2`](https://huggingface.co/ai-sage/GigaAM-Multilingual-v2) (MIT, 21 languages, 776M parameters,
zapformer encoder, two RNN-T heads) into ONNX model folders for streaming on plain ONNX Runtime (CPU). There are two exports:
`export_window.py` (full context over a window, 2026-12, fewer errors, runs in `ParakeetTdtRecognizer`) and the older
`export_streaming.py` (chunks, runs in `libraries/SpeechLib/src/SpeechLib.Providers/GigaAm`, published as
`DimQ1/gigaam-multilingual-v2-onnx`, sub-folders `int4/`, `int8/`).

## What the model is (and what is exported)

| | |
|---|---|
| Languages | ru en kk ky uz be fr es ba ka hy ro tk az tg de it nl pl pt tt (21); language is a one-hot "slot" input (slot 0 = auto, slot i+1 = language i), used by FiLM every 4th layer and by a late-fusion MLP |
| Front end | 64 log-mel bins, n_fft = win = 320, hop 160, HTK mel, `center = false`, `log(clamp(x, 1e-9, 1e9))`, no normalisation (done in C#: `GigaAmStreamingMel`) |
| Encoder | causal Conv2D subsampling x4 (one encoder frame = 40 ms), 3 stages of 7 / 12 / 6 zapformer layers (dims 1024 / 1280 / 1024, downsampling 1 / 2 / 1), RoPE attention with gated values, convolution module with a weighted-mean branch |
| Streaming | a step is one chunk of 4, 8 or 16 encoder frames (**future context 160 / 320 / 640 ms**) aligned to the stream start; a frame sees its own chunk plus the last 32 stage-1 frames |
| Heads | `e2e` (4027 classes: punctuation, case, digits) and `raw` (2027 classes: lower case words); both exported, e2e is the default |
| Decoder | LSTM prediction network (hidden 320) + joint; greedy RNN-T, at most 3 symbols per frame |

### Graph interface (`config.json`, `model_type: "gigaam-multilingual-streaming"`)

* `encoder_step.onnx` (+ `encoder_step.onnx.data`): inputs `mel [1, 4*chunk, 64]`, `mel_len [1]`, `cache_valid [1]`,
  `language_vector [1, 32]` and **104 cache tensors** (`front_*`, and per layer `key_i`, `value_i`, `mean_i`, `conv_i`); outputs
  `enc_e2e`, `enc_raw` (`[1, chunk, 320]`, already projected for the joint), `encoded_len` and `next_<cache>` for every cache. The mel axis
  is dynamic, so one graph serves 160, 320 and 640 ms; cache shapes are static and listed in the manifest.
* `decoder_<head>.onnx` (token, h, c -> projected prediction, h, c) and `joint_<head>.onnx` (encoder frames, prediction -> logits).
* `vocab_<head>.txt`: one SentencePiece piece per line (line = id); the RNN-T blank is the id after the last piece.
* `config.json` carries everything the C# side needs (frame sizes, chunk sizes, cache names and shapes, language slots, heads, the
  default future context). Detection of a model folder is by `model_type` (`GigaAmModelDetector`).

**Cached keys and values instead of cached layer inputs.** The upstream streaming export caches the *inputs* of each attention layer and
recomputes the keys and values of the 32 cached frames at every step. Here the graph caches the (un-rotated) keys and the gated values,
so a step projects only the new frames (RoPE positions are relative and recomputed from the window start). Numerically the encoder agrees
with the upstream streaming encoder to 5e-6 .. 5e-5 (max abs difference, `verify/test_step_torch.py`), and the decoded text is identical.

## The second export: full context over a cached window (`export_window.py`)

The chunked mode above sees at most 640 ms of future audio, 320 ms on average. The model was trained without chunks too, and there a frame
attends to everything there is. `export_window.py` exports that mode for a **window** that ends at the newest audio: the frames after the
committed boundary are encoded again on every step with all the audio there is, the frames before it (62 rows of 80 ms = 5 s) come from a
cache of keys, gated values and convolution inputs, and the boundary moves only past tokens that are final. This is how the app runs
Parakeet, so the folder has the Parakeet format (`model_type: "nemo-conformer-tdt"`) and runs in `ParakeetTdtRecognizer`; no Silero file
is needed.

* `nemo128.onnx`: samples to log-mel, frames centred on `160 k` (the recognizer counts them that way).
* `encoder-model.onnx` + `.data`: `audio_signal [1, 64, M]`, `length`, optional `language_vector [1, 32]` (weights of the language slots,
  sum 1; several languages share it: "one of these"), optional `cache_kNN / vNN / cNN`; outputs `outputs [1, 320, T]`, `new_kNN / vNN / cNN`.
  Rotary positions and RMS norms are operators of ONNX Runtime (`com.microsoft.RotaryEmbedding`, `SimplifiedLayerNormalization`), the
  constants of the activation functions are folded into the weights.
* `decoder_joint-model.onnx`: the RNN-T head in the shape of a TDT one (duration 0 for a token, 1 for a blank), many frames per run.
* `config.json`: `encoder_frame_samples` 640 (40 ms), `window_align_samples` 1280, `cached_left_frames` 62, `streaming_defaults` (look-ahead
  1.28 s, step 0.64 s, no warm-up), `language`, `execution_provider: "cpu"` (never run on another one), `word_timing` (`token_delay_seconds` 0.18: the model
  emits a word that much after it starts; the recognizer moves the starts back) and `fresh_context_after_pause`:
  the model learned from single utterances, so after a finished sentence and a pause it says nothing more; the recognizer starts the window
  anew in every pause.
* The vocabulary has the word mark `▁` as a token of its own. The recognizer reports the piece after it as the start of a word; alone it is
  no text (the model likes to add one after a sentence).

```powershell
venv\Scripts\python -I export_window.py --dl <download folder> --out out\window-fp32
venv\Scripts\python -I quantize_encoder.py out\window-fp32 out\int4-v2 --bits 4 --block 32
```

Measurements: `docs/research/asr/gigaam-window.md`.

## Remote code: what was reviewed before it was run

The upstream repository ships `modeling_gigaam.py` (4803 lines, loaded by `trust_remote_code`). It was downloaded into its own folder
**without executing anything** and read in full before use. Result: it imports only the standard library, `numpy`, `omegaconf`,
`soundfile`, `torch`, `torchaudio`, `sentencepiece`, `transformers`, `tqdm` and, on demand, `onnx`/`onnxruntime`/`safetensors`; the only
`subprocess.run` is a list-argument `ffmpeg` call in its own audio loader; the only network access is the Hugging Face hub download
inside `from_pretrained`; no `eval`/`exec`, `pickle`, `torch.load` or writes outside the export folder. Our `upstream.py` does not call
`from_pretrained`: it executes the module from its path, builds `GigaAMDualASR` from `config.json` and loads `model.safetensors`
(strict key match, fp16 -> fp32). The old GigaAM `load_model()` (a pickle) is never used. Run the scripts in a venv with `python -I`.

## Steps

```powershell
python -m venv venv; venv\Scripts\pip install -r requirements.txt
# 1. download (config.json, modeling_gigaam.py, model.safetensors, tokenizers, LICENSE) into its own empty folder, read modeling_gigaam.py
# 2. fp32 export (about 45 s on a laptop CPU, 3.1 GB of weights)
venv\Scripts\python -I export_streaming.py --dl <download folder> --out out\fp32
# 3. weight-only quantisation of the encoder (MatMul -> MatMulNBits); decoders/joints stay fp32 (a few MB)
venv\Scripts\python -I quantize_encoder.py out\fp32 out\int4 --bits 4 --block 32 --precision-label int4
venv\Scripts\python -I quantize_encoder.py out\fp32 out\int8 --bits 8 --block 32 --acc 4 --precision-label int8
# 4. put silero_vad.onnx next to the model files (the recognizer needs its pause gate, see below)
```

* `gigaam_step.py`: the exportable step modules (`StepEncoder`, `DecoderStep`, `JointStep`), written against the upstream modules.
* `export_streaming.py`: legacy `torch.onnx.export` (opset 17, no dynamo), one external data file, manifest.
* `quantize_encoder.py`: all 236 large weights of the encoder are plain `MatMul` nodes (the frontend 1x1 convolutions are 0.4 MB and the
  depthwise convolutions are not MatMuls), so there is **no pointwise-convolution rewrite** to do here (unlike
  `tools/converters/EncoderRepack`, whose recipes this reuses through onnxruntime's `MatMulNBitsQuantizer`). Options: `--bits 4|8`,
  `--block`, `--asym`, `--acc` (`accuracy_level`), `--algo k_quant`, mixed precision (`--ffn-bits`).
* `ort_stream.py`: a pure-Python reference of the streaming loop over the ONNX graphs (parity checks, not used at run time).
* `verify/`: the parity scripts (PyTorch streaming vs the step modules vs the ONNX graphs), see below.

## Pause handling (why the folder needs `silero_vad.onnx`)

One stream that crosses a pause of a few seconds stops emitting text for what follows (five Common Voice clips joined with 3 s of
silence: 69 % WER in English, 40 % in Russian, against 16 % and 7 % when the same clips are streamed one by one; the upstream PyTorch
stream behaves the same). The recognizer therefore runs behind the shared Silero gate (`GigaAmPauseGate`, always on): after 0.6 s of
silence the stream is flushed and restarted, and the 1 s before the first speech window is replayed. The model folder must contain
`silero_vad.onnx` (MIT, from the Silero VAD project; the same file the Nemotron folders carry); the loader also looks in the parent folder.

## Verification

| check | result |
|---|---|
| PyTorch step encoder vs upstream streaming encoder (160 / 320 / 640 ms, incl. the final partial chunk) | max abs difference 5e-6 .. 5e-5 |
| ONNX (Python onnxruntime) vs upstream PyTorch stream, token for token | identical text on 6/6 ru clips (640) and 6/6 en clips (160, 320) |
| C# `GigaAmRecognizer` fp32 vs upstream PyTorch stream (640 ms) | identical hypotheses on 8/8 ru clips; WER on 50 en DEV clips 14.82 % in both |
| INT4 / INT8 vs fp32 | see the model card (`DimQ1/gigaam-multilingual-v2-onnx`) and `build/wer-reports/gigaam-*.md` |

## Licence

Weights and code of GigaAM-Multilingual-v2 are MIT, Copyright (c) 2026 Giga (`LICENSE` is copied verbatim into every model folder).
The scripts in this folder are part of this repository; `gigaam_step.py` is written against the upstream modules (it imports and wraps
them, it does not copy them).
