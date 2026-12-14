"""Parity of the hybrid graph (build_hybrid.py) against the two separate pipelines on the reference wavs (section 13).
  python -I verify_hybrid.py --model <debug_model.onnx> [--wavs F:/.../titanet/reference] [--threads 1]
Needs a model built with --debug-outputs (component vectors and the two feature tensors)."""
import argparse, sys
from pathlib import Path
import numpy as np, soundfile as sf
import onnxruntime as ort
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

ap = argparse.ArgumentParser(); ap.add_argument("--model", required=True); ap.add_argument("--wavs", default=str(S.ROOT / "titanet" / "reference")); ap.add_argument("--threads", type=int, default=1)
a = ap.parse_args()
so = ort.SessionOptions(); so.intra_op_num_threads = a.threads; so.log_severity_level = 3
sess = ort.InferenceSession(a.model, so, providers=["CPUExecutionProvider"])
cam, tn = S.SpeakerModel("campplus_zh_en_adv", 1), S.SpeakerModel("titanet_small", 1)
l2 = lambda v: v / np.linalg.norm(v)
cos = lambda p, q: float(l2(p) @ l2(q))
res, fused = [], {}
for f in sorted(Path(a.wavs).glob("*.wav")):
    pcm, sr = sf.read(str(f), dtype="int16"); x = (pcm.astype(np.float32) / 32768.0)
    outs = dict(zip([o.name for o in sess.get_outputs()], sess.run(None, {"waveform": x[None]})))
    ref_cam, ref_tn = cam.embed(x), tn.embed(x)
    fb_ref = cam.features(x); mel_ref, _ = tn._titanet_features(x)
    d_fb = np.abs(outs["cam_fbank"][0] - fb_ref).max(); d_mel = np.abs(outs["tn_mel"][0] - mel_ref[0]).max()
    c1, c2 = cos(outs["cam_embedding"][0], ref_cam), cos(outs["tn_embedding"][0], ref_tn)
    want = np.concatenate([l2(ref_cam), l2(ref_tn)]) / np.sqrt(2)
    got = outs["embedding"][0]
    res.append((f.stem, len(x), d_fb, d_mel, c1, c2, float(np.abs(got - want).max()), float(np.linalg.norm(got))))
    fused[f.stem] = (got, want)
    print(f"{f.stem:14s} N={len(x):6d} fbank maxdiff {d_fb:.1e}  mel maxdiff {d_mel:.1e}  cos(cam) {c1:.8f}  cos(tn) {c2:.8f}  fused maxabs {res[-1][6]:.1e} norm {res[-1][7]:.7f}")
names = list(fused)
worst = 0.0
for i in range(len(names)):
    for j in range(i + 1, len(names)):
        g = float(fused[names[i]][0] @ fused[names[j]][0]); w = float(fused[names[i]][1] @ fused[names[j]][1]); worst = max(worst, abs(g - w))
print(f"fused cosine of all clip pairs vs average of the separate cosines: max |diff| {worst:.2e}")
print("worst component cosine: cam", min(r[4] for r in res), "tn", min(r[5] for r in res), "max fbank diff", max(r[2] for r in res), "max mel diff", max(r[3] for r in res))
