"""Export GigaAM-Multilingual-v2 as a cache-aware streaming ONNX model folder (fp32).

    python -I export_streaming.py --dl <download folder> --out <output folder>

Writes ``encoder_step.onnx`` (+ external data), ``decoder_<head>.onnx``, ``joint_<head>.onnx`` for the e2e and raw heads,
``vocab_<head>.txt`` (one piece per line, line = id; the blank is the last id) and ``config.json`` (the manifest the C# recognizer
reads). See README.md for the graph interface.
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
import warnings
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import numpy as np
import onnx
import torch

from gigaam_step import LEFT_CONTEXT, DecoderStep, JointStep, StepEncoder
from upstream import load_model

HEADS = ("e2e", "raw")


def export(module, name, out, inputs, input_names, output_names, dynamic_axes, opset=17):
    path = out / f"{name}.onnx"
    with torch.no_grad(), warnings.catch_warnings():
        warnings.simplefilter("ignore")
        torch.onnx.export(module, inputs, str(path), input_names=input_names, output_names=output_names,
                          dynamic_axes=dynamic_axes, opset_version=opset, dynamo=False, do_constant_folding=True)
    return path


def consolidate(tmp_path: Path, final_path: Path):
    """Re-save with a single external data file next to the graph (the exporter may scatter one file per tensor)."""
    model = onnx.load(str(tmp_path), load_external_data=True)
    onnx.save_model(model, str(final_path), save_as_external_data=True, all_tensors_to_one_file=True,
                    location=final_path.name + ".data", size_threshold=1024)


def write_vocab(dl: Path, out: Path, head: str, model_path: str, classes: int):
    import sentencepiece as spm
    sp = spm.SentencePieceProcessor()
    sp.load(str(dl / Path(model_path).name))
    assert len(sp) == classes - 1, (len(sp), classes)
    lines = [sp.id_to_piece(i) for i in range(len(sp))]
    (out / f"vocab_{head}.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dl", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--chunk", type=int, default=4, help="example chunk (frames) used for tracing; the graph accepts 4, 8 and 16")
    ap.add_argument("--no-encoder", action="store_true")
    args = ap.parse_args()
    dl, out = Path(args.dl), Path(args.out)
    out.mkdir(parents=True, exist_ok=True)

    mg, model, _ = load_model(dl)
    cfg = model.cfg
    step = StepEncoder(model, HEADS).eval()
    in_names = ["mel", "mel_len", "cache_valid", "language_vector", *step.cache_names]
    out_names = [f"enc_{h}" for h in HEADS] + ["encoded_len"] + [f"next_{n}" for n in step.cache_names]
    mel_frames = 4 * args.chunk
    inputs = (torch.randn(1, mel_frames, 64) * 2 - 8, torch.tensor([mel_frames]), torch.tensor([0]),
              torch.eye(32)[:1], *step.zero_caches())
    axes = {"mel": {1: "mel_frames"}}
    for h in HEADS:
        axes[f"enc_{h}"] = {1: "frames"}

    if not args.no_encoder:
        tmp = out / "_tmp"
        tmp.mkdir(exist_ok=True)
        path = export(step, "encoder_step", tmp, inputs, in_names, out_names, axes)
        consolidate(path, out / "encoder_step.onnx")
        shutil.rmtree(tmp)
        print("encoder:", sum(f.stat().st_size for f in out.glob("encoder_step.onnx*")) / 1e6, "MB")

    hidden = int(cfg.heads.e2e.decoder.pred_hidden)
    for h in HEADS:
        head = model.heads[h]
        classes = int(cfg.heads[h].decoder.num_classes)
        dec = DecoderStep(head).eval()
        export(dec, f"decoder_{h}", out, (torch.tensor([[classes - 1]]), torch.zeros(1, 1, hidden), torch.zeros(1, 1, hidden)),
               ["token", "h", "c"], ["pred", "next_h", "next_c"], {})
        joint = JointStep(head).eval()
        export(joint, f"joint_{h}", out, (torch.randn(1, 4, hidden), torch.randn(1, 1, hidden)),
               ["enc", "pred"], ["logits"], {"enc": {1: "frames"}, "logits": {1: "frames"}})
        write_vocab(dl, out, h, cfg.decodings[h].model_path, classes)

    manifest = {
        "model_type": "gigaam-multilingual-streaming",
        "format_version": 1,
        "source": "ai-sage/GigaAM-Multilingual-v2",
        "license": "MIT",
        "sample_rate": 16000,
        "num_mels": 64,
        "n_fft": 320,
        "win_length": 320,
        "hop_length": 160,
        "mel_scale": "htk",
        "subsampling_factor": 4,
        "frame_ms": 40,
        "left_context_frames": LEFT_CONTEXT,
        "future_context_ms": [160, 320, 640],
        "chunk_frames": [4, 8, 16],
        "streaming_defaults": {"future_context_ms": 640},
        "encoder": {
            "file": "encoder_step.onnx", "data": "encoder_step.onnx.data",
            "mel": "mel", "mel_length": "mel_len", "cache_valid": "cache_valid", "language": "language_vector",
            "encoded_length": "encoded_len",
            "caches": [{"name": n, "shape": s} for n, s in zip(step.cache_names, step.cache_shapes)],
        },
        "language": {
            "slots": 32,
            "auto": 0,
            "languages": list(cfg.language_conditioning.languages),
            "aliases": {"kz": "kk"},
        },
        "heads": {
            h: {
                "decoder": f"decoder_{h}.onnx", "joint": f"joint_{h}.onnx", "vocab": f"vocab_{h}.txt",
                "classes": int(cfg.heads[h].decoder.num_classes), "blank_id": int(cfg.heads[h].decoder.num_classes) - 1,
                "max_symbols_per_step": int(cfg.decodings[h].max_symbols_per_step),
                "pred_hidden": hidden, "enc_output": f"enc_{h}",
            }
            for h in HEADS
        },
        "default_head": "e2e",
    }
    (out / "config.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    shutil.copyfile(dl / "LICENSE", out / "LICENSE")
    print("done", out)


if __name__ == "__main__":
    main()
