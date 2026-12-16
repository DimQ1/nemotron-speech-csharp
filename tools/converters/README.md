# Model Converters

Each subdirectory is an independent converter that can be copied or developed
separately from the applications and shared libraries.

- [NemotronAsr](NemotronAsr/README.md) - NeMo to ONNX export and quantization
  recipes for Nemotron ASR.
- [Qwen3Asr](Qwen3Asr/README.md) - Qwen3-ASR ONNX decoder INT4 RTN packaging,
  parameter reporting, and hybrid FP32-encoder/INT4-decoder deployment.
- [NemotronTranscribe](NemotronTranscribe/README.md) - MoE compression probe for
  a large speech-LLM checkpoint: merge/prune headroom, low rank, INT4 block size,
  and where a 30B-A4B transcribe model's bytes actually go.
