"""Accuracy study: the numbers the app needs for the recommended combination (adaptive s-norm with the shipped cohort, one rule per language,
probe-length ramp), all fitted on DEV and checked on TEST.   python acc_final_params.py
Output <ACC>/results/final_params.json
"""
import json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import acc_exp_cv as X
import large_library_core as LL

LIB4 = (20, 50, 100, 300)
K = 200


def pair_len(cv, kind, cond, coh, k=K, m=1):
    d = {}
    for side in ("dev", "test"):
        s = cv.sides[side]
        P, own, _ = s.probes(kind, cond); C = D.centroid_of(s.E, m)[:, 0]
        d[side] = (D.asnorm_scores(P @ C.T, P, C, coh, k=k), own)
    return d["dev"], d["test"]


def long_pair(cv, coh, cond, name, m=1):
    sets = {}
    for side in ("dev", "test"):
        pos, W, Q = X.person_windows(cv, side, cond, X.LONG_SPEC)
        P = X.long_variants(W, X.LONG_SPEC)[name]; C = D.centroid_of(cv.sides[side].E, m)[:, 0]
        sets[side] = (D.asnorm_scores(P @ C.T, P, C, coh, k=K), pos)
    return sets["dev"], sets["test"]


def main():
    coh = np.load(A.ACC / "cohort_shipped.npy")
    out = {}
    for lang in ("ru", "en"):
        cv = D.CV(lang); pm = cv.perms(); r = {}
        # 1 % rule from the clean 3 s probes, and the suggestion tier (5 %) on the same data
        p3 = pair_len(cv, "w3", "clean", coh)
        t1 = {L: LL.pick_threshold(LL.run_draws(p3[0][0], p3[0][1], pm["dev"][L]), 0.01) for L in LIB4}
        t5 = {L: LL.pick_threshold(LL.run_draws(p3[0][0], p3[0][1], pm["dev"][L]), 0.05) for L in LIB4}
        a, b = D.fit_rule(t1)
        r["rule_3s_clean"] = dict(intercept=a, slope=b, T=t1, suggest_offset=float(np.mean([t1[L] - t5[L] for L in LIB4])))
        # probe length: DEV thresholds at 2 / 3 / 5 s (single windows) and 8 s (ru chain), clean and 10 dB pooled
        lens = {}
        for kind, secs in (("w2", 2), ("w3", 3), ("w5", 5)):
            T = {}
            for cond in ("clean", "snr10"):
                pr = pair_len(cv, kind, cond, coh)
                T[cond] = {L: LL.pick_threshold(LL.run_draws(pr[0][0], pr[0][1], pm["dev"][L]), 0.01) for L in (20, 100, 300)}
            lens[secs] = T
        if lang == "ru":
            for name, secs in (("2.5 s hop, 5.5 s (2 windows)", 5.5), ("2.5 s hop, 8 s (3 windows)", 8), ("live hop 1 s, 8 s (6 windows)", 8.1)):
                T = {}
                for cond in ("clean", "snr10", "call_wb"):
                    pr = long_pair(cv, coh, cond, name)
                    T[cond] = {L: LL.pick_threshold(LL.run_draws(pr[0][0], pr[0][1], pm["dev"][L]), 0.01) for L in (20, 100)}
                lens[secs] = T
            T3 = {}
            for cond in ("clean", "snr10", "call_wb"):
                pr = long_pair(cv, coh, cond, "3 s")
                T3[cond] = {L: LL.pick_threshold(LL.run_draws(pr[0][0], pr[0][1], pm["dev"][L]), 0.01) for L in (20, 100)}
            lens["3 (same persons as the long probes)"] = T3
        r["threshold_by_probe_seconds"] = {str(k): v for k, v in lens.items()}
        # TEST with the clean rule, per condition and probe length: right / unknown-named
        rule = lambda L: a + b * np.log10(max(L, 20))
        ev = {}
        for cond in X.FINAL_CONDS:
            pr = X.asn_pair(cv, cond, coh, K)
            ev[cond] = D.evaluate(pr[0], pr[1], pm, (20, 100, 300), extra_t={"rule": rule})
        r["eval_3s"] = {c: {str(L): v[L] for L in v} for c, v in ev.items()}
        out[lang] = r
        print(lang, "rule", round(a, 3), round(b, 3), "suggest offset", round(r["rule_3s_clean"]["suggest_offset"], 3), flush=True)
        print(" T by length", {k: {c: {L: round(float(x), 2) for L, x in t.items()} for c, t in v.items()} for k, v in lens.items()}, flush=True)
    json.dump(out, open(A.ACC / "results" / "final_params.json", "w"), indent=1, default=float)


if __name__ == "__main__":
    main()
