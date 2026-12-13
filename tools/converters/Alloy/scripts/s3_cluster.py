"""Transfer test with condition clusters (piecewise-linear map): zhat_G -> Z_P, K-means on the global estimate, one ridge per cluster.
usage: s3_cluster.py <ctx> <lam> <K,...> [limit]     env: GTAG, SCALE=1 (restore the variance of Z per direction)"""
import sys, os, json, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, fuse
from alloy.parakeet import Parakeet

ctx, lam, Ks = int(sys.argv[1]), float(sys.argv[2]), [int(k) for k in sys.argv[3].split(",")]
limit = int(sys.argv[4]) if len(sys.argv) > 4 else None
gtag = os.environ.get("GTAG", "G0")
P = Parakeet(r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32", threads=4)

def grid(which, lang, lim=None):
    hp, hg = acts.Acts(which, lang, "P"), acts.Acts(which, lang, gtag)
    X, Z = [], []
    for i in range(len(hp) if not lim else min(lim, len(hp))):
        z = P.to_z(hp.clip(i)); x = fuse.stack_context(hg.clip(i), ctx, ratio=2)
        T = min(len(z), len(x)); X.append(x[:T].astype(np.float32)); Z.append(z[:T].astype(np.float32))
    return hp.names[:len(X)], X, Z

trX, trZ = [], []
for lang in ("ru", "en"):
    _, X, Z = grid("cal", lang); trX += X; trZ += Z
Xa, Za = np.concatenate(trX), np.concatenate(trZ)
acc = fuse.CovAccumulator(Xa.shape[1], 640); acc.update(Xa, Za)
a0, b0, ev0 = fuse.ridge(acc, lam)
Z0 = Xa @ a0.T + b0
print("global cal explained", round(ev0, 4), "frames", len(Xa), flush=True)
devs = {lang: grid("dev", lang, limit) for lang in ("ru", "en")}
for K in Ks:
    if K == 1:
        maps = [(a0, b0)]; centers = None
    else:
        centers = fuse.kmeans(Z0[::3], K, iters=20)
        lab = fuse.assign(Z0, centers)
        maps = []
        for k in range(K):
            m = lab == k
            ak = fuse.CovAccumulator(Xa.shape[1], 640); ak.update(Xa[m], Za[m])
            a, b, _ = fuse.ridge(ak, lam * 3)           # fewer frames per cluster: stronger ridge
            maps.append((a, b))
    res = {"K": K, "ctx": ctx, "lam": lam, "gtag": gtag}
    for lang, (names, X, Z) in devs.items():
        refs = [load_clip("dev", lang, n).ref for n in names]
        hyp, num, den = [], 0.0, 0.0
        for x, z in zip(X, Z):
            z0 = x @ a0.T + b0
            if centers is None:
                zh = z0
            else:
                lab = fuse.assign(z0, centers)
                zh = np.empty_like(z0)
                for k in range(K):
                    m = lab == k
                    if m.any(): zh[m] = x[m] @ maps[k][0].T + maps[k][1]
            num += ((zh - z) ** 2).sum(); den += ((z - z.mean(0)) ** 2).sum()
            hyp.append(P.decode(P.h_from_z(zh)))
        res[lang] = {"wer": round(wer(refs, hyp)[0], 2), "dev_explained": round(1 - num / den, 4)}
    print(json.dumps(res), flush=True)
