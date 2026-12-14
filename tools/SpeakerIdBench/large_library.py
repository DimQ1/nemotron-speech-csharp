"""Large-library study, step 3: run every analysis and write results.json (see large_library_core.py for the terms).
  python large_library.py --out F:/nemotron-speech/speaker-id/big/results.json [--langs en,ru] [--libs 20,50] [--draws-scale 0.2]
Phases per language:
  A  baseline (variant cos = first enrolment clip): for every probe length, condition and library size L draw random
     libraries on DEV and TEST; fixed thresholds, DEV-picked thresholds (1 % and 0.5 % unknown-named), margin rules,
     the mixed-condition threshold, the 'recent people first' tier;
  B  thr(L) rule: fitted on the DEV thresholds, checked on TEST;
  C  other score variants (asnorm, and for ru cent3 / max3): DEV threshold at 1 % / 0.5 %, TEST numbers.
"""
import argparse, json, sys, time
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import large_library_core as C

TARGETS = (0.01, 0.005)
MARGINS = (0.05, 0.08)


def slim(d):  # keep only what the metrics need
    return {k: (v.astype(np.float32) if v.dtype == np.float64 else v) for k, v in d.items()}


def analyse_cell(dev, test, t20=None):
    """dev/test: {cond: [draw dicts]}. Returns a dict for one (len, L)."""
    out = {}
    pool_dev = [d for c in C.CONDS for d in dev[c]]
    t_mix = {t: C.pick_threshold(pool_dev, t) for t in TARGETS}
    for cond in C.CONDS:
        r = {"fixed": C.metrics(test[cond], C.FIXED["acc"], C.FIXED["sug"])}
        t_sug = C.pick_threshold(dev[cond], 0.05)
        for t in TARGETS:
            T = C.pick_threshold(dev[cond], t)
            r[f"dev{t}"] = dict(T=T, T_sug=t_sug, test=C.metrics(test[cond], T, t_sug), dev=C.metrics(dev[cond], T, t_sug))
            r[f"mix{t}"] = dict(T=t_mix[t], test=C.metrics(test[cond], t_mix[t], t_sug))
        for m in MARGINS:
            r[f"margin{m}_fixed"] = C.metrics(test[cond], C.FIXED["acc"], C.FIXED["sug"], margin=m)
            T = C.pick_threshold(dev[cond], 0.01, margin=m)
            r[f"margin{m}_dev0.01"] = dict(T=T, test=C.metrics(test[cond], T, t_sug, margin=m))
        # recent-first tier (needs L > RECENT)
        if "top_r" in test[cond][0]:
            r["recent"] = recent_cell(dev[cond], test[cond], {"fixed": 0.58, **({"n20": t20[cond]} if t20 else {})})
        r["dev_imp_tops"] = None
        out[cond] = r
    return out


def recent_metrics(draws, t_r, t_o):
    res = {k: [] for k in ("named", "right_recent", "right_old", "wrong_recent", "wrong_old", "maybe_recent", "maybe_old")}
    for d in draws:
        imp = ~d["known"]
        pr, po = d["top_r"] >= t_r, d["top_o"] >= t_o
        acc = pr | po
        use_r = pr & (~po | (d["top_r"] >= d["top_o"]))
        ok = np.where(use_r, d["ok_r"], d["ok_o"]) & acc
        rec = d["known"] & d["recent_owner"]; old = d["known"] & ~d["recent_owner"]
        res["named"].append((acc & imp).sum() / max(imp.sum(), 1))
        for name, g in (("recent", rec), ("old", old)):
            n = max(g.sum(), 1)
            res[f"right_{name}"].append((ok & g).sum() / n); res[f"wrong_{name}"].append((acc & ~ok & g).sum() / n)
            res[f"maybe_{name}"].append((~acc & (np.maximum(d["top_r"], d["top_o"]) >= C.FIXED["sug"]) & g).sum() / n)
    return {k: float(np.mean(v)) for k, v in res.items()}


def recent_cell(dev, test, t_rs):
    grid = np.arange(0.40, 1.0, 0.005)
    res = {}
    for target in TARGETS:  # one threshold for everybody, for comparison (same code path, T_r == T_o)
        T = C.pick_threshold(dev, target)
        res[f"single_{target}"] = dict(T=T, test=recent_metrics(test, T, T))
    for t_r_name, tr in t_rs.items():
        for target in TARGETS:
            chosen = None
            for to in grid:
                if recent_metrics(dev, tr, to)["named"] <= target: chosen = to; break
            if chosen is None: chosen = 1.0
            res[f"{t_r_name}_{target}"] = dict(T_r=tr, T_o=float(chosen), test=recent_metrics(test, tr, chosen))
    return res


def variant_cell(dev, test):
    out = {}
    for cond in C.CONDS:
        t_sug = C.pick_threshold(dev[cond], 0.05)
        r = {}
        for t in TARGETS:
            T = C.pick_threshold(dev[cond], t)
            r[f"dev{t}"] = dict(T=T, test=C.metrics(test[cond], T, t_sug))
        out[cond] = r
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=str(C.S.ROOT / "big" / "results.json")); ap.add_argument("--langs", default="en,ru")
    ap.add_argument("--libs", default=",".join(map(str, C.LIBS))); ap.add_argument("--lens", default="2,3,5")
    ap.add_argument("--check-rules", default="0.46,0.06;0.47,0.06;0.48,0.06", help="candidate rules a,b;a,b evaluated on TEST as T(L)=a+b*log10(L), suggest = T-0.055")
    ap.add_argument("--draws-scale", type=float, default=1.0); ap.add_argument("--no-variants", action="store_true")
    ap.add_argument("--emb-dir", default="emb", help="embeddings of embed_big.py: relative = under <root>/big (default emb), absolute = as given")
    a = ap.parse_args()
    big = C.S.ROOT / "big"
    libs_req = [int(x) for x in a.libs.split(",")]; lens = [int(x) for x in a.lens.split(",")]
    C.LENS = tuple(lens)
    for L in C.DRAWS: C.DRAWS[L] = max(10, int(C.DRAWS[L] * a.draws_scale))
    results = {}
    for lang in a.langs.split(","):
        t0 = time.time()
        pools = C.load(lang, big, a.emb_dir)
        ne = {s: len(p.elig) for s, p in pools.items()}
        libs = [L for L in libs_req if L <= min(ne.values())]
        info = dict(elig_dev=ne["dev"], elig_test=ne["test"], single_dev=len(pools["dev"].single), single_test=len(pools["test"].single),
                    libs=libs, draws={str(L): C.DRAWS[L] for L in libs}, probes={})
        for n in lens:
            for cond in C.CONDS:
                info["probes"][f"{n}|{cond}"] = {s: dict(n=pools[s].n_probes(n, cond), known_people=int((pools[s].probes[(n, cond)][1] >= 0).sum()),
                                                          owners=int(len(set(pools[s].probes[(n, cond)][1][pools[s].probes[(n, cond)][1] >= 0]))))
                                                 for s in pools}
        pm = C.perms(ne)
        variants = ["cos"] if a.no_variants else (["cos", "asnorm"] + (["cent3", "max3"] if lang == "ru" else []))
        res = {"info": info, "cells": {}, "variants": {}}
        for n in lens:
            Sm = {}
            for cond in C.CONDS:
                Sm[cond] = C.score_matrices(pools, n, cond, variants)
            for L in libs:
                dev = {c: [slim(d) for d in C.run_draws(Sm[c]["cos"]["dev"], pools["dev"].probes[(n, c)][1], pm["dev"][L])] for c in C.CONDS}
                test = {c: [slim(d) for d in C.run_draws(Sm[c]["cos"]["test"], pools["test"].probes[(n, c)][1], pm["test"][L])] for c in C.CONDS}
                t20 = {c: res["cells"][f"{n}|{libs[0]}"][c]["dev0.01"]["T"] for c in C.CONDS} if L != libs[0] and libs[0] == 20 else None
                res["cells"][f"{n}|{L}"] = analyse_cell(dev, test, t20)
                # raw dev thresholds for the rule fit: T at 1 % / 0.5 % per condition (already in cells); the rule check needs the test draws
                res["cells"][f"{n}|{L}"]["_rule_inputs"] = {c: dict(T_dev={str(t): C.pick_threshold(dev[c], t) for t in TARGETS}) for c in C.CONDS}
                res.setdefault("_test_draws", {})[f"{n}|{L}"] = test
                res.setdefault("_dev_draws", {})[f"{n}|{L}"] = dev
                print(lang, "len", n, "L", L, f"{time.time() - t0:.0f}s", flush=True)
                for v in variants[1:]:
                    dv = {c: [slim(d) for d in C.run_draws(Sm[c][v]["dev"], pools["dev"].probes[(n, c)][1], pm["dev"][L])] for c in C.CONDS}
                    ts = {c: [slim(d) for d in C.run_draws(Sm[c][v]["test"], pools["test"].probes[(n, c)][1], pm["test"][L])] for c in C.CONDS}
                    res["variants"].setdefault(v, {})[f"{n}|{L}"] = variant_cell(dv, ts)
        # phase B: thr(L) = a + b log10 L fitted on DEV per (len, condition / mixed), checked on TEST
        res["rule"] = rule_fit(res, libs, lens)
        res["rule_check"] = {}
        for spec in a.check_rules.split(";"):
            ra, rb = (float(x) for x in spec.split(","))
            res["rule_check"][spec] = {k: {c: dict(T=ra + rb * np.log10(int(k.split("|")[1])), **C.metrics(test[c], ra + rb * np.log10(int(k.split("|")[1])), ra + rb * np.log10(int(k.split("|")[1])) - 0.055)) for c in C.CONDS}
                                         for k, test in res["_test_draws"].items()}
        res.pop("_test_draws"); res.pop("_dev_draws")
        results[lang] = res
        json.dump(results, open(a.out, "w"), indent=1)
        print("done", lang, f"{time.time() - t0:.0f}s", flush=True)


def rule_fit(res, libs, lens):
    """Fit T(L) = a + b*log10(L) on the DEV thresholds (1 % target) of one probe length, pooled over both conditions
    (mixed), then evaluate that rule on the TEST draws at every L."""
    out = {}
    for n in lens:
        for target in TARGETS:
            ts = []
            for L in libs:
                dev = res["_dev_draws"][f"{n}|{L}"]
                ts.append(C.pick_threshold([d for c in C.CONDS for d in dev[c]], target))
            x = np.log10(libs); b, a_ = np.polyfit(x, ts, 1)
            cells = {}
            for L in libs:
                T = float(a_ + b * np.log10(L)); test = res["_test_draws"][f"{n}|{L}"]
                t_sug = C.pick_threshold([d for c in C.CONDS for d in res["_dev_draws"][f"{n}|{L}"][c]], 0.05)
                cells[str(L)] = dict(T=T, **{c: C.metrics(test[c], T, t_sug) for c in C.CONDS})
            out[f"{n}|{target}"] = dict(a=float(a_), b=float(b), T_dev={str(L): t for L, t in zip(libs, ts)}, cells=cells)
    return out


if __name__ == "__main__":
    main()
