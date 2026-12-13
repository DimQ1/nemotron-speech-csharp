"""Phase 2 hub test: ridge stitch of ANY source tap (P19, C18, T22, ...) into GigaAM stage-1 layer `l` (default 10, 80 ms grid), then GigaAM's upper stack + raw RNN-T head,
offline WER on DEV (adapter only, alpha = 0).  Optional global time shift of the source frames (positive = the source lags the target) and context stacking.
usage: p2_stitch.py <source tag> <ctx> <lam> [--fit en,ru] [--eval en] [--limit N] [--shift d] [--target 10] [--fitset cal] [--evalset dev] [--via hub.npz]
Prints the explained variance on CAL and the DEV WER per eval language."""
import sys, os, json, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

ap = argparse.ArgumentParser()
ap.add_argument("src"); ap.add_argument("ctx", type=int); ap.add_argument("lam", type=float)
ap.add_argument("--fit", default="en,ru"); ap.add_argument("--eval", default="en"); ap.add_argument("--limit", type=int, default=None)
ap.add_argument("--shift", type=int, default=0); ap.add_argument("--target", type=int, default=10)
ap.add_argument("--fitset", default="cal"); ap.add_argument("--evalset", default="dev")
ap.add_argument("--out", default=None)
a = ap.parse_args()
G = GigaAM(int(os.environ.get("NT", "10")))
layer = G.model.encoder.encoder.encoders[1].layers[a.target]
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
ttag = f"GS{a.target}"
dz = 1024


def srcx(which, lang, j, ap_):
    x = ap_.clip(j)
    if a.shift:
        x = fuse.shift_frames(x, a.shift)
    return fuse.stack_context(x, a.ctx, ratio=1)


acc = None
for lang in a.fit.split(","):
    ap_, tp = acts.Acts(a.fitset, lang, a.src), acts.Acts(a.fitset, lang, ttag)
    for j in range(len(ap_.names)):
        x = srcx(a.fitset, lang, j, ap_)
        z = tp.clip(j)
        if acc is None:
            acc = fuse.CovAccumulator(x.shape[1], z.shape[1])
        T = min(len(x), len(z)); acc.update(x[:T], z[:T])
A, b, ev = fuse.ridge(acc, a.lam)
print(f"{a.src} -> G{a.target}: ctx {a.ctx} lam {a.lam} shift {a.shift} fit {a.fit}: CAL explained variance {ev:.4f}", flush=True)
res = {"src": a.src, "ctx": a.ctx, "lam": a.lam, "shift": a.shift, "ev": round(float(ev), 4)}
for lang in a.eval.split(","):
    names = clip_names(a.evalset, lang, a.limit)
    ap_ = acts.Acts(a.evalset, lang, a.src)
    assert ap_.names[:len(names)] == names, "activation store and clip list differ"
    hyps, refs = [], []
    for j, n in enumerate(names):
        c = load_clip(a.evalset, lang, n)
        x = srcx(a.evalset, lang, j, ap_)
        z = (x @ A.T + b).astype(np.float32)
        state["ovr"] = torch.from_numpy(z)[None]
        hyps.append(G.decode(G.encode(c.wav, None), "raw"))
        refs.append(c.ref)
    state["ovr"] = None
    w, e, nw = wer(refs, hyps)
    res[f"{lang}_wer"] = round(w, 2); res[f"{lang}_err"] = f"{e}/{nw}"
print(json.dumps(res), flush=True)
if a.out:
    open(a.out, "a", encoding="utf-8").write(json.dumps(res) + "\n")
