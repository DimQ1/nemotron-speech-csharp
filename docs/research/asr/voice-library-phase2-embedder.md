# Voice library phase 2: the speaker embedder (TitaNet, CPU optimisations, WebGPU)

Status 2026-12-14, branch `feat/voice-embedder-opt` (from `feat/voice-library` 267955a). Model-level part of phase 2; the library, the
History/Settings UI and the live names are in `voice-library-phase2.md`. Everything below is measured on this machine (Intel Core Ultra 7
255HX, 8P + 12E, Windows 11, ONNX Runtime 1.30 in C#, RTX 5070 Ti Laptop GPU + Intel iGPU) unless it says **unmeasured**.
Raw logs: `F:\nemotron-speech\phase2\` (`cpu_runs2.log`, `gpu_grid.log`, `gpu_batch.log`, `conc.log`, `live.log`, `diar_gpu*.log`,
`int8_cost.log`, `verification_int8.json`). Tools: `tools/SpeakerEmbedBench` (+ `gpu-child.ps1`), `tools/SpeakerIdBench` (`quantize_campplus*.py`, `combined --embed-folder`).

**Noise warning.** The machine was shared with other agents (Python jobs, a running Uno app, UI checks) during all timing runs; the CPU lock
file was respected, but background load of a few percent and the hybrid P/E scheduling still make single timings vary by up to 2x (the same
1-thread 3 s embedding measured 37 to 64 ms in different runs). Therefore each cell shows the 25th percentile and the median of 30 to 100
calls (min where it says so); read ratios inside one table, not absolute values across tables. The spike's idle numbers
(CAM++ 1 thread: 13.7 / 32.2 / 52.6 ms for 1 / 3 / 5 s) are the best case.

## 1. Result in ten lines

1. **TitaNet works in C#**: NeMo mel front end ported (`NemoMelFrontEnd`), channels-first `[1,80,T]` + `length` engine layout; the C# vectors equal the
   TitaNet-research Python reference with cosine **1.0000000** (max difference 6e-7) on 9 clips for both large and small.
2. The Nemotron/Parakeet mel code was **not reused** (section 2).
3. **CPU optimisations are small**: the Kaldi fbank is 1.8 to 2.2x faster with a float real FFT (0.3 / 1.1 / 1.4 ms for 1 / 3 / 5 s), but it was only 2 to 3 %
   of the embedding time; the graph is the cost. Vectors unchanged (cosine 1.00000000 to the first implementation).
4. **Batching** equal-length windows in one graph run helps only with 4 threads (about 22 % less time per window); on 1 to 2 threads it is neutral.
5. **Threads**: 1 thread = least CPU time per embedding, 2 threads = best latency per CPU second (3 s window: 42 -> 33 ms p25, +25 % CPU time), 4 threads = 26 ms but +35 % CPU time.
6. **INT8 CAM++ is rejected**: dynamic INT8 is not faster in ORT 1.30 (1 thread 3 s: 44 vs 35 ms p25), its vectors differ from fp32 (cosine 0.946), minDCF is worse
   (0.222 -> 0.248 ru, 0.075 -> 0.095 en); static INT8 is broken (cosine 0.32, symmetric 0.78).
7. **WebGPU, CAM++**: no benefit for the live use. Latency is flat 19 to 20 ms for any window length (CPU 17 / 37 / 70 ms for 1 / 3 / 5 s), and the CPU time per call stays 21 ms (CPU 19 / 42 / 76).
   Only batches (8 windows: 49 ms and 55 ms CPU against 123 ms and 376 ms CPU on 4 CPU threads) and windows of 5 s and more gain. **Default: CPU.**
8. **WebGPU, TitaNet**: large 16x faster (3 s: 10 ms against 164 ms) and 25x less CPU time (7 against 178 ms per call); small 4.7x faster (8 against 37 ms). **TitaNet-large default: WebGPU when allowed; small: CPU.**
9. The streaming diarizer on WebGPU (fp32 graph) is a big win that is **not wired**: RTF 0.035 and 0.03 cores of CPU, against 0.11 and 0.35 for the INT8 graph on the CPU (same 22 turns), see section 7.
10. In the live pipeline (Parakeet + diarizer + 1 CAM++ window per second) the optimised embedder is indistinguishable from phase 1: 0.053 to 0.063 busy s per audio s (phase 1: 0.056 to 0.070); the ASR run-to-run
    spread (5.3 to 5.5 cores alone) is larger than the cost of the embedder.

## 2. TitaNet front end

NeMo `AudioToMelSpectrogramPreprocessor` of `titanet-{large,small}.yaml` (eval mode), taken from the TitaNet research
(`F:\nemotron-speech\speaker-id\titanet\models\README.md`, verified there against NVIDIA's `FilterbankFeatures` to 3e-4 on the features): pre-emphasis 0.97 (no DC removal), centred STFT with
256 zeros of constant padding on both ends, symmetric Hann(400) centred in a 512 FFT, hop 160, power spectrum, 80 Slaney mel filters (librosa `htk=False, norm="slaney"`, 0 to 8 kHz),
`ln(mel + 2^-24)`, `floor(samples/160)` frames, per-bin `(x - mean) / (std + 1e-5)` with the unbiased std; graph input `audio_signal [1,80,T]` (channels first) and `length int64 [1]`, output `embs` (192, not normalised).

**Why `NemotronStreamingMel` was not reused:** it is an `internal` streaming extractor (chunk by chunk, carried pre-emphasis sample, 256-sample left overlap, 56-zero tail, no per-feature
normalisation, no centre padding, its own bin count) written to reproduce GenAI bit for bit. TitaNet needs the offline recipe with normalisation over the whole window. Only the shared ideas (Slaney filters, 512-FFT power
spectrum, `ln(x + 2^-24)`) coincide, so `NemoMelFrontEnd` is a small standalone class; the 512-point real FFT is shared with the Kaldi front end (`Fft512`).

Parity (`SpeakerEmbedBench parity`, cosine to the Python L2 vector, 9 reference wavs of the research: 1 s, 2 s, 3 s x3, 5 s x2, a 7 s clip, a clip scaled by 0.1):

| model | cosine (worst of 9) | max abs difference per component |
|---|---|---|
| TitaNet-large | 1.0000000 | 6.0e-7 |
| TitaNet-small | 1.0000000 | 5.1e-7 |

The mel filter matrix matches the saved librosa matrix (spot values to 1e-7, 500 non-zero entries, sum 2.558261) - `Unit_NemoMelTests`. Tests: `E2E_TitaNetEmbedderTests` (3 reference clips x 2 sizes, committed
under `tests/SpeechLib.Diarization.Tests/Data/titanet/`, skipped without the model: `SPEECHLIB_TITANET_{LARGE,SMALL}_MODEL` or `titanet-*-onnx` under `<models>/diarization`).

The research notes one more fact for the app: the embedding is level dependent (a clip scaled by 0.1 has cosine 0.965 large / 0.978 small to the original, because of the pre-emphasis and the 2^-24 guard); whether normalising the probe level helps is **unmeasured**.

## 3. Model profiles and thresholds (what changed in the API)

`SpeakerModelProfile` (id, version, folder, dimension, front end, `SpeakerThresholdRule`, `RecommendedProvider`), `SpeakerModelProfiles.{CamPlus, TitaNetLarge, TitaNetSmall}`, `SpeakerEmbeddingModelLocator.FindAll`/`Find(roots, profile)`.
`SpeakerEmbeddingModelDescriptor.Profile/Space` (vectors of different `Space` are never compared). Threshold rules are in `voice-library-phase2.md` (CAM++ = section 11.5).
**TitaNet thresholds are still the placeholder** (`SpeakerThresholdRule.TitaNetPlaceholder`: intercept 0.51 = CAM++ + 0.03 from section 7, `IsMeasured = false`): section 12 of the spike (branch `research/titanet-eval`) had no results when this was written, so nothing was changed.

Embedder API added (all source compatible; `Load/Embed/Features/Profile/ModelId` unchanged):

```csharp
public IReadOnlyList<SpeakerEmbedding?> SpeakerEmbedder.EmbedBatch(IReadOnlyList<float[]> windows);  // equal-length windows in one run; null for < MinSamples
public SpeakerEmbedding SpeakerEmbedder.EmbedFeatures(float[] features, int frames, int samples);   // features computed by the caller (benchmarks)
public SpeakerEmbedderProvider SpeakerEmbedder.Provider { get; }                                    // Requested, Effective ("cpu"|"webgpu"), Adapter, Reason
public string? SpeakerEmbedderOptions.ExecutionProvider { get; set; }                               // null/"cpu" (default) | "webgpu" | "auto"
public string SpeakerModelProfile.RecommendedProvider { get; init; }                                // what "auto" asks for
public sealed class NemoMelFrontEnd { Compute(ReadOnlySpan<float>, out int frames); static SlaneyFilterbank(...); }
```

`Features(...)` returns `frames x 80` row-major for the Kaldi front ends and `80 x frames` (channels first) for TitaNet.

## 4. CPU optimisations (CAM++ unless said otherwise)

### 4.1 fbank (a)

Kaldi fbank, `SpeakerEmbedBench fbank`, median of 300 calls, legacy = the double-precision complex 512 FFT of the first production version (copy kept in the bench), new = `Fft512` (256-point complex FFT of the even/odd samples, float, flat arrays, no allocation per frame):

| audio | legacy | new | speed-up | max feature difference | embedding cosine legacy vs new | share of the whole embedding |
|---|---|---|---|---|---|---|
| 1 s | 0.69 ms | 0.31 ms | 2.2x | 1.2e-4 | 1.00000000 | 1 % of 29 ms |
| 3 s | 1.89 ms | 1.06 ms | 1.8x | 4.7e-4 | 1.00000000 | 2 % of 46 ms |
| 5 s | 2.53 ms | 1.44 ms | 1.8x | 4.7e-4 | 1.00000000 | 2.5 % of 57 ms |
| 10 s | 7.0 ms | 4.0 ms | 1.8x | 8.5e-4 | 1.00000000 | 2 % of 194 ms |

The existing E2E tests against the Python reference (cosine to 5 decimals, max difference < 1e-4) pass unchanged. The graph is more than 95 % of the time, so the front end cannot matter.

### 4.2 Threads (c) and the cost of a call

`SpeakerEmbedBench cost`, 100 calls, ms (min / p25 / median) and process CPU ms per call (over the loop):

| threads | 1 s | 3 s | 5 s |
|---|---|---|---|
| 1 | 16.1 / 16.9 / 17.6, CPU 17 | 37.1 / 42.2 / 46.9, CPU 47 | 67 / 84 / 89, CPU 87 |
| 2 | 14.5 / 16.6 / 17.3, CPU 28 | 31.0 / 33.0 / 34.1, CPU 58 | 46.6 / 51.1 / 52.8, CPU 90 |
| 4 | 14.2 / 15.8 / 16.5, CPU 38 | 23.0 / 25.6 / 26.6, CPU 63 | 34.7 / 37.3 / 38.1, CPU 100 |

Recommendation: **1 thread** for anything that runs next to the ASR (live: one window per second costs 0.05 to 0.06 busy s per audio s, spike and phase 1), **2 threads** for an offline enrolment job.

### 4.3 Batching (b)

Both graphs have dynamic batch and time axes (CAM++ `[N,T,80]`; TitaNet `[B,80,T]` + `length[B]`; checked with ONNX Runtime and in C#): `EmbedBatch` groups windows of the same length into one run; others go one by one.
Vectors equal the single runs (cosine 1.00000000, max difference 5e-7 to 1.8e-6). ms per window (p10 of 30 runs; the equivalent sequential in brackets), 3 s windows:

| threads | N = 1 | N = 2 | N = 4 | N = 8 |
|---|---|---|---|---|
| 1 | 36.5 (37.0) | 43.9 (43.1) | 48.0 (45.3) | 60.4 (49.6) |
| 2 | 32.2 (31.9) | 27.4 (30.7) | 28.7 (32.1) | 34.1 (32.3) |
| 4 | 26.7 (27.1) | 28.8 (28.7) | **21.2 (27.6)** | **21.5 (27.2)** |

Neutral on 1 to 2 threads (the larger tensors cost cache), -22 % on 4 threads; CPU time is not lower. Worth it only for a one-off enrolment on 4 threads or on the GPU (section 6).

### 4.4 Windows below the minimum (d)

`Embed` and `EmbedBatch` return null for fewer than 8000 samples (0.5 s) and for fewer than two TitaNet frames before computing anything; in a batch such windows cost nothing and keep their slot (null). Nothing to measure beyond the unit test (`EmbedBatch_ShouldEqualSingleEmbeds_SkipShortWindowsAndGroupByLength`).

### 4.5 INT8 CAM++ (e): rejected

`tools/SpeakerIdBench/quantize_campplus.py` and `quantize_campplus_variants.py` (ORT 1.24 quantization tools, input = the fp32 model of the spike). Cosine of the quantised vector to the fp32 vector, 30 to 40 windows of 3 s:

| variant | size | cosine mean (min) |
|---|---|---|
| fp32 | 28.3 MB | 1 |
| dynamic QInt8 (per tensor or per channel, with or without pre-processing) | 8.6 MB | 0.946 (0.929) |
| static QDQ QUInt8 activations, per channel, 200 / 300 calibration windows of DEV clips | 9.1 MB | 0.32 (0.07) |
| static QOperator / QDQ per tensor | 8.7 to 8.9 MB | 0.25 to 0.26 |
| static QDQ symmetric QInt8 activations | 9.3 MB | 0.78 (0.65) |

Speed in C# (ORT 1.30, p25 / median ms): dynamic INT8 is **not faster**: 1 thread 1 / 3 / 5 s: 19.6 / 44.4 / 59.7 (median 20.6 / 51.5 / 66.7) against fp32 15.8 / 35.4 / 56.6 (16.8 / 38.8 / 57.7); 2 threads 16.2 / 33.3 / 51.5 against 13.2 / 27.5 / 39.7.
Verification (`eval_verification.py` on the spike clips, TEST clients, EER % / minDCF; fp32 reproduces the spike table exactly):

| | ru raw | ru centred | en raw | en centred | cross en-ru raw |
|---|---|---|---|---|---|
| CAM++ fp32 | 3.75 / 0.222 | 3.62 / 0.215 | 1.13 / 0.075 | 1.13 / 0.066 | 2.81 / 0.225 |
| CAM++ INT8 dynamic | 4.17 / 0.248 | 3.84 / 0.238 | 0.85 / 0.095 | 0.85 / 0.093 | 2.81 / 0.247 |

EER moves within what these trial lists resolve, minDCF is worse in every column (+12 to +27 %), the vectors live in a different space (cosine 0.946), and there is no speed-up. The section 11 cells (L = 100 / 300) were **not run**: nothing to gain, so the 20 CPU-minutes were not spent.
INT8 stays off; `tools/SpeakerIdBench` keeps the scripts (`embed_big.py --model --emb-dir --ns`, `large_library.py --emb-dir --lens`) so it can be repeated for another model.

## 5. TitaNet cost on the CPU

`SpeakerEmbedBench cost` (50 / 60 calls; p25 / median ms; CPU ms per call):

| model | threads | 1 s | 3 s | 5 s |
|---|---|---|---|---|
| CAM++ (reference) | 1 | 16.9 / 17.6 | 42 / 47 | 84 / 89 |
| TitaNet-small | 1 | 14.3 / 15.3 (CPU 16) | 37.0 / 39.2 (CPU 39) | 61.8 / 67.4 (CPU 71) |
| TitaNet-small | 2 | 13.4 / 15.5 | 35.0 / 38.8 | 64.8 / 71.9 |
| TitaNet-large | 1 | 63 / 68.5 (CPU 67) | 153 / 185 (CPU 188) | 266 / 332 (CPU 330) |
| TitaNet-large | 2 | 42.5 / 47.3 | 86.5 / 97.5 | 149 / 168 |

TitaNet-small costs like CAM++; TitaNet-large is 4 to 5x CAM++ on the CPU: one 3 s window per second would be 0.15 to 0.19 busy seconds per audio second on one thread (CAM++: 0.04): too much next to a CPU ASR, which is what the GPU is for.

## 6. WebGPU

**Rules kept** (AGENTS.md execution-provider pitfall): discrete adapter only (`IsDiscrete`; low-power refused); plugin missing or no adapter -> CPU with the reason; a stale crash marker keeps WebGPU off until `SPEECHLIB_WEBGPU_RETRY=1`; the plugin appends without checking, so
`new InferenceSession` is wrapped: any failure -> CPU session, one warning, `WebGpuProcessGate.ReportFailure` closes WebGPU for the process; a run that fails later moves the model to the CPU for good; the crash marker is armed before the session exists, disarmed after 4 successful runs or on a clean dispose.
Measurements ran **only in child processes with a time limit** (`tools/SpeakerEmbedBench/gpu-child.ps1`, private marker folder `F:\nemotron-speech\phase2\webgpu-state`, files only); the tests use fakes (`ISpeakerGpu`, a hand-encoded ONNX graph, no plugin in the test process). No crash, no hang, no timeout occurred in about 20 child runs. Device loss was not induced.

**Who wins the GPU.** `WebGpuProcessGate` allows one WebGPU user per process. The speaker embedder is a **secondary** user: `WebGpuProcessGate.TryAcquireSecondary` refuses when the gate is held and, new, **for the rest of the process once the ASR asked for WebGPU**
(`NemotronProviderPolicy.Decide` now calls `Gate.DeclarePrimaryInterest()` for every non-low-power WebGPU request, whether or not the encoder got the gate). So the ASR encoder can never lose its GPU to an embedder that was created first, and an embedder created while the ASR is on WebGPU runs on the CPU, with the reason in `Provider.Reason`.
Across processes the gate does not apply (measured below: two processes sharing the GPU were fine, as in the Nemotron research). Tests: `Unit_WebGpuProcessGateTests` (secondary role), `Unit_SpeakerEmbedderEngineTests` (policy, guarded creation, fallback, marker, lease).

### 6.1 Latency and CPU time per call, one window, 1 CPU thread for the CPU rows

`SpeakerEmbedBench gpu-child`, 40 calls, p25 ms (process CPU ms per call):

| model | provider | 1 s | 3 s | 5 s |
|---|---|---|---|---|
| CAM++ | CPU | 16.9 (19) | 36.7 (42) | 69.9 (76) |
| CAM++ | WebGPU | 19.3 (22) | 19.5 (22) | 19.8 (22) |
| TitaNet-small | CPU | 18.8 (21) | 37.4 (47) | 59.4 (76) |
| TitaNet-small | WebGPU | 7.3 (5) | 8.0 (7) | 8.8 (7) |
| TitaNet-large | CPU | 39.7 (42) | 163.9 (178) | 274 (280) |
| TitaNet-large | WebGPU | 8.4 (9) | 10.1 (7) | 12.5 (9) |

(The CAM++ GPU run is dominated by a fixed 19 ms: many tiny ops, one dispatch each, and the process burns a CPU core at the same rate, 21 ms of CPU per 20 ms of wall time. TitaNet's big convolutions suit the GPU.)

### 6.2 Batch of 8 windows of 3 s (one `EmbedBatch` call; p25 ms, CPU ms per call)

| model | WebGPU | CPU, 4 threads |
|---|---|---|
| CAM++ | 49.4 (55) | 122.6 (376) |
| TitaNet-small | 21.2 (16) | 179 (543) |
| TitaNet-large | 33.4 (16) | 575 (1903) |

### 6.3 With the ASR on WebGPU at the same time (two processes)

Nemotron INT4 c056 `WerEval --streaming` over 60 Common Voice clips (encoder on WebGPU `webgpu:hp`) and an embedder (3 s windows, 600 calls) started 12 s later in another process, GPU shared:

| run | ASR RTF | embedder median ms (alone) |
|---|---|---|
| ASR encoder on CPU (reference) | 0.248 | |
| ASR encoder on WebGPU alone | 0.081 | |
| + CAM++ on WebGPU | 0.091 (+12 %) | 29.5 (20.7) |
| + TitaNet-large on WebGPU | 0.087 (+7 %) | 16.1 (9.6) |
| + CAM++ on the CPU, 1 thread | 0.089 (+10 %) | 43.6 (36.5) |

The ASR slows by 7 to 12 % next to an embedder on either device (the CPU embedder costs as much, so most of it is CPU/memory contention rather than the GPU), the WER text is identical in every run (143 errors / 520 words). An embedder on the GPU slows by about 1.5x while the ASR runs. In **one** process this combination is refused by the gate.

### 6.4 In the live pipeline (phase 1 method, Parakeet on the CPU)

With the CAM++ embedder on WebGPU the whole process used 6.19 to 6.24 cores per audio second (CPU: 5.40 and 6.14, noise included) and an embedding took 48 to 58 ms (alone: 20 ms): next to a CPU-saturated ASR the GPU path gains nothing.

### 6.5 Recommendation

| model | default provider | why |
|---|---|---|
| CAM++ zh-en | **CPU** | same latency as 1 CPU thread at 3 s, the same CPU time; only 5 s windows and batches gain; adds a GPU dependency and a crash surface for nothing |
| TitaNet-small | **CPU** | 37 ms and 0.04 busy s per audio s on one thread is fine; GPU saves 30 ms per window but not a decision |
| TitaNet-large | **WebGPU when allowed** (`auto`), CPU otherwise | 164 -> 10 ms per 3 s window, 178 -> 7 ms CPU time; on the CPU it is too heavy for live use |

`SpeakerEmbedderOptions.ExecutionProvider = "auto"` resolves to `SpeakerModelProfile.RecommendedProvider` (`cpu`, `cpu`, `webgpu`) and falls back to the CPU quietly. A History enrolment job (some dozens of windows) can pass `webgpu` explicitly for CAM++ and gets 3x less wall time and 7x less CPU time per batch, once; no setting is needed for it.
The default stays `cpu` for `ExecutionProvider = null`.

## 7. The streaming diarizer on WebGPU (not wired)

`SpeakerEmbedBench diar` in a child, `ncpp_v3_streaming`, 4 threads, spinning off, 100.8 s Russian 4-speaker file fed in 0.1 s blocks unpaced:

| graph | provider | wall | RTF | process CPU | turns |
|---|---|---|---|---|---|
| INT8 (105 MB) | CPU | 11.0 s | 0.109 | 35.0 s = 0.35 cores of audio | 22 |
| INT8 | WebGPU | 20.9 s | 0.207 | 32.5 s = 0.32 | 22 |
| fp32 (399 MB) | CPU | 22.8 s | 0.226 | 78.4 s = 0.78 | 22 |
| **fp32** | **WebGPU** | **3.5 s** | **0.035** | **3.1 s = 0.03** | 22 |

The fp32 graph on the discrete GPU takes 0.03 cores instead of 0.35 and answers 3x faster, with the same turn count (DER against the CPU run **unmeasured**). It is not wired because `DiarizationModel.Load` goes through `ExecutionProviderSelector`
without the discrete-adapter check, the crash marker, the gate (it would have to be a secondary user as well) or the run-time fallback, and because it needs the fp32 download (399 MB instead of 105 MB; INT8 is slower on WebGPU). That guard is the same code as the embedder's (`SpeakerEmbedderGpuPolicy` / `ISpeakerGpu`) and is the next step if the CPU cost of live labels matters.

## 8. The live pipeline with the optimised embedder

Method of `live-diarization-phase1.md` section 2 (`SpeakerIdBench combined`, 101.8 s Russian 4-speaker file at real-time pace, Parakeet INT4 + `StreamingDiarizer` `ncpp_v3_streaming` 4 threads spinning off + one 3 s CAM++ window per second, 1 embedder thread), now with the production embedder (`--embed-folder`). Cores of CPU per audio second:

| run | repeat 1 | repeat 2 | phase 1 repeat A / B |
|---|---|---|---|
| ASR alone | 5.49 | 5.27 | 5.47 / 5.72 |
| ASR + diarizer | 6.12 | 6.08 | 6.20 / 5.57 |
| ASR + diarizer + CAM++ (CPU) | 5.40 | 6.14 | 6.45 / 5.52 |
| ASR + diarizer + CAM++ (WebGPU) | 6.24 | 6.19 | - |

Busy seconds per audio second: embedder 0.053 / 0.063 on the CPU (53 / 63 ms per 3 s window; phase 1 probe: 0.056 to 0.070), 0.058 / 0.048 on WebGPU; diarizer 0.151 to 0.195 (phase 1: 0.156 to 0.176); ASR 0.50 to 0.59. Nothing fell behind (end lag 0.0 to 0.2 s, RTF 1.000 to 1.002).
The differences between rows are inside the ASR's own run-to-run spread (5.27 to 5.49 alone), as in phase 1; the shared machine (other agents' jobs) prevents a finer reading. Conclusion: **the optimised embedder does not change the live cost**, which was already small; the diarizer's CPU time (section 7) and the ASR dominate.

## 9. Open or unmeasured

- TitaNet thresholds (placeholder); TitaNet identification/EER on the large library is the research agent's section 12.
- INT8 on the section 11 cells (not run, see 4.5); static INT8 with a better calibration or QAT is not tried.
- DER of the diarizer on WebGPU against the CPU; wiring the guarded GPU diarizer; phones and other adapters (AMD, Apple, the Intel iGPU is refused by design: **unmeasured** for the embedder).
- Level normalisation of TitaNet probes; resident memory of the embedder on CPU and GPU; battery.
- Timings were taken on a shared machine (see the noise warning); the live table has two repeats only.
