"""Every number of a SpeakerThresholdRule for one embedding model: fitted on the DEV people of the large-library study, checked on the TEST people
(sections 11 to 14 of the spike document; the vectors are keyed as embed_big.py / embed_acc.py write them).
  python fit_profile.py <folder with ru.npz and en.npz> | hybrid
Printed per language: the accept line (1 % of strangers named, clean 3 s probes, one enrolment clip), the suggestion offset (5 % of strangers), what a longer probe and
a longer enrolment add, the duplicate and the same-name thresholds; then the finished rule on TEST in every condition.
"""
import json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import large_library_core as LL

LIBS = (20, 50, 100, 300)


def load(src, lang):
    if src == "hybrid": return D.CV(lang)
    cv = D.CV.__new__(D.CV); cv.lang = lang; cv.sel = json.load(open(A.BIG / "selected.json"))[lang]
    cv.emb = dict(np.load(Path(src) / f"{lang}.npz")); cv.sides = {s: D.Side(cv, s) for s in ("dev", "test")}
    return cv


def line(T): return D.fit_rule(T)


def thresholds(S, own, perms, target, libs=LIBS): return {L: LL.pick_threshold(LL.run_draws(S, own, perms[L]), target) for L in libs if L in perms}


def long_probe(cv, side, n, cond="clean"):
    """Mean of the first n windows (hop 1 s) of the people who have all six: 1 window = 3 s, 3 = 5 s, 6 = 8 s."""
    emb, P, own = cv.emb, [], []
    for c in cv.sides[side].el:
        k = [f"{c}|h{j}|{cond}" for j in range(6)]
        if all(x in emb for x in k): P.append(D.l2n(np.stack([emb[x] for x in k[:n]])).mean(0)); own.append(cv.sides[side].pos[c])
    return (D.l2n(np.stack(P)), np.array(own)) if P else (None, None)


def main():
    src = sys.argv[1]; cvs = {l: load(src, l) for l in ("ru", "en")}; rules = {}
    for lang, cv in cvs.items():
        pm = cv.perms(); dev, test = cv.sides["dev"], cv.sides["test"]
        P, own, _ = dev.probes("w3", "clean"); S = D.score_matrix(P, dev.E, "cent", m=1)
        t1, t5 = thresholds(S, own, pm["dev"], .01), thresholds(S, own, pm["dev"], .05); a, b = line(t1); rules[lang] = (a, b)
        print(f"{lang} accept {a:.3f} + {b:.3f} log10 L   T " + " ".join(f"{L}:{t:.3f}" for L, t in t1.items()) + f"   suggest offset {np.mean([t1[L] - t5[L] for L in t1]):.3f}")
        add = []
        for kind, cond in (("w2", "clean"), ("w5", "clean"), ("w5", "snr10")):
            Q, o, _ = dev.probes(kind, cond); R, ro, _ = dev.probes("w3", cond)
            x, y = (thresholds(D.score_matrix(q, dev.E, "cent", m=1), w, pm["dev"], .01, (20, 100)) for q, w in ((Q, o), (R, ro))); add.append(f"{kind[1]} s {cond} {np.mean([x[L] - y[L] for L in x]):+.3f}")
        if lang == "ru":
            for cond in ("clean", "snr10", "call_wb"):
                base = None
                for n, sec in ((1, 3), (3, 5), (6, 8)):
                    Q, o = long_probe(cv, "dev", n, cond); x = thresholds(D.score_matrix(Q, dev.E, "cent", m=1), o, pm["dev"], .01, (20, 100)); base = base or x
                    if n > 1: add.append(f"{sec} s chain {cond} {np.mean([x[L] - base[L] for L in x]):+.3f}")
            e = []
            for kind, cond in (("w3", "clean"), ("w3", "snr10"), ("w3", "call_wb"), ("w3", "reverb"), ("w3", "babble10"), ("w5", "clean")):
                Q, o, _ = dev.probes(kind, cond); x, y = (thresholds(D.score_matrix(Q, dev.E, "cent", m=m), o, pm["dev"], .01) for m in (3, 1)); e.append(np.mean([x[L] - y[L] for L in x]))
            add.append(f"| enrolment of 3 clips (about 13 s) {np.mean(e):+.3f} ({min(e):+.3f} to {max(e):+.3f})")
        print("   longer probe: " + ", ".join(add))
        def pairs(sd):     # the same person from disjoint speech: enrolment centroid against the mean of the 5 s windows
            s = cv.sides[sd]; E = D.centroid_of(s.E, s.m)[:, 0]; Q, o, _ = s.probes("w5", "clean"); I = [i for i in range(len(E)) if (o == i).any()]
            B = D.l2n(np.stack([Q[o == i].mean(0) for i in I])); M = E[I] @ B.T; R, ro, _ = s.probes("w3", "clean"); k = ro >= 0; same = (R[k] * E[ro[k]]).sum(1); wrong = (R[k] * E[np.random.default_rng(0).permutation(len(E))[ro[k]]]).sum(1)
            return np.diag(M), M[~np.eye(len(I), dtype=bool)], same, wrong
        (ds, dd, q, _), (ts, td, tq, tw) = pairs("dev"), pairs("test"); dup = next(t for t in np.arange(.3, .95, .01) if np.mean(dd >= t) <= .001); sn = np.percentile(q, 1)
        print(f"   enrolment of {dev.m} clip(s): duplicate {dup:.2f} (TEST: same person {100 * np.mean(ts >= dup):.1f} %, others {100 * np.mean(td >= dup):.2f} %), same name {sn:.3f} (TEST, minus .10: right person asked {100 * np.mean(tq < sn - .1):.1f} %, wrong person asked {100 * np.mean(tw < sn - .1):.1f} %)")
        for g in (.50, .54, .58, .62): print(f"      cosine {g}: same person {100 * np.mean(ts >= g):.1f} %, two different people {100 * np.mean(td >= g):.3f} %")
    for lang, cv in cvs.items():
        pm = cv.perms()
        for cond in ("clean", "snr10", "call_wb", "reverb", "babble10"):
            d, t = ((D.score_matrix(P, cv.sides[s].E, "cent", m=1), o) for s in ("dev", "test") for P, o, _ in [cv.sides[s].probes("w3", cond)])
            r = D.evaluate(d, t, pm, (20, 100, 300), extra_t={"own": lambda L: rules[lang][0] + rules[lang][1] * np.log10(max(L, 20)), "ru": lambda L: rules["ru"][0] + rules["ru"][1] * np.log10(max(L, 20))})
            print(f"TEST {lang} {cond:8} right / strangers named, own line and the Russian line: " + "  ".join(f"L={L} {v['extra']['own']['right']:.1f}/{v['extra']['own']['named']:.2f} {v['extra']['ru']['right']:.1f}/{v['extra']['ru']['named']:.2f}" for L, v in r.items()))


if __name__ == "__main__":
    main()
