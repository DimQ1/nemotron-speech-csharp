"""Compatibility map (stage 0 item 6, reduced): variance of Parakeet layer-L output explained linearly by GigaAM stage-1 layer l (context +-1 frame),
CAL fit, DEV score. usage: s2_map.py <Ls> <ls> <ctx> <lam>"""
import sys, os, json, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, fuse

Ls = [int(x) for x in sys.argv[1].split(",")]; ls = [int(x) for x in sys.argv[2].split(",")]
ctx, lam = int(sys.argv[3]), float(sys.argv[4])

def pairs(which, lang, tagX, tagZ):
    ax, az = acts.Acts(which, lang, tagX), acts.Acts(which, lang, tagZ)
    for i in range(len(ax)):
        x = fuse.stack_context(ax.clip(i), ctx, ratio=1)
        z = az.clip(i); T = min(len(x), len(z))
        yield x[:T], z[:T]

res = {}
for l in ls:
    for L in Ls:
        acc = fuse.CovAccumulator(1024 * (2 * ctx + 1), 1024)
        for lang in ("ru", "en"):
            for x, z in pairs("cal", lang, f"GS{l}", f"P{L}"):
                acc.update(x, z)
        a, b, ev = fuse.ridge(acc, lam)
        num = den = 0.0
        out = {"cal": round(ev, 3)}
        for lang in ("ru", "en"):
            n = d = 0.0
            for x, z in pairs("dev", lang, f"GS{l}", f"P{L}"):
                zh = x @ a.T + b
                n += ((zh - z) ** 2).sum(); d += ((z - z.mean(0)) ** 2).sum()
            out[lang] = round(1 - n / d, 3)
        res[f"G_s1l{l}->P{L}"] = out
        print(f"G stage1 layer {l} -> P layer {L}:", out, flush=True)
