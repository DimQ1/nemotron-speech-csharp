# Model Converters

Each subdirectory is an independent converter that can be copied or developed
separately from the applications and shared libraries.

- [NemotronAsr](NemotronAsr/README.md) - NeMo to ONNX export and quantization
  recipes for Nemotron ASR.
- [ReDimNet2](ReDimNet2/export.py) - ReDimNet2 and ReDimNet2+ speaker embeddings to one
  ONNX file with the front end inside (waveform in, unit vector out);
  [optimize.py](ReDimNet2/optimize.py) makes the small, fast INT8 file the app uses.
- [Qwen3Asr](Qwen3Asr/README.md) - Qwen3-ASR ONNX decoder INT4 RTN packaging,
  parameter reporting, and hybrid FP32-encoder/INT4-decoder deployment.
