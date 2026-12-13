"""Phase 2 step 2: hub H by MAX-VAR GCCA over mid-layer taps of several models (P Parakeet, C Cohere, T Transcribe, G GigaAM stage 1), on CAL frames (80 ms grid, per-clip truncation to the
shortest view, optional global lag per view).  Adapters: X -> H = (x - mu) U_x (closed form), H -> GigaAM layer 10 = ridge.  Test = GigaAM's upper stack + raw head fed from the adapted layer 10
(offline DEV WER), for: each view alone through H, the MEAN of the views in H (the multi-model fusion in the hub), a ridge from the concatenated views (no bottleneck) and the direct ridge P -> G10.
usage: p2_hub.py [--views P19,C18,T22] [--k 512] [--lam 0.05] [--lang en] [--limit N] [--lags P19=0,C18=0] [--ctx 0] [--modes single,mean,concat]"""
import sys, os, json, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

ap = argparse.ArgumentParser()
ap.add_argument("--views", default="P19,C18,T22"); ap.add_argument("--k", type=int, default=512); ap.add_argument("--lam", type=float, default=0.05)
ap.add_argument("--lang", default="en"); ap.add_argument("--limit", type=int, default=None)
ap.add_argument("--lags", default=""); ap.add_argument("--rlam", type=float, default=0.1)
ap.add_argument("--modes", default="single,mean,concat"); ap.add_argument("--target", default="GS10")
ap.add_argument("--out", default=None)
a = ap.parse_args()
views = a.views.split(",")
lags = {kv.split("=")[0]: int(kv.split("=")[1]) for kv in a.lags.split(",") if kv}


def clip_views(which, j, store):
    xs = [fuse.shift_frames(store[v].clip(j), lags.get(v, 0)) for v in views]
    z = store[a.target].clip(j)
    T = min([len(x) for x in xs] + [len(z)])
    return [x[:T] for x in xs], z[:T]


def load(which):
    return {t: acts.Acts(which, a.lang, t) for t in views + [a.target]}


cal = load("cal")
dims = [cal[v].clip(0).shape[1] for v in views]
off = np.cumsum([0] + dims)
D = off[-1]
n = 0; sx = np.zeros(D); sxx = np.zeros((D, D)); sz = np.zeros(1024); szx = np.zeros((1024, D)); szz = np.zeros((1024, 1024))
for j in range(len(cal[views[0]].names)):
    xs, z = clip_views("cal", j, cal)
    X = np.concatenate(xs, 1).astype(np.float64); Z = z.astype(np.float64)
    n += len(X); sx += X.sum(0); sxx += X.T @ X; sz += Z.sum(0); szx += Z.T @ X; szz += Z.T @ Z
mx, mz = sx / n, sz / n
cxx = sxx / n - np.outer(mx, mx); czx = szx / n - np.outer(mz, mx)
covs = [[cxx[off[i]:off[i + 1], off[j]:off[j + 1]] for j in range(len(views))] for i in range(len(views))]
E = fuse.gcca(covs, a.k, a.lam)                                    # per view [D_v, k]
print(f"GCCA over {views} (dims {dims}), k {a.k}, lam {a.lam}, {n} CAL frames", flush=True)

# hub coordinates of every view (mean of per-view estimates is the consensus); decode H -> G10 by ridge on CAL with H = mean over views
def hub(x_list, which_views=None):
    hs = []
    for i, v in enumerate(views):
        if which_views is not None and v not in which_views:
            continue
        hs.append((x_list[i] - mx[off[i]:off[i + 1]]) @ E[i])
    return np.mean(hs, 0)

acc_h = fuse.CovAccumulator(a.k, 1024)
acc_cat = fuse.CovAccumulator(D, 1024)
per_view_acc = {v: fuse.CovAccumulator(a.k, 1024) for v in views}
for j in range(len(cal[views[0]].names)):
    xs, z = clip_views("cal", j, cal)
    acc_h.update(hub(xs), z)
    for v in views:
        per_view_acc[v].update(hub(xs, [v]), z)
    acc_cat.update(np.concatenate(xs, 1), z)
R = {}
R["mean"] = fuse.ridge(acc_h, a.rlam)
for v in views:
    R[v] = fuse.ridge(per_view_acc[v], a.rlam)
R["concat"] = fuse.ridge(acc_cat, a.rlam)
print("CAL explained variance of G10: " + ", ".join(f"{k}={r[2]:.3f}" for k, r in R.items()), flush=True)

G = GigaAM(int(os.environ.get("NT", "6")))
layer = G.model.encoder.encoder.encoders[1].layers[int(a.target[2:])]
state = {}
def ovr(m, inp, o):
    t = state.get("ovr")
    if t is None:
        return None
    T = o.shape[1]
    if t.shape[1] < T:
        t = torch.cat([t, t[:, -1:].repeat(1, T - t.shape[1], 1)], 1)
    return t[:, :T]
layer.register_forward_hook(ovr)

dev = load("dev")
names = clip_names("dev", a.lang, a.limit)
assert dev[views[0]].names[:len(names)] == names
modes = a.modes.split(",")
cases = []
if "single" in modes:
    cases += [(v, lambda xs, v=v: hub(xs, [v]) @ R[v][0].T + R[v][1]) for v in views]
if "mean" in modes:
    cases.append(("mean", lambda xs: hub(xs) @ R["mean"][0].T + R["mean"][1]))
if "concat" in modes:
    cases.append(("concat", lambda xs: np.concatenate(xs, 1) @ R["concat"][0].T + R["concat"][1]))
hyps = {c[0]: [] for c in cases}; refs = []
for j, nm in enumerate(names):
    clip = load_clip("dev", a.lang, nm); refs.append(clip.ref)
    xs, z = clip_views("dev", j, dev)
    for name, f in cases:
        state["ovr"] = torch.from_numpy(f(xs).astype(np.float32))[None]
        hyps[name].append(G.decode(G.encode(clip.wav, None), "raw"))
    state["ovr"] = None
res = {"views": views, "k": a.k, "lam": a.lam, "lags": lags}
for name, _ in cases:
    w, e, nw = wer(refs, hyps[name]); res[name] = f"{w:.2f}% ({e}/{nw})"
print(json.dumps(res), flush=True)
if a.out:
    open(a.out, "a", encoding="utf-8").write(json.dumps(res) + "\n")
