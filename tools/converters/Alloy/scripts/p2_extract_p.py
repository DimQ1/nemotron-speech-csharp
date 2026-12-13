"""Phase 2: Parakeet Ultra taps (layer outputs, 80 ms) of CV17 sets for more languages, into the alloy activation store (tag P<layer>), same code path as pipeline.extract_missing.
usage: python p2_extract_p.py <set> <lang[,lang..]> <layers e.g. 19,11> [--limit N]   (first-party code: run without -I; the ONNX taps model is work/alloy/out/p_taps)"""
import os, sys, time, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np
import onnxruntime as ort
from alloy.common import clip_names, load_clip, WORK
from alloy import acts, onnxsurgery as osg
from alloy.parakeet import Parakeet

ap = argparse.ArgumentParser()
ap.add_argument("set"); ap.add_argument("langs"); ap.add_argument("layers"); ap.add_argument("--limit", type=int, default=None)
ap.add_argument("--src", default=os.environ.get("ALLOY_PARAKEET_ULTRA_FP32", r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"))
a = ap.parse_args()
layers = [int(x) for x in a.layers.split(",")]
dst = os.path.join(WORK, "out", "p_taps")
f = os.path.join(dst, "encoder-model.onnx")
if not os.path.exists(f):
    osg.add_taps_and_override(os.path.join(a.src, "encoder-model.onnx"), f, list(range(24)))
    osg.link_external(a.src, dst, ["encoder-model.onnx.data"])
o = ort.SessionOptions(); o.intra_op_num_threads = int(os.environ.get("NT", "6")); o.log_severity_level = 3
sess = ort.InferenceSession(f, o, providers=["CPUExecutionProvider"])
P = Parakeet(a.src, threads=2, load_encoder=False)
taps = [osg.layer_tensor(l) for l in layers]
for lang in a.langs.split(","):
    names = clip_names(a.set, lang, a.limit)
    mats = {l: [] for l in layers}
    t0 = time.time()
    for n in names:
        feats, fl = P.features(load_clip(a.set, lang, n).wav)
        outs = sess.run(taps, {"audio_signal": feats, "length": fl})
        for l, x in zip(layers, outs):
            mats[l].append(x[0])
    for l in layers:
        acts.save(a.set, lang, f"P{l}", names, mats[l])
    print(f"{a.set}/{lang}: {len(names)} clips, taps {layers}, {time.time() - t0:.0f}s", flush=True)
