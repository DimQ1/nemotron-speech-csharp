"""Score WerEval --hyp-out TSVs against the data folders; per-clip errors, sign tests.

usage: score.py <split dev|test> <tsv> [<tsv> ...]      (the first TSV is the baseline of the sign tests)
       prints WER per language (WerEval normaliser; 'fold' = additionally yo->e, Russian only) and, for every other TSV,
       the two-sided exact sign test on the per-clip error counts against the first.
"""
import os, sys, math
sys.path.insert(0, os.path.dirname(__file__))
from wercommon import tokenize, levenshtein

ROOT = os.environ.get("GIGAAM_DATA", os.path.join(os.path.dirname(__file__), "data"))


def load(tsv):
    out = {}
    for line in open(tsv, encoding="utf-8"):
        path, _, hyp = line.rstrip("\n").partition("\t")
        out[path.replace("\\", "/")] = hyp
    return out


def fold(t):
    return t.replace("ё", "е")


def clip_errors(split, hyps, fold_yo=False):
    res = {}
    for path, hyp in hyps.items():
        lang = path.split("/")[0]
        ref = open(os.path.join(ROOT, split, path[:-4] + ".txt"), encoding="utf-8").read().strip()
        r, h = (fold(ref), fold(hyp)) if fold_yo else (ref, hyp)
        rt, ht = tokenize(r), tokenize(h)
        res[path] = (levenshtein(rt, ht), len(rt))
    return res


def per_lang(errs):
    agg = {}
    for path, (e, n) in errs.items():
        lang = path.split("/")[0]
        a = agg.setdefault(lang, [0, 0, 0])
        a[0] += e; a[1] += n; a[2] += 1
    return agg


def sign_test(a, b):
    """two-sided exact binomial on clips where the error counts differ; returns (a_better, b_better, p)."""
    wa = wb = 0
    for k in a:
        if k in b:
            if a[k][0] < b[k][0]: wa += 1
            elif a[k][0] > b[k][0]: wb += 1
    n = wa + wb
    if n == 0:
        return wa, wb, 1.0
    k = min(wa, wb)
    p = sum(math.comb(n, i) for i in range(0, k + 1)) / 2 ** n * 2
    return wa, wb, min(1.0, p)


def main():
    split = sys.argv[1]
    tsvs = sys.argv[2:]
    all_errs = {}
    for t in tsvs:
        h = load(t)
        all_errs[t] = clip_errors(split, h)
    langs = sorted({p.split("/")[0] for p in all_errs[tsvs[0]]})
    print("lang".ljust(6) + "".join(os.path.basename(t)[:-4].rjust(22) for t in tsvs))
    for lang in langs + ["TOTAL"]:
        row = lang.ljust(6)
        for t in tsvs:
            agg = per_lang(all_errs[t])
            if lang == "TOTAL":
                e = sum(v[0] for v in agg.values()); n = sum(v[1] for v in agg.values())
            else:
                e, n, _ = agg[lang]
            row += f"{100.0 * e / max(n, 1):>14.2f}% ({e}/{n})".rjust(22)
        print(row)
    ru_files = [t for t in tsvs]
    print("ru with yo folded:")
    for t in tsvs:
        h = {k: v for k, v in load(t).items() if k.startswith("ru/")}
        if h:
            e = clip_errors(split, h, fold_yo=True)
            agg = per_lang(e)["ru"]
            print(" ", os.path.basename(t), f"{100.0 * agg[0] / agg[1]:.2f}% ({agg[0]}/{agg[1]})")
    base = all_errs[tsvs[0]]
    for t in tsvs[1:]:
        print("sign test", os.path.basename(t), "vs", os.path.basename(tsvs[0]))
        for lang in langs + ["TOTAL"]:
            sa = {k: v for k, v in base.items() if lang == "TOTAL" or k.startswith(lang + "/")}
            sb = {k: v for k, v in all_errs[t].items() if lang == "TOTAL" or k.startswith(lang + "/")}
            wa, wb, p = sign_test(sa, sb)
            print(f"  {lang}: baseline better {wa}, other better {wb}, p={p:.3f}")


main()
