# ONNX Runtime 1.32 + WebGPU plugin 0.6 and LiteRT-LM 0.20 in one process (2026-12-15)

Branch `feat/ort132-litert020`. Machine: Windows 11, Core Ultra 7 255HX, Intel Graphics + NVIDIA GeForce RTX 5070 Ti Laptop GPU
(driver 32.0.16.2147). What changed: `Microsoft.ML.OnnxRuntime` 1.30.0 -> 1.32.0, `Microsoft.ML.OnnxRuntime.EP.WebGpu` 0.4.0 -> 0.6.0,
LiteRtLmSharp 1.5.0-dimq1.2 (LiteRT-LM 0.19.1, C API 1.0.0) -> 1.6.0-dimq1.1 (LiteRT-LM 0.20.x, C API 1.1.0).

## LiteRT-LM 0.20.x

* v0.20.2 (2026-12-09) changed only the OSS Bazel source build (Metal 31-buffer limit patch, an MSVC fix in `c/engine.cc`) and published no
  C API archive, wheel or xcframework. Its notes say the Metal fix is already in the v0.20.1 prebuilts. The binaries are therefore the
  **v0.20.1** ones (C API zip `litert_lm_c_api-1.1.0.zip` + `CLiteRTLM.xcframework`); the fork's release is `native-v0.20.1`.
* The fork merges upstream's `repin-v0.20.0` branch (sessions with checkpoints, model sync, C API 1.1.0 bindings; 203 imports checked against the
  v0.20.1 headers by `scripts/check-capi.py`). `Greedy`/`TopK` now decode as named on CPU and GPU: measured with Gemma 4 E2B, an explicit
  `Greedy` conversation works on CPU and GPU, repeats the same text, and `UNIMPLEMENTED: Sampler type: 3` did not occur (the 0.16 quirk).
* The XNNPack weight cache written by 0.19.1 is rebuilt once on the first CPU load (`Cache header magic value is incorrect ... Cache needs to
  be built again`, logged as ERROR, harmless).
* The Gemma 4 E2B file on Hugging Face was re-published on 2026-12-14 (2,481,831,936 bytes, sha256 3bbd6af6...; the maintainer's local file is
  2,588,147,712 bytes). The fork's model tests pass with the new file on Windows, Linux x64 and arm64 (CPU and GPU). `LlmModelCatalog` still says
  2,588,147,712 (display only).

## Native files per RID and collisions

| RID | ONNX Runtime 1.32.0 + WebGPU plugin 0.6.0 | LiteRtLmSharp.runtime 1.6.0-dimq1.1 | collision |
|---|---|---|---|
| win-x64 | `onnxruntime.dll`, `onnxruntime_providers_shared.dll`, `onnxruntime_providers_webgpu.dll`, `dxcompiler.dll` (DXC 1.8.2502.8, no dxil), `D3D12\D3D12Core.dll`, `D3D12\d3d12SDKLayers.dll` (Agility SDK 1.721) | `LiteRtLm.dll` (Dawn static, C API 1.1.0), `dxcompiler.dll` + `dxil.dll` (DXC 1.9.2602.17) | **`dxcompiler.dll`** only |
| linux-x64 / linux-arm64 | `libonnxruntime.so`, `libonnxruntime_providers_shared.so`, `libonnxruntime_providers_webgpu.so` | `libLiteRtLm.so` (exports only `litert_lm_*` plus linker `__start/__stop_*` section symbols) | none |
| osx-arm64 | `libonnxruntime.dylib`, `libonnxruntime_providers_webgpu.dylib` | `libLiteRtLm.dylib` | none |
| android-arm64 | `onnxruntime.aar` (CPU) | `libLiteRtLm.so` | none (no WebGPU plugin on Android) |
| ios-arm64 | `onnxruntime.xcframework` (static) | not shipped in the head | none |

LiteRT-LM ships no `onnxruntime`, no separate Dawn and no `libvulkan`; the ORT plugin ships no `webgpu_dawn`. Both link Dawn statically.

### The DXC problem is bigger than a collision

Both stacks look the compiler up by the plain name `dxcompiler.dll`, so one process uses ONE module for every Dawn in it. Before this upgrade the SDK's
file-version conflict resolution happened to pick LiteRT's newer 1.9.2602.17 pair and the 0.4.0 plugin worked with it. **The 0.6.0 plugin does not**
(its encoder session fails with `Failed to create a WebGPU compute pipeline: DXC compile failed with error ...` and the recognizer falls back to the CPU):

| DXC next to plugin 0.6.0 | result (Nemotron INT4, 6 clips, `--ep webgpu:hp`) |
|---|---|
| 1.8.2502.8 (the plugin's own), with or without a dxil.dll (1.8 or 1.9) | E_INVALIDARG, CPU fallback; the fp32 model and the c112 model fail the same way |
| 1.9.2602.17 pair (LiteRT's), 1.9.2609.5 pair | E_FAIL, CPU fallback |
| no dxcompiler.dll at all | `ShapeInferenceNotRegistered`, CPU fallback |
| **1.10.2611.19 pair** (Microsoft.Direct3D.DXC, same bytes as the GitHub release) | **works**, encoder on the RTX 5070 Ti, RTF 0.110 |

Gemma on the LiteRT GPU backend (Dawn/D3D12) also works with 1.10.2611.19 (translations as with 1.9.2602.17, 20/20 non-empty, p50 about 200 ms).

Rule (`libraries/SpeechLib/msbuild/DxcSingleCopy.targets`, imported by the CLI, the Uno head, WerEval, WebGpuShare, the speaker benches and
Providers): the **Microsoft.Direct3D.DXC 1.10.2611.19** pair is the only `dxcompiler.dll` + `dxil.dll` in the output, copied from the package
explicitly; the plugin's and the LiteRT runtime's copies are removed from the copy-local list before the SDK's conflict resolution, so build and
publish, portable and RID-specific (root folder), give the same files (checked: CLI publish, CLI `-r win-x64`, Uno desktop, WebGpuShare, WerEval).
In the running Uno app one `dxcompiler.dll` 1.10.2611.19 is loaded, next to `LiteRtLm.dll` 1.1.0 and the 1.32.0 plugin. A program without
a WebGPU consumer is unchanged. Raise `SpeechLibDxcVersion` when the plugin or LiteRT-LM asks for a newer compiler. The fork's own package
still ships the 1.9.2602.17 pair (its pin); the application overrides it.

## Measurements

* WER, CV17 250 + 250 clips, INT4: identical before and after (Parakeet en 9.99 %, ru 6.04 %; Nemotron en 22.46 %, ru 15.18 %, same error counts).
* RTF, interleaved before/after (A B A B A B, 3 pairs, `cpu-measure.lock` held; the machine was NOT idle, other agents ran, so absolute RTFs are
  about twice the idle ones): Parakeet en (100 clips) 0.077 0.077 0.060 -> 0.074 0.065 0.067, ratio after/before 0.96; Nemotron en (60 clips)
  0.442 0.416 0.428 -> 0.453 0.421 0.408, ratio 1.00. No slowdown from ORT 1.32.
* WebGPU, one process, 204 s paced (cv_ru_03.wav twice), Nemotron encoder + Gemma 4 E2B on the LiteRT GPU backend: no crash or hang;
  ASR chunk latency p50 47 ms alone, 71 ms with Gemma, RTF 0.998, worst lag 0.16-0.18 s; Gemma 1112 translations, p50 177 ms (alone 177 ms), 0 empty.
* The same with the diarizer and the speaker embedder (WebGpuScheduler serial): ASR lag 0.57 s worst, Gemma 944 translations p50 197 ms.
* `WebGpuShare` serial asr+diar+embed, 5 unpaced runs + 2 paced runs of 204 s: 7 of 7 exit 0, no stale crash marker, no hang.
