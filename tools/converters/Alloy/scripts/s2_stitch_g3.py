"""Stitch test, GigaAM anchor, CLUSTER-CONDITIONAL adapter: K-means (on the Parakeet layer-L frame) picks one of K ridge adapters, each fitted on its own
cluster's frames with a prior of rho * (its sample mass) from the global fit. alpha = weight of GigaAM's own layer-l features.
usage: s2_stitch_g3.py <L> <l> <ctx> <lam> <K> <rho> <alphas> [limit] [fit_langs=en] [eval_langs=en]"""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

L, l, ctx, lam, K, rho = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), float(sys.argv[4]), int(sys.argv[5]), float(sys.argv[6])
alphas = [float(a) for a in sys.argv[7].split(",")]
limit = int(sys.argv[8]) if len(sys.argv) > 8 and sys.argv[8] != "0" else None
fit_langs = (sys.argv[9] if len(sys.argv) > 9 else "en").split(",")
eval_langs = (sys.argv[10] if len(sys.argv) > 10 else "en").split(",")
G = GigaAM(int(os.environ.get("NT", "10")))
stack = G.model.encoder.encoder.encoders[1]
state = {"ovr": None}
def hook(m, i, o):
    if state["ovr"] is None: return None
    t = state["ovr"]; T = o.shape[1]
    if t.shape[1] < T: t = torch.cat([t, t[:, -1:].repeat(1, T - t.shape[1], 1)], 1)
    return t[:, :T]
stack.layers[l].register_forward_hook(hook)

def pairs(which, lang, lim=None):
    ap, ag = acts.Acts(which, lang, f"P{L}"), acts.Acts(which, lang, f"GS{l}")
    for i in range(len(ag) if not lim else min(lim, len(ag))):
        x = fuse.stack_context(ap.clip(i), ctx, ratio=1); z = ag.clip(i); T = min(len(x), len(z))
        yield ag.names[i], x[:T], z[:T], x, z

D = 1024 * (2 * ctx + 1)
centre = slice(ctx * 1024, (ctx + 1) * 1024)
# 1) centres from a sample of the centre frames
rng = np.random.default_rng(0)
sample = []
for lang in fit_langs:
    for _, x, z, _, _ in pairs("cal", lang):
        sample.append(x[rng.choice(len(x), min(len(x), 150), replace=False)][:, centre])
centers = fuse.kmeans(np.concatenate(sample), K, iters=15)
# 2) per-cluster and global moments
accs = [fuse.CovAccumulator(D, 1024) for _ in range(K)]
accg = fuse.CovAccumulator(D, 1024)
for lang in fit_langs:
    for _, x, z, _, _ in pairs("cal", lang):
        lab = fuse.assign(x[:, centre], centers)
        accg.update(x, z)
        for k in range(K):
            m = lab == k
            if m.any(): accs[k].update(x[m], z[m])
def merged(a, g, w):
    out = fuse.CovAccumulator(D, 1024)
    out.n = a.n + w * g.n
    for f in ("sx", "sz", "sxx", "szx", "szz"):
        setattr(out, f, getattr(a, f) + w * getattr(g, f))
    return out
ab, ev_g = [], 0
A_g, b_g, ev_g = fuse.ridge(accg, lam)
for k in range(K):
    if accs[k].n < 50:
        ab.append((A_g, b_g)); continue
    w = rho * accs[k].n / accg.n
    a, b, ev = fuse.ridge(merged(accs[k], accg, w), lam)
    ab.append((a, b))
sizes = [int(a.n) for a in accs]
print("cluster sizes", sizes, "global explained", round(ev_g, 3), flush=True)

def apply(xf):
    lab = fuse.assign(xf[:, centre], centers)
    out = np.empty((len(xf), 1024), np.float32)
    for k in range(K):
        m = lab == k
        if m.any(): out[m] = xf[m] @ ab[k][0].T + ab[k][1]
    return out

res = {"L": L, "l": l, "ctx": ctx, "lam": lam, "K": K, "rho": rho, "fit": fit_langs}
for lang in eval_langs:
    names, hyps, ex_g, ex_k = [], {al: [] for al in alphas}, [], []
    for n, x, z, xf, zf in pairs("dev", lang, limit):
        c = load_clip("dev", lang, n); names.append(n)
        zh = apply(xf)
        zg = (xf @ A_g.T + b_g).astype(np.float32)
        ex_g.append(((zf - zg[:len(zf)]) ** 2).sum()); ex_k.append(((zf - zh[:len(zf)]) ** 2).sum())
        if len(zh) < len(zf): zh = np.concatenate([zh, np.repeat(zh[-1:], len(zf) - len(zh), 0)])
        zh = zh[:len(zf)]
        for al in alphas:
            state["ovr"] = torch.from_numpy((al * zf + (1 - al) * zh).astype(np.float32))[None] if al < 1 else None
            hyps[al].append(G.decode(G.encode(c.wav), "raw"))
    refs = [load_clip("dev", lang, n).ref for n in names]
    res[f"{lang}_sse_ratio_cluster_vs_global"] = round(float(sum(ex_k) / sum(ex_g)), 3)
    for al in alphas: res[f"{lang}_alpha{al}"] = round(wer(refs, hyps[al])[0], 2)
    print(json.dumps(res), flush=True)
