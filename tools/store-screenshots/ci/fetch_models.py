"""The models of the pictures, in the app's own folder layout (ModelStorageLayout), and the Piper voices of the meetings.

    python fetch_models.py <models root> <voices folder> [--no-llm]
"""
import json
import pathlib
import shutil
import sys

from huggingface_hub import hf_hub_download, snapshot_download


def folder(repo, target, subfolder=None, ignore=()):
    target = pathlib.Path(target)
    if (target / ".done").exists():
        return
    staging = target.with_name(target.name + ".partial")
    snapshot_download(repo, local_dir=staging, allow_patterns=[f"{subfolder}/*"] if subfolder else None,
                      ignore_patterns=list(ignore))
    shutil.rmtree(staging / ".cache", ignore_errors=True)
    shutil.rmtree(target, ignore_errors=True)
    shutil.move(staging / subfolder if subfolder else staging, target)
    shutil.rmtree(staging, ignore_errors=True)
    (target / ".done").touch()
    print("fetched", target)


def main():
    root, voices_dir = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
    for d in ("asr", "llm", "diarization"):
        (root / d).mkdir(parents=True, exist_ok=True)
    folder("DimQ1/parakeet-ultra-onnx", root / "asr/parakeet-ultra-onnx-int4-v2", "int4-v2")
    folder("DimQ1/nemotron-3-diarization-onnx", root / "diarization/nemotron-3-diarization-onnx-int8", "int8")
    folder("DimQ1/redimnet2-plus-onnx", root / "diarization/redimnet2-plus-onnx", ignore=("reference/*",))
    if "--no-llm" not in sys.argv and not (root / "llm/gemma-4-E2B-it.litertlm").exists():
        hf_hub_download("litert-community/gemma-4-E2B-it-litert-lm", "gemma-4-E2B-it.litertlm", local_dir=root / "llm")
        shutil.rmtree(root / "llm/.cache", ignore_errors=True)

    voices_dir.mkdir(parents=True, exist_ok=True)
    names = json.loads((pathlib.Path(__file__).parent / "meetings.json").read_text(encoding="utf-8"))["voices"].values()
    for name in names:
        language, speaker, quality = name.split("-")
        base = f"{language.split('_')[0]}/{language}/{speaker}/{quality}/{name}.onnx"
        for path in (base, base + ".json"):
            target = voices_dir / pathlib.Path(path).name
            if not target.exists():
                shutil.copy(hf_hub_download("rhasspy/piper-voices", path), target)


if __name__ == "__main__":
    main()
