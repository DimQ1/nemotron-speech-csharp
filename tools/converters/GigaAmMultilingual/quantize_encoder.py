"""Weight-only quantisation of a GigaAM-Multilingual-v2 encoder (MatMul -> MatMulNBits): a folder of export_window.py
(encoder-model.onnx) or of export_streaming.py (encoder_step.onnx).

usage: quantize_encoder.py <fp32 folder> <out folder> [--bits 4|8] [--block 32] [--asym] [--acc 0|1|2|3|4]
                           [--algo default|k_quant] [--keep PATTERN ...] [--attn-bits N] [--ffn-bits N]

All 236 big weights of the encoder are plain MatMul nodes (the 1x1 convs of the frontend are 0.4 MB and stay FP32, the
depthwise convs are not MatMuls), so no pointwise rewrite is needed (unlike the FastConformer encoders, see
tools/converters/EncoderRepack). The decoder / joint graphs (small) are copied unchanged.

--ffn-bits / --attn-bits quantise feed-forward and attention projections with their own bit width (mixed precision):
first the nodes named *feed_forward*, then everything else.
--keep PATTERN : MatMul nodes whose name contains PATTERN stay FP32 (for example the final fusion or frontend).
"""
import argparse
import json
import os
import shutil

import onnx
from onnxruntime.quantization.matmul_nbits_quantizer import (
    DefaultWeightOnlyQuantConfig,
    KQuantWeightOnlyQuantConfig,
    MatMulNBitsQuantizer,
)

ap = argparse.ArgumentParser()
ap.add_argument("src")
ap.add_argument("dst")
ap.add_argument("--bits", type=int, default=4)
ap.add_argument("--block", type=int, default=32)
ap.add_argument("--asym", action="store_true")
ap.add_argument("--acc", type=int, default=0, help="accuracy_level (4 = int8 activations); 0 = not set")
ap.add_argument("--algo", default="default", choices=["default", "k_quant"])
ap.add_argument("--keep", nargs="*", default=[])
ap.add_argument("--ffn-bits", type=int, default=0)
ap.add_argument("--ffn-block", type=int, default=0)
ap.add_argument("--precision-label", default="")
a = ap.parse_args()

os.makedirs(a.dst, exist_ok=True)
encoder = next(f for f in ("encoder-model.onnx", "encoder_step.onnx") if os.path.exists(os.path.join(a.src, f)))
model = onnx.load(os.path.join(a.src, encoder), load_external_data=True)
names = [n.name for n in model.graph.node if n.op_type == "MatMul"]
keep = [n for n in names if any(p in n for p in a.keep)]


def run(m, bits, block, exclude):
    if a.algo == "k_quant":
        cfg = KQuantWeightOnlyQuantConfig(block_size=block, bits=bits) if bits == 4 else DefaultWeightOnlyQuantConfig(
            block_size=block, is_symmetric=not a.asym, bits=bits, accuracy_level=a.acc or None)
        q = MatMulNBitsQuantizer(m, nodes_to_exclude=exclude, algo_config=cfg, accuracy_level=a.acc or None)
    else:
        q = MatMulNBitsQuantizer(m, block_size=block, is_symmetric=not a.asym, bits=bits, nodes_to_exclude=exclude,
                                 accuracy_level=a.acc or None)
    q.process()
    return q.model.model


if a.ffn_bits:
    ffn = [n for n in names if "feed_forward" in n]
    others = [n for n in names if "feed_forward" not in n]
    model = run(model, a.ffn_bits, a.ffn_block or a.block, keep + others)
    model = run(model, a.bits, a.block, keep + ffn)
else:
    model = run(model, a.bits, a.block, keep)

out = os.path.join(a.dst, encoder)
for f in (out, out + ".data"):
    if os.path.exists(f):
        os.remove(f)
onnx.save_model(model, out, save_as_external_data=True, all_tensors_to_one_file=True,
                location=encoder + ".data", size_threshold=1024)
size = os.path.getsize(out) + (os.path.getsize(out + ".data") if os.path.exists(out + ".data") else 0)
print("encoder", round(size / 1e6), "MB")

for f in os.listdir(a.src):
    if f.startswith(encoder):
        continue
    s = os.path.join(a.src, f)
    if os.path.isfile(s):
        shutil.copyfile(s, os.path.join(a.dst, f))

cfg_path = os.path.join(a.dst, "config.json")
cfg = json.load(open(cfg_path, encoding="utf-8"))
label = a.precision_label or (f"int{a.bits}" + (f"-ffn{a.ffn_bits}" if a.ffn_bits else "")) + f"-b{a.block}"
cfg["precision"] = label
if "encoder" in cfg and os.path.exists(out + ".data"):
    cfg["encoder"]["data"] = encoder + ".data"
cfg["quantization"] = {"bits": a.bits, "block_size": a.block, "symmetric": not a.asym, "accuracy_level": a.acc,
                       "algo": a.algo, "ffn_bits": a.ffn_bits, "kept_float": keep}
json.dump(cfg, open(cfg_path, "w", encoding="utf-8"), indent=2)
