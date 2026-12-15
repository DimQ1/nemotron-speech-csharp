"""Accuracy study, idea 1b/3: a score bonus that grows with the noisiness of the probe, so that ONE threshold rule serves clean and noisy speech.
 delta = clip(REF - dyn, 0, 12) with dyn = p90 - p10 of the 10 ms frame energies (dB) of the probe's windows (acc_common.quality: speech-only frames, so noise
 fills the valleys); score' = score + gamma * delta. (REF, gamma) are chosen on DEV (mean right-name at a pooled threshold, penalty when a condition's
 unknown-named leaves 1.2 %), the rule T(L) = a + b log10 L is fitted on DEV, TEST is reported per condition.   python acc_snr_rule.py
"""
import json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import acc_exp_cv as X
import large_library_core as LL

POOL = ["clean", "snr10", "call_wb", "reverb", "babble10"]
ALL = X.FINAL_CONDS
LIB4 = (20, 50, 100, 300)
GRID = [(ref, g) for ref in (20.0, 22.0, 24.0) for g in (0.0, 0.002, 0.003, 0.004, 0.005, 0.006, 0.008)]


def conds_data(cv):
    """{cond: {side: (P-scores base matrix, own, delta dyn)}}"""
    out = {}
    for cond in ALL:
        c = "call_wb" if cond == "call_wb_both" else cond
        out[cond] = {}
        for side in ("dev", "test"):
            s = cv.sides[side]
            P, own, _, Q = s.probes("w3", c, q=True)
            E = s.enr_call() if cond == "call_wb_both" else s.E
            out[cond][side] = (D.score_matrix(P, E, "cent", m=1), own, Q[:, 1])
    return out


def adj(cd, cond, side, ref, g):
    S0, own, dyn = cd[cond][side]
    return S0 + g * np.clip(ref - np.nan_to_num(dyn, nan=ref), 0, 12)[:, None].astype(np.float32), own


def pooled_stats(cd, pm, ref, g, L, conds):
    dr = {c: LL.run_draws(*adj(cd, c, "dev", ref, g), pm["dev"][L]) for c in conds}
    t = LL.pick_threshold([d for c in conds for d in dr[c]], 0.01)
    res = {}
    for c in conds:
        m = LL.metrics(dr[c], t, t - 0.05); res[c] = (100 * m["right"], 100 * m["named"])
    return t, res


def main():
    out = {}
    for lang in ("ru", "en"):
        cv = D.CV(lang); pm = cv.perms(); cd = conds_data(cv); best = None; rows = []
        for ref, g in GRID:
            t, res = pooled_stats(cd, pm, ref, g, 100, POOL)
            mr = np.mean([r for r, n in res.values()]); mx = max(n for r, n in res.values())
            score = mr - 20 * max(0, mx - 1.2)
            rows.append(dict(ref=ref, gamma=g, T=round(t, 4), dev_mean_right=round(mr, 2), dev_max_named=round(mx, 2), objective=round(score, 2)))
            if best is None or score > best[0]: best = (score, ref, g)
        _, ref, g = best
        pooled = {L: pooled_stats(cd, pm, ref, g, L, POOL)[0] for L in LIB4}
        a, b = D.fit_rule(pooled); rule = lambda L: a + b * np.log10(max(L, 20))
        ev = {}
        for c in ALL:
            D_, T_ = adj(cd, c, "dev", ref, g), adj(cd, c, "test", ref, g)
            ev[c] = {str(L): v for L, v in D.evaluate(D_, T_, pm, (20, 100, 300), extra_t={"rule": rule}).items()}
        # the same rule with no bonus (gamma = 0), fitted the same way, for the comparison
        pooled0 = {L: pooled_stats(cd, pm, ref, 0.0, L, POOL)[0] for L in LIB4}; a0, b0 = D.fit_rule(pooled0); rule0 = lambda L: a0 + b0 * np.log10(max(L, 20))
        ev0 = {c: {str(L): v for L, v in D.evaluate(adj(cd, c, "dev", ref, 0.0), adj(cd, c, "test", ref, 0.0), pm, (20, 100, 300), extra_t={"rule": rule0}).items()} for c in ALL}
        out[lang] = dict(grid=rows, chosen=dict(ref=ref, gamma=g), rule=dict(a=a, b=b, pooled_T=pooled), rule_no_bonus=dict(a=a0, b=b0), eval=ev, eval_no_bonus=ev0)
        print(lang, "chosen REF", ref, "gamma", g, "rule", round(a, 3), round(b, 3), "(no bonus", round(a0, 3), round(b0, 3), ")", flush=True)
        for c in ALL:
            print("  ", c, "L=100 pooled rule: bonus", ev[c]["100"]["extra"]["rule"]["right"], ev[c]["100"]["extra"]["rule"]["named"], "| no bonus", ev0[c]["100"]["extra"]["rule"]["right"], ev0[c]["100"]["extra"]["rule"]["named"], flush=True)
    json.dump(out, open(A.ACC / "results" / "snr_rule.json", "w"), indent=1, default=float)


if __name__ == "__main__":
    main()
