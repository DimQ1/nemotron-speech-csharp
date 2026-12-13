"""Stage 0.7 quick look: cosine of named tensors between Parakeet (P) and Nemotron (N) encoders, plus v3 vs Ultra as control."""
import sys, onnx, numpy as np
from onnx import numpy_helper
M = r"E:/Learn/nemotron-speech-csharp/models/asr/"
def load(p, prefix):
    m = onnx.load(p, load_external_data=True)
    d = {}
    for i in m.graph.initializer:
        if i.name.startswith(prefix + "layers.") and ("pointwise" in i.name or "norm_" in i.name or "pos_bias" in i.name):
            d[i.name[len(prefix):]] = numpy_helper.to_array(i).astype(np.float64)
    return d
P = load(M + "parakeet-tdt-0.6b-v3-onnx-fp32/encoder-model.onnx", "")
U = load(r"E:/Learn/nemotron-speech-csharp/work/parakeet-ultra/out/parakeet-ultra-onnx-fp32/encoder-model.onnx", "")
N = load(M + "nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu/encoder.onnx", "enc.")
def cos(a, b):
    a, b = a.ravel(), b.ravel()
    return float(a @ b / (np.linalg.norm(a) * np.linalg.norm(b) + 1e-30))
def rel(a, b): return float(np.linalg.norm(a - b) / (np.linalg.norm(a) + 1e-30))
import re, collections
for name, A, B in (("v3 vs Ultra", P, U), ("v3 vs Nemotron", P, N)):
    agg = collections.defaultdict(list)
    for k in A:
        if k in B and A[k].shape == B[k].shape:
            agg[re.sub(r"layers\.\d+\.", "layers.N.", k)].append((cos(A[k], B[k]), rel(A[k], B[k])))
    print("==", name)
    for k, v in sorted(agg.items()):
        c = [x[0] for x in v]; r = [x[1] for x in v]
        print(f"{k:50s} n={len(v):2d} cos min/mean {min(c):.3f}/{np.mean(c):.3f}  rel mean {np.mean(r):.3f}")
    if name.endswith("Nemotron"):
        for L in (0, 6, 12, 18, 23):
            k = f"layers.{L}.conv.pointwise_conv1.weight"
            print("L", L, "pw1 cos", round(cos(A[k], B[k]), 4))
