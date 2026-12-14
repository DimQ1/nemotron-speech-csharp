"""The hybrid model's OWN output on windows of the large-library study (section 13): for a sample of people of the study, the same enrolment clips and
2 / 3 / 5 s windows (clean and 10 dB pink noise, same seeds as embed_big.py) are run through the hybrid ONNX file and compared with the fused vectors
(make_fused_emb.py) the section 12 tables were computed from. If they agree to ~1e-6 the section 12 numbers of the fusion ARE the hybrid's numbers.
  python -I verify_hybrid_big.py --model <hybrid.onnx> --fused F:/.../titanet/emb/fuse_campplus_titanet_small --clients 30"""
import argparse, json, sys, zlib
from pathlib import Path
import numpy as np
import onnxruntime as ort
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from eval_ident import pink_noise

ap = argparse.ArgumentParser(); ap.add_argument("--model", required=True); ap.add_argument("--fused", required=True); ap.add_argument("--clients", type=int, default=30); ap.add_argument("--threads", type=int, default=2)
a = ap.parse_args()
big = S.ROOT / "big"; sel = json.load(open(big / "selected.json"))
so = ort.SessionOptions(); so.intra_op_num_threads = a.threads; so.log_severity_level = 3
sess = ort.InferenceSession(a.model, so, providers=["CPUExecutionProvider"])
emb = {}
for f in sorted(Path(a.fused).glob("*_s*.npz")): emb.update(dict(np.load(f)))
run = lambda x: sess.run(["embedding"], {"waveform": x[None].astype(np.float32)})[0][0]
rng = np.random.default_rng(5)
cos_min, abs_max, n = 1.0, 0.0, 0
for lang in ("en", "ru"):
    cl = sorted(c for c, v in sel[lang].items() if v["kind"] == "elig" and f"{c}|enr" in emb)
    for c in [cl[i] for i in rng.choice(len(cl), a.clients, replace=False)]:
        v = sel[lang][c]
        files = [big / "cv" / lang / f"{c}_{s[0]}{r}.flac" for s, r in v["rows"]]
        files = [f for f in files if f.exists()]
        clips = [S.speech_only(S.load_wav(f)) for f in files]
        enr_n = 1 if lang == "en" else 3
        probe = np.concatenate(clips[enr_n:])
        pairs = [(f"{c}|enr", clips[0])] if False else []
        for k in range(enr_n):
            want = emb[f"{c}|enr"][k]; got = run(clips[k]); pairs.append((want, got))
        for nn in (2, 3, 5):
            L = nn * S.SR
            for k in range(min(2, len(probe) // L)):
                seg = probe[k * L:(k + 1) * L]; key = f"{c}|w{nn}|{k}"
                for cond in ("clean", "snr10"):
                    x = seg
                    if cond == "snr10":
                        nz = pink_noise(len(seg), np.random.default_rng(zlib.crc32(key.encode()))); x = seg + nz * np.sqrt(np.mean(seg ** 2)) * 10 ** (-10 / 20)
                    pairs.append((emb[f"{key}|{cond}"], run(x)))
        for want, got in pairs:
            want = want / np.linalg.norm(want); cos_min = min(cos_min, float(want @ got / np.linalg.norm(got))); abs_max = max(abs_max, float(np.abs(want - got).max())); n += 1
print(f"{n} vectors (enrolment clips and windows, clean and 10 dB): min cosine hybrid vs fused-from-separate {cos_min:.8f}, max |diff| {abs_max:.2e}")
