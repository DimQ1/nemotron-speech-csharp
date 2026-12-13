"""Activation taps. P: encoder layer outputs (0-based layer index) [T,1024] at 80 ms; G: stage-1 layer outputs [T,1024] at 80 ms.
usage: extract_taps.py <p|g> <cal|dev|test> <lang> <layers,...>"""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np
from alloy.common import *
from alloy import acts, onnxsurgery as osg

model, which, lang = sys.argv[1], sys.argv[2], sys.argv[3]
layers = [int(x) for x in sys.argv[4].split(",")]
names = clip_names(which, lang)
t0 = time.time()
if model == "p":
    import onnxruntime as ort
    from alloy.parakeet import Parakeet
    PSRC = r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"
    dst = os.path.join(WORK, "out", "p_taps")
    f = os.path.join(dst, "encoder-model.onnx")
    if not os.path.exists(f):
        osg.add_taps_and_override(os.path.join(PSRC, "encoder-model.onnx"), f, list(range(24)))
        osg.link_external(PSRC, dst, ["encoder-model.onnx.data"])
    o = ort.SessionOptions(); o.intra_op_num_threads = int(os.environ.get("NT", "10")); o.log_severity_level = 3
    sess = ort.InferenceSession(f, o, providers=["CPUExecutionProvider"])
    outs = ["outputs", "encoded_lengths"] + [osg.layer_tensor(k) for k in layers]
    P = Parakeet(PSRC, threads=4, load_encoder=False)
    mats = {k: [] for k in layers}
    for n in names:
        feats, fl = P.features(load_clip(which, lang, n).wav)
        r = sess.run(outs, {"audio_signal": feats, "length": fl})
        for k, a in zip(layers, r[2:]):
            mats[k].append(a[0])
    for k in layers:
        acts.save(which, lang, f"P{k}", names, mats[k])
else:
    import torch
    from alloy.gigaam import GigaAM
    G = GigaAM(int(os.environ.get("NT", "10")))
    stack = G.model.encoder.encoder.encoders[1]
    cap = {}
    for k in layers:
        stack.layers[k].register_forward_hook(lambda m, i, o, k=k: cap.__setitem__(k, o[0].detach().numpy().copy() if isinstance(o, tuple) else o[0].detach().numpy().copy()))
    mats = {k: [] for k in layers}
    for n in names:
        G.encode(load_clip(which, lang, n).wav, None)
        for k in layers:
            mats[k].append(cap[k])
    for k in layers:
        acts.save(which, lang, f"GS{k}", names, mats[k])
print(model, which, lang, layers, len(names), round(time.time() - t0), "s")
