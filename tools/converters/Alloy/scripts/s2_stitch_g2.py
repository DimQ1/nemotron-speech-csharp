"""Stitch test, GigaAM anchor, richer adapter: features from several Parakeet layers (concatenated, +-ctx frames) -> ridge -> GigaAM stage-1
layer l. alpha = weight of GigaAM's own layer-l features (0 = pure adapter output).
usage: s2_stitch_g2.py <L1,L2,..> <l> <ctx> <lam> <alphas> [limit] [langs=ru,en]"""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

Ls = [int(x) for x in sys.argv[1].split(",")]
l, ctx, lam = int(sys.argv[2]), int(sys.argv[3]), float(sys.argv[4])
alphas = [float(a) for a in sys.argv[5].split(",")]
limit = int(sys.argv[6]) if len(sys.argv) > 6 and sys.argv[6] != "0" else None
langs = sys.argv[7].split(",") if len(sys.argv) > 7 else ["ru", "en"]
fit_langs = sys.argv[8].split(",") if len(sys.argv) > 8 else ["ru", "en"]    # languages the adapter is fitted on
G = GigaAM(int(os.environ.get("NT", "10")))
stack = G.model.encoder.encoder.encoders[1]
state = {"ovr": None}
def hook(m, i, o):
    if state["ovr"] is None: return None
    t = state["ovr"]; T = o.shape[1]
    if t.shape[1] < T: t = torch.cat([t, t[:, -1:].repeat(1, T - t.shape[1], 1)], 1)
    return t[:, :T]
stack.layers[l].register_forward_hook(hook)

def feats(which, lang, i, store):
    return np.concatenate([fuse.stack_context(s.clip(i), ctx, ratio=1) for s in store], 1)

def pairs(which, lang, lim=None):
    aps = [acts.Acts(which, lang, f"P{L}") for L in Ls]; ag = acts.Acts(which, lang, f"GS{l}")
    for i in range(len(ag) if not lim else min(lim, len(ag))):
        x = feats(which, lang, i, aps); z = ag.clip(i); T = min(len(x), len(z))
        yield ag.names[i], x[:T], z[:T], x, z

D = 1024 * (2 * ctx + 1) * len(Ls)
acc = fuse.CovAccumulator(D, 1024)
for lang in fit_langs:
    for _, x, z, _, _ in pairs("cal", lang): acc.update(x, z)
a, b, ev = fuse.ridge(acc, lam)
res = {"P_layers": Ls, "G_s1_layer": l, "ctx": ctx, "lam": lam, "cal_explained": round(ev, 3)}
print(res, flush=True)
for lang in langs:
    names, hyps = [], {al: [] for al in alphas}
    ex = []
    for n, x, z, xf, zf in pairs("dev", lang, limit):
        c = load_clip("dev", lang, n); names.append(n)
        zh = xf @ a.T + b
        if len(zh) < len(zf): zh = np.concatenate([zh, np.repeat(zh[-1:], len(zf) - len(zh), 0)])
        zh = zh[:len(zf)]
        ex.append(1 - ((zf - zh) ** 2).sum() / ((zf - zf.mean(0)) ** 2).sum())
        for al in alphas:
            state["ovr"] = torch.from_numpy((al * zf + (1 - al) * zh).astype(np.float32))[None] if al < 1 else None
            hyps[al].append(G.decode(G.encode(c.wav), "raw"))
    refs = [load_clip("dev", lang, n).ref for n in names]
    res[f"{lang}_dev_explained"] = round(float(np.mean(ex)), 3)
    for al in alphas: res[f"{lang}_alpha{al}"] = round(wer(refs, hyps[al])[0], 2)
    print(json.dumps(res), flush=True)
