"""Phase 2 step 3: closed-form language id on the trunk activations (Parakeet layer P<L>): LDA with a shared covariance on per-frame vectors, score of a window = mean over its frames of
(w_c . x_t + b_c), decision = argmax.  Fit on CAL, report DEV accuracy for whole clips and for the first N seconds (the gate sees only a short window at the start of an utterance).
usage: p2_langid.py [--tag P19] [--langs en,ru,de,...] [--lam 0.1] [--save out.npz] [--secs 1.0,2.0,4.0]"""
import sys, os, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np
from alloy import acts

ap = argparse.ArgumentParser()
ap.add_argument("--tag", default="P19"); ap.add_argument("--langs", default="en,ru,de,es,fr,it,nl,pt,pl,el")
ap.add_argument("--rest", default="", help="languages pooled into ONE class rest (3-class en|ru|rest: --langs en,ru --rest de,es,...)")
ap.add_argument("--lam", type=float, default=0.1); ap.add_argument("--save", default=None)
ap.add_argument("--secs", default="1.0,2.0,4.0"); ap.add_argument("--fitset", default="cal"); ap.add_argument("--evalset", default="dev")
a = ap.parse_args()
langs = a.langs.split(",")
rest = [l for l in a.rest.split(",") if l]
classes = langs + (["rest"] if rest else [])
K = len(classes)
members = {c: [c] for c in langs}
if rest:
    members["rest"] = rest
mus, S, n = [], 0.0, 0
for c in classes:
    # equal weight per language inside a pooled class, so that no language dominates it
    xs = [np.concatenate(acts.Acts(a.fitset, l, a.tag).all(), 0).astype(np.float64) for l in members[c]]
    wts = [1.0 / len(x) for x in xs]; wsum = sum(wts)
    mu = sum(w * x.sum(0) for w, x in zip(wts, xs)) / sum(w * len(x) for w, x in zip(wts, xs))
    mus.append(mu)
    nc = float(np.mean([len(x) for x in xs]))
    S = S + nc * sum(((x - mu).T @ (x - mu)) / len(x) for x in xs) / len(xs); n += nc
S /= n
S = S + a.lam * np.trace(S) / len(S) * np.eye(len(S))
M = np.stack(mus)                                  # [K, D]
Wm = np.linalg.solve(S, M.T).T                     # [K, D]
b = -0.5 * (Wm * M).sum(1)                         # equal priors
print(f"LDA over {classes}, tag {a.tag}, lam {a.lam}, {n} frames")
for secs in [float(s) for s in a.secs.split(",")] + [None]:
    ev_langs = langs + rest
    cls_of = lambda l: classes.index(l) if l in classes else classes.index("rest")
    conf = np.zeros((len(ev_langs), K), int)
    for ci, l in enumerate(ev_langs):
        A = acts.Acts(a.evalset, l, a.tag)
        for j in range(len(A.names)):
            x = A.clip(j)
            if secs:
                x = x[: max(1, int(secs / 0.08))]
            conf[ci, int(np.argmax((x @ Wm.T + b).mean(0)))] += 1
    acc = sum(conf[i, cls_of(l)] for i, l in enumerate(ev_langs)) / conf.sum()
    per = " ".join(f"{l}:{conf[i, cls_of(l)] / conf[i].sum():.2f}" for i, l in enumerate(ev_langs))
    print(f"first {secs if secs else 'all'} s: accuracy {acc:.3f} | {per}")
if a.save:
    np.savez(a.save, langs=np.array(classes), W=Wm.astype(np.float32), b=b.astype(np.float32))
