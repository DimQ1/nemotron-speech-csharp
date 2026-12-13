"""Stitch test: replace / blend the Parakeet layer-L output with the linear estimate from GigaAM stage-1 layer l, run the P upper layers + decoder.
usage: s2_stitch.py <L> <l> <ctx> <lam> <alphas e.g. 0,0.5,1> [limit]     alpha = weight of the Parakeet's own layer-L output (1 = plain Parakeet)"""
import sys, os, json, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
import onnxruntime as ort
from alloy.common import *
from alloy import acts, fuse, onnxsurgery as osg
from alloy.parakeet import Parakeet

L, l, ctx, lam = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), float(sys.argv[4])
alphas = [float(a) for a in sys.argv[5].split(",")]
limit = int(sys.argv[6]) if len(sys.argv) > 6 else None
PSRC = r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"
dst = os.path.join(WORK, "out", f"p_ovr{L}")
f = os.path.join(dst, "encoder-model.onnx")
if not os.path.exists(f):
    osg.add_taps_and_override(os.path.join(PSRC, "encoder-model.onnx"), f, [], override_layer=L)
    osg.link_external(PSRC, dst, ["encoder-model.onnx.data"])
o = ort.SessionOptions(); o.intra_op_num_threads = 6; o.log_severity_level = 3
sess = ort.InferenceSession(f, o, providers=["CPUExecutionProvider"])
P = Parakeet(PSRC, threads=2, load_encoder=False)

def pairs(which, lang, lim=None):
    ax, az = acts.Acts(which, lang, f"GS{l}"), acts.Acts(which, lang, f"P{L}")
    for i in range(len(ax) if not lim else min(lim, len(ax))):
        x = fuse.stack_context(ax.clip(i), ctx, ratio=1); z = az.clip(i)
        if len(x) < len(z): x = np.concatenate([x, np.repeat(x[-1:], len(z) - len(x), 0)])
        yield ax.names[i], x[:len(z)], z

acc = fuse.CovAccumulator(1024 * (2 * ctx + 1), 1024)
for lang in ("ru", "en"):
    for _, x, z in pairs("cal", lang):
        acc.update(x, z)
a, b, ev = fuse.ridge(acc, lam)
print("cal explained", round(ev, 3), flush=True)
res = {"L": L, "l": l, "ctx": ctx, "lam": lam, "cal_explained": round(ev, 3)}
for lang in ("ru", "en"):
    names, refs, zs, xs = [], [], [], []
    for n, x, z in pairs("dev", lang, limit):
        names.append(n); xs.append(x); zs.append(z)
    refs = [load_clip("dev", lang, n).ref for n in names]
    wavs = [load_clip("dev", lang, n).wav for n in names]
    for alpha in alphas:
        hyp = []
        for n, w, x, z in zip(names, wavs, xs, zs):
            feats, fl = P.features(w)
            zh = x @ a.T + b
            ovr = (alpha * z + (1 - alpha) * zh).astype(np.float32)
            Tn = ovr.shape[0]
            out = sess.run(["outputs"], {"audio_signal": feats, "length": fl, "ovr": ovr[None]})[0][0].T
            hyp.append(P.decode(out))
        res[f"{lang}_alpha{alpha}"] = round(wer(refs, hyp)[0], 2)
    print(json.dumps(res), flush=True)
