"""Accuracy study: the shippable no-training changes on TEST, scoring unchanged (dot product of the hybrid vectors).
 rules (cos space, T = a + b log10 L + length bonus): shipped (0.455 + 0.062, bonus 0.015 flat from 5 s), per-language clean DEV fits (ru, en),
 'auto' = the ru rule for every language, and the measured length ramp (0 at 3 s, +0.017 at 5 s, +0.027 at 8 s).   python acc_rule_eval.py
"""
import json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import acc_exp_cv as X

RULE = {"ru": (0.462, 0.059), "en": (0.419, 0.060)}     # clean DEV 1 % fits of acc_exp_cv.py final ("dot clean fit")
SHIP = (0.455, 0.062)
def cur_bonus(sec): return 0.0 if sec <= 3 else (0.015 if sec >= 5 else 0.015 * (sec - 3) / 2)
def new_bonus(sec):
    if sec <= 3: return 0.0
    if sec <= 5: return 0.017 * (sec - 3) / 2
    return 0.017 + 0.010 * (min(sec, 8) - 5) / 3
rule = lambda ab, bonus: (lambda L: ab[0] + ab[1] * np.log10(max(L, 20)) + bonus)


def main():
    out = {}
    for lang in ("ru", "en"):
        cv = D.CV(lang); pm = cv.perms(); r = {}
        def ex(sec):
            return {"shipped": rule(SHIP, cur_bonus(sec)), "lang": rule(RULE[lang], new_bonus(sec)), "auto(ru rule)": rule(RULE["ru"], new_bonus(sec)),
                    "shipped+ramp": rule(SHIP, new_bonus(sec)), "lang+flat": rule(RULE[lang], cur_bonus(sec))}
        for kind, cond, label in X.SCEN:
            sec = {"w2": 2, "w3": 3, "w5": 5}[kind]
            pr = X.pair(cv, kind, cond, m=1)
            if pr: r[f"{kind}|{cond}"] = dict(label=label, res=D.evaluate(pr[0], pr[1], pm, (20, 100, 300), extra_t=ex(sec)))
        if lang == "ru":
            for cond in ("clean", "snr10", "call_wb"):
                for name, sec in (("2.5 s hop, 5.5 s (2 windows)", 5.5), ("2.5 s hop, 8 s (3 windows)", 8), ("live hop 1 s, 8 s (6 windows)", 8)):
                    sets = {}
                    for side in ("dev", "test"):
                        pos, W, Q = X.person_windows(cv, side, cond, X.LONG_SPEC)
                        sets[side] = (D.score_matrix(X.long_variants(W, X.LONG_SPEC)[name], cv.sides[side].E, "cent", m=1), pos)
                    r[f"long|{cond}|{name}"] = dict(label=f"{name} {cond}", res=D.evaluate(sets["dev"], sets["test"], pm, (20, 100), extra_t=ex(sec)))
        out[lang] = r
        for k, v in r.items():
            print(lang, v["label"], {L: {n: (e["right"], e["named"]) for n, e in x["extra"].items() if n in ("shipped", "lang", "auto(ru rule)")} for L, x in v["res"].items() if L == 100}, flush=True)
    json.dump(out, open(A.ACC / "results" / "rule_eval.json", "w"), indent=1, default=float)


if __name__ == "__main__":
    main()
