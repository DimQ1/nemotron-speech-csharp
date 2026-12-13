"""Window-faithful activation taps for the adapter fit: P layer L and G stage-1 layer l of every committed frame, computed the way the streaming recognizer computes them
(a window of `left` seconds of left context + `right` seconds of right context, step 0.32 s; both models see the SAME windows, 80 ms alignment grid), instead of one
full-attention pass over the whole clip. Saved to the activation store under the tags P<L>W and GS<l>W.
usage: extract_win.py <cal|cal2> <lang> <limit> [L=19] [l=10] [left=5] [right=1]"""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, onnxruntime as ort
from alloy.common import *
from alloy import acts, onnxsurgery as osg
from alloy.parakeet import Parakeet
from alloy.windows import windowed_encode
from alloy.gigaam import GigaAM

which, lang, limit = sys.argv[1], sys.argv[2], int(sys.argv[3])
L = int(sys.argv[4]) if len(sys.argv) > 4 else 19
l = int(sys.argv[5]) if len(sys.argv) > 5 else 10
left = float(sys.argv[6]) if len(sys.argv) > 6 else 5.0
right = float(sys.argv[7]) if len(sys.argv) > 7 else 1.0
nt = int(os.environ.get("NT", "10"))
PSRC = r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"
f = os.path.join(WORK, "out", "p_taps", "encoder-model.onnx")
o = ort.SessionOptions(); o.intra_op_num_threads = nt; o.log_severity_level = 3
sess = ort.InferenceSession(f, o, providers=["CPUExecutionProvider"])
P = Parakeet(PSRC, threads=2, load_encoder=False)
G = GigaAM(nt)
cap = {}
G.model.encoder.encoder.encoders[1].layers[l].register_forward_hook(
    lambda m, i, out: cap.__setitem__("g", (out[0] if isinstance(out, tuple) else out)[0].detach().numpy().copy()))
tname = osg.layer_tensor(L)

def p_tap(w):
    feats, fl = P.features(w)
    return sess.run([tname], {"audio_signal": feats, "length": fl})[0][0]

def g_tap(w):
    G.encode(w, None)
    return cap["g"]

names = clip_names(which, lang, limit)
pm, gm = [], []
t0 = time.time()
for k, n in enumerate(names):
    w = load_clip(which, lang, n).wav
    pm.append(windowed_encode(p_tap, w, 1280, left=left, right=right))
    gm.append(windowed_encode(g_tap, w, 1280, left=left, right=right))
    if k % 50 == 0: print(k, round(time.time() - t0), "s", flush=True)
acts.save(which, lang, f"P{L}W", names, pm)
acts.save(which, lang, f"GS{l}W", names, gm)
print("saved", which, lang, len(names), round(time.time() - t0), "s")
