"""Print markdown tables from verification.json / ident.json / conv_ident.json (for the spike document)."""
import json, sys, collections
from pathlib import Path
import numpy as np
R = Path(sys.argv[1] if len(sys.argv) > 1 else "F:/nemotron-speech/speaker-id")
if (R / "verification.json").exists():
    v = json.load(open(R / "verification.json"))
    for variant in ("raw", "centred"):
        print(f"\n### verification, {variant} cosine (EER % / minDCF0.01), TEST clients\n")
        print("| model | ru | en | cross en-ru |\n|---|---|---|---|")
        for m, r in v.items():
            x = r[variant]; f = lambda k: f"{x[k]['eer']} / {x[k]['mindcf']}" if x.get(k) else "-"
            print(f"| {m} | {f('ru_test')} | {f('en_test')} | {f('cross_en_ru')} |")
    x = v[next(iter(v))]["raw"]
    print("\ntrial counts:", {k: (t['n_target'], t['n_nontarget']) for k, t in x.items() if t})
if (R / "ident.json").exists():
    d = json.load(open(R / "ident.json"))
    for lang in ("ru", "en"):
        print(f"\n### identification {lang}: closed-set top-1 (all test speakers / random 8) by seconds of speech\n")
        print("| model | 1 s | 2 s | 3 s | 5 s |\n|---|---|---|---|---|")
        for m, r in d.items():
            g = r.get(lang, {})
            print(f"| {m} | " + " | ".join(f"{g[n]['acc_closed_all']*100:.1f} / {g[n]['acc_closed_8']*100:.1f}" if n in g else "-" for n in ("1", "2", "3", "5")) + " |")
        print(f"\n### open-set {lang} (known right / known WRONG / suggested / unknown-person accepted), thresholds picked on DEV\n")
        print("| model | N s | accept thr | suggest thr | known: right | known: wrong name | known: suggested | unknown accepted |\n|---|---|---|---|---|---|---|---|")
        for m, r in d.items():
            for n, g in r.get(lang, {}).items():
                o = g.get("open", {})
                if o: print(f"| {m} | {n} | {g['thr']['accept']} | {g['thr']['suggest']} | {o['known_right']*100:.1f} | {o['known_wrong']*100:.1f} | {(o['known_suggest_right']+o['known_suggest_wrong'])*100:.1f} | {o['unk_accept']*100:.1f} |")
if (R / "conv_ident.json").exists():
    c = json.load(open(R / "conv_ident.json"))
    print("\n### live-diarizer channels: top-1 among the 4 people / among 20 enrolled, by seconds of exclusive channel speech\n")
    models = [k for k in next(iter(r for r in c if r["id"]))["id"]["1"] if k not in ("t_end_s",)]
    for lang in ("ru", "en"):
        rows = [r for r in c if r["lang"] == lang]
        if not rows: continue
        pur = np.mean([r["purity"] for r in rows])
        print(f"\n{lang}: {len(rows)} channels, mean purity {pur:.3f}\n")
        print("| model | " + " | ".join(f"{n} s" for n in (1, 2, 3, 5, 10)) + " |\n|---|---|---|---|---|---|")
        for m in models:
            cells = []
            for n in ("1", "2", "3", "5", "10"):
                xs = [r["id"][n][m] for r in rows if n in r["id"] and m in r["id"][n]]
                cells.append(f"{100*np.mean([x['top4'] for x in xs]):.0f} / {100*np.mean([x['top20'] for x in xs]):.0f} (n={len(xs)})" if xs else "-")
            print(f"| {m} | " + " | ".join(cells) + " |")

# ---- extra: noise mismatch and conversation open-set -------------------------------------------------------------
def conv_open(cfile, ifile, title):
    if not (R / cfile).exists() or not (R / ifile).exists(): return
    c = json.load(open(R / cfile)); idn = json.load(open(R / ifile))
    print(f"\n### {title}: per channel at the pooled-DEV thresholds of {ifile} (accept = FA 1 %): named correctly / named wrongly / unknown; a NOT-enrolled speaker named\n")
    print("| model | N s | thr | right name | wrong name | no name | not-enrolled speaker given a name |\n|---|---|---|---|---|---|---|")
    for m in [k for k in idn]:
        for n in ("1", "2", "3", "5", "10"):
            thr = idn[m]["ru"].get("5" if n == "10" else n, {}).get("thr", {}).get("accept")
            xs = [r["id"][n][m] for r in c if n in r["id"] and m in r["id"][n]]
            if not xs or thr is None: continue
            right = np.mean([x["top20"] == 1 and x["top_score"] >= thr for x in xs])
            wrong = np.mean([x["top20"] == 0 and x["top_score"] >= thr for x in xs])
            unk = np.mean([x["top_other"] >= thr for x in xs])
            print(f"| {m} | {n} | {thr} | {right*100:.0f} % | {wrong*100:.0f} % | {(1-right-wrong)*100:.0f} % | {unk*100:.0f} % (n={len(xs)}) |")

conv_open("conv_ident.json", "ident.json", "live channels, clean")
conv_open("conv_ident_snr10.json", "ident.json", "live channels, pink noise 10 dB SNR in the conversation (enrollment clean)")
if (R / "ident_snr10.json").exists():
    d = json.load(open(R / "ident_snr10.json"))
    for lang in ("ru", "en"):
        print(f"\n### identification {lang}, probes with pink noise 10 dB SNR (enrollment clean): closed-set top-1 all / 8, then open-set known-right / wrong / unknown-person-accepted at the CLEAN-DEV thresholds\n")
        print("| model | 1 s | 2 s | 3 s | 5 s |\n|---|---|---|---|---|")
        for m, r in d.items():
            g = r.get(lang, {})
            print(f"| {m} | " + " | ".join((f"{g[n]['acc_closed_all']*100:.1f} / {g[n]['acc_closed_8']*100:.1f}" if n in g else "-") for n in ("1", "2", "3", "5")) + " |")
