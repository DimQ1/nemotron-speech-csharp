"""Closed-form fit of the (P layer L -> G stage-1 layer l) hybrid: ridge adapter + LDA language gate, from CAL activations only.
usage: fit_hybrid.py <L> <l> <out.npz> [ctx=1] [lam=0.1]
The gate: per-frame LDA direction w (ru vs en) on P layer-L frames; the window score is the MEAN of w.x_t + c over the window frames;
gate g = sigmoid(k * score) is the weight of GigaAM's own features (1 = GigaAM, 0 = Parakeet-through-adapter)."""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy import acts, fuse

L, l = int(sys.argv[1]), int(sys.argv[2])
out = sys.argv[3]
ctx = int(sys.argv[4]) if len(sys.argv) > 4 else 1
lam = float(sys.argv[5]) if len(sys.argv) > 5 else 0.1

# env ACT_SUFFIX = "W": adapter fitted on the window-faithful taps (extract_win.py) of the languages in FIT_LANGS (default ru,en); the gate always uses the plain taps
SUF = os.environ.get("ACT_SUFFIX", "")
FIT_LANGS = os.environ.get("FIT_LANGS", "ru,en").split(",")
acc = fuse.CovAccumulator(1024 * (2 * ctx + 1), 1024)
sums = {}
for lang in ("ru", "en"):
    ap, ag = acts.Acts("cal", lang, f"P{L}"), acts.Acts("cal", lang, f"GS{l}")
    n = 0; s = np.zeros(1024); ss = np.zeros((1024, 1024))
    for i in range(len(ap)):
        h = ap.clip(i)
        hd = h.astype(np.float64); s += hd.sum(0); ss += hd.T @ hd; n += len(hd)
    sums[lang] = (n, s, ss)
    if lang not in FIT_LANGS: continue
    apf, agf = (acts.Acts("cal", lang, f"P{L}{SUF}"), acts.Acts("cal", lang, f"GS{l}{SUF}")) if SUF else (ap, ag)
    for i in range(len(apf)):
        x = fuse.stack_context(apf.clip(i), ctx, ratio=1); z = agf.clip(i); T = min(len(x), len(z))
        acc.update(x[:T], z[:T])
a, b, ev = fuse.ridge(acc, lam)
print("ridge cal explained", round(ev, 3), flush=True)

# LDA language gate on P layer-L frames
(nr, sr, ssr), (ne, se, sse) = sums["ru"], sums["en"]
mr, me = sr / nr, se / ne
cov = ((ssr - nr * np.outer(mr, mr)) + (sse - ne * np.outer(me, me))) / (nr + ne)
cov += 1e-2 * np.trace(cov) / 1024 * np.eye(1024)
w = np.linalg.solve(cov, mr - me)                  # ru positive
c = -0.5 * w @ (mr + me)
def clip_scores(which, lang, tag=f"P{L}"):
    ap = acts.Acts(which, lang, tag)
    return np.array([float((ap.clip(i).astype(np.float64) @ w + c).mean()) for i in range(len(ap))])
cal = {lg: clip_scores("cal", lg) for lg in ("ru", "en")}
dev = {lg: clip_scores("dev", lg) for lg in ("ru", "en")}
for nm, d in (("cal", cal), ("dev", dev)):
    print(nm, {lg: (round(float(v.mean()), 3), round(float(v.std()), 3), round(float(v.min()), 3), round(float(v.max()), 3)) for lg, v in d.items()})
# scale so that the class means sit at about +-4 logits
gap = (cal["ru"].mean() - cal["en"].mean()) / 2
k = 4.0 / gap
for nm, d in (("cal", cal), ("dev", dev)):
    print(nm, "ru gate mean", round(float(np.mean(1 / (1 + np.exp(-k * d["ru"])))), 4), "en gate mean", round(float(np.mean(1 / (1 + np.exp(-k * d["en"])))), 4),
          "ru<0.5:", int((d["ru"] < 0).sum()), "en>0.5:", int((d["en"] > 0).sum()))
np.savez(out, A=a.astype(np.float32), b=b.astype(np.float32), w=w.astype(np.float32), c=np.float32(c), k=np.float32(k), L=L, l=l, ctx=ctx, lam=lam)
print("saved", out)
