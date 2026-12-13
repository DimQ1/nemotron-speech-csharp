"""Stage 3 item 2 (transfer test): feed the Parakeet decoder only zhat_G = A_G [h_G context] and measure DEV WER.
usage: s3_transfer.py <gtag G0|G640> <ctx> <lam,...> [limit]"""
import sys, os, time, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, fuse
from alloy.parakeet import Parakeet

gtag, ctx, lams = sys.argv[1], int(sys.argv[2]), [float(x) for x in sys.argv[3].split(",")]
limit = int(sys.argv[4]) if len(sys.argv) > 4 else None
P = Parakeet(r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32", threads=4)

def grid(which, lang):
    hp, hg = acts.Acts(which, lang, "P"), acts.Acts(which, lang, gtag)
    X, Z = [], []
    for i in range(len(hp)):
        z = P.to_z(hp.clip(i))
        x = fuse.stack_context(hg.clip(i), ctx, ratio=2)
        T = min(len(z), len(x))
        X.append(x[:T]); Z.append(z[:T])
    return hp.names, X, Z

t0 = time.time()
accs = {}
trX, trZ = [], []
for lang in os.environ.get("CALLANGS", "ru,en").split(","):
    _, X, Z = grid("cal", lang)
    trX += X; trZ += Z
print("cal clips", len(trX), "frames", sum(len(x) for x in trX), "dim", trX[0].shape[1], round(time.time() - t0), "s", flush=True)
acc = fuse.CovAccumulator(trX[0].shape[1], 640)
for x, z in zip(trX, trZ):
    acc.update(x, z)
devs = {lang: grid("dev", lang) for lang in os.environ.get("DEVLANGS", "ru,en").split(",")}
for lam in lams:
    a, b, ev = fuse.ridge(acc, lam)
    res = {"gtag": gtag, "ctx": ctx, "lam": lam, "cal_explained": round(ev, 4)}
    for lang, (names, X, Z) in devs.items():
        refs = [load_clip("dev", lang, n).ref for n in names][:limit]
        hyp_g, hyp_p = [], []
        ev_d = []
        for i, (x, z) in enumerate(zip(X, Z)):
            if limit and i >= limit: break
            zh = x @ a.T + b
            hyp_g.append(P.decode(P.h_from_z(zh)))
            ev_d.append((((zh - z) ** 2).sum(), ((z - z.mean(0)) ** 2).sum()))
        res[lang] = {"wer_zhatG_in_Pdecoder": wer(refs, hyp_g)[0], "dev_explained": 1 - sum(e[0] for e in ev_d) / sum(e[1] for e in ev_d)}
    print(json.dumps(res), flush=True)
