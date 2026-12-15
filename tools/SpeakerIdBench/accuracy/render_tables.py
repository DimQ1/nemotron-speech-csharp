"""Accuracy study: the markdown tables of the spike document section 14 from <ACC>/results/*.json.   python render_tables.py > tables.md"""
import json, sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
R = A.ACC / "results"
ld = lambda n: json.load(open(R / f"{n}.json"))
f = lambda x: f"{x:.1f}"
cell = lambda r: f"{r['right']:.1f} / {r['named']:.2f}"

def stage0():
    s = ld("stage0_cv"); out = []
    for lang in ("ru", "en"):
        key = "hybrid_m1" if lang == "ru" else "hybrid"; ckey = "campp_m1" if lang == "ru" else "campp"
        out.append(f"\n**{lang}** (enrolment: one clip; cell = TEST right-name % / unknown-named % at the DEV threshold for 1 % unknown-named of the same condition; hybrid, then CAM++ alone)\n")
        out.append("| condition | hybrid L=20 | L=100 | L=300 | CAM++ L=20 | L=100 | L=300 | hybrid L=100 with the shipped rule T(L) |\n|---|---|---|---|---|---|---|---|")
        for k, v in s[lang].items():
            h, c = v[key], v[ckey]
            out.append(f"| {v['label']} | " + " | ".join(cell(h[L]) for L in ("20", "100", "300")) + " | " + " | ".join(cell(c[L]) for L in ("20", "100", "300")) + f" | {cell(h['100']['extra']['shipped'])} (T {h['100']['extra']['shipped']['T']}) |")
        if lang == "ru":
            out.append("\nru, enrolment from 3 clips of the same session (centroid), hybrid:\n\n| condition | L=20 | L=100 | L=300 |\n|---|---|---|---|")
            for k, v in s[lang].items(): out.append(f"| {v['label']} | " + " | ".join(cell(v['hybrid_m3'][L]) for L in ("20", "100", "300")) + " |")
    return "\n".join(out)

def vox():
    v = ld("vox"); out = ["\n| condition | probe | L=20 | L=100 | L=300 |\n|---|---|---|---|---|"]
    for lab, x in v.items():
        for k in ("probe 2 s", "probe 3 s", "probe 5.5 s", "probe 8 s"):
            if k in x: out.append(f"| {lab} | {k[6:]} | " + " | ".join(f"{x[k][L]['shipped']['right']:.1f} / {x[k][L]['shipped']['named']:.1f} (in-sample T {x[k][L]['in_sample']['T']})" for L in ("20", "100", "300")) + " |")
    return "\n".join(out)

def t_stage0_compact():
    s = ld("stage0_cv"); out = []
    for lang in ("ru", "en"):
        key = "hybrid_m1" if lang == "ru" else "hybrid"; ckey = "campp_m1" if lang == "ru" else "campp"
        out.append(f"\n**{lang}**\n\n| condition | hybrid L=20 | hybrid L=100 | hybrid L=300 | CAM++ alone L=100 | hybrid L=100, shipped line (3 s) |\n|---|---|---|---|---|---|")
        for k, v in s[lang].items():
            h = v[key]; e = h["100"]["extra"]["shipped"]
            out.append(f"| {v['label']} | " + " | ".join(cell(h[L]) for L in ("20", "100", "300")) + f" | {cell(v[ckey]['100'])} | {cell(e)} |")
    return "\n".join(out)

def t_long():
    s = ld("s1_long")["ru"]; names = ["3 s", "live hop 1 s, 5 s (3 windows)", "2.5 s hop, 5.5 s (2 windows)", "one pass 5 s", "live hop 1 s, 8 s (6 windows)", "2.5 s hop, 8 s (3 windows)", "one pass 8 s"]
    out = ["| probe (ru, one-clip enrolment) | clean L=20 | clean L=100 | 10 dB L=20 | 10 dB L=100 | call L=20 | call L=100 |\n|---|---|---|---|---|---|---|"]
    for m in (1, 3):
        if m == 3: out.append("| **enrolment from 3 clips** | | | | | | |")
        for n in names:
            row = []
            for c in ("clean", "snr10", "call_wb"):
                r = s[f"{c}|m{m}"][n]; row += [cell(r["20"]), cell(r["100"])]
            out.append(f"| {n} | " + " | ".join(row) + " |")
    return "\n".join(out)

def t_multi():
    s = ld("s1_multivector")["ru"]; out = ["| ru, 3 s probe, L=100 | " + " | ".join(s.keys()) + " |\n|---|" + "---|" * len(s)]
    for n in s["clean"]: out.append(f"| {n} | " + " | ".join(cell(s[c][n]["100"]) for c in s) + " |")
    return "\n".join(out)

def t_weight():
    s = ld("s1_weight"); out = ["| w (CAM++ share) | " + " | ".join(f"ru {c}" for c in ("clean", "snr10", "call_wb", "reverb", "babble10")) + " | " + " | ".join(f"en {c}" for c in ("clean", "snr10", "call_wb", "reverb", "babble10")) + " | ru DEV mean | en DEV mean |\n|---|" + "---|" * 12]
    for w in s["ru"]:
        row = []; dm = []
        for lang in ("ru", "en"):
            row += [f"{s[lang][w][c]['100']['right']:.1f}" for c in ("clean", "snr10", "call_wb", "reverb", "babble10")]
            dm.append(sum(s[lang][w][c]['100']['dev_right'] for c in ("clean", "snr10", "call_wb", "reverb", "babble10")) / 5)
        out.append(f"| {w} | " + " | ".join(row) + f" | {dm[0]:.1f} | {dm[1]:.1f} |")
    return "\n".join(out)

def t_rules():
    s = ld("rule_eval"); out = []
    for lang in ("ru", "en"):
        out.append(f"\n**{lang}**, L=100 (TEST right % / unknown-named %), thresholds NOT fitted per condition\n\n| probe | shipped line (0.455 + 0.062 log10 L, flat 5 s bonus) | the language's line + new length ramp | ru line for every language (what 'auto' would be) |\n|---|---|---|---|")
        for k, v in s[lang].items():
            e = v["res"]["100"]["extra"]; out.append(f"| {v['label']} | {cell(e['shipped'])} | {cell(e['lang'])} | {cell(e['auto(ru rule)'])} |")
    return "\n".join(out)

def t_asnorm():
    s = ld("s1_final"); out = ["| language | scoring | rule fitted on the clean DEV impostors (a, b) | mean right over clean / 10 dB / call / reverb / babble at L=100 | highest unknown-named of the five |\n|---|---|---|---|---|"]
    for lang in ("ru", "en"):
        for name, v in s[lang].items():
            ev = v["eval"]; cs = ("clean", "snr10", "call_wb", "reverb", "babble10")
            mr = sum(ev[c]["100"]["clean"]["right"] for c in cs) / 5; mx = max(ev[c]["100"]["clean"]["named"] for c in cs)
            out.append(f"| {lang} | {name} | {v['fit_clean'][0]:.3f}, {v['fit_clean'][1]:.3f} | {mr:.1f} | {mx:.2f} |")
    return "\n".join(out)

def t_asnorm_cond():
    s = ld("s1_asnorm"); out = []
    for lang in ("ru", "en"):
        out.append(f"\n**{lang}** (L=100, per-condition DEV threshold, cell = right / unknown-named)\n\n| condition | no norm | clean cohort k=100 | clean cohort k=200 | mixed-condition cohort k=200 |\n|---|---|---|---|---|")
        for c in s[lang]:
            r = s[lang][c]; out.append(f"| {c} | {cell(r['none']['100'])} | {cell(r['clean k=100']['100'])} | {cell(r['clean k=200']['100'])} | {cell(r['mixed k=200']['100'])} |")
    return "\n".join(out)

def t_vox_base():
    v = ld("vox"); out = ["| condition | probe | L=20 | L=100 | L=300 | T at 1 % in these draws (L=20 / 100) |\n|---|---|---|---|---|---|"]
    for lab in ("clean", "10 dB", "call", "call both coded"):
        for k in ("probe 2 s", "probe 3 s", "probe 5.5 s", "probe 8 s"):
            if k in v[lab]:
                x = v[lab][k]; out.append(f"| {lab} | {k[6:]} | " + " | ".join(f"{x[L]['shipped']['right']:.1f} / {x[L]['shipped']['named']:.1f}" for L in ("20", "100", "300")) + f" | {x['20']['in_sample']['T']} / {x['100']['in_sample']['T']} |")
    return "\n".join(out)

def t_vox_enrol():
    v = ld("vox"); out = ["| enrolment | clean L=20 | clean L=100 | 10 dB L=20 | 10 dB L=100 | call L=20 | call L=100 |\n|---|---|---|---|---|---|---|"]
    for n in ("enrol 1 sessions cent (3 s)", "enrol 2 sessions cent (3 s)", "enrol 2 sessions max (3 s)", "enrol 2 sessions topk2 (3 s)", "enrol 3 sessions cent (3 s)", "enrol 3 sessions max (3 s)", "enrol 3 sessions topk2 (3 s)"):
        row = []
        for lab in ("clean", "10 dB", "call"): row += [f"{v[lab][n][L]['shipped']['right']:.1f}" for L in ("20", "100")]
        out.append(f"| {n[7:-6]} | " + " | ".join(row) + " |")
    return "\n".join(out)

def t_vox_asnorm():
    v = ld("vox"); out = ["| condition (3 s probe, one session) | dot product, T at 1 % in-sample: right % (T) | adaptive s-norm, shipped cohort k=200, T at 1 % in-sample: right % (T) | s-norm with the Common Voice rule: right % / unknown-named % |\n|---|---|---|---|"]
    for lab in ("clean", "10 dB", "call"):
        a = v[lab]["probe 3 s"]["20"]["in_sample"]; b = v[lab]["asnorm shipped cohort, 3 s, enrol 1 sessions"]["20"]
        out.append(f"| {lab}, L=20 | {a['right']} ({a['T']}) | {b['in_sample']['right']} ({b['in_sample']['T']}) | {b['shipped']['right']} / {b['shipped']['named']} |")
    return "\n".join(out)

def t_enrol_bonus():
    e = ld("enrol_bonus"); out = ["| enrolment bonus | clean | 10 dB | call | reverb | babble | 1 s overlap | clean L=20 | clean L=300 |\n|---|---|---|---|---|---|---|---|---|"]
    for b, row in e.items():
        out.append(f"| +{b} | " + " | ".join(f"{row[c]['100'][0]:.1f} / {row[c]['100'][1]:.2f}" for c in ("clean", "snr10", "call_wb", "reverb", "babble10", "ovl33")) + f" | {row['clean']['20'][0]:.1f} / {row['clean']['20'][1]:.2f} | {row['clean']['300'][0]:.1f} / {row['clean']['300'][1]:.2f} |")
    return "\n".join(out)

def t_ru_final():
    e = ld("ru_final_rule"); out = ["| ru, 3-clip enrolment, 3 s probe | today (shipped line, flat bonus) L=20 | L=100 | L=300 | after (ru line + ramp + 0.03) L=20 | L=100 | L=300 |\n|---|---|---|---|---|---|---|"]
    for c, lab in (("clean", "clean"), ("snr10", "10 dB"), ("call_wb", "call"), ("reverb", "reverb"), ("babble10", "babble 10 dB"), ("ovl33", "1 s overlap")):
        r = e[f"all3s|{c}"]; out.append(f"| {lab} | " + " | ".join(f"{r[L]['today']['right']:.1f} / {r[L]['today']['named']:.2f}" for L in ("20", "100", "300")) + " | " + " | ".join(f"{r[L]['final']['right']:.1f} / {r[L]['final']['named']:.2f}" for L in ("20", "100", "300")) + " |")
    out.append("\n| ru, 8 s probe (6 windows, hop 1 s), persons with 8 s of probe speech | today L=20 | L=100 | after L=20 | L=100 |\n|---|---|---|---|---|")
    for m in (1, 3):
        for c, lab in (("clean", "clean"), ("snr10", "10 dB"), ("call_wb", "call")):
            r = e[f"{c}|m{m}|live hop 1 s, 8 s (6 windows)"]
            out.append(f"| {lab}, enrolment {m} clip(s) | " + " | ".join(f"{r[L]['today']['right']:.1f} / {r[L]['today']['named']:.2f}" for L in ("20", "100")) + " | " + " | ".join(f"{r[L]['final']['right']:.1f} / {r[L]['final']['named']:.2f}" for L in ("20", "100")) + " |")
    return "\n".join(out)

def t_snr():
    s = ld("snr_rule"); out = []
    for lang in ("ru", "en"):
        c = s[lang]; out.append(f"\n**{lang}**: chosen on DEV REF {c['chosen']['ref']} dB, gamma {c['chosen']['gamma']}; pooled rule {c['rule']['a']:.3f} + {c['rule']['b']:.3f} log10 L (without the bonus {c['rule_no_bonus']['a']:.3f} + {c['rule_no_bonus']['b']:.3f}); L=100, cell = right / unknown-named\n\n| condition | pooled rule, no bonus | pooled rule + noise bonus |\n|---|---|---|")
        for k in c["eval"]:
            out.append(f"| {k} | {cell(c['eval_no_bonus'][k]['100']['extra']['rule'])} | {cell(c['eval'][k]['100']['extra']['rule'])} |")
    return "\n".join(out)

def t_quality():
    s = ld("s1_quality")["ru"]["rows"]; out = ["| ru, 8 s live probe (6 windows), L=100, one-clip enrolment | clean | 10 dB | call | windows rejected clean / 10 dB / call (%) |\n|---|---|---|---|---|"]
    for n, row in s.items():
        out.append(f"| {n} | " + " | ".join(cell(row[f"{c}|m1"]["res"]["100"]) for c in ("clean", "snr10", "call_wb")) + " | " + " / ".join(f"{row[f'{c}|m1']['rejected_windows']:.0f}" for c in ("clean", "snr10", "call_wb")) + " |")
    return "\n".join(out)

if __name__ == "__main__":
    import sys
    for fn in sys.argv[1:] or ["t_stage0_compact"]: print(f"\n### {fn}\n", globals()[fn]())
