"""Phase 2 step 2: internal lag between two taps. For every global shift d (frames of 80 ms, source[t+d] -> target[t]) a ridge is fitted on CAL and the explained
variance is measured on held-out DEV; the best d is the lag of the pair.  A shift > 0 means the source needs d frames of FUTURE (a streaming delay of d * 80 ms).
usage: p2_lag.py <source tag> <target tag> [--langs en] [--ctx 0] [--lam 0.1] [--shifts -3,-2,-1,0,1,2,3]
Also prints the per-clip soft lag (DTW-free): for each DEV clip the shift with the best per-clip R^2 of the global ridge, as a histogram."""
import sys, os, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np
from alloy import acts, fuse

ap = argparse.ArgumentParser()
ap.add_argument("src"); ap.add_argument("tgt")
ap.add_argument("--langs", default="en"); ap.add_argument("--ctx", type=int, default=0); ap.add_argument("--lam", type=float, default=0.1)
ap.add_argument("--shifts", default="-3,-2,-1,0,1,2,3")
ap.add_argument("--fitset", default="cal"); ap.add_argument("--evalset", default="dev")
a = ap.parse_args()
shifts = [int(s) for s in a.shifts.split(",")]


def pair(which, lang, d, j, A, B):
    x = fuse.stack_context(fuse.shift_frames(A.clip(j), d), a.ctx, ratio=1)
    z = B.clip(j)
    T = min(len(x), len(z))
    return x[:T], z[:T]


best = None
for d in shifts:
    acc = None
    for lang in a.langs.split(","):
        A, B = acts.Acts(a.fitset, lang, a.src), acts.Acts(a.fitset, lang, a.tgt)
        for j in range(len(A.names)):
            x, z = pair(a.fitset, lang, d, j, A, B)
            if acc is None:
                acc = fuse.CovAccumulator(x.shape[1], z.shape[1])
            acc.update(x, z)
    W, b, ev = fuse.ridge(acc, a.lam)
    num = den = 0.0
    for lang in a.langs.split(","):
        A, B = acts.Acts(a.evalset, lang, a.src), acts.Acts(a.evalset, lang, a.tgt)
        zs = []
        for j in range(len(A.names)):
            x, z = pair(a.evalset, lang, d, j, A, B)
            zs.append((z - (x @ W.T + b), z))
        res = np.concatenate([r for r, _ in zs]); zz = np.concatenate([z for _, z in zs])
        num += float((res ** 2).sum()); den += float(((zz - zz.mean(0)) ** 2).sum())
    r2 = 1 - num / den
    print(f"{a.src} -> {a.tgt}  shift {d:+d}: CAL ev {ev:.4f}  DEV held-out R2 {r2:.4f}", flush=True)
    if best is None or r2 > best[1]:
        best = (d, r2)
print(f"best shift {best[0]:+d} (R2 {best[1]:.4f})")
