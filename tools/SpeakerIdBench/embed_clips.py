"""Embed every downloaded CV clip (speech-only frames) with every candidate model and cache to <root>/emb/<model>.npz.
  python embed_clips.py [--models a,b] [--threads 4]
Incremental: clips already in the cache are skipped. Not a timing run (see bench_cost.py)."""
import argparse, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

ap = argparse.ArgumentParser(); ap.add_argument("--models", default=",".join(S.MODELS)); ap.add_argument("--threads", type=int, default=4)
a = ap.parse_args()
files = sorted((S.ROOT / "cv").glob("*/*.wav"))
(S.ROOT / "emb").mkdir(exist_ok=True)
for name in a.models.split(","):
    out = S.ROOT / "emb" / f"{name}.npz"
    cache = dict(np.load(out)) if out.exists() else {}
    todo = [f for f in files if f"{f.parent.name}/{f.stem}" not in cache]
    if not todo: continue
    mod = S.SpeakerModel(name, a.threads)
    for i, f in enumerate(todo):
        cache[f"{f.parent.name}/{f.stem}"] = mod.embed(S.speech_only(S.load_wav(f)))
        if i % 300 == 0: print(name, i, len(todo), flush=True)
    np.savez(out, **cache)
    print("saved", name, len(cache), flush=True)
