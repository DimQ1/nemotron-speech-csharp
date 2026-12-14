"""Score-level fusion of two speaker-embedding models for the large-library study (section 12): the average of the two cosines is
the dot product of the concatenated unit vectors divided by 2, so concat(l2n(a), l2n(b)) / sqrt(2) is a unit vector whose cosine
IS the average of the two model cosines. (For the 3-clip ru centroid the concatenated centroid is used: the cosine of
concatenated centroids, not exactly the average of two centroid cosines; the difference is far below the noise of the study.)
Reads two embed_big.py output folders (same keys), writes <out>/<lang>_s0.npz with 2 x 192 = 384-d vectors.
  python make_fused_emb.py --a F:/.../titanet/emb/campplus_zh_en_adv --b F:/.../titanet/emb/titanet_large --out F:/.../titanet/emb/fuse_campplus_titanet_large"""
import argparse, json
from pathlib import Path
import numpy as np

ap = argparse.ArgumentParser(); ap.add_argument("--a", required=True); ap.add_argument("--b", required=True); ap.add_argument("--out", required=True)
ap.add_argument("--selected", default="F:/nemotron-speech/speaker-id/big/selected.json")
a = ap.parse_args()
O = Path(a.out); O.mkdir(parents=True, exist_ok=True)


def l2n(x): return x / (np.linalg.norm(x, axis=-1, keepdims=True) + 1e-12)


def load(d):
    out = {}
    for f in sorted(Path(d).glob("*_s*.npz")): out.update(dict(np.load(f)))
    return out


za, zb = load(a.a), load(a.b)
res = {}
for k, va in za.items():
    if k.endswith("|bad"): res[k] = va
    elif k in zb and not (k.endswith("|bad")):
        res[k] = np.zeros((0, 384), np.float32) if len(va) == 0 else (np.concatenate([l2n(va), l2n(zb[k])], axis=-1) / np.sqrt(2)).astype(np.float32)
sel = json.load(open(a.selected))
for lang in ("en", "ru"):
    cl = set(sel[lang])
    np.savez(O / f"{lang}_s0.npz", **{k: v for k, v in res.items() if k.split("|")[0] in cl})
print("fused", len(res), "keys ->", O)
