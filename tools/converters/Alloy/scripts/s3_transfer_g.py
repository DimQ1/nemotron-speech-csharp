"""Transfer test with the GigaAM decoder as anchor: feed it only zhat_P = A_P [h_P context] (z_G of the raw head, 2 G frames per P frame).
usage: s3_transfer_g.py <ctx> <lam,...> [limit]    env: CALLANGS, DEVLANGS, GTAG (G0|G640), CAL_LIMIT"""
import sys, os, time, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

ctx, lams = int(sys.argv[1]), [float(x) for x in sys.argv[2].split(",")]
limit = int(sys.argv[3]) if len(sys.argv) > 3 else None
gtag = os.environ.get("GTAG", "G0")
G = GigaAM(10)

def pair(z):  # [T40, 320] -> [ceil(T40/2), 640]
    if len(z) % 2: z = np.concatenate([z, z[-1:]], 0)
    return z.reshape(-1, 640)

def grid(which, lang):
    hp, hg = acts.Acts(which, lang, "P"), acts.Acts(which, lang, gtag)
    X, Z, T40 = [], [], []
    for i in range(len(hp)):
        z = pair(G.to_z(hg.clip(i)))
        x = fuse.stack_context(hp.clip(i), ctx, ratio=1)
        T = min(len(z), len(x))
        X.append(x[:T]); Z.append(z[:T]); T40.append(len(hg.clip(i)))
    return hp.names, X, Z, T40

trX, trZ = [], []
for lang in os.environ.get("CALLANGS", "ru,en").split(","):
    _, X, Z, _ = grid("cal", lang)
    lim = int(os.environ.get("CAL_LIMIT", "0")) or None
    trX += X[:lim]; trZ += Z[:lim]
acc = fuse.CovAccumulator(trX[0].shape[1], 640)
for x, z in zip(trX, trZ):
    acc.update(x, z)
print("cal clips", len(trX), "frames", acc.n, flush=True)
devs = {lang: grid("dev", lang) for lang in os.environ.get("DEVLANGS", "ru,en").split(",")}
for lam in lams:
    a, b, ev = fuse.ridge(acc, lam)
    res = {"ctx": ctx, "lam": lam, "gtag": gtag, "cal_explained": round(ev, 4)}
    for lang, (names, X, Z, T40) in devs.items():
        refs = [load_clip("dev", lang, n).ref for n in names][:limit]
        hyp, num, den = [], 0.0, 0.0
        for i, (x, z) in enumerate(zip(X, Z)):
            if limit and i >= limit: break
            zh = x @ a.T + b
            num += ((zh - z) ** 2).sum(); den += ((z - z.mean(0)) ** 2).sum()
            z40 = zh.reshape(-1, 320)[:T40[i]]
            hyp.append(G.decode(G.h_from_z(z40)))
        res[lang] = {"wer_zhatP_in_Gdecoder": wer(refs, hyp)[0], "dev_explained": 1 - num / den}
    print(json.dumps(res), flush=True)
