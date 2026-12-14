"""Section 12 tables: the large-library study (section 11) for several embedding models side by side, from the results.json files of
large_library.py (all numbers are TEST; every threshold and rule is fitted on DEV).
  python titanet_tables.py F:/.../titanet/results     (reads large_<label>.json, dedupe_<label>.json)
Labels and display names are in MODELS below."""
import json, sys
from pathlib import Path
import numpy as np

R = Path(sys.argv[1] if len(sys.argv) > 1 else "F:/nemotron-speech/speaker-id/titanet/results")
MODELS = [("campplus", "CAM++"), ("titanet_small", "TitaNet-S"), ("titanet_large", "TitaNet-L"),
          ("fuse_campplus_titanet_large", "CAM++ + TitaNet-L"), ("fuse_campplus_titanet_small", "CAM++ + TitaNet-S")]
D = {}
for k, name in MODELS:
    f = R / f"large_{k}.json"
    if f.exists(): D[k] = json.load(open(f))
LIBS = {"en": (20, 50, 100, 300, 1000), "ru": (20, 50, 100, 300)}
p1 = lambda x: f"{100 * x:.1f}"
p2 = lambda x: f"{100 * x:.2f}"
out = []
w = out.append
names = {k: n for k, n in MODELS if k in D}


def cell(k, lang, n, L, cond, key="dev0.01"):
    return D[k][lang]["cells"][f"{n}|{L}"][cond][key]


def header(first):
    return "| " + " | ".join(first + list(names.values())) + " |\n|" + "---|" * (len(first) + len(names))


for n in (3, 2, 5):
    for cond, cname in (("clean", "clean"), ("snr10", "10 dB pink noise")):
        w(f"\n#### 3.{n}: {n} s probe, {cname}: threshold picked on DEV for 1 % unknown-named; TEST right-name % / unknown-named % (threshold)\n" if False else
          f"\n**{n} s probe, {cname}** (DEV 1 % threshold; cell = right-name % / unknown-named % (T))\n")
        w(header(["lang", "L"]))
        for lang in ("en", "ru"):
            for L in LIBS[lang]:
                row = []
                for k in names:
                    c = cell(k, lang, n, L, cond)
                    row.append(f"{p1(c['test']['right'])} / {p2(c['test']['named'])} ({c['T']:.3f})")
                w(f"| {lang} | {L} | " + " | ".join(row) + " |")

w("\n**Rule T(L) = a + b log10(L), fitted on DEV (clean + 10 dB impostors pooled)** (1 % target / 0.5 % target):\n")
w(header(["lang", "probe"]))
for lang in ("en", "ru"):
    for n in (2, 3, 5):
        row = []
        for k in names:
            a1, a5 = D[k][lang]["rule"][f"{n}|0.01"], D[k][lang]["rule"][f"{n}|0.005"]
            row.append(f"{a1['a']:.3f} + {a1['b']:.3f}; {a5['a']:.3f} + {a5['b']:.3f}")
        w(f"| {lang} | {n} s | " + " | ".join(row) + " |")

w("\n**Suggest offset** = mean over libraries of T_accept - T_suggest (DEV: 5 % of impostors reach T_suggest), 3 s, clean; and the share of strangers who get a suggestion:\n")
w(header(["lang"]))
for lang in ("en", "ru"):
    row = []
    for k in names:
        offs = [cell(k, lang, 3, L, "clean")["T"] - cell(k, lang, 3, L, "clean")["T_sug"] for L in LIBS[lang]]
        imp = [cell(k, lang, 3, L, "clean")["test"]["imp_maybe"] for L in LIBS[lang]]
        row.append(f"{np.mean(offs):.3f} (range {min(offs):.3f} to {max(offs):.3f}); strangers with a suggestion {100*np.mean(imp):.1f} %")
    w(f"| {lang} | " + " | ".join(row) + " |")

w("\n**The rule on TEST, 3 s, 1 % target, a and b of the model's own DEV fit** (right-name % / unknown-named %, clean; 10 dB):\n")
w(header(["lang", "L"]))
for lang in ("en", "ru"):
    for L in LIBS[lang]:
        row = []
        for k in names:
            c = D[k][lang]["rule"]["3|0.01"]["cells"][str(L)]
            row.append(f"{p1(c['clean']['right'])} / {p2(c['clean']['named'])}; 10 dB {p1(c['snr10']['right'])} / {p2(c['snr10']['named'])}")
        w(f"| {lang} | {L} | " + " | ".join(row) + " |")

w("\n**ru, enrolment from 3 clips (centroid, about 12 to 15 s) against one clip, 3 s probe, DEV-1 % threshold** (right-name % / unknown-named %; clean; 10 dB):\n")
w(header(["variant", "L"]))
for var, vn in (("cos", "1 clip"), ("cent3", "3-clip centroid")):
    for L in LIBS["ru"]:
        row = []
        for k in names:
            if var == "cos":
                a, b = cell(k, "ru", 3, L, "clean"), cell(k, "ru", 3, L, "snr10")
            else:
                v = D[k]["ru"]["variants"][var][f"3|{L}"]; a, b = v["clean"]["dev0.01"], v["snr10"]["dev0.01"]
            row.append(f"{p1(a['test']['right'])} / {p2(a['test']['named'])}; 10 dB {p1(b['test']['right'])} / {p2(b['test']['named'])}")
        w(f"| {vn} | {L} | " + " | ".join(row) + " |")

w("\n**Duplicate voice and 'same name, different voice' thresholds** (dedupe_big.py; TEST numbers, thresholds picked on DEV):\n")
w("| model | lang | T_dup | dup caught % (test) | different people flagged % (test) | T_q | same person raises the question % (test) | a wrong person raises it % (test) |\n|---|---|---|---|---|---|---|---|")
for k, n in MODELS:
    f = R / f"dedupe_{k}.json"
    if not f.exists(): continue
    d = json.load(open(f))
    for lang in ("ru", "en"):
        x = d[lang]
        w(f"| {n} | {lang} | {x['T_dup']} | {x['dup']['test']['caught']} | {x['dup']['test']['flagged']} | {x['T_q']} | {x['question']['test']['same_question']} | {x['question']['test']['other_random_question']} |")
        w(f"|   | {lang} stats | same-person cosine 1/5/50 % (test) {x['same_pct']['test']} | different 50/99/99.9/max {x['diff_pct']['test']} | | | | |")

print("\n".join(out))
