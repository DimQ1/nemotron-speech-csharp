"""Shapes of the G encoder ONNX at the stitch point, and agreement with PyTorch."""
import sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, onnx, onnxruntime as ort
from onnx import helper, TensorProto
from alloy.common import *
from alloy import acts

src = r"E:\Learn\nemotron-speech-csharp\work\alloy\out\g_onnx_full\v4_rnnt_encoder.onnx"
tap = "/encoders.1/layers.10/norm/Mul_2_output_0"
m = onnx.load(src)
m.graph.output.append(helper.make_tensor_value_info(tap, TensorProto.FLOAT, None))
o = ort.SessionOptions(); o.intra_op_num_threads = 8
s = ort.InferenceSession(m.SerializeToString(), o, providers=["CPUExecutionProvider"])
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.gigaam import GigaAM
G = GigaAM(8)
import torch
c = load_clip("dev", "ru", clip_names("dev", "ru")[0])
x = torch.from_numpy(c.wav)[None]
with torch.inference_mode():
    feats, flen = G.model.preprocessor(x, torch.tensor([x.shape[1]]))
print("mel", feats.shape, flen)
r = s.run(None, {"audio_signal": feats.numpy(), "length": flen.numpy()})
print([a.shape for a in r], r[0])
ho, tp = r[1], r[2]
print("head_outputs", ho.shape, "tap", tp.shape)
ref = acts.Acts("dev", "ru", "GS10").clip(0)
t2 = tp.reshape(-1, tp.shape[-1]) if tp.ndim == 3 else tp
print("ref", ref.shape, "tap2", t2.shape, "maxdiff", float(np.abs(t2[:len(ref)] - ref[:len(t2)]).max()))
h = G.encode(c.wav)
print("torch enc", h.shape)
raw_idx = [k for k in G.heads].index("raw") if isinstance(G.heads, dict) or hasattr(G.heads, "keys") else None
print("heads order", list(G.heads.keys()) if hasattr(G.heads, "keys") else G.heads)
z_raw = G.to_z(h, "raw"); z_e2e = G.to_z(h, "e2e")
for i in (0, 1):
    print("head", i, "vs raw", float(np.abs(ho[i, 0] - z_raw).max()), "vs e2e", float(np.abs(ho[i, 0] - z_e2e).max()))
