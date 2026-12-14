"""Reference for a C# port / parity test of the hybrid model (section 13): the wavs of the TitaNet reference (16 kHz mono PCM16) and,
per wav, the expected 384-d fused vector computed from the SEPARATE pipelines (kaldi-native-fbank + CAM++ graph, NeMo numpy front end +
TitaNet-small graph): concat(l2n(cam), l2n(tn)) / sqrt(2). Also the components and the Kaldi fbank / NeMo mel of the first wav.
  python -I hybrid_reference.py --out F:/nemotron-speech/speaker-id/hybrid/campp-titanet-s-hybrid-onnx/reference"""
import argparse, json, shutil, sys
from pathlib import Path
import numpy as np, soundfile as sf
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

ap = argparse.ArgumentParser(); ap.add_argument("--out", required=True); a = ap.parse_args()
out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
src = S.ROOT / "titanet" / "reference"
cam, tn = S.SpeakerModel("campplus_zh_en_adv", 1), S.SpeakerModel("titanet_small", 1)
l2 = lambda v: v / np.linalg.norm(v)
fused, comps = {}, {}
for i, f in enumerate(sorted(src.glob("*.wav"))):
    shutil.copy(f, out / f.name)
    pcm, _ = sf.read(str(f), dtype="int16"); x = pcm.astype(np.float32) / 32768.0
    c, t = cam.embed(x), tn.embed(x)
    fused[f.stem] = (np.concatenate([l2(c), l2(t)]) / np.sqrt(2)).tolist()
    comps[f.stem] = dict(campplus=l2(c).tolist(), titanet_small=l2(t).tolist())
    if i == 0:
        np.save(out / f"{f.stem}_kaldi_fbank_cmn_Tx80.npy", cam.features(x)); np.save(out / f"{f.stem}_nemo_mel_80xT.npy", tn._titanet_features(x)[0][0])
json.dump(fused, open(out / "hybrid_expected.json", "w")); json.dump(comps, open(out / "components_expected.json", "w"))
print(len(fused), "wavs ->", out)
