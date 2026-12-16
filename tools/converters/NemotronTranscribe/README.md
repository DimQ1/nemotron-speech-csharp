# Nemotron Transcribe: MoE compression probe and GGUF trimming

Tools for deciding how a large speech-LLM checkpoint can be made smaller *before*
paying for a full conversion, plus one trimming step that is already safe to
apply. The subject is
[nvidia/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B](https://huggingface.co/nvidia/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B)
(33.75 B parameters, 4.3 B active, one 67.5 GB `model.safetensors`), but the probe
works on any checkpoint with the `...mixer.experts.gate_and_up_projs` /
`...mixer.experts.down_projs` layout of the Nemotron-H MoE.

## `probe_moe_layer.py`

Reads the safetensors header, fetches the expert tensors of **one** layer over
HTTP range requests (2.55 GB instead of 67.5 GB), and reports what can and
cannot be compressed:

| Question | How it is answered |
|---|---|
| Can experts be merged or pruned? | pairwise cosine between expert weight vectors, effective dimension of the bank |
| Can an expert be low-rank (SVD) compressed? | singular spectrum, rank needed for 99 % energy |
| How much does group-wise INT4 cost? | functional error of the expert on unit-RMS inputs, per block size |
| Is the INT4 error structured? | share of the residual energy a rank-r correction recovers |
| How sparse is the activation? | fraction of negative pre-activations under relu² |

```powershell
# remote checkpoint: header + one layer over range requests (about 2.55 GB)
python tools/converters/NemotronTranscribe/probe_moe_layer.py `
  --repo nvidia/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B --layer 1

# a fully downloaded checkpoint
python probe_moe_layer.py --file model.safetensors --layer 1
```

### Measured on layer 1 (128 experts, hidden 2688, intermediate 1856)

| Test | Result | Verdict |
|---|---|---|
| cosine between experts | median +0.028 (up), +0.001 (down), max +0.041 | **merging is invalid**: averaging near-orthogonal experts destroys them |
| effective dimension | 124.7 of 128 (up), 128.0 of 128 (down) | the 128 experts really do span 128 directions |
| rank for 99 % energy | 1483 to 1486 of 1856 | **low rank is invalid**: an expert is full rank |
| INT4 functional error | block 16 = 10.2 %, 32 = 11.7 %, 64 = 13.0 %, 128 = 14.3 % | block size is worth 4 points; **use 16** |
| block divisibility | 2688 / 1856 / 3712 divide 16, 32 and 64, not 128 | a block-128 quantizer must pad or reject |
| INT4 residual | rank 256 recovers 37 % of it | a residual correction does not pay for its bytes |
| AWQ per-channel scale | 0.00 point change | the per-block scale already absorbs channel outliers |
| relu² sparsity | 50.4 % negative pre-activations | half of the expert's neurons cost nothing |

The conclusion these support: **these expert weights have no exploitable
structure**. They are close to i.i.d. Gaussian, so the only compression axis left
is the number of bits, and the published quality sweep (below) shows that axis
runs out between 4 and 2 bits.

## Where the 67.5 GB goes

| Component | Parameters | At 4 bit |
|---|---|---|
| routed experts, 23 MoE layers x 128 x 9.98 M | 29.37 B | 14.7 GB |
| MTP layer experts (a full MoE block) | 1.28 B | 0.66 GB |
| shared expert per layer (read on every token) | 0.46 B | 0.23 GB |
| Mamba-2 (23 layers) + attention (6) + norms (read on every token) | 1.04 B | 0.52 GB |
| embeddings + lm_head | 0.71 B | 0.35 GB |
| ASR encoder, 32 x d1280 | 0.63 B | - |
| Sortformer diarization branch + speaker model | 0.10 B | - |
| CTC timestamp head | 0.10 B | - |

Audio tokens arrive at 12.5 per second of speech (100 mel frames, subsampling 8),
which matches the card's "one hour of audio" and 65 536-token context. Decoding is
memory-bound: one token reads about 1.6 GB at 4 bits. Offline batching is the only
lever that improves throughput without touching quality.

## Published precisions and their measured cost

Word error change against the BF16 decoder, 2200 utterances, paired bootstrap, from
the [AtomicChat GGUF conversion](https://huggingface.co/AtomicChat/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B-GGUF):

| Decoder | Size | English | German / French / Spanish | Chinese CER |
|---|---|---|---|---|
| IQ4_NL, NVFP4 | 19.68 GB | within noise | within noise | +0.03 / +0.24 |
| Q2_0_L | 15.55 GB | -0.08 | +0.17 / +0.08 / +0.06 | +0.41 |
| Q2_0_M (6 hot MoE layers kept at IQ4) | 13.57 GB | -0.01 | +0.12 / +0.03 / +0.06 | +1.53 |
| Q2 on every expert (measured, not published) | 11.06 GB | +0.2 | +0.8 | +2.2 |

## `strip_gguf_tensors.py`

Drops or re-encodes tensors a runtime never reads. For this checkpoint the
upstream llama.cpp path reports the whole MTP block as unused and ignores it:

```
model has unused tensor blk.52.ffn_up_exps.weight (size = 359202816 bytes) -- ignoring
```

Deleting those tensors is **not** possible: the loader still validates their
dimensions (`check_tensor_dims: tensor 'blk.52.nextn.enorm.weight' not found`).
Re-encoding them as zeros in the smallest type that fits their dimensions is:

| Step | Size | Effect |
|---|---|---|
| original `AD-Q2_0_M` | 13.57 GB | - |
| `--shrink-prefix blk.52. --shrink-type 0` | **13.07 GB** | -0.503 GB, transcripts unchanged |

Verified on 10 Common Voice 17 Russian files: byte-identical transcripts, same
peak memory, and the runtime keeps reporting the tensors as unused.

```powershell
python tools/converters/NemotronTranscribe/strip_gguf_tensors.py `
  --input decoder.gguf --output decoder-trimmed.gguf --shrink-prefix blk.52. --shrink-type 0
```

Only trim a file whose runtime provably ignores those tensors, and keep the
original: a runtime that later implements MTP speculative decoding would read the
zeros.

## Measured end to end (Russian, CPU only)

`AD-Q2_0_M` 13.57 GB decoder + the 1.67 GB encoder, NeMo-Speech.cpp 0.3.0 nightly
prebuilt CPU binary in WSL2, Intel Core Ultra 7 255HX, 23 GB of RAM,
`--asr.salm.max_sequences 1 --asr.salm.n_ctx_per_sequence 8192 --asr.salm.max_context 8192
--asr.salm.n_batch 512 --asr.salm.encoder_max_batch 1`, 250 files of
`Test-Audio/cv17/ru`, greedy, `-l ru`:

| Metric | Value |
|---|---|
| WER (corpus, WerEval normalisation) | **5.66 %** (117 errors / 2068 words) |
| Same corpus, Qwen3-ASR 1.7B INT4 streaming (`docs/qwen3-asr-onnx-streaming.md`) | 13.88 % (287 errors / 2068 words) |
| Wall clock | 2635 s for 23.0 min of audio, RTF **1.91** (0.5x real time) |
| Peak RSS | 18.45 GB |
| Model load | about 28 s |

So the smallest published rung is **2.5x more accurate than the 1.7 B model this
project ships** and runs on a CPU-only laptop, but slower than real time: fit for
offline file transcription, not for dictation.

WSL2 needs `memory=24GB` in `%USERPROFILE%\.wslconfig` - the default 50 % of host
RAM is not enough for a 13.6 GB decoder plus the encoder.

## What would get below 11 GB

- **bits**: exhausted at 4, nearly free at 2 (13.6 GB), costs a little at 11 GB;
- **prune experts** (not merge): needs the per-layer routing histogram on the
  target domain, which no published conversion measures. The router row norms
  spread 1.57x (2.68 to 4.22), so selection is not uniform even for isotropic
  inputs, but that is a prior, not a measurement;
- **distil** into the 1.7 B decoder this project already ships, which is the only
  option that removes the ~19 GB RAM requirement entirely.

Runtime note: on CPU, `Q2_0` is a poor choice by itself - upstream llama.cpp
repacks Q4-family and Q8_0 kernels for AVX but not Q2_0, so the smallest file is
not the fastest one. Measure the rung you intend to ship.
