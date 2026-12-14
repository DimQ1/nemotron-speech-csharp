"""ms per embedding (features + graph) in Python ONNX Runtime, per model / threads / seconds of audio. Run ONLY on an idle CPU,
sequentially. The graph numbers are the same ORT CPU kernels as C#; the Python features are not a speed reference
(the C# `cost` command measures the shipped feature path).
  python bench_cost.py --wav conv.wav [--models a,b] [--threads 1,2] [--seconds 1,3,5] [--repeat 15]"""
import argparse, sys, time
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
ap = argparse.ArgumentParser(); ap.add_argument("--wav", required=True); ap.add_argument("--models", default="campplus_zh_en_adv,titanet_small,titanet_large")
ap.add_argument("--threads", default="1,4"); ap.add_argument("--seconds", default="1,3,5"); ap.add_argument("--repeat", type=int, default=15)
a = ap.parse_args()
w = S.load_wav(a.wav)
for name in a.models.split(","):
    for th in map(int, a.threads.split(",")):
        m = S.SpeakerModel(name, th)
        for sec in map(float, a.seconds.split(",")):
            seg = w[16000:16000 + int(sec * 16000)]
            for _ in range(3): m.embed(seg)
            ts, cs = [], []
            for _ in range(a.repeat):
                c0 = time.process_time(); t = time.perf_counter(); m.embed(seg); ts.append((time.perf_counter() - t) * 1000); cs.append((time.process_time() - c0) * 1000)
            print(f"{name:24s} threads={th} audio={sec:g}s  wall median {np.median(ts):7.1f} ms  p90 {np.percentile(ts, 90):7.1f} ms  process CPU median {np.median(cs):7.1f} ms", flush=True)
