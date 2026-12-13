"""Final TEST table of phase 2 (markdown): per language WER (errors) of every system and the per-clip sign test of the delivered model against each other system.
usage: p2_final_table.py <delivered.tsv> <label=file.tsv> [<label=file.tsv> ...]   (TEST references: Test-Audio/cv17 for en/ru, work/alloy/phase2/test for the other languages)
Files are WerEval --hyp-out tsv (key <lang>/NNNN.wav); a system without a language simply has no cell for it."""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from alloy.common import wer, per_file_errors, sign_test

ROOTS = [r"E:\Learn\nemotron-speech-csharp\Test-Audio\cv17", r"E:\Learn\nemotron-speech-csharp\work\alloy\phase2\test"]
LANGS = ["en", "ru", "de", "es", "fr", "it", "nl", "pt", "pl", "el"]


def load(p):
    out = {}
    for line in open(p, encoding="utf-8", errors="replace"):
        f, _, h = line.rstrip("\n").partition("\t")
        out[f.replace("\\", "/")] = h
    return out


def ref_of(k):
    for r in ROOTS:
        p = os.path.join(r, k[:-4] + ".txt")
        if os.path.exists(p):
            return open(p, encoding="utf-8").read().strip()
    raise FileNotFoundError(k)


deliv = load(sys.argv[1])
systems = [(a.split("=", 1)[0], load(a.split("=", 1)[1])) for a in sys.argv[2:]]
print("| Language | clips | words | delivered | " + " | ".join(l for l, _ in systems) + " |")
print("|---|---:|---:|---:|" + "---:|" * len(systems))
tot = {"deliv": [0, 0]}
for l, _ in systems:
    tot[l] = [0, 0]
for lang in LANGS:
    keys = sorted(k for k in deliv if k.startswith(lang + "/"))
    if not keys:
        continue
    refs = [ref_of(k) for k in keys]
    w, e, n = wer(refs, [deliv[k] for k in keys])
    ed = per_file_errors(refs, [deliv[k] for k in keys])
    tot["deliv"][0] += e; tot["deliv"][1] += n
    cells = []
    for l, h in systems:
        if not all(k in h for k in keys):
            cells.append("-"); continue
        w2, e2, _ = wer(refs, [h[k] for k in keys])
        eo = per_file_errors(refs, [h[k] for k in keys])
        a, b, p = sign_test(ed, eo)           # a = clips where the delivered model is better, b = where the other is
        tot[l][0] += e2; tot[l][1] += n
        cells.append(f"{w2:.2f} % ({e2}); {a}/{b}, p={p:.2f}")
    print(f"| {lang} | {len(keys)} | {n} | **{w:.2f} % ({e})** | " + " | ".join(cells) + " |")
print("\n(sign test cells: clips where the delivered model is better / worse than that system, two-sided p; totals are over the languages that system covers)")
for l, _ in systems:
    if tot[l][1]:
        print(f"- {l}: {100 * tot[l][0] / tot[l][1]:.2f} % over {tot[l][1]} words")
print(f"- delivered: {100 * tot['deliv'][0] / tot['deliv'][1]:.2f} % over {tot['deliv'][1]} words")
