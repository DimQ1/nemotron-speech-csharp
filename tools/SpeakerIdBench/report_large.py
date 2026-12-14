"""Markdown tables for the 'Large libraries' section from large_library.py's results.json.
  python report_large.py [results.json] > report_large.md
"""
import json, sys
from pathlib import Path
R = json.load(open(sys.argv[1] if len(sys.argv) > 1 else "F:/nemotron-speech/speaker-id/big/results.json"))
P = lambda x: f"{100 * x:.1f}"
P2 = lambda x: f"{100 * x:.2f}"
CONDS = ("clean", "snr10")
out = []
w = out.append


def lens_libs(res):
    cells = [k for k in res["cells"]]
    lens = sorted({int(k.split("|")[0]) for k in cells}); libs = sorted({int(k.split("|")[1]) for k in cells})
    return lens, libs


for lang, res in R.items():
    lens, libs = lens_libs(res); info = res["info"]
    w(f"\n#### {lang}: pools\n")
    w(f"DEV {info['elig_dev']} enrollable people (+{info['single_dev']} single-clip), TEST {info['elig_test']} (+{info['single_test']}); "
      f"libraries drawn per cell: {info['draws']}.\n")
    w("| probe | side | probes | people with a probe | of which known to be enrollable |\n|---|---|---|---|---|")
    for k, v in info["probes"].items():
        n, cond = k.split("|")
        if cond != "clean": continue
        for s in ("dev", "test"): w(f"| {n} s | {s} | {v[s]['n']} | - | {v[s]['owners']} (of {info['elig_' + s]}) |")
    # T1 fixed thresholds
    for cond in CONDS:
        w(f"\n#### {lang}, {cond}: fixed thresholds accept 0.58 / suggest 0.50 (TEST)\n")
        w("| probe | library | right % | wrong % | maybe % | unknown % | unknown-named % | unknown-maybe % |\n|---|---|---|---|---|---|---|---|")
        for n in lens:
            for L in libs:
                m = res["cells"][f"{n}|{L}"][cond]["fixed"]
                w(f"| {n} s | {L} | {P(m['right'])} | {P2(m['wrong'])} | {P(m['maybe'])} | {P(m['unknown'])} | {P2(m['named'])} | {P(m['imp_maybe'])} |")
    # T2 DEV picked
    for cond in CONDS:
        w(f"\n#### {lang}, {cond}: accept threshold picked on DEV for 1 % / 0.5 % unknown-named, TEST result\n")
        w("| probe | library | T(1%) | right % | wrong % | maybe % | unk-named % | T(0.5%) | right % | unk-named % |\n|---|---|---|---|---|---|---|---|---|---|")
        for n in lens:
            for L in libs:
                c = res["cells"][f"{n}|{L}"][cond]; a, b = c["dev0.01"], c["dev0.005"]
                w(f"| {n} s | {L} | {a['T']:.3f} | {P(a['test']['right'])} | {P2(a['test']['wrong'])} | {P(a['test']['maybe'])} | {P2(a['test']['named'])} | {b['T']:.3f} | {P(b['test']['right'])} | {P2(b['test']['named'])} |")
    # rule
    w(f"\n#### {lang}: rule T(L) = a + b*log10(L), fitted on DEV (clean+noisy pooled)\n")
    w("| probe | target | a | b | L | T(DEV exact) | T(rule) | clean: right / unk-named % | 10 dB: right / unk-named % |\n|---|---|---|---|---|---|---|---|---|")
    for key, rr in res["rule"].items():
        n, t = key.split("|")
        for L in libs:
            c = rr["cells"][str(L)]
            w(f"| {n} s | {float(t) * 100:g} % | {rr['a']:.3f} | {rr['b']:.3f} | {L} | {rr['T_dev'][str(L)]:.3f} | {c['T']:.3f} | {P(c['clean']['right'])} / {P2(c['clean']['named'])} | {P(c['snr10']['right'])} / {P2(c['snr10']['named'])} |")
    # margin
    for cond in CONDS:
        w(f"\n#### {lang}, {cond}: margin rule (best - second >= m)\n")
        w("| probe | library | 0.58, no margin: right / unk-named | m=0.05: right / maybe / unk-named | m=0.08: right / maybe / unk-named | DEV-1%: T, right, unk-named | DEV-1% + m=0.05: T, right, unk-named | DEV-1% + m=0.08: T, right, unk-named |\n|---|---|---|---|---|---|---|---|")
        for n in lens:
            for L in libs:
                c = res["cells"][f"{n}|{L}"][cond]; f = c["fixed"]
                m5, m8 = c["margin0.05_fixed"], c["margin0.08_fixed"]; d0 = c["dev0.01"]; d5 = c["margin0.05_dev0.01"]; d8 = c["margin0.08_dev0.01"]
                w(f"| {n} s | {L} | {P(f['right'])} / {P2(f['named'])} | {P(m5['right'])} / {P(m5['maybe'])} / {P2(m5['named'])} | {P(m8['right'])} / {P(m8['maybe'])} / {P2(m8['named'])} | "
                  f"{d0['T']:.3f}, {P(d0['test']['right'])}, {P2(d0['test']['named'])} | {d5['T']:.3f}, {P(d5['test']['right'])}, {P2(d5['test']['named'])} | {d8['T']:.3f}, {P(d8['test']['right'])}, {P2(d8['test']['named'])} |")
    # recent first
    for cond in CONDS:
        w(f"\n#### {lang}, {cond}: 'recent people first' (10 most recent use T_r, the rest T_o; unknown-named 1 % on DEV)\n")
        w("| probe | library | single T: T, right(recent) / right(old) / unk-named | T_r=0.58: T_o, right(recent) / right(old) / unk-named | T_r=T(20): T_r, T_o, right(recent) / right(old) / unk-named |\n|---|---|---|---|---|")
        for n in lens:
            for L in libs:
                c = res["cells"][f"{n}|{L}"][cond]
                if "recent" not in c: continue
                r = c["recent"]; s = r["single_0.01"]; f = r["fixed_0.01"]; q = r.get("n20_0.01")
                row = f"| {n} s | {L} | {s['T']:.3f}, {P(s['test']['right_recent'])} / {P(s['test']['right_old'])} / {P2(s['test']['named'])} | {f['T_o']:.3f}, {P(f['test']['right_recent'])} / {P(f['test']['right_old'])} / {P2(f['test']['named'])} | "
                row += (f"{q['T_r']:.3f}, {q['T_o']:.3f}, {P(q['test']['right_recent'])} / {P(q['test']['right_old'])} / {P2(q['test']['named'])} |" if q else "- |")
                w(row)
    # variants
    if res.get("variants"):
        for cond in CONDS:
            w(f"\n#### {lang}, {cond}: score variants at the DEV-1 % threshold (TEST right % / unknown-named %)\n")
            vs = list(res["variants"])
            w("| probe | library | cos (clip 1) | " + " | ".join(vs) + " |\n|---|---|---|" + "---|" * len(vs))
            for n in lens:
                for L in libs:
                    c = res["cells"][f"{n}|{L}"][cond]["dev0.01"]
                    row = f"| {n} s | {L} | {P(c['test']['right'])} / {P2(c['test']['named'])} (T {c['T']:.3f}) |"
                    for v in vs:
                        x = res["variants"][v].get(f"{n}|{L}", {}).get(cond, {}).get("dev0.01")
                        row += f" {P(x['test']['right'])} / {P2(x['test']['named'])} (T {x['T']:.3f}) |" if x else " - |"
                    w(row)
print("\n".join(out))
