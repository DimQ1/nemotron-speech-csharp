# Docs Index

Quick navigation for the most important project documents.

## Start here

- Project overview: [README.md](README.md)
- The VoiceType app, fact sheet for people and AI assistants (features, platforms, models, privacy, MCP, FAQ): [docs/voicetype.md](docs/voicetype.md); short machine-readable entry point: [llms.txt](llms.txt)
- Agent/dev workflow notes: [AGENTS.md](AGENTS.md)
- Documentation map: [docs/README.md](docs/README.md)
- CI/CD (workflows, tests in CI, releases, Android signing, open decisions): [docs/ci.md](docs/ci.md)

## Store publishing

- Store release runbook of the Uno app (replaces VoiceType.WinUI under the same identity): [docs/store/uno-store-release.md](docs/store/uno-store-release.md)
- Store MSIX build script: [apps/VoiceType.Uno/src/VoiceType.Uno/build-store-msix.ps1](apps/VoiceType.Uno/src/VoiceType.Uno/build-store-msix.ps1)
- Store CSV imports (all): [docs/store/imports](docs/store/imports)
- EN/RU full import template: [docs/store/imports/listingData-store-import-v1.1.29-en-ru-full-template.csv](docs/store/imports/listingData-store-import-v1.1.29-en-ru-full-template.csv)
- EN/RU compact import template: [docs/store/imports/listingData-store-import-v1.1.29-en-ru.csv](docs/store/imports/listingData-store-import-v1.1.29-en-ru.csv)
- Multilang import template: [docs/store/imports/listingData-store-import-v1.1.29-multilang.csv](docs/store/imports/listingData-store-import-v1.1.29-multilang.csv)
- Certification artifacts: [docs/store/certification](docs/store/certification)

## Uno app

- App README (status, heads, build and run): [apps/VoiceType.Uno/README.md](apps/VoiceType.Uno/README.md)
- The former VoiceType.WinUI app was removed; the Uno app replaced it, also in the Microsoft Store.

## Research and plans

- ASR timestamp analysis: [docs/research/asr/nemotron-3.5-asr-timestamps-analysis.md](docs/research/asr/nemotron-3.5-asr-timestamps-analysis.md)
- ONNX Runtime GenAI idea backlog (recipes for the plain-ORT recognizers): [docs/research/onnxruntime-genai-ideas.md](docs/research/onnxruntime-genai-ideas.md)
- Nemotron on plain ONNX Runtime, limitations and next candidates: [docs/research/nemotron-pure-ort-followups.md](docs/research/nemotron-pure-ort-followups.md)
- Nemotron on WebGPU or CPU, provider policy and measurements: [docs/research/nemotron-webgpu.md](docs/research/nemotron-webgpu.md)
- Nemotron golden oracle (recorded from GenAI 0.16.0): harness and regeneration in [tools/nemotron-golden/README.md](tools/nemotron-golden/README.md), data in `libraries/SpeechLib/tests/SpeechLib.Nemotron.Tests/Data/golden-full`
- ONNX opset analysis: [docs/research/onnx/opset24-analysis.md](docs/research/onnx/opset24-analysis.md)
- ONNX conversion notes: [docs/research/onnx/opset24-conversion.md](docs/research/onnx/opset24-conversion.md)
