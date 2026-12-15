"""Accuracy study ru/en, Common Voice experiments (stage 0 baseline and the CV part of stage 1). Results -> <ACC>/results/*.json
  python acc_exp_cv.py stage0 [--langs ru,en]
  python acc_exp_cv.py stage1 [--langs ru,en]
"""
import argparse, json, sys, time
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import large_library_core as LL

RES = A.ACC / "results"; RES.mkdir(exist_ok=True, parents=True)
LIBS = (20, 100, 300)
SHIPPED = lambda L: 0.455 + 0.062 * np.log10(max(L, 20))        # SpeakerThresholdRule.Hybrid, 3 s probe
# (kind, condition, label)
SCEN = [
    ("w3", "clean", "3 s clean"), ("w3", "snr10", "3 s 10 dB pink"), ("w3", "call_wb", "3 s call (probe coded)"), ("w3", "call_wb_both", "3 s call (both coded)"),
    ("w3", "call_nb", "3 s call narrow-band"), ("w3", "reverb", "3 s reverb"), ("w3", "reverb_snr10", "3 s reverb + 10 dB"), ("w3", "babble10", "3 s babble 10 dB"),
    ("w3", "ovl17", "3 s, 0.5 s overlap"), ("w3", "ovl33", "3 s, 1 s overlap"),
    ("w2", "clean", "2 s clean"), ("w2", "snr10", "2 s 10 dB pink"), ("w2", "call_wb", "2 s call"), ("w2", "reverb", "2 s reverb"),
    ("w5", "clean", "5 s clean"), ("w5", "snr10", "5 s 10 dB pink"),
]


def get(cv, side, kind, cond, m=1, w=None, mode="cent", k=1):
    c = "call_wb" if cond == "call_wb_both" else cond
    s = cv.sides[side]
    P, own, _ = s.probes(kind, c)
    E = s.enr_call() if cond == "call_wb_both" else s.E
    if E is None: return None
    return D.score_matrix(P, E, mode, m=m, k=k, w=w), own


def pair(cv, kind, cond, **kw):
    d, t = get(cv, "dev", kind, cond, **kw), get(cv, "test", kind, cond, **kw)
    return None if d is None or t is None else (d, t)


def stage0(langs):
    out = {}
    for lang in langs:
        t0 = time.time(); cv = D.CV(lang); pm = cv.perms(); out[lang] = {}
        for kind, cond, label in SCEN:
            row = {}
            for model, w in (("hybrid", None), ("campp", 1.0)):
                for mm in ((1, 3) if lang == "ru" else (1,)):
                    pr = pair(cv, kind, cond, m=mm, w=w)
                    if pr is None: continue
                    row[f"{model}" + (f"_m{mm}" if lang == "ru" else "")] = D.evaluate(pr[0], pr[1], pm, LIBS, extra_t={"shipped": SHIPPED})
            if row: out[lang][f"{kind}|{cond}"] = dict(label=label, **row)
            print(lang, label, {k: {L: (v["right"], v["named"]) for L, v in r.items()} for k, r in row.items() if k.startswith("hybrid")}, f"{time.time() - t0:.0f}s", flush=True)
    f = RES / "stage0_cv.json"
    if f.exists(): out = {**json.load(open(f)), **out}
    json.dump(out, open(f, "w"), indent=1)


POOL_CONDS = ["clean", "snr10", "call_wb", "reverb", "babble10"]     # the conditions the shipped rule must survive together


def save(name, out):
    """Write results merged with what an earlier run of the other language left."""
    f = RES / f"{name}.json"
    if f.exists(): out = {**json.load(open(f)), **out}
    json.dump(out, open(f, "w"), indent=1)


def short(r): return {L: (v["right"], v["named"], v["T"]) for L, v in r.items()}


def s1_weight(langs):
    """Idea 4: fusion weight w (CAM++ share) at scoring time. Chosen on DEV (mean DEV right-name over the pooled conditions, L = 100), reported on TEST."""
    out = {}
    for lang in langs:
        cv = D.CV(lang); pm = cv.perms(); out[lang] = {}
        for w in (0.0, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 1.0):
            row = {}
            for cond in POOL_CONDS:
                pr = pair(cv, "w3", cond, m=1, w=w)
                row[cond] = D.evaluate(pr[0], pr[1], pm, LIBS)
            out[lang][str(w)] = row
            print(lang, "w", w, {c: (row[c][100]["right"], row[c][100]["dev_right"]) for c in row}, flush=True)
    save("s1_weight", out)


def s1_thresholds(langs):
    """Idea 3: T(L) = a + b log10 L per language. DEV thresholds per condition and library size, the pooled (all conditions together) threshold per L and its fit,
    then the TEST right / unknown-named per condition at: the shipped rule, the language's own pooled fit."""
    out = {}
    LIB4 = (20, 50, 100, 300)
    for lang in langs:
        cv = D.CV(lang); pm = cv.perms(); prs = {c: pair(cv, "w3", c, m=1) for c in POOL_CONDS + ["call_nb", "reverb_snr10", "ovl17", "ovl33"]}
        per = {c: D.evaluate(p[0], p[1], pm, LIB4) for c, p in prs.items()}
        pooled = D.evaluate_pooled({c: prs[c] for c in POOL_CONDS}, pm, LIB4)
        fit = D.fit_rule({L: pooled[POOL_CONDS[0]][L]["T"] for L in LIB4})
        fit_each = {c: D.fit_rule({L: per[c][L]["T"] for L in LIB4}) for c in per}
        own = lambda L: fit[0] + fit[1] * np.log10(max(L, 20))
        ev = {c: D.evaluate(p[0], p[1], pm, LIB4, extra_t={"shipped": SHIPPED, "lang_fit": own}) for c, p in prs.items()}
        out[lang] = dict(per_cond_dev_thresholds={c: {L: per[c][L]["T"] for L in LIB4} for c in per}, pooled={L: pooled[POOL_CONDS[0]][L]["T"] for L in LIB4},
                         fit=fit, fit_each=fit_each, eval=ev)
        print(lang, "pooled T", {L: pooled[POOL_CONDS[0]][L]["T"] for L in LIB4}, "fit", fit, "\n fit per cond", {c: tuple(round(x, 3) for x in f) for c, f in fit_each.items()}, flush=True)
    save("s1_thresholds", out)


def s1_multivector(langs):
    """Idea 2 on Common Voice (ru: 3 enrolment clips of ONE session; en has one clip, see the vox part): centroid vs max vs top-k, 1 / 2 / 3 clips."""
    out = {}
    for lang in langs:
        if lang != "ru": continue
        cv = D.CV(lang); pm = cv.perms(); out[lang] = {}
        for cond in ("clean", "snr10", "call_wb", "reverb", "babble10"):
            row = {}
            for name, mode, m, k in (("cent m=1", "cent", 1, 1), ("cent m=2", "cent", 2, 1), ("cent m=3", "cent", 3, 1), ("max m=2", "max", 2, 1), ("max m=3", "max", 3, 1),
                                     ("top2 m=3", "topk", 3, 2), ("top2 m=2", "topk", 2, 2)):
                pr = pair(cv, "w3", cond, m=m, mode=mode, k=k)
                row[name] = D.evaluate(pr[0], pr[1], pm, LIBS)
            out[lang][cond] = row
            print(lang, cond, {n: short(r)[100] for n, r in row.items()}, flush=True)
    save("s1_multivector", out)


def s1_asnorm(langs):
    """Idea 5: adaptive s-norm with a DEV cohort (clean windows, or a mix of clean / 10 dB / call windows of the cohort people)."""
    out = {}
    for lang in langs:
        cv = D.CV(lang); pm = cv.perms(); out[lang] = {}
        cohorts = {"clean": cv.sides["dev"].cohort(("clean",)), "mixed": cv.sides["dev"].cohort(("clean", "snr10", "call_wb", "reverb"))}
        print(lang, "cohort sizes", {k: len(v) for k, v in cohorts.items()}, flush=True)
        for cond in ("clean", "snr10", "call_wb", "reverb", "babble10"):
            row = {"none": None}
            for ck, coh in cohorts.items():
                for k in (50, 100, 200):
                    d = {}
                    for side in ("dev", "test"):
                        s = cv.sides[side]; c = "call_wb" if cond == "call_wb_both" else cond
                        P, own, _ = s.probes("w3", c); C = D.centroid_of(s.E, 1)[:, 0]
                        d[side] = (D.asnorm_scores(P @ C.T, P, C, coh, k=k), own)
                    row[f"{ck} k={k}"] = D.evaluate(d["dev"], d["test"], pm, LIBS)
            pr = pair(cv, "w3", cond, m=1); row["none"] = D.evaluate(pr[0], pr[1], pm, LIBS)
            out[lang][cond] = row
            print(lang, cond, {n: short(r)[100][:2] for n, r in row.items()}, flush=True)
    save("s1_asnorm", out)


def person_windows(cv, side, cond, spec):
    """Windows of the eligible people that have ALL of spec (key suffixes, '<client>|<suffix>|<cond>'): (positions in el, [n, len(spec), 384], quality [n, len(spec), 3])."""
    s = cv.sides[side]; pos, arr, qq = [], [], []
    for c in s.el:
        ks = [f"{c}|{x}|{cond}" for x in spec]
        if all(k in cv.emb for k in ks):
            pos.append(s.pos[c]); arr.append(np.stack([cv.emb[k] for k in ks]))
            qq.append(np.stack([cv.emb.get(k + "|q", np.full(3, np.nan, np.float32)) for k in ks]))
    return np.array(pos), D.l2n(np.stack(arr)), np.stack(qq)


LONG_SPEC = ["a0", "a1", "a2"] + [f"h{j}" for j in range(6)] + ["s5", "s8"]


def long_variants(W, spec):
    """probe vectors per strategy from the windows W [n, len(spec), 384] of LONG_SPEC."""
    g = {x: i for i, x in enumerate(spec)}
    mean = lambda names: D.l2n(np.mean([W[:, g[x]] for x in names], axis=0))
    return {
        "3 s": W[:, g["h0"]],
        "live hop 1 s, 5 s (3 windows)": mean(["h0", "h1", "h2"]), "live hop 1 s, 8 s (6 windows)": mean([f"h{j}" for j in range(6)]),
        "2.5 s hop, 5.5 s (2 windows)": mean(["a0", "a1"]), "2.5 s hop, 8 s (3 windows)": mean(["a0", "a1", "a2"]),
        "one pass 5 s": W[:, g["s5"]], "one pass 8 s": W[:, g["s8"]],
    }


def s1_long(langs):
    """Idea 1 (ru: the probe audio is 8 to 10 s): how the probe is accumulated: windows every second (what the live namer does), every 2.5 s, one single pass."""
    out = {}
    for lang in langs:
        if lang != "ru": continue
        cv = D.CV(lang); pm = cv.perms(); out[lang] = {}
        for cond in ("clean", "snr10", "call_wb"):
            sets = {}
            for side in ("dev", "test"):
                pos, W, Q = person_windows(cv, side, cond, LONG_SPEC); sets[side] = (pos, W)
            for m in (1, 3):
                row = {}
                variants = {side: long_variants(sets[side][1], LONG_SPEC) for side in sets}
                for name in variants["dev"]:
                    d = {side: (D.score_matrix(variants[side][name], cv.sides[side].E, "cent", m=m), sets[side][0]) for side in sets}
                    row[name] = D.evaluate(d["dev"], d["test"], pm, (20, 100))
                out[lang][f"{cond}|m{m}"] = row
                print(lang, cond, f"enrol m={m}", "persons", {s: len(sets[s][0]) for s in sets}, {n: short(r) for n, r in row.items()}, flush=True)
    save("s1_long", out)


QCOND = ("clean", "snr10", "call_wb")
HOP = [f"h{j}" for j in range(6)]


def weighted_probe(W, Q, wfun, gate):
    """W [n, 6, 384] hop windows, Q [n, 6, 3]; weights wfun(Q) [n, 6] and a boolean gate [n, 6] (False = window rejected). Returns probes [n, 384] and a mask of probes that exist."""
    w = wfun(Q) * gate
    ok = w.sum(1) > 0
    x = (W * w[..., None]).sum(1)
    return D.l2n(x), ok


def s1_quality(langs):
    """Idea 1b: quality-weighted pooling and a quality gate on the 6 windows (hop 1 s) of the live probe. The quality feature is the dynamic range
    (p90 - p10 of the 10 ms frame energies, dB) of the window: noise fills the valleys of speech. Parameters are chosen on DEV (pooled over the conditions), reported on TEST."""
    out = {}
    for lang in langs:
        if lang != "ru": continue
        cv = D.CV(lang); pm = cv.perms(); data = {}
        for cond in QCOND:
            for side in ("dev", "test"):
                data[(cond, side)] = person_windows(cv, side, cond, HOP)
        dyn = np.concatenate([data[(c, "dev")][2][..., 1].ravel() for c in QCOND]); mu, sd = np.nanmean(dyn), np.nanstd(dyn)
        print("dyn mean/sd (DEV windows)", mu, sd, {c: round(float(np.nanmean(data[(c, 'dev')][2][..., 1])), 1) for c in QCOND}, flush=True)
        out[lang] = dict(dyn_mean={c: float(np.nanmean(data[(c, 'dev')][2][..., 1])) for c in QCOND}, rows={})
        configs = [("mean of 6", lambda Q: np.ones(Q.shape[:2]), None)]
        for beta in (0.5, 1.0, 2.0):
            configs.append((f"weight exp({beta} z)", (lambda b: lambda Q: np.exp(b * (Q[..., 1] - mu) / sd))(beta), None))
        for qt in (0.1, 0.2, 0.3):
            thr = float(np.nanquantile(dyn, qt))
            configs.append((f"gate dyn >= {thr:.1f} dB (DEV q{int(qt * 100)})", lambda Q: np.ones(Q.shape[:2]), thr))
        for qt in (0.2,):
            thr = float(np.nanquantile(dyn, qt))
            configs.append((f"gate q20 + weight exp(1 z)", lambda Q: np.exp(1.0 * (Q[..., 1] - mu) / sd), thr))
        for name, wfun, thr in configs:
            row = {}
            for m in (1, 3):
                for cond in QCOND:
                    d = {}; rej = {}
                    for side in ("dev", "test"):
                        pos, W, Q = data[(cond, side)]
                        gate = np.ones(Q.shape[:2], bool) if thr is None else (Q[..., 1] >= thr)
                        P, ok = weighted_probe(W, Q, wfun, gate)
                        S = D.score_matrix(P, cv.sides[side].E, "cent", m=m)
                        S[~ok] = -1.0          # nothing left after the gate: no name
                        d[side] = (S, pos); rej[side] = float(1 - gate.mean()), float(1 - ok.mean())
                    r = D.evaluate(d["dev"], d["test"], pm, (20, 100))
                    row[f"{cond}|m{m}"] = dict(res=r, rejected_windows=round(100 * rej["test"][0], 1), no_probe=round(100 * rej["test"][1], 1))
            out[lang]["rows"][name] = row
            print(name, {k: (v["res"][100]["right"], v["res"][100]["named"], v["rejected_windows"]) for k, v in row.items() if k.endswith("m1")}, flush=True)
    save("s1_quality", out)


FINAL_CONDS = ["clean", "snr10", "call_wb", "call_wb_both", "call_nb", "reverb", "reverb_snr10", "babble10", "ovl17", "ovl33"]


def asn_pair(cv, cond, coh, k, m=1):
    d = {}
    for side in ("dev", "test"):
        s = cv.sides[side]; c = "call_wb" if cond == "call_wb_both" else cond
        P, own, _ = s.probes("w3", c); E = s.enr_call() if cond == "call_wb_both" else s.E
        C = D.centroid_of(E, m)[:, 0]
        d[side] = (D.asnorm_scores(P @ C.T, P, C, coh, k=k), own)
    return d["dev"], d["test"]


def s1_final(langs):
    """The condition-agnostic rule an app can ship: one T(L) = a + b log10 L per language fitted on the DEV impostors of the pooled conditions
    (clean, 10 dB, call, reverb, babble), evaluated on TEST for every condition. Variants: dot product (shipped scoring) vs adaptive s-norm with
    the language's cohort / a cohort of both languages, several cohort sizes and k."""
    LIB4 = (20, 50, 100, 300); out = {}
    cvs = {l: D.CV(l) for l in langs}
    cohorts = {l: cvs[l].sides["dev"].cohort(("clean",)) for l in langs}
    both = {l: D.CV(l).sides["dev"].cohort(("clean",)) for l in ("ru", "en")} if set(langs) != {"ru", "en"} else cohorts
    rng = np.random.default_rng(5)
    # the cohort to ship: ALL ru windows (348) + a fixed random 652 of the en windows = 1000 windows of both languages (DEV singles, never evaluated)
    shipped = np.concatenate([both["ru"], both["en"][rng.permutation(len(both["en"]))[:1000 - len(both["ru"])]]])
    np.save(A.ACC / "cohort_shipped.npy", shipped.astype(np.float32))
    for lang in langs:
        cv = cvs[lang]; pm = cv.perms(); out[lang] = {}
        variants = {"dot": None, "asnorm own cohort (all) k=100": (cohorts[lang], 100)}
        for k in (50, 100, 200): variants[f"asnorm shipped cohort n=1000 k={k}"] = (shipped, k)
        for name, v in variants.items():
            prs = {c: (pair(cv, "w3", c, m=1) if v is None else asn_pair(cv, c, v[0], v[1])) for c in FINAL_CONDS}
            pooled = D.evaluate_pooled({c: prs[c] for c in POOL_CONDS}, pm, LIB4)
            fit = D.fit_rule({L: pooled[POOL_CONDS[0]][L]["T"] for L in LIB4})
            cl = D.evaluate(prs["clean"][0], prs["clean"][1], pm, LIB4)          # the safe rule: the clean DEV 1 % thresholds (the highest of all conditions)
            fit_clean = D.fit_rule({L: cl[L]["T"] for L in LIB4})
            mk = lambda f: (lambda L: f[0] + f[1] * np.log10(max(L, 20)))
            ev = {c: D.evaluate(prs[c][0], prs[c][1], pm, (20, 100, 300), extra_t={"pooled": mk(fit), "clean": mk(fit_clean)}) for c in FINAL_CONDS}
            out[lang][name] = dict(fit_pooled=fit, fit_clean=fit_clean, pooled_T={L: pooled[POOL_CONDS[0]][L]["T"] for L in LIB4},
                                   eval={c: {L: dict(pooled=ev[c][L]["extra"]["pooled"], clean=ev[c][L]["extra"]["clean"], own=dict(T=ev[c][L]["T"], right=ev[c][L]["right"], named=ev[c][L]["named"])) for L in ev[c]} for c in ev})
            for rn in ("pooled", "clean"):
                mr = np.mean([out[lang][name]["eval"][c][100][rn]["right"] for c in POOL_CONDS]); mn = max(out[lang][name]["eval"][c][100][rn]["named"] for c in POOL_CONDS)
                print(lang, name, rn, "fit", tuple(round(x, 3) for x in (fit if rn == "pooled" else fit_clean)), "mean right (5 conds, L=100)", round(mr, 1), "max named", mn, flush=True)
    save("s1_final", out)


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("cmd"); ap.add_argument("--langs", default="ru,en")
    a = ap.parse_args(); langs = a.langs.split(",")
    {"stage0": stage0, "weight": s1_weight, "thr": s1_thresholds, "multi": s1_multivector, "asnorm": s1_asnorm, "long": s1_long, "quality": s1_quality, "final": s1_final}[a.cmd](langs)


if __name__ == "__main__":
    main()
