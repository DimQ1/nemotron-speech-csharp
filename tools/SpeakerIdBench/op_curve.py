"""Operating curves from the cached embeddings of eval_ident.py (run it first): for a grid of accept thresholds, on TEST clients
with random half-enrolled / half-unknown libraries (200 splits, ru and en pooled with equal weight):
  right-name rate of enrolled speakers, wrong-name rate, and the rate at which a NOT enrolled speaker is given a name.
Also with a margin rule (top1 - top2 >= m). These numbers are tuned on the test clients on purpose (they show what threshold
a given false-name rate needs); the honest DEV-chosen numbers are in ident.json.
  python op_curve.py --models campplus_zh_en_adv,titanet_small --n 2,3,5"""
import argparse, json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from eval_verification import split_of
from eval_ident import client_clips

ap = argparse.ArgumentParser(); ap.add_argument("--models", default="campplus_zh_en_adv,titanet_small,wespeaker_resnet34"); ap.add_argument("--n", default="1,2,3,5")
ap.add_argument("--snr", type=float, default=None); a = ap.parse_args()
sel = json.load(open(S.ROOT / "cv" / "selected.json")); cross = set(sel["cross"])
rng = np.random.default_rng(5)
for name in a.models.split(","):
    z = np.load(S.ROOT / "emb" / f"{name}.npz"); wc = np.load(S.ROOT / "emb" / f"win_{name}.npz")
    suffix = f"/snr{a.snr:g}" if a.snr is not None else ""
    for n in map(int, a.n.split(",")):
        sets = []
        for lang, ne in (("ru", 3), ("en", 1)):
            enrol, probes = {}, {}
            for c, files in client_clips(lang).items():
                if c in cross or split_of(c) != "test" or len(files) < ne + 1: continue
                if lang == "ru" and len(files) < 8: continue
                pk = [k for k in range(6) if f"{lang}/{c}/{n}/{k}{suffix}" in wc.files]
                if not pk: continue
                enrol[c] = S.l2n(S.l2n(np.stack([z[f"{lang}/{f.stem}"] for f in files[:ne]])).mean(0))
                probes[c] = S.l2n(np.stack([wc[f"{lang}/{c}/{n}/{k}{suffix}"] for k in pk]))
            sets.append((enrol, probes))
        grid = np.arange(0.40, 0.76, 0.02)
        print(f"\n{name}  N={n} s" + (f"  (noise {a.snr:g} dB)" if a.snr is not None else ""))
        print("thr   | right%  wrong% | not-enrolled named% || with margin>=0.05: right%  not-enrolled named%")
        acc = {t: [] for t in grid}
        for enrol, probes in sets:
            cs = sorted(enrol)
            for _ in range(200):
                perm = rng.permutation(len(cs)); kn = [cs[i] for i in perm[: len(cs) // 2]]; un = [cs[i] for i in perm[len(cs) // 2:]]
                L = np.stack([enrol[c] for c in kn])
                K = np.concatenate([probes[c] for c in kn]); ky = np.concatenate([[i] * len(probes[c]) for i, c in enumerate(kn)])
                U = np.concatenate([probes[c] for c in un])
                sk = K @ L.T; su = U @ L.T
                top_k = sk.max(1); who = sk.argmax(1); top_u = su.max(1)
                srt = np.sort(sk, 1); mk = srt[:, -1] - srt[:, -2]; srtu = np.sort(su, 1); mu = srtu[:, -1] - srtu[:, -2]
                for t in grid:
                    acc[t].append((np.mean((top_k >= t) & (who == ky)), np.mean((top_k >= t) & (who != ky)), np.mean(top_u >= t),
                                   np.mean((top_k >= t) & (who == ky) & (mk >= 0.05)), np.mean((top_u >= t) & (mu >= 0.05))))
        for t in grid:
            v = np.mean(acc[t], 0) * 100
            print(f"{t:.2f}  | {v[0]:6.1f} {v[1]:6.1f} | {v[2]:6.1f} || {v[3]:6.1f} {v[4]:6.1f}")
