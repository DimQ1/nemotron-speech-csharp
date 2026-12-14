"""`alloy build <config.yaml>`: passports + one config -> a hybrid model folder. Everything is closed-form on activation statistics.

Steps (each skipped when its output exists unless --force): extract CAL activations at the two taps -> ridge adapter + language gate
(fit) -> ONNX folder (preprocessor, encoder, decoder/joint shim, vocab, config.json) -> optional INT4 -> optional offline self-check.

Supported kinds today (a kind = how to read a passport; see README "Adding a model"):
  trunk  kind onnx-fastconformer : encoder ONNX with a tap template (Parakeet TDT, same family)
  anchor kind gigaam-zapformer   : GigaAM-v4 RNN-T (safetensors + the package source, torch; its ONNX export for the graph)
"""
from __future__ import annotations

import json
import os
import re
import sys
import time

import numpy as np
import yaml

from . import acts, fuse
from .common import STATS, WORK, clip_names, load_clip


def _expand(s):
    if isinstance(s, str):
        return re.sub(r"\$\{(\w+)\}", lambda m: os.environ.get(m.group(1), m.group(0)), s)
    return s


def load_yaml(path: str) -> dict:
    with open(path, encoding="utf-8") as f:
        d = yaml.safe_load(f)
    def walk(x):
        if isinstance(x, dict):
            return {k: walk(v) for k, v in x.items()}
        if isinstance(x, list):
            return [walk(v) for v in x]
        return _expand(x)
    return walk(d)


def load_passport(ref: str, base_dir: str) -> dict:
    p = ref if os.path.isabs(ref) else os.path.join(base_dir, ref)
    if not p.endswith(".yaml"):
        p += ".yaml"
    d = load_yaml(p)
    d["_path"] = p
    return d


# ------------------------------------------------------------------------------------------------------------------ extraction

def trunk_tag(layer: int) -> str:
    return f"P{layer}"


def anchor_tag(layer: int) -> str:
    return f"GS{layer}"


def extract_missing(cfg: dict, trunk: dict, anchor: dict, sets: list[tuple[str, str]], log=print):
    """CAL activations for every (set, lang) at the two taps; existing files are kept."""
    tl, al = int(cfg["trunk"]["layer"]), int(cfg["anchor"]["layer"])
    need_t = [(w, lg) for w, lg in sets if not acts.exists(w, lg, trunk_tag(tl))]
    need_a = [(w, lg) for w, lg in sets if not acts.exists(w, lg, anchor_tag(al))]
    if need_t:
        import onnxruntime as ort
        from . import onnxsurgery as osg
        from .parakeet import Parakeet
        src = trunk["folder"]
        dst = os.path.join(WORK, "out", "p_taps")
        f = os.path.join(dst, "encoder-model.onnx")
        if not os.path.exists(f):
            osg.add_taps_and_override(os.path.join(src, "encoder-model.onnx"), f, list(range(int(trunk.get("layers", 24)))))
            osg.link_external(src, dst, ["encoder-model.onnx.data"])
        o = ort.SessionOptions(); o.intra_op_num_threads = int(os.environ.get("NT", "10")); o.log_severity_level = 3
        sess = ort.InferenceSession(f, o, providers=["CPUExecutionProvider"])
        P = Parakeet(src, threads=4, load_encoder=False)
        tap = osg.layer_tensor(tl)
        for w, lg in need_t:
            t0 = time.time(); names = clip_names(w, lg); mats = []
            for n in names:
                feats, fl = P.features(load_clip(w, lg, n).wav)
                mats.append(sess.run([tap], {"audio_signal": feats, "length": fl})[0][0])
            acts.save(w, lg, trunk_tag(tl), names, mats)
            log(f"  trunk tap {tl}: {w}/{lg} {len(names)} clips {time.time() - t0:.0f}s")
    if need_a:
        os.environ.setdefault("ALLOY_GIGAAM_SRC", anchor["src_dir"]); os.environ.setdefault("ALLOY_GIGAAM_HF", anchor["hf_dir"])
        from .gigaam import GigaAM
        G = GigaAM(int(os.environ.get("NT", "10")))
        stack = G.model.encoder.encoder.encoders[1]
        cap = {}
        stack.layers[al].register_forward_hook(lambda m, i, o: cap.__setitem__("x", (o[0] if isinstance(o, tuple) else o)[0].detach().numpy().copy()))
        for w, lg in need_a:
            t0 = time.time(); names = clip_names(w, lg); mats = []
            for n in names:
                G.encode(load_clip(w, lg, n).wav, None)
                mats.append(cap["x"])
            acts.save(w, lg, anchor_tag(al), names, mats)
            log(f"  anchor tap {al}: {w}/{lg} {len(names)} clips {time.time() - t0:.0f}s")


# ------------------------------------------------------------------------------------------------------------------ fit

def fit_hybrid(cfg: dict, log=print) -> dict:
    """Ridge adapter trunk-layer -> anchor-layer on CAL, and the LDA language gate on the trunk frames. Returns the arrays."""
    tl, al = int(cfg["trunk"]["layer"]), int(cfg["anchor"]["layer"])
    ctx, lam = int(cfg["adapter"].get("ctx", 1)), float(cfg["adapter"].get("lam", 0.1))
    langs = list(cfg["gate"]["classes"])
    dim = 1024
    acc = fuse.CovAccumulator(dim * (2 * ctx + 1), dim)
    stats = {}
    for lg in langs:
        ap, ag = acts.Acts("cal", lg, trunk_tag(tl)), acts.Acts("cal", lg, anchor_tag(al))
        n = 0; s = np.zeros(dim); ss = np.zeros((dim, dim))
        for i in range(len(ap)):
            h = ap.clip(i)
            x = fuse.stack_context(h, ctx, ratio=1); z = ag.clip(i); T = min(len(x), len(z))
            acc.update(x[:T], z[:T])
            hd = h.astype(np.float64); s += hd.sum(0); ss += hd.T @ hd; n += len(hd)
        stats[lg] = (n, s, ss)
    A, b, ev = fuse.ridge(acc, lam)
    log(f"  adapter: cal explained variance {ev:.3f}")
    # LDA between the first (positive) class and the rest pooled
    pos = langs[0]
    n1, s1, ss1 = stats[pos]
    n0 = sum(stats[l][0] for l in langs[1:]); s0 = sum(stats[l][1] for l in langs[1:]); ss0 = sum(stats[l][2] for l in langs[1:])
    m1, m0 = s1 / n1, s0 / n0
    cov = ((ss1 - n1 * np.outer(m1, m1)) + (ss0 - n0 * np.outer(m0, m0))) / (n1 + n0)
    cov += 1e-2 * np.trace(cov) / dim * np.eye(dim)
    w = np.linalg.solve(cov, m1 - m0)
    c = -0.5 * w @ (m1 + m0)
    scores = {}
    for lg in langs:
        ap = acts.Acts("cal", lg, trunk_tag(tl))
        scores[lg] = np.array([float((ap.clip(i).astype(np.float64) @ w + c).mean()) for i in range(len(ap))])
    gap = (scores[pos].mean() - np.mean(np.concatenate([scores[l] for l in langs[1:]]))) / 2
    k = float(cfg["gate"].get("logit_at_class_mean", 4.0)) / gap
    for lg in langs:
        g = 1 / (1 + np.exp(-k * scores[lg]))
        log(f"  gate {lg}: mean weight of the anchor {g.mean():.3f}, clips on the wrong side {(int((scores[lg] < 0).sum()) if lg == pos else int((scores[lg] > 0).sum()))}/{len(g)}")
    return dict(A=A.astype(np.float32), b=b.astype(np.float32), w=w.astype(np.float32), c=np.float32(c), k=np.float32(k), L=tl, l=al, ctx=ctx, lam=lam)


# ------------------------------------------------------------------------------------------------------------------ build

def build(cfg_path: str, force: bool = False, log=print):
    base = os.path.dirname(os.path.abspath(cfg_path))
    cfg = load_yaml(cfg_path)
    pdir = os.path.join(os.path.dirname(os.path.abspath(__file__)), "passports")
    trunk = load_passport(cfg["trunk"]["passport"], pdir)
    anchor = load_passport(cfg["anchor"]["passport"], pdir)
    out = cfg["output"]["dir"]
    os.makedirs(out, exist_ok=True)
    log(f"alloy build {cfg['name']}: trunk {trunk['name']} layer {cfg['trunk']['layer']} -> anchor {anchor['name']} layer {cfg['anchor']['layer']}")
    sets = [("cal", lg) for lg in cfg["gate"]["classes"]]
    log("1/4 activations")
    extract_missing(cfg, trunk, anchor, sets, log)
    fit_file = os.path.join(out, "fit.npz")
    log("2/4 fit")
    if force or not os.path.exists(fit_file):
        fit = fit_hybrid(cfg, log)
        np.savez(fit_file, **fit)
    else:
        log("  fit.npz exists, kept")
    fit = dict(np.load(fit_file))
    log("3/4 ONNX")
    os.environ.setdefault("ALLOY_GIGAAM_SRC", anchor["src_dir"]); os.environ.setdefault("ALLOY_GIGAAM_HF", anchor["hf_dir"])
    from .gigaam import GigaAM
    from . import hybrid_build as hb
    G = GigaAM(8)
    folder = os.path.join(out, "fp32")
    os.makedirs(folder, exist_ok=True)
    hb.build_preprocessor(os.path.join(trunk["folder"], "nemo128.onnx"), G.model.preprocessor.featurizer[0], os.path.join(folder, "nemo128.onnx"))
    hb.build_decoder_joint(G.heads[anchor.get("head", "raw")], int(anchor["blank_id"]), os.path.join(folder, "decoder_joint-model.onnx"))
    hb.write_vocab(os.path.join(anchor["onnx_dir"], anchor["tokenizer"].replace("_raw_", "_%s_" % anchor.get("head", "raw"))), os.path.join(folder, "vocab.txt"))
    json.dump({"model_type": "alloy-hybrid", "name": cfg["name"], "features_size": 128 + int(anchor.get("mel", 64)), "max_tokens_per_step": 10,
               "encoder_frame_samples": int(anchor["frame_samples"]), "window_align_samples": int(trunk["frame_samples"]), "gate_scale": float(fit["k"]),
               "source": {"trunk": f"{trunk['name']} layers 0..{int(fit['L'])}", "anchor": f"{anchor['name']} from stage-1 layer {int(fit['l'])}"}},
              open(os.path.join(folder, "config.json"), "w"), indent=2)
    hb.build_encoder(os.path.join(trunk["folder"], "encoder-model.onnx"), os.path.join(anchor["onnx_dir"], anchor["encoder_onnx"]), fit, folder, head=anchor.get("head", "raw"))
    log(f"  fp32 folder {folder}")
    if cfg["output"].get("int4", False):
        log("4/4 INT4")
        import subprocess
        subprocess.check_call([sys.executable, "-I", os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "scripts", "quantize_hybrid_int4.py"),
                               folder, os.path.join(out, "int4")])
    comp = cfg["output"].get("compact")
    if comp:
        log("4/4 compact (pointwise convs as MatMul, trunk INT%d block %d, anchor INT%d block %d)" % (comp.get("bits", 4), comp.get("block", 64), comp.get("g_bits", 8), comp.get("g_block", 128)))
        import subprocess
        subprocess.check_call([sys.executable, "-I", os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "scripts", "compact_hybrid.py"),
                               folder, os.path.join(out, "compact"), "--part", "both", "--bits", str(comp.get("bits", 4)), "--block", str(comp.get("block", 64)),
                               "--g-bits", str(comp.get("g_bits", 8)), "--g-block", str(comp.get("g_block", 128))])
    return out
