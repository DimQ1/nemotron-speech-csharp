"""Builds the G-anchored hybrid model folder and self-checks it in Python.
usage: build_g_hybrid.py <fit.npz> <out_dir> [gate_scale|-] [force_gate 0|1|-] [head raw|e2e]
head e2e = GigaAM-v4 punctuated + capitalised head (own prediction net, joint, tokenizer; the encoder is shared with the raw head)."""
import sys, os, json, shutil, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, onnx, onnxruntime as ort, torch
from alloy.common import *
from alloy import hybrid_build as hb
from alloy.gigaam import GigaAM

fit_path, out = sys.argv[1], sys.argv[2]
gate_scale = float(sys.argv[3]) if len(sys.argv) > 3 and sys.argv[3] != "-" else None
force_gate = float(sys.argv[4]) if len(sys.argv) > 4 and sys.argv[4] != "-" else None
head = sys.argv[5] if len(sys.argv) > 5 else "raw"
PSRC = r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"
GSRC = r"E:\Learn\nemotron-speech-csharp\work\alloy\out\g_onnx_full"
fit = dict(np.load(fit_path))
os.makedirs(out, exist_ok=True)
G = GigaAM(8)
t0 = time.time()
hb.build_preprocessor(os.path.join(PSRC, "nemo128.onnx"), G.model.preprocessor.featurizer[0], os.path.join(out, "nemo128.onnx"))
print("preprocessor", round(time.time() - t0, 1), flush=True)
hb.build_decoder_joint(G.heads[head], 1024, os.path.join(out, "decoder_joint-model.onnx"))
n = hb.write_vocab(os.path.join(GSRC, f"v4_rnnt_{head}_tokenizer.model"), os.path.join(out, "vocab.txt"))
print("decoder+vocab", n, round(time.time() - t0, 1), flush=True)
json.dump({"model_type": "alloy-pg-hybrid", "features_size": 192, "subsampling_factor": 8, "max_tokens_per_step": 10,
           "encoder_frame_samples": 640, "window_align_samples": 1280, "gate_scale": float(fit["k"]) if gate_scale is None else gate_scale,
           "source": {"trunk": "Parakeet Ultra layers 0..%d" % int(fit["L"]), "upper": "GigaAM-v4 RNN-T %s head from stage-1 layer %d" % (head, int(fit["l"]))}},
          open(os.path.join(out, "config.json"), "w"), indent=2)
hb.build_encoder(os.path.join(PSRC, "encoder-model.onnx"), os.path.join(GSRC, "v4_rnnt_encoder.onnx"), fit, out, gate_scale, force_gate, head)
print("encoder", round(time.time() - t0, 1), flush=True)
print(sorted(os.listdir(out)), [round(os.path.getsize(os.path.join(out, f)) / 1e6) for f in sorted(os.listdir(out))])
