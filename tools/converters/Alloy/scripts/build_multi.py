"""Builds the multilingual hybrid (variant A, alloy.multi_build) from the phase-1 fp32 hybrid folder and the Parakeet Ultra fp32 folder.
usage: build_multi.py <pg fp32 folder> <ultra fp32 folder> <langid.npz (W [1024,3], b [3], classes en|ru|rest)> <out folder> [--force-class en|ru|rest] [--no-if] [--compact]
Output: out/fp32 (flat, both branches computed: for checks), out/fp32-if (ONNX If), and with --compact out/compact (INT4 Parakeet part block 64, INT8 GigaAM part block 128; the If form)."""
import os, sys, shutil, json, argparse, subprocess
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, onnx
from onnx import TensorProto
from alloy import multi_build as mb

ap = argparse.ArgumentParser()
ap.add_argument("pg"); ap.add_argument("ultra"); ap.add_argument("langid"); ap.add_argument("out")
ap.add_argument("--force-class", default=None); ap.add_argument("--compact", action="store_true"); ap.add_argument("--merged-vocab", default=None)
ap.add_argument("--acc", type=int, default=0, help="MatMulNBits accuracy_level of the compact form (4 = int8 activation compute)"); ap.add_argument("--g-ffn-bits", type=int, default=0); ap.add_argument("--g-acc", type=int, default=-1, help="accuracy_level of the GigaAM part (-1 = same as --acc)")
a = ap.parse_args()
li = dict(np.load(a.langid, allow_pickle=False))
if li["W"].shape[0] != 1024:                        # p2_langid.py saves [classes, 1024]; the graph wants [1024, classes]
    li["W"] = np.ascontiguousarray(li["W"].T)
if a.force_class:                                   # plumbing tests: the language id always answers one class
    k = {"en": 0, "ru": 1, "rest": 2}[a.force_class]
    li["W"] = np.zeros((1024, 3), np.float32); li["b"] = np.eye(3, dtype=np.float32)[k]
flat = os.path.join(a.out, "flat")
os.makedirs(flat, exist_ok=True)
mb.build_encoder_multi(a.pg, os.path.join(a.ultra, "encoder-model.onnx"), li, flat)


def finish(src_dir: str, dst_dir: str, pg_dir: str):
    """flat encoder folder -> If form + decoder + vocab + preprocessor + config"""
    os.makedirs(dst_dir, exist_ok=True)
    m = onnx.load(os.path.join(src_dir, "encoder-model.onnx"))
    mb.to_if(m, "m_rest", [("outputs", "m_p_branch", "m_g_branch", TensorProto.FLOAT), ("encoded_lengths", "m_p_len", "m_g_len", TensorProto.INT64)])
    onnx.save_model(m, os.path.join(dst_dir, "encoder-model.onnx"), save_as_external_data=True, all_tensors_to_one_file=True,
                    location="encoder-model.onnx.data", size_threshold=1024)
    mb.build_decoder_multi(os.path.join(a.ultra, "decoder_joint-model.onnx"), os.path.join(pg_dir, "decoder_joint-model.onnx"), os.path.join(dst_dir, "decoder_joint-model.onnx"))
    shutil.copy2(os.path.join(pg_dir, "nemo128.onnx"), os.path.join(dst_dir, "nemo128.onnx"))
    pv = [l.rstrip("\n") for l in open(os.path.join(a.ultra, "vocab.txt"), encoding="utf-8") if l.strip()]
    gv = [l.rstrip("\n") for l in open(os.path.join(pg_dir, "vocab.txt"), encoding="utf-8") if l.strip()]
    assert pv[-1].startswith("<blk> 8192") and len(pv) == 8193 and len(gv) == 1025, (len(pv), len(gv))
    lines = pv + [f"{l[:l.rfind(' ')]} {8193 + int(l[l.rfind(' ') + 1:])}" for l in gv[:1024]]   # GigaAM tokens 0..1023 -> 8193.. ; its <blk> is the shared 8192
    open(os.path.join(dst_dir, "vocab.txt"), "w", encoding="utf-8", newline="\n").write("\n".join(lines) + "\n")
    cfg = json.load(open(os.path.join(pg_dir, "config.json")))
    cfg.update({"model_type": "alloy-pgm-hybrid", "features_size": 192, "encoder_frame_samples": 640, "window_align_samples": 1280,
                "source": {"trunk": "Parakeet Ultra layers 0..19", "upper": "GigaAM-v4 raw head from stage-1 layer 10 (en, ru) or Parakeet Ultra layers 20..23 + TDT head (other languages)",
                           "language id": "LDA on Parakeet layer-19 frames (en | ru | rest)"}})
    json.dump(cfg, open(os.path.join(dst_dir, "config.json"), "w"), indent=2)


finish(flat, os.path.join(a.out, "fp32-if"), a.pg)
if a.compact:
    cdir = os.path.join(a.out, "compact-flat")
    subprocess.check_call([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "compact_hybrid.py"), flat, cdir, "--part", "both", "--bits", "4", "--block", "64",
                           "--g-bits", "8", "--g-block", "128", "--acc", str(a.acc), "--g-acc", str(a.acc if a.g_acc < 0 else a.g_acc)]
                          + (["--g-ffn-bits", str(a.g_ffn_bits)] if a.g_ffn_bits else []))
    finish(cdir, os.path.join(a.out, "compact"), a.pg)
print("done", a.out)
