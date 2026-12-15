"""Stage 0, ru cross-session set from the maintainer's History: embeds the exclusive speech of NAMED people (history_scan.py plan) in place.
READ-ONLY: audio is decoded in memory from the History folder and never copied; only vectors and pseudonymous labels (P1.., R1..) are written
to <out>/history_vectors.npz. Windows of 3 s are cut as VoiceSpeech.Windows does (pieces of the exclusive ranges concatenated, a last piece
>= 1.5 s), at most 90 s per (person, recording), spread evenly.
  python history_embed.py --root "%LOCALAPPDATA%/VoiceType/sessions" --out F:/.../accuracy/history
"""
import argparse, ctypes, json, os, sys
from pathlib import Path
import numpy as np
import soundfile as sf
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A

def windows(ranges, budget):
    allw, pieces, filled = [], [], 0.0
    for s, e in ranges:
        st = s
        while st < e - 1e-6:
            take = min(3.0 - filled, e - st); pieces.append((st, st + take)); filled += take; st += take
            if filled >= 3.0 - 1e-6: allw.append(pieces); pieces, filled = [], 0.0
    if filled >= 1.5: allw.append(pieces)
    mx = max(1, int(budget // 3))
    if len(allw) <= mx: return allw
    return [allw[int((i + 0.5) * len(allw) / mx)] for i in range(mx)]

def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--root", required=True); ap.add_argument("--out", required=True)
    a = ap.parse_args()
    try: ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)
    except Exception: pass
    out = Path(a.out); plan = json.load(open(out / "history_plan.json")); mp = json.load(open(out / "private" / "mapping.json"))
    rev = {v: k for k, v in mp["recordings"].items()}; root = Path(a.root)
    mod = A.Hybrid(1); res = {}; info = {}
    for p, recs in plan.items():
        for r, v in recs.items():
            f = root / rev[r] / v["audio"]
            if not f.exists() or v["seconds"] < 3: continue            # audio no longer kept: nothing to read
            x, sr = sf.read(str(f), dtype="float32"); assert sr == 16000
            if x.ndim > 1: x = x.mean(1)
            ws = windows(v["ranges"], 90)
            vecs, qs = [], []
            for pcs in ws:
                seg = np.concatenate([x[int(round(s * 16000)): int(round(e * 16000))] for s, e in pcs])
                vecs.append(mod.embed(seg)); qs.append(A.quality(seg))
            if vecs:
                res[f"{p}|{r}"] = np.stack(vecs); res[f"{p}|{r}|q"] = np.stack(qs); info[f"{p}|{r}"] = dict(windows=len(vecs), speech_s=round(v["seconds"], 1))
    np.savez(out / "history_vectors.npz", **res)
    json.dump(info, open(out / "history_vectors_info.json", "w"), indent=1)
    print(json.dumps(info, indent=0))

if __name__ == "__main__": main()
