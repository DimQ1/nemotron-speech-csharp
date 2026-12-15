"""Quality features (acc_common.quality) of the 3 s probe windows of the ORIGINAL embeddings (clean and 10 dB pink, seeds as embed_big.py), no model run.
Output <ACC>/emb/<lang>_qbase_s0.npz with keys <client>|w3|<k>|<clean|snr10>|q.    python quality_base.py --lang ru"""
import argparse, ctypes, json, sys, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import spkid_common as S
from eval_ident import pink_noise

ap = argparse.ArgumentParser(); ap.add_argument("--lang", required=True); a = ap.parse_args()
try: ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)
except Exception: pass
sel = json.load(open(A.BIG / "selected.json"))[a.lang]
base = np.load(A.ROOT / "titanet" / "emb" / "fuse_campplus_titanet_small" / f"{a.lang}_s0.npz")
keys = {k for k in base.files if "|w3|" in k and k.endswith("|clean")}
have = sorted({k.split("|")[0] for k in keys}); out = {}
for c in have:
    _, probe = A.client_audio(a.lang, c, sel[c]); L = 3 * S.SR
    for k in range(2):
        if f"{c}|w3|{k}|clean" not in keys: continue
        seg = probe[k * L:(k + 1) * L]; key = f"{c}|w3|{k}"
        if len(seg) < L: continue
        nz = pink_noise(len(seg), np.random.default_rng(zlib.crc32(key.encode())))
        out[key + "|clean|q"] = A.quality(seg)
        out[key + "|snr10|q"] = A.quality((seg + nz * np.sqrt(np.mean(seg ** 2)) * 10 ** (-10 / 20)).astype(np.float32))
np.savez(A.ACC / "emb" / f"{a.lang}_qbase_s0.npz", **out); print(a.lang, len(out))
