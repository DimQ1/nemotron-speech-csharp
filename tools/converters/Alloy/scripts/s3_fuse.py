"""Stage 3 item 3: inverse-covariance fusion of the available sensors in the Parakeet Z space, decoded by the Parakeet decoder (DEV WER).
usage: s3_fuse.py <sensors e.g. P,G,N> <ctxP,ctxG,ctxN> <lam> <iters> [limit]    env: GTAG (G0|G640), SET (dev|test), CAL_LIMIT"""
import sys, os, json, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, fuse
from alloy.parakeet import Parakeet

sensors = sys.argv[1].split(",")
ctxs = dict(zip(sensors, [int(x) for x in sys.argv[2].split(",")]))
lam, iters = float(sys.argv[3]), int(sys.argv[4])
limit = int(sys.argv[5]) if len(sys.argv) > 5 else None
gtag, which = os.environ.get("GTAG", "G0"), os.environ.get("SET", "dev")
tags = {"P": "P", "G": gtag, "N": "N112"}
ratio = {"P": 1, "G": 2, "N": 1}
P = Parakeet(r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32", threads=4)

def grid(split, lang, lim=None):
    A = {s: acts.Acts(split, lang, tags[s]) for s in sensors}
    n = len(A["P"]) if "P" in A else len(next(iter(A.values())))
    n = min(n, lim) if lim else n
    xs = {s: [] for s in sensors}; zs = []
    for i in range(n):
        z = P.to_z(A["P"].clip(i)) if "P" in A else None
        feats = {s: fuse.stack_context(A[s].clip(i), ctxs[s], ratio=ratio[s]).astype(np.float32) for s in sensors}
        T = min([len(z)] + [len(f) for f in feats.values()])
        zs.append(z[:T].astype(np.float32))
        for s in sensors: xs[s].append(feats[s][:T])
    return A["P"].names[:n], xs, zs

t0 = time.time()
calL = int(os.environ.get("CAL_LIMIT", "0")) or None
X = {s: [] for s in sensors}; Zt = []
for lang in ("ru", "en"):
    _, xs, zs = grid("cal", lang, calL)
    for s in sensors: X[s] += xs[s]
    Zt += zs
print("cal frames", sum(len(z) for z in Zt), round(time.time() - t0), "s", flush=True)
fit = fuse.fit_fusion([X[s] for s in sensors], Zt, lam=lam, iters=iters)
del X
res = {"sensors": sensors, "ctx": ctxs, "lam": lam, "iters": iters, "gtag": gtag, "explained_cal": [round(e, 3) for e in fit.explained],
       "neg_share": [round(n, 3) for n in fit.neg_share], "weight_trace_share": [round(float(np.trace(w)) / 640, 3) for w in fit.weights]}
for lang in ("ru", "en"):
    names, xs, zs = grid(which, lang, limit)
    refs = [load_clip(which, lang, n).ref for n in names]
    hyp, hyp_single = [], {s: [] for s in sensors}
    for i in range(len(names)):
        zf = fuse.apply_fusion(fit, [xs[s][i] for s in sensors])
        hyp.append(P.decode(P.h_from_z(zf)))
    res[lang] = {"wer_fused": round(wer(refs, hyp)[0], 2), "n": len(names)}
    # reference: the Parakeet decoder on its own z (identity) = single-model P in offline mode
    res[lang]["wer_P_own"] = round(wer(refs, [P.decode(P.h_from_z(zs_)) for zs_ in zs])[0], 2)
print(json.dumps(res), flush=True)
