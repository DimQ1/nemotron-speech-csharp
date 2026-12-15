"""Builds the hybrid speaker-embedding model (section 13 of the speaker-identification spike): 3D-Speaker CAM++ zh-en advanced and
NVIDIA TitaNet-small merged into ONE ONNX graph. No pickle, no torch: only the two published ONNX files are read.

Output vector = concat(a / sqrt(2), b / sqrt(2)) with a, b the L2-normalised embeddings of the two networks, then L2-normalised
again (a no-op up to rounding): 384 floats, unit length, and the cosine of two such vectors is EXACTLY the average of the two
cosines (the fusion score of section 12).

Two variants (--variant):
  waveform : input `waveform` float32 [1, N] (16 kHz mono, [-1, 1]); BOTH front ends are in the graph. Every front-end step is
             linear up to the power spectrum, so framing, per-frame DC removal (CAM++), pre-emphasis, window and DFT are folded
             into ONE Conv1d per branch (kernel 400, stride 160, 512 filters = cos and sin of the DFT bins, weights composed in
             float64); the rest is Mul/Add/MatMul/Log/ReduceMean. (--stft uses the ONNX STFT op instead of the Conv DFT.)
  features : inputs `fbank` float32 [1, T, 80] (Kaldi fbank, mean-normalised like SpeakerEmbedder.Embed does) and `mel` float32
             [1, 80, T2] + `length` int64 [1] (NeMo log-mel, per-feature normalised); the C# front ends fill them.
Both: output `embedding` [1, 384]. The merge prefixes every node / initializer / value name (`cam/`, `tn/`), moves CAM++ to opset 17
with onnx.version_converter, and drops the TitaNet classifier head (`logits`, 192x16681 weights, never used).
  python build_hybrid.py --out <dir>/model.onnx [--variant waveform|features] [--debug-outputs] [--stft]
"""
import argparse, sys
from pathlib import Path
import numpy as np
import onnx
from onnx import TensorProto as TP, helper as H, numpy_helper as NH, version_converter

ROOT = Path("F:/nemotron-speech/speaker-id")
CAM = ROOT / "models" / "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"
TN = ROOT / "titanet" / "models" / "nemo_en_titanet_small.onnx"
OPSET = 17
EPS_KALDI = 1.1920929e-07
GUARD_NEMO = 2.0 ** -24


# --------------------------------------------------------------------------------------------------- graph surgery
def prefixed(model: onnx.ModelProto, prefix: str, rename_inputs: dict[str, str], keep_outputs: list[str]):
    """Nodes + initializers of `model` with every tensor / node name prefixed. Graph inputs are mapped by `rename_inputs`
    (old name -> new full name); only the subgraph feeding `keep_outputs` is kept (dead nodes and unused initializers dropped)."""
    g = model.graph
    produced = {o for n in g.node for o in n.output}
    inits = {i.name: i for i in g.initializer}
    name_map = dict(rename_inputs)

    def new(n):
        if n == "":
            return ""
        if n not in name_map:
            name_map[n] = prefix + n
        return name_map[n]

    # reachable set, backwards from the outputs
    prod_by = {o: n for n in g.node for o in n.output}
    need, stack = set(), list(keep_outputs)
    while stack:
        t = stack.pop()
        if t in need or t not in prod_by:
            continue
        need.add(t)
        stack.extend(prod_by[t].input)
    nodes, used = [], set()
    for n in g.node:
        if not any(o in need for o in n.output):
            continue
        used.update(n.input)
        m = onnx.NodeProto(); m.CopyFrom(n)
        m.name = prefix + n.name
        del m.input[:]; m.input.extend(new(i) for i in n.input)
        del m.output[:]; m.output.extend(new(o) for o in n.output)
        nodes.append(m)
    new_inits = []
    for name, t in inits.items():
        if name in used:
            c = onnx.TensorProto(); c.CopyFrom(t); c.name = new(name); new_inits.append(c)
    return nodes, new_inits, [new(o) for o in keep_outputs]


def mel_kaldi(num_bins=80, fft=512, low=20.0, high=8000.0, sr=16000):
    """Kaldi mel triangles over the first fft/2 power bins (no Nyquist), as KaldiFbank.cs: [256, 80]."""
    mel = lambda f: 1127.0 * np.log(1.0 + f / 700.0)
    lo, hi = mel(low), mel(high)
    delta = (hi - lo) / (num_bins + 1)
    f = sr / fft * np.arange(fft // 2)
    m = mel(f)
    W = np.zeros((fft // 2, num_bins))
    for b in range(num_bins):
        left = lo + b * delta; center = left + delta; right = left + 2 * delta
        up = (m - left) / (center - left); dn = (right - m) / (right - center)
        W[:, b] = np.where((m > left) & (m < right), np.where(m <= center, up, dn), 0.0)
    return W


def mel_slaney(num_mels=80, n_fft=512, sr=16000):
    import librosa
    return librosa.filters.mel(sr=sr, n_fft=n_fft, n_mels=num_mels, fmin=0.0, fmax=sr / 2, norm="slaney")  # [80, 257]


def dft_kernels(window: np.ndarray, pre: np.ndarray | None, bins: int, fft=512):
    """Conv1d weights [2*bins, 1, 400]: rows 0..bins-1 = windowed cos, bins..2*bins-1 = windowed sin of the DFT, with the linear
    per-frame pre-processing matrix `pre` [400, 400] (y = pre @ frame) folded in (float64)."""
    n = np.arange(len(window))
    k = np.arange(bins)[:, None]
    C = np.cos(2 * np.pi * k * n[None] / fft) * window[None]
    S = -np.sin(2 * np.pi * k * n[None] / fft) * window[None]
    if pre is not None:
        C, S = C @ pre, S @ pre
    return np.concatenate([C, S], 0)[:, None, :].astype(np.float32)


# --------------------------------------------------------------------------------------------------- front ends
class B:
    """Tiny builder: nodes, initializers, unique names."""

    def __init__(self, prefix):
        self.p, self.nodes, self.inits, self.k = prefix, [], [], 0

    def n(self, op, ins, outs=1, **attrs):
        self.k += 1
        names = [f"{self.p}{op.lower()}{self.k}_{i}" for i in range(outs)]
        self.nodes.append(H.make_node(op, ins, names, name=f"{self.p}{op}{self.k}", **attrs))
        return names[0] if outs == 1 else names

    def c(self, value, name=None, dtype=None):
        self.k += 1
        a = np.asarray(value, dtype=dtype)
        nm = name or f"{self.p}const{self.k}"
        self.inits.append(NH.from_array(a, nm))
        return nm


def campplus_frontend(b: B, wave: str, use_stft=False):
    """Kaldi fbank 80 (povey, DC removal, pre-emphasis 0.97, snip-edges, log floor eps) + per-utterance mean removal -> [1, T, 80]."""
    N = 400
    P = np.eye(N); P[np.arange(1, N), np.arange(N - 1)] = -0.97; P[0, 0] = 1 - 0.97   # kaldi: frame[0] -= 0.97 * frame[0]
    A = P @ (np.eye(N) - np.ones((N, N)) / N)                                           # DC removal first, then pre-emphasis
    win = (0.5 - 0.5 * np.cos(2 * np.pi * np.arange(N) / (N - 1))) ** 0.85
    x3 = b.n("Unsqueeze", [wave, b.c([1], dtype=np.int64)])                              # [1,1,N]
    w = dft_kernels(win, A, 256)                                                        # [512,1,400]
    y = b.n("Conv", [x3, b.c(w)], kernel_shape=[400], strides=[160])           # [1,512,T]
    re = b.n("Slice", [y, b.c([0], dtype=np.int64), b.c([256], dtype=np.int64), b.c([1], dtype=np.int64)])
    im = b.n("Slice", [y, b.c([256], dtype=np.int64), b.c([512], dtype=np.int64), b.c([1], dtype=np.int64)])
    pw = b.n("Add", [b.n("Mul", [re, re]), b.n("Mul", [im, im])])                       # [1,256,T]
    mel = b.n("MatMul", [b.c(mel_kaldi().T.astype(np.float32)), pw])           # [1,80,T]
    lg = b.n("Log", [b.n("Max", [mel, b.c(np.float32(EPS_KALDI))])])
    cmn = b.n("Sub", [lg, b.n("ReduceMean", [lg], axes=[2], keepdims=1)])
    return b.n("Transpose", [cmn], perm=[0, 2, 1])                                      # [1,T,80]


def nemo_frontend(b: B, wave: str):
    """NeMo AudioToMelSpectrogramPreprocessor of TitaNet -> (audio_signal [1,80,n], length int64 [1])."""
    N = 400
    ax1 = b.c([1], dtype=np.int64); zero = b.c([0], dtype=np.int64); one = b.c([1], dtype=np.int64); big = b.c([2 ** 62], dtype=np.int64)
    first = b.n("Slice", [wave, zero, one, ax1])                                         # x[:, :1]
    rest = b.n("Slice", [wave, one, big, ax1])                                           # x[:, 1:]
    prev = b.n("Slice", [wave, zero, b.c([-1], dtype=np.int64), ax1])                    # x[:, :-1]
    z = b.n("Concat", [first, b.n("Sub", [rest, b.n("Mul", [prev, b.c(np.float32(0.97))])])], axis=1)   # pre-emphasis, z[0] = x[0]
    z3 = b.n("Unsqueeze", [z, b.c([1], dtype=np.int64)])
    zp = b.n("Pad", [z3, b.c([0, 0, 200, 0, 0, 200], dtype=np.int64)], mode="constant")  # constant zero padding after pre-emphasis
    win = 0.5 - 0.5 * np.cos(2 * np.pi * np.arange(N) / (N - 1))                          # symmetric Hann (periodic=False)
    w = dft_kernels(win, None, 257)                                                      # [514,1,400]; |X|^2 is shift invariant
    y = b.n("Conv", [zp, b.c(w)], kernel_shape=[400], strides=[160])            # [1,514,floor(N/160)+1]
    re = b.n("Slice", [y, b.c([0], dtype=np.int64), b.c([257], dtype=np.int64), b.c([1], dtype=np.int64)])
    im = b.n("Slice", [y, b.c([257], dtype=np.int64), b.c([514], dtype=np.int64), b.c([1], dtype=np.int64)])
    pw = b.n("Add", [b.n("Mul", [re, re]), b.n("Mul", [im, im])])                        # [1,257,F]
    mel = b.n("MatMul", [b.c(mel_slaney().astype(np.float32)), pw])             # [1,80,F]
    lg = b.n("Log", [b.n("Add", [mel, b.c(np.float32(GUARD_NEMO))])])
    # valid frames n = N // 160
    nsamp = b.n("Gather", [b.n("Shape", [wave]), b.c([1], dtype=np.int64)], axis=0)       # [1] int64
    n = b.n("Div", [nsamp, b.c([160], dtype=np.int64)])
    x = b.n("Slice", [lg, b.c([0], dtype=np.int64), n, b.c([2], dtype=np.int64)])        # first n frames
    mean = b.n("ReduceMean", [x], axes=[2], keepdims=1)
    d = b.n("Sub", [x, mean])
    nf = b.n("Cast", [n], to=TP.FLOAT)                                                   # [1]
    var = b.n("Div", [b.n("ReduceSum", [b.n("Mul", [d, d]), b.c([2], dtype=np.int64)], keepdims=1), b.n("Sub", [nf, b.c(np.float32(1.0))])])
    std = b.n("Sqrt", [var])
    feats = b.n("Div", [d, b.n("Add", [std, b.c(np.float32(1e-5))])])                   # [1,80,n]
    return feats, n



def _stft_power(b: B, sig3: str, window512: np.ndarray, corr=None):
    """ONNX STFT (frame 512, step 160, onesided) of sig3 [1, M, 1] -> power [1, T, 257]; `corr` = (m [1,T,1], coef [2, 257]) is subtracted
    from (re, im) first (the rank-1 DC-removal term of the Kaldi branch)."""
    spec = b.n("STFT", [sig3, b.c(np.array(160, np.int64)), b.c(window512.astype(np.float32)), b.c(np.array(512, np.int64))], onesided=1)   # [1,T,257,2]
    re = b.n("Squeeze", [b.n("Slice", [spec, b.c([0], dtype=np.int64), b.c([1], dtype=np.int64), b.c([3], dtype=np.int64)]), b.c([3], dtype=np.int64)])
    im = b.n("Squeeze", [b.n("Slice", [spec, b.c([1], dtype=np.int64), b.c([2], dtype=np.int64), b.c([3], dtype=np.int64)]), b.c([3], dtype=np.int64)])
    if corr is not None:
        m, coef = corr
        re = b.n("Sub", [re, b.n("Mul", [m, b.c(coef[0][None, None, :].astype(np.float32))])])
        im = b.n("Sub", [im, b.n("Mul", [m, b.c(coef[1][None, None, :].astype(np.float32))])])
    return b.n("Add", [b.n("Mul", [re, re]), b.n("Mul", [im, im])])


def campplus_frontend_stft(b: B, wave: str):
    """Same result as campplus_frontend with the STFT op: per-frame DC removal + pre-emphasis equal the global pre-emphasis z minus
    0.03 * (frame mean of x), because the Povey window is 0 at sample 0 (the one sample where Kaldi's first-sample rule differs)."""
    N = 400
    win = (0.5 - 0.5 * np.cos(2 * np.pi * np.arange(N) / (N - 1))) ** 0.85
    w512 = np.zeros(512); w512[:N] = win
    zero = b.c([0], dtype=np.int64); one = b.c([1], dtype=np.int64); ax1 = b.c([1], dtype=np.int64); big = b.c([2 ** 62], dtype=np.int64)
    first = b.n("Slice", [wave, zero, one, ax1]); rest = b.n("Slice", [wave, one, big, ax1]); prev = b.n("Slice", [wave, zero, b.c([-1], dtype=np.int64), ax1])
    z = b.n("Concat", [first, b.n("Sub", [rest, b.n("Mul", [prev, b.c(np.float32(0.97))])])], axis=1)
    zp = b.n("Pad", [b.n("Unsqueeze", [z, b.c([2], dtype=np.int64)]), b.c([0, 0, 0, 0, 112, 0], dtype=np.int64)], mode="constant")   # [1, N+112, 1]
    m = b.n("AveragePool", [b.n("Unsqueeze", [wave, b.c([1], dtype=np.int64)])], kernel_shape=[400], strides=[160])                  # [1,1,T] frame means
    m = b.n("Transpose", [m], perm=[0, 2, 1])                                                                                       # [1,T,1]
    Wd = np.fft.rfft(w512)                                                                                                          # DFT of the window, 257 bins
    coef = np.stack([0.03 * Wd.real, 0.03 * Wd.imag])
    pw = _stft_power(b, zp, w512, (m, coef))                                                                                        # [1,T,257]
    melw = np.zeros((257, 80)); melw[:256] = mel_kaldi()
    mel = b.n("MatMul", [pw, b.c(melw.astype(np.float32))])                                                                         # [1,T,80]
    lg = b.n("Log", [b.n("Max", [mel, b.c(np.float32(EPS_KALDI))])])
    return b.n("Sub", [lg, b.n("ReduceMean", [lg], axes=[1], keepdims=1)])


def nemo_frontend_stft(b: B, wave: str):
    N = 400
    win = 0.5 - 0.5 * np.cos(2 * np.pi * np.arange(N) / (N - 1))
    w512 = np.zeros(512); w512[56:456] = win                                            # centred in the FFT, as torch.stft does
    zero = b.c([0], dtype=np.int64); one = b.c([1], dtype=np.int64); ax1 = b.c([1], dtype=np.int64); big = b.c([2 ** 62], dtype=np.int64)
    first = b.n("Slice", [wave, zero, one, ax1]); rest = b.n("Slice", [wave, one, big, ax1]); prev = b.n("Slice", [wave, zero, b.c([-1], dtype=np.int64), ax1])
    z = b.n("Concat", [first, b.n("Sub", [rest, b.n("Mul", [prev, b.c(np.float32(0.97))])])], axis=1)
    zp = b.n("Pad", [b.n("Unsqueeze", [z, b.c([2], dtype=np.int64)]), b.c([0, 256, 0, 0, 256, 0], dtype=np.int64)], mode="constant")  # [1, N+512, 1]
    pw = _stft_power(b, zp, w512)                                                        # [1,F,257]
    mel = b.n("MatMul", [pw, b.c(mel_slaney().T.astype(np.float32))])                    # [1,F,80]
    lg = b.n("Log", [b.n("Add", [mel, b.c(np.float32(GUARD_NEMO))])])
    nsamp = b.n("Gather", [b.n("Shape", [wave]), b.c([1], dtype=np.int64)], axis=0)
    n = b.n("Div", [nsamp, b.c([160], dtype=np.int64)])
    x = b.n("Slice", [lg, b.c([0], dtype=np.int64), n, b.c([1], dtype=np.int64)])        # first n frames, [1,n,80]
    mean = b.n("ReduceMean", [x], axes=[1], keepdims=1)
    d = b.n("Sub", [x, mean])
    nf = b.n("Cast", [n], to=TP.FLOAT)
    var = b.n("Div", [b.n("ReduceSum", [b.n("Mul", [d, d]), b.c([1], dtype=np.int64)], keepdims=1), b.n("Sub", [nf, b.c(np.float32(1.0))])])
    feats = b.n("Div", [d, b.n("Add", [b.n("Sqrt", [var]), b.c(np.float32(1e-5))])])
    return b.n("Transpose", [feats], perm=[0, 2, 1]), n


# --------------------------------------------------------------------------------------------------- the merge
def build(variant: str, debug_outputs=False, stft=False):
    cam = onnx.load(str(CAM)); tn = onnx.load(str(TN))
    cam = version_converter.convert_version(cam, OPSET)
    cam_nodes, cam_inits, (cam_out,) = prefixed(cam, "cam/", {"x": "cam_in"}, ["embedding"])
    tn_nodes, tn_inits, (tn_out,) = prefixed(tn, "tn/", {"audio_signal": "tn_in", "length": "tn_len"}, ["embs"])
    fb = B("fe/")
    inputs = []
    if variant == "waveform":
        wave = "waveform"
        inputs = [H.make_tensor_value_info("waveform", TP.FLOAT, [1, "N"])]
        fbank = campplus_frontend_stft(fb, wave) if stft else campplus_frontend(fb, wave)
        feats, length = nemo_frontend_stft(fb, wave) if stft else nemo_frontend(fb, wave)
        fb.nodes.append(H.make_node("Identity", [fbank], ["cam_in"], name="fe/to_cam"))
        fb.nodes.append(H.make_node("Identity", [feats], ["tn_in"], name="fe/to_tn"))
        fb.nodes.append(H.make_node("Identity", [length], ["tn_len"], name="fe/to_tn_len"))
    else:
        inputs = [H.make_tensor_value_info("fbank", TP.FLOAT, [1, "T", 80]), H.make_tensor_value_info("mel", TP.FLOAT, [1, 80, "T2"]),
                  H.make_tensor_value_info("length", TP.INT64, [1])]
        fb.nodes.append(H.make_node("Identity", ["fbank"], ["cam_in"], name="fe/to_cam"))
        fb.nodes.append(H.make_node("Identity", ["mel"], ["tn_in"], name="fe/to_tn"))
        fb.nodes.append(H.make_node("Identity", ["length"], ["tn_len"], name="fe/to_tn_len"))
    # fusion: l2n(a), l2n(b) -> concat / sqrt(2) -> l2n
    f = B("fuse/")
    def l2n(t):
        nrm = f.n("Sqrt", [f.n("Add", [f.n("ReduceSum", [f.n("Mul", [t, t]), f.c([1], dtype=np.int64)], keepdims=1), f.c(np.float32(1e-12))])])
        return f.n("Div", [t, nrm])
    a, bb = l2n(cam_out), l2n(tn_out)
    cat = f.n("Mul", [f.n("Concat", [a, bb], axis=1), f.c(np.float32(1 / np.sqrt(2)))])
    out = l2n(cat)
    f.nodes.append(H.make_node("Identity", [out], ["embedding"], name="fuse/out"))
    outputs = [H.make_tensor_value_info("embedding", TP.FLOAT, [1, 384])]
    if debug_outputs:
        for nm, t in (("cam_embedding", cam_out), ("tn_embedding", tn_out), ("cam_fbank", "cam_in"), ("tn_mel", "tn_in")):
            f.nodes.append(H.make_node("Identity", [t], [nm], name="fuse/dbg_" + nm))
        outputs += [H.make_tensor_value_info("cam_embedding", TP.FLOAT, [1, 192]), H.make_tensor_value_info("tn_embedding", TP.FLOAT, [1, 192]),
                    H.make_tensor_value_info("cam_fbank", TP.FLOAT, [1, "T", 80]), H.make_tensor_value_info("tn_mel", TP.FLOAT, [1, 80, "T2"])]
    g = H.make_graph(fb.nodes + cam_nodes + tn_nodes + f.nodes, "campplus_titanet_small_hybrid", inputs, outputs,
                     initializer=fb.inits + cam_inits + tn_inits + f.inits)
    m = H.make_model(g, opset_imports=[H.make_opsetid("", OPSET)], producer_name="voicetype-hybrid", ir_version=8)
    H.set_model_props(m, {
        "description": "MODIFIED combined work: 3D-Speaker CAM++ zh-en advanced (Apache-2.0) + NVIDIA TitaNet-small (NVIDIA NeMo, NeMo Toolkit license, Apache-2.0) fused: concat(a, b)/sqrt(2) of the L2-normalised embeddings, L2-normalised. Not endorsed by the original authors; see NOTICE.md next to this file",
        "variant": variant, "output_dim": "384", "sample_rate": "16000"})
    onnx.checker.check_model(m)
    return m


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--out", required=True); ap.add_argument("--variant", default="waveform", choices=["waveform", "features"])
    ap.add_argument("--debug-outputs", action="store_true"); ap.add_argument("--stft", action="store_true", help="STFT op instead of the Conv DFT")
    a = ap.parse_args()
    m = build(a.variant, a.debug_outputs, a.stft)
    Path(a.out).parent.mkdir(parents=True, exist_ok=True)
    onnx.save(m, a.out)
    print("saved", a.out, Path(a.out).stat().st_size, "bytes", len(m.graph.node), "nodes")


if __name__ == "__main__":
    main()
