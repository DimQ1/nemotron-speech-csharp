"""Compact tables for docs/research/asr/speaker-identification-spike.md section 11 from results.json (all TEST numbers).
  python doc_tables.py [results.json] > doc_tables.md
"""
import json, sys
R = json.load(open(sys.argv[1] if len(sys.argv) > 1 else "F:/nemotron-speech/speaker-id/big/results.json"))
p = lambda x: f"{100 * x:.1f}"
p2 = lambda x: f"{100 * x:.2f}"
o = []
w = o.append
LENS = (2, 3, 5)


def cells(lang):
    return R[lang]["info"]["libs"]


w("### T1 fixed thresholds 0.58 / 0.50\n")
w("| lang | probe | library | clean: right | wrong | maybe | unknown-named | unknown-maybe | 10 dB: right | wrong | unknown-named |\n|---|---|---|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in LENS:
        for L in cells(lang):
            c = R[lang]["cells"][f"{n}|{L}"]; a, b = c["clean"]["fixed"], c["snr10"]["fixed"]
            w(f"| {lang} | {n} s | {L} | {p(a['right'])} | {p2(a['wrong'])} | {p(a['maybe'])} | {p2(a['named'])} | {p(a['imp_maybe'])} | {p(b['right'])} | {p2(b['wrong'])} | {p2(b['named'])} |")
w("\n### T2 accept threshold picked on DEV (per probe length, library size and condition)\n")
w("| lang | probe | library | clean 1 %: T | right | wrong | maybe | unknown-named | clean 0.5 %: T | right | unknown-named | 10 dB 1 %: T | right | wrong | unknown-named | 10 dB 0.5 %: T | right | unknown-named |\n|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in LENS:
        for L in cells(lang):
            c = R[lang]["cells"][f"{n}|{L}"]; a1, a5, b1, b5 = c["clean"]["dev0.01"], c["clean"]["dev0.005"], c["snr10"]["dev0.01"], c["snr10"]["dev0.005"]
            w(f"| {lang} | {n} s | {L} | {a1['T']:.3f} | {p(a1['test']['right'])} | {p2(a1['test']['wrong'])} | {p(a1['test']['maybe'])} | {p2(a1['test']['named'])} | {a5['T']:.3f} | {p(a5['test']['right'])} | {p2(a5['test']['named'])} | "
              f"{b1['T']:.3f} | {p(b1['test']['right'])} | {p2(b1['test']['wrong'])} | {p2(b1['test']['named'])} | {b5['T']:.3f} | {p(b5['test']['right'])} | {p2(b5['test']['named'])} |")
w("\n### T3 suggest threshold (DEV: 5 % of impostors reach it) and what it gives at accept = DEV 1 %\n")
w("| lang | probe | library | T_accept | T_suggest | clean: maybe | of which right | impostors that get a suggestion |\n|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in LENS:
        for L in cells(lang):
            c = R[lang]["cells"][f"{n}|{L}"]["clean"]["dev0.01"]; t = c["test"]
            w(f"| {lang} | {n} s | {L} | {c['T']:.3f} | {c['T_sug']:.3f} | {p(t['maybe'])} | {p(t['maybe_right'])} | {p(t['imp_maybe'])} |")
w("\n### T4 rule T(L) = a + b log10(L) fitted on DEV (clean + 10 dB impostors pooled); a, b and the TEST check\n")
w("| lang | probe | target | a | b | L | T(DEV exact) | T(rule) | clean: right | unknown-named | 10 dB: right | unknown-named |\n|---|---|---|---|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in LENS:
        for t in ("0.01", "0.005"):
            r = R[lang]["rule"][f"{n}|{t}"]
            for L in cells(lang):
                c = r["cells"][str(L)]
                w(f"| {lang} | {n} s | {float(t) * 100:g} % | {r['a']:.3f} | {r['b']:.3f} | {L} | {r['T_dev'][str(L)]:.3f} | {c['T']:.3f} | {p(c['clean']['right'])} | {p2(c['clean']['named'])} | {p(c['snr10']['right'])} | {p2(c['snr10']['named'])} |")
w("\n### T5 margin rule: fixed 0.58 and DEV-1 % threshold re-picked with the margin\n")
w("| lang | probe | cond | library | 0.58: right / unk-named | +m 0.05: right / unk-named | +m 0.08: right / unk-named | DEV-1 %: T, right / unk-named | DEV-1 % + m 0.05: T, right / unk-named | DEV-1 % + m 0.08: T, right / unk-named |\n|---|---|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in (3,):
        for cond in ("clean", "snr10"):
            for L in cells(lang):
                c = R[lang]["cells"][f"{n}|{L}"][cond]; f, m5, m8, d0, d5, d8 = c["fixed"], c["margin0.05_fixed"], c["margin0.08_fixed"], c["dev0.01"], c["margin0.05_dev0.01"], c["margin0.08_dev0.01"]
                w(f"| {lang} | {n} s | {cond} | {L} | {p(f['right'])} / {p2(f['named'])} | {p(m5['right'])} / {p2(m5['named'])} | {p(m8['right'])} / {p2(m8['named'])} | {d0['T']:.3f}, {p(d0['test']['right'])} / {p2(d0['test']['named'])} | "
                  f"{d5['T']:.3f}, {p(d5['test']['right'])} / {p2(d5['test']['named'])} | {d8['T']:.3f}, {p(d8['test']['right'])} / {p2(d8['test']['named'])} |")
w("\n### T6 recent people first (3 s), TEST: right-name rate for a probe of one of the 10 recent / of an older person; unknown-named\n")
w("| lang | cond | library | single threshold: T, recent / old / unk-named | tier A (recent 0.58, rest T_o): T_o, recent / old / unk-named | tier B (recent = T(20), rest T_o): T_r, T_o, recent / old / unk-named |\n|---|---|---|---|---|---|")
for lang in R:
    for cond in ("clean", "snr10"):
        for L in cells(lang):
            r = R[lang]["cells"][f"3|{L}"][cond].get("recent")
            if not r: continue
            s, f, q = r["single_0.01"], r["fixed_0.01"], r.get("n20_0.01")
            qq = f"{q['T_r']:.3f}, {q['T_o']:.3f}, {p(q['test']['right_recent'])} / {p(q['test']['right_old'])} / {p2(q['test']['named'])}" if q else "-"
            w(f"| {lang} | {cond} | {L} | {s['T']:.3f}, {p(s['test']['right_recent'])} / {p(s['test']['right_old'])} / {p2(s['test']['named'])} | {f['T_o']:.3f}, {p(f['test']['right_recent'])} / {p(f['test']['right_old'])} / {p2(f['test']['named'])} | {qq} |")
w("\n### T7 score variants at the DEV-1 % threshold (TEST right / unknown-named)\n")
for lang in R:
    vs = list(R[lang]["variants"])
    w(f"\n{lang}\n\n| probe | cond | library | cos, clip 1 | " + " | ".join(vs) + " |\n|---|---|---|---|" + "---|" * len(vs))
    for n in LENS:
        for cond in ("clean", "snr10"):
            for L in cells(lang):
                c = R[lang]["cells"][f"{n}|{L}"][cond]["dev0.01"]
                row = f"| {n} s | {cond} | {L} | {p(c['test']['right'])} / {p2(c['test']['named'])} |"
                for v in vs:
                    x = R[lang]["variants"][v][f"{n}|{L}"][cond]["dev0.01"]
                    row += f" {p(x['test']['right'])} / {p2(x['test']['named'])} |"
                w(row)
w("\n### T9 recommended rule T(L) = 0.48 + 0.06 log10(L), suggest = T - 0.055, TEST\n")
w("| lang | probe | library | T | clean: right | wrong | maybe | unknown-named | unknown-maybe | 10 dB: right | maybe | unknown-named |\n|---|---|---|---|---|---|---|---|---|---|---|---|")
for lang in R:
    for n in LENS:
        for L in cells(lang):
            c = R[lang]["rule_check"]["0.48,0.06"][f"{n}|{L}"]; a, b = c["clean"], c["snr10"]
            w(f"| {lang} | {n} s | {L} | {a['T']:.3f} | {p(a['right'])} | {p2(a['wrong'])} | {p(a['maybe'])} | {p2(a['named'])} | {p(a['imp_maybe'])} | {p(b['right'])} | {p(b['maybe'])} | {p2(b['named'])} |")
w("\n### T8 pools and statistics\n")
for lang in R:
    i = R[lang]["info"]; w(f"{lang}: DEV {i['elig_dev']} enrollable + {i['single_dev']} impostor-only people, TEST {i['elig_test']} + {i['single_test']}; draws {i['draws']}")
    for k, v in i["probes"].items():
        if k.endswith("clean"): w(f"  {k.split('|')[0]} s probes: DEV {v['dev']['n']} ({v['dev']['owners']} enrollable owners), TEST {v['test']['n']} ({v['test']['owners']} owners)")
print("\n".join(o))
