"""WER per language and sign tests from WerEval --hyp-out files made over one root with <lang>/NNNN.wav|txt (DEV or TEST).
usage: p2_score.py <root[,root2,...]> <base.tsv> [other.tsv ...]   (several roots: the first one that holds the clip's .txt wins; e.g. Test-Audio/cv17,work/alloy/phase2/test)
Prints per language: WER of every file and the per-clip sign test of every other file against the base (base-better/other-better clips, p)."""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from alloy.common import wer, per_file_errors, sign_test

roots, files = sys.argv[1].split(","), sys.argv[2:]


def ref_of(k):
    for r in roots:
        p = os.path.join(r, k[:-4] + ".txt")
        if os.path.exists(p):
            return open(p, encoding="utf-8").read().strip()
    raise FileNotFoundError(k)


def load(p):
    out = {}
    for line in open(p, encoding="utf-8", errors="replace"):
        f, _, h = line.rstrip("\n").partition("\t")
        out[f.replace("\\", "/")] = h
    return out


hyps = [load(p) for p in files]
labels = [os.path.basename(p)[:-4] for p in files]
langs = sorted({k.split("/")[0] for k in hyps[0]})
print("lang  n   " + "  ".join(f"{l:>14s}" for l in labels))
tot = [[0, 0] for _ in files]
for lang in langs:
    keys = sorted(k for k in hyps[0] if k.startswith(lang + "/") and all(k in h for h in hyps))
    keys = [k for k in keys if any(os.path.exists(os.path.join(r, k[:-4] + ".txt")) for r in roots)]
    if not keys:
        continue
    refs = [ref_of(k) for k in keys]
    row, errs = [], []
    for i, h in enumerate(hyps):
        hh = [h[k] for k in keys]
        w, e, n = wer(refs, hh)
        tot[i][0] += e; tot[i][1] += n
        errs.append(per_file_errors(refs, hh))
        s = f"{w:6.2f}%"
        if i:
            win, loss, p = sign_test(errs[0], errs[i])
            s += f" {win}/{loss} p={p:.3f}"
        row.append(f"{s:>14s}")
    print(f"{lang:4s} {len(keys):4d}  " + "  ".join(row))
print("ALL        " + "  ".join(f"{100 * e / max(n, 1):13.2f}%" for e, n in tot))
