"""Stitch test, GigaAM anchor: blend the GigaAM stage-1 layer-l output with the linear estimate from the Parakeet layer-L output; the rest of the
GigaAM encoder and its raw-head decoder run unchanged. alpha = weight of GigaAM's own features (1 = plain GigaAM).
usage: s2_stitch_g.py <L> <l> <ctx> <lam> <alphas> [limit] [future_ms]"""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

L, l, ctx, lam = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), float(sys.argv[4])
alphas = [float(a) for a in sys.argv[5].split(",")]
limit = int(sys.argv[6]) if len(sys.argv) > 6 else None
fut = int(sys.argv[7]) if len(sys.argv) > 7 else 0
G = GigaAM(10)
stack = G.model.encoder.encoder.encoders[1]
state = {"ovr": None}
def hook(m, i, o):
    if state["ovr"] is None: return None
    t = state["ovr"]
    T = o.shape[1]
    if t.shape[1] < T: t = torch.cat([t, t[:, -1:].repeat(1, T - t.shape[1], 1)], 1)
    return t[:, :T]
stack.layers[l].register_forward_hook(hook)

def pairs(which, lang, lim=None):
    ap, ag = acts.Acts(which, lang, f"P{L}"), acts.Acts(which, lang, f"GS{l}")
    for i in range(len(ap) if not lim else min(lim, len(ap))):
        x = fuse.stack_context(ap.clip(i), ctx, ratio=1); z = ag.clip(i); T = min(len(x), len(z))
        yield ap.names[i], x[:T], z[:T], x, z

acc = fuse.CovAccumulator(1024 * (2 * ctx + 1), 1024)
for lang in ("ru", "en"):
    for _, x, z, _, _ in pairs("cal", lang): acc.update(x, z)
a, b, ev = fuse.ridge(acc, lam)
res = {"P_layer": L, "G_s1_layer": l, "ctx": ctx, "lam": lam, "future_ms": fut, "cal_explained": round(ev, 3)}
print(res, flush=True)
for lang in ("ru", "en"):
    names, hyps = [], {al: [] for al in alphas}
    for n, x, z, xf, zf in pairs("dev", lang, limit):
        c = load_clip("dev", lang, n); names.append(n)
        for al in alphas:
            zh = xf @ a.T + b
            if len(zh) < len(zf): zh = np.concatenate([zh, np.repeat(zh[-1:], len(zf) - len(zh), 0)])
            zh = zh[:len(zf)]
            state["ovr"] = torch.from_numpy((al * zf + (1 - al) * zh).astype(np.float32))[None] if al < 1 else None
            if al == 1: state["ovr"] = None
            h = G.encode(c.wav, fut or None)
            hyps[al].append(G.decode(h, "raw"))
    refs = [load_clip("dev", lang, n).ref for n in names]
    for al in alphas: res[f"{lang}_alpha{al}"] = round(wer(refs, hyps[al])[0], 2)
    print(json.dumps(res), flush=True)
