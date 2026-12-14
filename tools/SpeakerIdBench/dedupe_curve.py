"""Library dedupe: how far apart are two voice vectors of the SAME person (built from disjoint clips) vs of DIFFERENT people?
ru: centroid of clips 1-3 vs centroid of clips 4-6 (about 15 s each); en: one clip vs one clip. TEST clients only.
Reports the similarity quantiles and, for a grid of 'same voice' thresholds, the share of same-person pairs caught (duplicate found)
and of different-person pairs wrongly flagged (a false 'is this the same person?' question).
  python dedupe_curve.py --models campplus_zh_en_adv,titanet_small"""
import argparse, json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from eval_verification import split_of
from eval_ident import client_clips
ap = argparse.ArgumentParser(); ap.add_argument("--models", default="campplus_zh_en_adv,titanet_small,wespeaker_resnet34"); a = ap.parse_args()
sel = json.load(open(S.ROOT / "cv" / "selected.json")); cross = set(sel["cross"])
for name in a.models.split(","):
    z = np.load(S.ROOT / "emb" / f"{name}.npz")
    for lang, k in (("ru", 3), ("en", 1)):
        A, B = [], []
        for c, f in client_clips(lang).items():
            if c in cross or split_of(c) != "test": continue
            if lang == "ru" and len(f) >= 6:
                A.append(S.l2n(S.l2n(np.stack([z[f"{lang}/{x.stem}"] for x in f[:3]])).mean(0))); B.append(S.l2n(S.l2n(np.stack([z[f"{lang}/{x.stem}"] for x in f[3:6]])).mean(0)))
            elif lang == "en" and len(f) >= 2:
                A.append(S.l2n(z[f"{lang}/{f[0].stem}"])); B.append(S.l2n(z[f"{lang}/{f[1].stem}"]))
        A, B = np.stack(A), np.stack(B); M = A @ B.T
        same = np.diag(M); diff = M[~np.eye(len(A), dtype=bool)]
        print(f"\n{name} {lang}: {len(A)} people; same-person sim quantiles 1/5/50/95 %: {np.percentile(same,[1,5,50,95]).round(3)}; different-person sim 50/99/99.9/max: {np.percentile(diff,[50,99,99.9,100]).round(3)}")
        print("  thr:  duplicate caught % | different people flagged %")
        for t in (0.5, 0.55, 0.6, 0.65, 0.7, 0.75):
            print(f"  {t:.2f}: {100*np.mean(same>=t):6.1f} | {100*np.mean(diff>=t):6.2f}")
