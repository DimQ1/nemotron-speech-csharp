"""Extract final encoder outputs of P (full attention) and G (full + block modes) for a set.
usage: extract.py <p|g> <cal|dev|test> <lang> [modes,...]   (g modes: 0 = full attention, 160/320/640 = block)"""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts

model, which, lang = sys.argv[1], sys.argv[2], sys.argv[3]
names = clip_names(which, lang)
t0 = time.time()
if model == "p":
    from alloy.parakeet import Parakeet
    P = Parakeet(r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32", threads=10)
    mats = [P.encode(load_clip(which, lang, n).wav) for n in names]
    acts.save(which, lang, "P", names, mats)
else:
    from alloy.gigaam import GigaAM
    G = GigaAM(10)
    for mode in [int(x) for x in (sys.argv[4] if len(sys.argv) > 4 else "0,640").split(",")]:
        mats = [G.encode(load_clip(which, lang, n).wav, mode or None) for n in names]
        acts.save(which, lang, f"G{mode}", names, mats)
print(model, which, lang, len(names), "clips", round(time.time() - t0), "s")
