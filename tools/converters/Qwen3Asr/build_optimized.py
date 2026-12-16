#!/usr/bin/env python3
"""Build optimized Qwen3-ASR CPU and WebGPU ONNX profiles from original weights."""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
from pathlib import Path


HERE = Path(__file__).resolve().parent
REQUIRED_EXPORTS = ("encoder.onnx", "decoder_init.onnx", "decoder_step.onnx", "embed_tokens.bin")


def run(*command: object) -> None:
    parts = [str(value) for value in command]
    print("+", subprocess.list2cmdline(parts), flush=True)
    subprocess.run(parts, check=True)


def require_exporter(exporter_repo: Path) -> None:
    required = (
        exporter_repo / "export.py",
        exporter_repo / "optimize_graphs.py",
        exporter_repo / "export_encoder_native_fp16.py",
    )
    missing = [str(path) for path in required if not path.exists()]
    if missing:
        raise FileNotFoundError(
            "The original-weight exporter is incomplete: " + ", ".join(missing)
        )


def has_complete_export(path: Path) -> bool:
    return all((path / name).exists() for name in REQUIRED_EXPORTS)


def export_original(
    exporter_repo: Path,
    model: str,
    output: Path,
    opset: int,
    reuse_export: bool,
) -> None:
    if reuse_export and has_complete_export(output):
        print(f"Reusing original-weight export: {output}")
        return

    output.mkdir(parents=True, exist_ok=True)
    run(
        sys.executable,
        exporter_repo / "export.py",
        "--model",
        model,
        "--output",
        output,
        "--opset",
        opset,
        "--dtype",
        "fp32",
    )


def optimize_export(exporter_repo: Path, export_dir: Path, reuse_export: bool) -> None:
    marker = export_dir / "optimized_graphs.json"
    if reuse_export and marker.exists():
        print(f"Reusing optimized graphs: {export_dir}")
        return

    run(
        sys.executable,
        exporter_repo / "optimize_graphs.py",
        "--input",
        export_dir,
    )
    marker.write_text(
        json.dumps(
            {
                "decoder": "SimplifiedLayerNormalization fusion before INT4",
                "encoder": "SkipLayerNormalization and BiasGelu fusion",
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )


def quantize_profile(
    export_dir: Path,
    output: Path,
    profile: str,
    quantize_encoder: bool = False,
    embedding_dtype: str = "float32",
) -> None:
    if output.exists():
        shutil.rmtree(output)
    command = [
        sys.executable,
        HERE / "quantize_int4.py",
        "--input",
        export_dir,
        "--output",
        output,
        "--block-size",
        64,
        "--init-accuracy-level",
        0,
        "--step-accuracy-level",
        4,
        "--profile",
        profile,
        "--embedding-dtype",
        embedding_dtype,
    ]
    if quantize_encoder:
        command.extend(["--quantize-encoder", "--encoder-accuracy-level", 4])
    run(*command)


def write_streaming_manifest(model_dir: Path, block_frames: int) -> None:
    block_seconds = block_frames / 100.0
    run(
        sys.executable,
        HERE / "export_block_streaming.py",
        "--input",
        model_dir,
        "--output",
        model_dir,
        "--block-frames",
        block_frames,
        "--block-seconds",
        block_seconds,
        "--window-seconds",
        max(16.0, block_seconds * 2),
        "--force",
        "--verify-equivalence",
    )


def create_webgpu_encoder(exporter_repo: Path, model: str, output: Path, opset: int) -> None:
    run(
        sys.executable,
        exporter_repo / "export_encoder_native_fp16.py",
        "--model",
        model,
        "--output",
        output / "encoder.int4.onnx",
        "--opset",
        opset,
        "--verify",
    )

    config_path = output / "config.json"
    if config_path.exists():
        config = json.loads(config_path.read_text(encoding="utf-8"))
        config["int4_encoder_storage"] = "native_fp16_webgpu_only"
        config_path.write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Build Qwen3-ASR 1.7B CPU and encoder-WebGPU ONNX INT4 profiles"
    )
    parser.add_argument("--model", default="Qwen/Qwen3-ASR-1.7B")
    parser.add_argument(
        "--exporter-repo",
        type=Path,
        help="Path to a clone of the Qwen3-ASR ONNX exporter.",
    )
    parser.add_argument(
        "--workspace",
        type=Path,
        default=HERE.parents[2] / "build" / "qwen3-asr-1.7b",
        help="Directory for the original export and both optimized profiles.",
    )
    parser.add_argument(
        "--export-dir",
        type=Path,
        help="Existing original export directory; useful after a standalone export.py run.",
    )
    parser.add_argument("--opset", type=int, default=18)
    parser.add_argument("--block-frames", type=int, default=200)
    parser.add_argument(
        "--reuse-export",
        action="store_true",
        help="Reuse a complete and already optimized original-weight export.",
    )
    args = parser.parse_args()

    repository = HERE.parents[2]
    exporter_repo = (
        args.exporter_repo.resolve()
        if args.exporter_repo
        else repository / "work" / "qwen3-asr-onnx"
    )
    workspace = args.workspace.resolve()
    export_dir = args.export_dir.resolve() if args.export_dir else workspace / "original"
    cpu_dir = workspace / "cpu-int4"
    compact_dir = workspace / "cpu-int4-compact"
    webgpu_dir = workspace / "webgpu-int4"

    require_exporter(exporter_repo)
    workspace.mkdir(parents=True, exist_ok=True)

    export_original(exporter_repo, args.model, export_dir, args.opset, args.reuse_export)
    optimize_export(exporter_repo, export_dir, args.reuse_export)

    quantize_profile(export_dir, cpu_dir, "cpu")
    write_streaming_manifest(cpu_dir, args.block_frames)

    quantize_profile(
        export_dir,
        compact_dir,
        "cpu",
        quantize_encoder=True,
        embedding_dtype="float16",
    )
    write_streaming_manifest(compact_dir, args.block_frames)

    quantize_profile(export_dir, webgpu_dir, "webgpu")
    create_webgpu_encoder(exporter_repo, args.model, webgpu_dir, args.opset)
    write_streaming_manifest(webgpu_dir, args.block_frames)

    print(f"CPU profile   : {cpu_dir}")
    print(f"CPU compact   : {compact_dir}")
    print(f"WebGPU profile: {webgpu_dir}")
    print(
        "WebGPU profile policy: encoder on WebGPU, decoder_init and decoder_step on CPU INT4."
    )


if __name__ == "__main__":
    main()
