"""C# (SpeakerIdBench parity) vs Python (kaldi-native-fbank + onnxruntime) features and embeddings on one wav.
  python compare_parity.py <model_name> <wav> <path to SpeakerIdBench.dll folder>"""
import subprocess, sys, tempfile, os
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
name, wav, bindir = sys.argv[1], sys.argv[2], sys.argv[3]
spec = S.MODELS[name]
tmp = tempfile.mkdtemp(dir=str(S.ROOT))
subprocess.run(["dotnet", str(Path(bindir) / "SpeakerIdBench.dll"), "parity", "--model", str(S.ROOT / "models" / spec["file"]), "--kind", spec["kind"], "--wav", wav,
                "--features", f"{tmp}/f.f32", "--emb", f"{tmp}/e.f32"], check=True)
m = S.SpeakerModel(name, 1); a = S.load_wav(wav)
fp = m.features(a); ep = m.embed(a)
fc = np.fromfile(f"{tmp}/f.f32", np.float32).reshape(-1, 80); ec = np.fromfile(f"{tmp}/e.f32", np.float32)
print(name, "frames py/cs", fp.shape[0], fc.shape[0], "max|dfeat| %.2e" % np.abs(fp - fc).max(), "max|demb| %.2e" % np.abs(ep - ec).max(), "cos %.7f" % (ep @ ec / np.linalg.norm(ep) / np.linalg.norm(ec)))
