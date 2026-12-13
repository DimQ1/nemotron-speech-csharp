"""WER per language and per-file sign tests from WerEval --hyp-out files (TEST references from Test-Audio/cv17/<lang>/NNNN.txt).
usage: score_hyp.py <hyp dir> [--vs label_a label_b ...]   (without --vs: table of every *.tsv; with --vs: sign tests of the first label against the rest)"""
import os, sys, glob
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import TEST_AUDIO, wer, per_file_errors, sign_test

d = sys.argv[1]
vs = sys.argv[sys.argv.index("--vs") + 1:] if "--vs" in sys.argv else []

def load(label):
    out = {}
    for line in open(os.path.join(d, label + ".tsv"), encoding="utf-8"):
        f, _, h = line.rstrip("\n").partition("\t")
        out[f.replace("\\", "/")] = h
    return out

def refs_for(files):
    return [open(os.path.join(TEST_AUDIO, f[:-4] + ".txt"), encoding="utf-8").read().strip() for f in files]

labels = sorted(os.path.basename(p)[:-4] for p in glob.glob(os.path.join(d, "*.tsv")))
cache = {}
def get(label):
    if label not in cache:
        h = load(label)
        cache[label] = {lg: sorted(f for f in h if f.startswith(lg + "/")) for lg in ("en", "ru")}, h
    return cache[label]

if not vs:
    print(f"{'label':22s} {'files':>6s} {'en %':>7s} {'ru %':>7s} {'avg %':>7s}")
    for label in labels:
        files, h = get(label)
        row = {}
        for lg in ("en", "ru"):
            fs = files[lg]
            row[lg] = wer(refs_for(fs), [h[f] for f in fs]) if fs else (float("nan"), 0, 0)
        e = row["en"][1] + row["ru"][1]; n = row["en"][2] + row["ru"][2]
        print(f"{label:22s} {len(h):6d} {row['en'][0]:7.2f} {row['ru'][0]:7.2f} {100 * e / max(n, 1):7.2f}   (errors en {row['en'][1]}/{row['en'][2]}, ru {row['ru'][1]}/{row['ru'][2]})")
else:
    a = vs[0]
    for b in vs[1:]:
        for lg in ("en", "ru"):
            fa, ha = get(a); fb, hb = get(b)
            fs = sorted(set(fa[lg]) & set(fb[lg]))
            r = refs_for(fs)
            ea = per_file_errors(r, [ha[f] for f in fs]); eb = per_file_errors(r, [hb[f] for f in fs])
            wa, wb, p = sign_test(ea, eb)
            n = sum(len(__import__("alloy.common", fromlist=["tokenize"]).tokenize(x)) for x in r)
            print(f"{lg}: {a} {100 * ea.sum() / n:.2f}% vs {b} {100 * eb.sum() / n:.2f}%  diff {100 * (ea.sum() - eb.sum()) / n:+.2f} pp  files better {wa} / worse {wb}  sign-test p={p:.3f}")
