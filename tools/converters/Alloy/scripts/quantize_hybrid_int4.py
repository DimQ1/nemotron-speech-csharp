"""INT4 of a hybrid folder with the catalog recipe (onnxruntime MatMulNBitsQuantizer: 4 bits, block 32, symmetric) on the constant-weight
MatMuls of the encoder; convolutions, the language-gate MatMul and the adapter conv stay fp32; the shim decoder/joint (6 MB) is copied.
usage: quantize_hybrid_int4.py <fp32 folder> <out folder> [--part both|trunk|anchor] [--block 32] [--asym]
  --part trunk  = only the Parakeet layers (nodes "p_...") are quantized, the GigaAM part stays fp32 (measured: INT4 of the GigaAM part costs WER)"""
import argparse, os, shutil
import onnx
from onnxruntime.quantization.matmul_nbits_quantizer import MatMulNBitsQuantizer

ap = argparse.ArgumentParser()
ap.add_argument("src"); ap.add_argument("dst")
ap.add_argument("--part", default="both", choices=["both", "trunk", "anchor"])
ap.add_argument("--block", type=int, default=32)
ap.add_argument("--asym", action="store_true")
a = ap.parse_args()
os.makedirs(a.dst, exist_ok=True)
model = onnx.load(os.path.join(a.src, "encoder-model.onnx"), load_external_data=True)
skip_prefix = {"both": (), "trunk": ("g_",), "anchor": ("p_",)}[a.part]
exclude = [n.name for n in model.graph.node if n.name == "h_gate_mm" or n.name.startswith(skip_prefix)] if skip_prefix else ["h_gate_mm"]
q = MatMulNBitsQuantizer(model, block_size=a.block, is_symmetric=not a.asym, bits=4, nodes_to_exclude=exclude)
q.process()
out = q.model.model
print("encoder-model.onnx", round(out.ByteSize() / 1e6), "MB", flush=True)
onnx.save_model(out, os.path.join(a.dst, "encoder-model.onnx"))
for f in ("nemo128.onnx", "decoder_joint-model.onnx", "vocab.txt", "config.json"):
    shutil.copy2(os.path.join(a.src, f), os.path.join(a.dst, f))
print(sorted(os.listdir(a.dst)))
