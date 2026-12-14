"""Writes the parity reference for a C# port of TitaNet (section 12): a few 16 kHz mono PCM16 wavs and, per model, the
expected NeMo log-mel features (first clip only) and the raw / L2-normalised 192-d embeddings, computed by the numpy front end
that was checked against NVIDIA's FilterbankFeatures (titanet_parity.py). Samples are taken AFTER the PCM16 round trip, so the
C# side reads the same numbers.
  python -I titanet_reference.py [--out F:/nemotron-speech/speaker-id/titanet/reference]"""
import argparse, json, sys
from pathlib import Path
import numpy as np, soundfile as sf
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

ap = argparse.ArgumentParser(); ap.add_argument("--out", default=str(S.ROOT / "titanet" / "reference")); a = ap.parse_args()
out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
files = sorted((S.ROOT / "cv").glob("*/*.wav")); rng = np.random.default_rng(11)
pick = [files[i] for i in rng.choice(len(files), 12, replace=False)]
cases = []  # (name, samples)
for sec, n in ((1.0, 1), (2.0, 1), (3.0, 3), (5.0, 2), (None, 1)):
    got = 0
    for f in pick:
        w = S.speech_only(S.load_wav(f))
        if sec is not None and len(w) < int(sec * 16000): continue
        seg = w if sec is None else w[: int(sec * 16000)]
        cases.append((f"{'full' if sec is None else str(sec).replace('.0','')+'s'}_{f.parent.name}_{got}", seg)); got += 1
        if got == n: break
# the same sentence at 1/3 the level: the model must not care (per-feature normalisation)
cases.append(("quiet_3s", cases[3][1] * 0.1))
meta = {"cases": []}
embs = {m: {} for m in ("titanet_large", "titanet_small")}
for name, seg in cases:
    pcm = np.clip(np.round(seg * 32767), -32768, 32767).astype(np.int16)
    sf.write(str(out / f"{name}.wav"), pcm, 16000, subtype="PCM_16")
    x = pcm.astype(np.float32) / 32768.0           # exactly what a C# PCM16 -> float reader gives
    meta["cases"].append(dict(name=name, samples=int(len(x)), frames=int(len(x) // 160)))
    for m in embs:
        mod = S.SpeakerModel(m, 1)
        e = mod.embed(x)
        embs[m][name] = e
        if name == cases[0][0]:
            feats, ln = mod._titanet_features(x); np.save(out / f"{m}_features_{name}.npy", feats[0])  # [80, T]
for m, d in embs.items():
    np.savez(out / f"{m}_embeddings.npz", **{k: v for k, v in d.items()})
    json.dump({k: dict(raw=v.tolist(), l2=(v / np.linalg.norm(v)).tolist()) for k, v in d.items()}, open(out / f"{m}_embeddings.json", "w"))
json.dump(meta, open(out / "cases.json", "w"), indent=1)
print(len(cases), "cases ->", out)
