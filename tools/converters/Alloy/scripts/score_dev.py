"""DEV sign tests from per-language WerEval --hyp-out files named <label>-<lang>.tsv (keys NNNN.wav, references from the DEV data dir).
usage: score_dev.py <hyp dir> <dev set dir, e.g. work/alloy/data/dev> <base label> <label> [<label> ...]
Prints, per language, the raw error counts and the per-clip sign test of every label against the base."""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.common import wer, per_file_errors, sign_test, tokenize

d, dev, base, others = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4:]

def load(label, lang):
    p = os.path.join(d, f"{label}-{lang}.tsv")
    if not os.path.exists(p): return None
    out = {}
    for line in open(p, encoding="utf-8"):
        f, _, h = line.rstrip("\n").partition("\t")
        out[os.path.basename(f.replace("\\", "/"))] = h
    return out

def ref(lang, f): return open(os.path.join(dev, lang, f[:-4] + ".txt"), encoding="utf-8").read().strip()

for lang in ("en", "ru"):
    hb = load(base, lang)
    if hb is None: continue
    for lab in [base] + others:
        h = load(lab, lang)
        if h is None: continue
        fs = sorted(set(hb) & set(h))
        r = [ref(lang, f) for f in fs]
        w, e, n = wer(r, [h[f] for f in fs])
        line = f"{lang} {lab:16s} errors {e:4d}/{n}  WER {w:6.2f}%"
        if lab != base:
            ea = per_file_errors(r, [hb[f] for f in fs]); eb = per_file_errors(r, [h[f] for f in fs])
            wa, wb, p = sign_test(ea, eb)
            line += f"   vs {base}: {int(eb.sum() - ea.sum()):+d} errors, clips better {wb} / worse {wa}, sign-test p={p:.3f}"
        print(line)
