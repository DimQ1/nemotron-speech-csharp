"""GigaAM-v4 in Parakeet-style buffered windows (left 5 s, right R s, step 0.32 s), raw head WER + saves activations.
usage: g_windowed.py <test|dev|cal> <lang> <right_s> [limit] [save]"""
import sys, os, json, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts
from alloy.gigaam import GigaAM
from alloy.windows import windowed_encode

which, lang, right = sys.argv[1], sys.argv[2], float(sys.argv[3])
limit = int(sys.argv[4]) if len(sys.argv) > 4 and sys.argv[4] != "all" else None
save = len(sys.argv) > 5
G = GigaAM(int(os.environ.get("NT", "10")))
names = clip_names(which, lang, limit)
refs, hyp_raw, hyp_e2e, mats = [], [], [], []
dur = comp = 0.0
for i, n in enumerate(names):
    c = load_clip(which, lang, n)
    t0 = time.perf_counter()
    h = windowed_encode(lambda a: G.encode(a, None), c.wav, 640, left=5.0, right=right)
    if i > 0: comp += time.perf_counter() - t0; dur += len(c.wav) / 16000
    mats.append(h); refs.append(c.ref)
    hyp_raw.append(G.decode(h, "raw")); hyp_e2e.append(G.decode(h, "e2e"))
res = {"set": which, "lang": lang, "right_s": right, "clips": len(names), "raw": wer(refs, hyp_raw)[:2], "e2e": wer(refs, hyp_e2e)[:2], "encode_rtf": comp / max(dur, 1e-9)}
print(json.dumps(res), flush=True)
json.dump([{"n": n, "ref": r, "raw": a, "e2e": b} for n, r, a, b in zip(names, refs, hyp_raw, hyp_e2e)],
          open(os.path.join(OUT, f"gwin_{which}_{lang}_{right}.json"), "w", encoding="utf-8"), ensure_ascii=False)
if save:
    acts.save(which, lang, f"GW{int(right*1000)}", names, mats)
