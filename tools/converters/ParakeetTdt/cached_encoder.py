"""Rebuilds a Parakeet TDT encoder graph so that a streaming step can continue from the activations of its left context.

Weights are not trained or changed (unless --codes replaces the 4-bit codes; the hybrid gets a new language classifier, --language): the same
layers are written again without the per-layer shape and mask arithmetic of the exported graph, and with optional cache inputs.  Sources:

  parakeet   encoder-model.onnx of a Parakeet TDT INT4 folder (24 layers)
  alloy      encoder-model.onnx of the hybrid (tools/converters/Alloy): Parakeet layers 0..19, language id, then an `If`.
             Written again with the `If` after layer 11 (FORK): the Parakeet top (layers 12..23) or the GigaAM branch, which gets caches
             of its own (class GigaBranch) and nothing from Parakeet: the source mixed 2 % of it in.

inputs    audio_signal [1,128|192,M]  features of the WHOLE window: nemo128.onnx "features" as before, or its new output "log_mel"
                                      (the graph normalises them itself, which changes nothing for normalised ones);  length [1]
          cache_kNN, cache_vNN [1,Tc,1024], cache_gNN [1,4,1024]   layer NN: keys, values and depthwise-convolution inputs of the
                                                                   window's first Tc frames (one row per 80 ms)
          cache_x [1,Tc,1024]          alloy: the output of layer 11 for the same frames
          top_cache_*, ru_cache_*      alloy: the caches of the two branches, each with a frame count of its own (0 when the last
                                       step took the other branch; the frames end where those of cache_* end)
          All cache inputs are initializers that a caller may override: without them the graph encodes the whole window.
outputs   outputs [1,C,T]              the whole window; the frames that came from a cache are zero (they were decoded earlier)
          encoded_lengths [1]
          new_*, top_new_*, ru_new_*   the same tensors for the frames computed by this run

Only the subsampling, the feed-forward, the attention queries and the convolutions of the new frames are computed; attention reads
the cached keys and values.  Relative positions come from a table for windows up to --table frames and are computed for longer ones.

usage: python cached_encoder.py <source folder> <target folder> [--codes weights.safetensors] [--language fork.npz] [--weights name] [--context 250] [--table 320]
"""
import argparse
import json
import os
import shutil
import sys

import numpy as np
import onnx
from onnx import TensorProto as TP
from onnx import helper as h
from onnx import numpy_helper as nh

F32 = np.float32
WIDTH, HEADS, HEAD = 1024, 8, 128
FUTURE = 64                  # frames of one run the position table covers; the cached and new frames together: --table
COLD = 62                    # left context (5 s) of a layer group that has to start without a cache
CONV_LEFT = 4
FORK = 12                    # hybrid: Parakeet layers every language runs. They tell Russian as well as 20 do (fewer do not), the rest is work for nothing
TAP = "fork"


def round_to_nearest(w, block):
    """MatMulNBits codes and scales of W [N,K], symmetric 4 bit"""
    n, k = w.shape
    w = np.pad(w, ((0, 0), (0, -k % block))).reshape(n, -1, block)
    hi, lo = w.max(2), w.min(2)
    s = (np.where(np.abs(hi) > np.abs(lo), hi, lo) / -8).astype(F32)
    q = np.clip(np.floor(w / np.where(s == 0, 1, s)[..., None] + 8.5), 0, 15).astype(np.uint8)
    return q[..., 0::2] | (q[..., 1::2] << 4), s


def dequantize(codes, scales, k):
    q = np.empty((codes.shape[0], codes.shape[1], codes.shape[2] * 2), F32)
    q[..., 0::2], q[..., 1::2] = codes & 15, codes >> 4
    return ((q - 8) * scales.reshape(codes.shape[0], -1)[..., None]).reshape(codes.shape[0], -1)[:, :k]


class Scope:
    """A list of nodes under construction (the main graph or the body of an `If`)."""

    def __init__(self, builder):
        self.b, self.nodes = builder, []

    def n(self, op, ins, outs, dom=None, **a):
        outs = [outs] if isinstance(outs, str) else outs
        self.nodes.append(h.make_node(op, ins, outs, name=op + "_" + outs[0], domain=dom, **a))
        return outs[0]


class Builder:
    def __init__(self, source, prefix="", codes=None, table=320):
        self.model = onnx.load(source)
        self.p, self.table, self.codes = prefix, table, {}
        if codes:
            from safetensors.numpy import load_file
            self.codes = load_file(codes)
        self.src = {i.name: i for i in self.model.graph.initializer}
        self.by = {}
        def walk(g):
            for n in g.node:
                for o in n.output:
                    self.by[o] = n
                for a in n.attribute:
                    if a.type == onnx.AttributeProto.GRAPH:
                        walk(a.g)
        walk(self.model.graph)
        self.init, self.main = {}, Scope(self)

    # ---- initializers
    def const(self, name, value, t=np.int64):
        if name not in self.init:
            self.init[name] = nh.from_array(np.asarray(value, t), name)
        return name

    def weight(self, name):
        """an initializer of the source, unchanged"""
        if name not in self.init:
            self.init[name] = self.src[name]
        return name

    def source_node(self, *outputs):
        return next(self.by[self.p + o] for o in outputs if self.p + o in self.by)

    # ---- layers
    def linear(self, s, x, out, hf, *source_outputs):
        """a 4-bit matrix multiplication: the codes of --codes, else those of the source, else (an fp32 pointwise convolution) rounded to nearest"""
        o = self.source_node(*source_outputs)
        if hf + ".q4" in self.codes:
            c = self.codes
            q, scale, k = c[hf + ".q4"], c[hf + ".s"], None
            ins = [x, self.const(hf + ".q4", q, np.uint8), self.const(hf + ".scales", scale, F32)]
            if (c[hf + ".z"] != 8).any():
                z = np.pad(c[hf + ".z"], ((0, 0), (0, c[hf + ".z"].shape[1] % 2)), constant_values=8)
                ins.append(self.const(hf + ".zero_points", z[:, 0::2] | (z[:, 1::2] << 4), np.uint8))
            if hf + ".nbias" in c:
                ins += [""] * (5 - len(ins)) + [self.const(hf + ".bias", c[hf + ".nbias"], F32)]
            block, n = q.shape[2] * 2, q.shape[0]
        elif o.op_type == "MatMulNBits":
            a = {t.name: h.get_attribute_value(t) for t in o.attribute}
            ins, block, n = [x] + [self.weight(i) if i else "" for i in o.input[1:]], a["block_size"], a["N"]
        else:
            w = nh.to_array(self.src[o.input[1]])[..., 0]
            q, scale = round_to_nearest(w, 32)
            ins, block, n = [x, self.const(hf + ".q4", q, np.uint8), self.const(hf + ".scales", scale, F32)], 32, w.shape[0]
        k = 4096 if ".linear2" in hf or "subsampling" in hf else WIDTH
        return s.n("MatMulNBits", ins, out, "com.microsoft", K=k, N=n, bits=4, block_size=block)

    def norm(self, s, x, out, name):
        return s.n("LayerNormalization", [x, self.weight(f"{self.p}{name}.weight"), self.weight(f"{self.p}{name}.bias")], out, axis=-1, epsilon=1e-5)

    def normalized(self, s, features):
        """Per-window normalisation of the 128 log-mel channels, as in nemo128.onnx.  It is here so that a caller can keep the
        log-mel frames of a stream and compute only the new ones; features that are normalised already do not change."""
        c = self.const
        s.n("Concat", [c("to128", [128]), "length"], "mel_to", axis=0)
        x = s.n("Slice", [features, c("z_2", [0, 0]), "mel_to", c("ax12", [1, 2])], "mel_valid")
        x = s.n("Sub", [x, s.n("ReduceMean", [x], "mel_mean", axes=[2], keepdims=1)], "mel_centered")
        count = s.n("Cast", [s.n("Sub", ["length", "i1"], "mel_n1")], "mel_n1f", to=TP.FLOAT)
        std = s.n("Sqrt", [s.n("Div", [s.n("ReduceSumSquare", [x], "mel_ss", axes=[2], keepdims=1), count], "mel_var")], "mel_std")
        x = s.n("Slice", [x, "mel_from", c("big", [1 << 40]), c("ax2", [2])], "mel_used")
        return s.n("Div", [x, s.n("Add", [std, c("mel_eps", 1e-5, F32)], "mel_std_eps")], "mel")

    def subsampling(self, s, mel):
        """[1,128,M] -> [1,T,1024]"""
        x = s.n("Unsqueeze", [s.n("Transpose", [mel], "mel_t", perm=[0, 2, 1]), self.const("ax1", [1])], "sub_in")
        for k in (0, 2, 3, 5, 6):
            n = onnx.NodeProto()
            n.CopyFrom(self.source_node(f"/pre_encode/conv/conv.{k}/Conv_output_0"))
            n.input[0], n.output[0], n.name = x, f"sub{k}", f"Conv_sub{k}"
            for i in n.input[1:]:
                self.weight(i)
            s.nodes.append(n)
            x = f"sub{k}"
            if k in (0, 3, 6):
                x = s.n("Relu", [x], f"sub{k}r")
        x = s.n("Slice", [x, "drop", self.const("big", [1 << 40]), self.const("ax2", [2])], "sub_s")
        x = s.n("Reshape", [s.n("Transpose", [x], "sub_t", perm=[0, 2, 1, 3]), self.const("rs4096", [1, -1, 4096])], "sub_r")
        x = self.linear(s, x, "sub_o", "encoder.subsampling.linear.weight", "/pre_encode/out/MatMul_output_0")
        return s.n("Add", [x, self.weight(self.p + "pre_encode.out.bias")], "x0")

    def positions(self, s, layers, g):
        """Tables of the projected relative positions, [8,offsets,128] per layer for the offsets table-1 .. -(FUTURE-1).  A window beyond
        them (a long file in one piece) gets its sinusoids <g>far_pe here and projects them layer by layer."""
        past, future, c = self.table, FUTURE, self.const
        pos = np.arange(past - 1, -future, -1, dtype=F32)[:, None]
        div = np.exp(np.arange(0, WIDTH, 2, dtype=F32) * -(np.log(10000.0) / WIDTH)).astype(F32)
        pe = np.zeros((len(pos), WIDTH), F32)
        pe[:, 0::2], pe[:, 1::2] = np.sin(pos * div), np.cos(pos * div)
        c("div", div[None], F32), c("sc_m1", -1), c("sh_pe", [-1, WIDTH]), c("axm1", [-1]), c("tmax", [past]), c("tmax1", [past - 1]), c("tfuture", [future])
        s.n("Sub", ["tmax", g + "Tk"], g + "p0"), s.n("Add", ["tmax1", g + "Tq"], g + "p1")
        fits = s.n("And", [s.n("LessOrEqual", [g + "Tk", "tmax"], g + "in_past"), s.n("LessOrEqual", [g + "Tq", "tfuture"], g + "in_future")], g + "in_table_1")
        s.n("Squeeze", [fits], g + "in_table")
        near, far, q = Scope(self), Scope(self), g + "far_"
        near.n("Identity", [c("no_pe", np.zeros((0, WIDTH)), F32)], q + "none")
        far.n("Add", [far.n("Squeeze", [g + "Tk"], q + "a"), "sc_m1"], q + "from")
        far.n("Neg", [far.n("Squeeze", [g + "Tq"], q + "b")], q + "to")
        r = far.n("Cast", [far.n("Range", [q + "from", q + "to", "sc_m1"], q + "r")], q + "f", to=TP.FLOAT)
        m = far.n("Mul", [far.n("Unsqueeze", [r, "axm1"], q + "u"), "div"], q + "m")
        sc = far.n("Concat", [far.n("Unsqueeze", [far.n("Sin", [m], q + "s"), "axm1"], q + "s1"), far.n("Unsqueeze", [far.n("Cos", [m], q + "c"), "axm1"], q + "c1")], q + "sc", axis=2)
        far.n("Reshape", [sc, "sh_pe"], q + "sines")
        body = lambda sc_, out: h.make_graph(sc_.nodes, out, [], [h.make_tensor_value_info(out, TP.FLOAT, [None, WIDTH])])
        s.nodes.append(h.make_node("If", [g + "in_table"], [q + "pe"], name=g + "positions", then_branch=body(near, q + "none"), else_branch=body(far, q + "sines")))
        for l in layers:
            hf, o = f"encoder.layers.{l}.self_attn.relative_k_proj.weight", f"/layers.{l}/self_attn/linear_pos/MatMul_output_0"
            if hf + ".q4" in self.codes:
                z = self.codes[hf + ".z"][..., None].astype(F32)
                w = dequantize(self.codes[hf + ".q4"], self.codes[hf + ".s"], None) - ((z - 8) * self.codes[hf + ".s"][..., None] * np.ones(self.codes[hf + ".q4"].shape[2] * 2, F32)).reshape(WIDTH, -1)
                b = self.codes.get(hf + ".nbias", 0)
            else:
                n = self.source_node(o)
                w, b = dequantize(nh.to_array(self.src[n.input[1]]), nh.to_array(self.src[n.input[2]]), WIDTH), 0
            self.const(f"l{l}_table", (pe @ w.T + b).reshape(-1, HEADS, HEAD).transpose(1, 0, 2).copy(), F32)

    def position_scores(self, s, l, g, query):
        """query [8,Tq,128] against the relative positions: [8,Tq,Tk+Tq-1], offsets Tk-1 .. -(Tq-1).  The product with the whole table
        and a slice of the small result is cheaper than a slice of the table, which would copy a megabyte per layer."""
        p, near, far = f"l{l}_", Scope(self), Scope(self)
        near.n("Slice", [near.n("FusedMatMul", [query, p + "table"], p + "rel_all", "com.microsoft", transB=1), g + "p0", g + "p1", "ax2"], p + "rel_near")
        y = self.linear(far, g + "far_pe", p + "far", f"encoder.layers.{l}.self_attn.relative_k_proj.weight", f"/layers.{l}/self_attn/linear_pos/MatMul_output_0")
        far.n("FusedMatMul", [query, far.n("Transpose", [far.n("Reshape", [y, "sh_h"], p + "far_r")], p + "far_t", perm=[1, 0, 2])], p + "rel_far", "com.microsoft", transB=1)
        body = lambda sc, out: h.make_graph(sc.nodes, out, [], [h.make_tensor_value_info(out, TP.FLOAT, [HEADS, None, None])])
        s.nodes.append(h.make_node("If", [g + "in_table"], [p + "rel"], name=p + "rel_if", then_branch=body(near, p + "rel_near"), else_branch=body(far, p + "rel_far")))
        return p + "rel"

    def layers(self, s, x, layers, g, suffix=""):
        """Conformer layers over the new frames x [1,Tq,1024]; reads <g>cache_*, writes <g>new_* (+ suffix)"""
        c = self.const
        for name, v in (("i0", [0]), ("i1", [1]), ("i2", [2]), ("ax0", [0]), ("ax2", [2]), ("im1", [-1]), ("i8", [HEADS]), ("sh_h", [-1, HEADS, HEAD]), ("sh_o", [1, -1, WIDTH]), ("pad_l", [0, 0, 1, 0, 0, 0])):
            c(name, v)
        c("half", 0.5, F32), c("sq", 1 / np.sqrt(HEAD), F32)
        s.n("Slice", [s.n("Shape", [x], g + "x_shape"), "i1", "i2", "ax0"], g + "Tq")
        s.n("Slice", [s.n("Shape", [f"{g}cache_k{layers[0]:02}"], g + "c_shape"), "i1", "i2", "ax0"], g + "Tc")
        s.n("Add", [g + "Tq", g + "Tc"], g + "Tk")
        s.n("Concat", [g + "Tc", g + "Tq"], g + "TcTq", axis=0)
        s.n("Concat", ["i8", "im1", g + "Tq"], g + "sh_a", axis=0)
        s.n("Concat", ["i8", g + "Tq", "im1"], g + "sh_b", axis=0)
        self.positions(s, layers, g)
        for l in layers:
            L, p, hf = f"/layers.{l}", f"l{l}_", f"encoder.layers.{l}."
            cached = lambda kind: f"{g}cache_{kind}{l:02}"
            new = lambda kind, value: s.n("Identity", [value], f"{g}new_{kind}{l:02}{suffix}")

            def ff(x, k):
                y = self.norm(s, x, p + f"ff{k}n", f"layers.{l}.norm_feed_forward{k}")
                y = self.linear(s, y, p + f"ff{k}a", hf + f"feed_forward{k}.linear1.weight", f"{L}/feed_forward{k}/linear1/MatMul_output_0")
                y = s.n("Mul", [y, s.n("Sigmoid", [y], p + f"ff{k}s")], p + f"ff{k}b")
                y = self.linear(s, y, p + f"ff{k}c", hf + f"feed_forward{k}.linear2.weight", f"{L}/feed_forward{k}/linear2/MatMul_output_0")
                return s.n("Add", [x, s.n("Mul", [y, "half"], p + f"ff{k}d")], p + f"ff{k}e")

            x = ff(x, 1)
            y = self.norm(s, x, p + "an", f"layers.{l}.norm_self_att")
            q, k, v = (self.linear(s, y, p + a, hf + f"self_attn.{a}_proj.weight", f"{L}/self_attn/linear_{a}/MatMul_output_0") for a in "qkv")
            new("k", k), new("v", v)
            heads = lambda t, name: s.n("Transpose", [s.n("Reshape", [t, "sh_h"], name + "r")], name + "t", perm=[1, 0, 2])            # [1,T,1024] -> [8,T,128]
            q = s.n("Reshape", [q, "sh_h"], p + "qr")
            qu, qv = (s.n("Transpose", [s.n("Add", [q, self.weight(f"{self.p}layers.{l}.self_attn.pos_bias_{u}")], p + "q" + u)], p + f"q{u}t", perm=[1, 0, 2]) for u in "uv")
            r = s.n("Pad", [self.position_scores(s, l, g, qv), "pad_l"], p + "rel_p")                      # relative shift of [8,Tq,Tk+Tq-1]
            r = s.n("Slice", [s.n("Reshape", [r, g + "sh_a"], p + "rel_a"), "i1", "big", "i1"], p + "rel_b")
            r = s.n("Slice", [s.n("Reshape", [r, g + "sh_b"], p + "rel_c"), "i0", g + "Tk", "ax2"], p + "rel_d")
            # The cached and the new keys and values are used one after the other: joining them would copy them all on every step.
            content = [s.n("FusedMatMul", [qu, heads(t, p + name)], p + name + "s", "com.microsoft", transB=1) for t, name in ((cached("k"), "kc"), (k, "kn"))]
            a = s.n("Mul", [s.n("Add", [s.n("Concat", content, p + "content", axis=2), r], p + "score"), "sq"], p + "scaled")
            s.n("Split", [s.n("Softmax", [a], p + "attention", axis=-1), g + "TcTq"], [p + "ac", p + "an_"], axis=2)
            a = s.n("Add", [s.n("MatMul", [p + "ac", heads(cached("v"), p + "vc")], p + "mix_c"), s.n("MatMul", [p + "an_", heads(v, p + "vn")], p + "mix_n")], p + "mix")
            a = s.n("Reshape", [s.n("Transpose", [a], p + "mix_t", perm=[1, 0, 2]), "sh_o"], p + "mix_r")
            x = s.n("Add", [x, self.linear(s, a, p + "ao", hf + "self_attn.o_proj.weight", f"{L}/self_attn/linear_out/MatMul_output_0")], p + "xa")

            y = self.norm(s, x, p + "cn", f"layers.{l}.norm_conv")
            pw = lambda k, y, out: self.linear(s, y, out, hf + f"conv.pointwise_conv{k}.weight", f"{L}/conv/pointwise_conv{k}/mm_out", f"{L}/conv/pointwise_conv{k}/Conv_output_0")
            s.n("Split", [pw(1, y, p + "p1")], [p + "ga", p + "gb"], axis=2)
            y = s.n("Mul", [p + "ga", s.n("Sigmoid", [p + "gb"], p + "gs")], p + "glu")
            new("g", y)
            y = s.n("Transpose", [s.n("Concat", [cached("g"), y], p + "gg", axis=1)], p + "ggt", perm=[0, 2, 1])
            o = self.source_node(f"{L}/conv/depthwise_conv/Conv_output_0")
            y = s.n("Conv", [y, self.weight(o.input[1]), self.weight(o.input[2])], p + "dw", dilations=[1], group=WIDTH, kernel_shape=[9], pads=[0, 4], strides=[1])
            y = s.n("Transpose", [s.n("Mul", [y, s.n("Sigmoid", [y], p + "ds")], p + "da")], p + "dat", perm=[0, 2, 1])
            x = s.n("Add", [x, pw(2, y, p + "p2")], p + "xc")
            x = self.norm(s, ff(x, 2), p + "out", f"layers.{l}.norm_out")
        return x

    def cache(self, name, width, frames=0):
        """a cache input with the value "no left context"; frames: a fixed number of rows, zeros by default"""
        self.const(name, np.zeros((1, frames, width), F32), F32)
        return info(name, [1, frames or name.split("cache_")[0] + "Tc", width])

    def layer_caches(self, g, layers):
        return [self.cache(f"{g}cache_{kind}{l:02}", WIDTH, frames) for l in layers for kind, frames in (("k", 0), ("v", 0), ("g", CONV_LEFT))]

    def frame_offsets(self, s):
        """first feature frame the subsampling needs and the frames it yields too many at the left"""
        c = self.const
        c("i0", [0]), c("i1", [1]), c("i2", [2]), c("ax0", [0]), c("i8", [HEADS])
        s.n("Slice", [s.n("Shape", ["cache_k00"], "ck_shape"), "i1", "i2", "ax0"], "cached_frames")
        s.n("Min", ["cached_frames", "i1"], "drop")
        s.n("Mul", [s.n("Sub", ["cached_frames", "drop"], "lead"), "i8"], "mel_from")

    def save(self, name, inputs, outputs, target):
        unused = set(self.init) - names_read(self.main.nodes)
        for u in unused:
            del self.init[u]
        g = h.make_graph(self.main.nodes, name, inputs, outputs, list(self.init.values()))
        opset = max(o.version for o in self.model.opset_import if o.domain == "")
        m = h.make_model(g, opset_imports=[h.make_opsetid("", opset), h.make_opsetid("com.microsoft", 1)], ir_version=8)
        data = os.path.basename(target) + ".data"
        for old in (target, target + ".data"):                                           # onnx appends to an existing data file
            if os.path.exists(old):
                os.remove(old)
        # external data is mapped, not copied: weights the runtime does not repack stay out of the private memory
        onnx.save_model(m, target, save_as_external_data=True, all_tensors_to_one_file=True, location=data, size_threshold=1024)
        print(f"{target}: {len(self.main.nodes)} nodes, {(os.path.getsize(target) + os.path.getsize(target + '.data')) / 1e6:.0f} MB")


class GigaBranch:
    """The GigaAM branch of the hybrid (Zapformer: stages of 4 / 11 / 4 layers at 40 / 80 / 40 ms per frame) over the new frames only.

    Same arithmetic as the exported branch, full attention over the window included.  What the left context contributes is cached in
    the group "ru_", one row per 80 ms frame (two 40 ms rows side by side): keys and gated values without their rotary positions
    (positions count from the start of the window, so they change with every step) and the input of the convolution module, which
    also averages it over the window.
    """

    STAGES = ((0, 4, 768, 12, 2), (1, 11, 1024, 16, 1), (2, 4, 768, 12, 2))       # index, layers, width, heads, 40 ms rows per cached row
    HEAD_DIM = 32

    def __init__(self, b, s):
        self.b, self.s = b, s

    @staticmethod
    def cache_widths():
        out = {}
        for i, layers, width, heads, rows in GigaBranch.STAGES:
            for l in range(layers):
                out[f"k{i}_{l:02}"] = out[f"v{i}_{l:02}"] = rows * heads * GigaBranch.HEAD_DIM
                if i != 1:
                    out[f"c{i}_{l:02}"] = rows * width
        return out

    def value(self, name):
        """an initializer, also behind the Identity nodes the exporter puts in for equal weights"""
        while name not in self.b.src:
            name = self.b.by[name].input[0]
        return nh.to_array(self.b.src[name])

    def linear(self, x, path, out, rows=None):
        """an 8-bit matrix multiplication of the source with its bias; rows: a permutation of the output channels"""
        b, s = self.b, self.s
        n = onnx.NodeProto()
        n.CopyFrom(b.by[f"g_{path}/MatMul_output_0"])
        add = b.by.get(f"g_{path}/Add_output_0")
        bias = next((i for i in add.input if i in b.src), None) if add is not None else None
        n.input[0], n.output[0], n.name = x, out + ("_m" if bias else ""), "MatMulNBits_" + out
        if rows is not None:
            for k in (1, 2):
                n.input[k] = b.const(n.input[k] + "_r", nh.to_array(b.src[n.input[k]])[rows], np.uint8 if k == 1 else F32)
            if bias:
                bias = b.const(bias + "_r", nh.to_array(b.src[bias])[rows], F32)
        for i in n.input[1:]:
            if i in b.src:
                b.weight(i)
        s.nodes.append(n)
        return s.n("Add", [out + "_m", b.weight(bias) if bias in b.src else bias], out) if bias else out

    def silu(self, x, out):
        return self.s.n("Mul", [x, self.s.n("Sigmoid", [x], out + "_s")], out)

    def rms_norm(self, x, path, out):
        s, c = self.s, self.b.const
        m = s.n("ReduceMean", [s.n("Mul", [x, x], out + "_sq")], out + "_ms", axes=[-1], keepdims=1)
        y = s.n("Mul", [x, s.n("Reciprocal", [s.n("Sqrt", [s.n("Add", [m, c("g_eps", 1e-6, F32)], out + "_e")], out + "_rt")], out + "_rc")], out + "_u")
        return s.n("Mul", [y, self.b.weight(f"g_model.encoder.encoder.{path}.weight")], out)

    def valid(self, first, rows, count, out, shape):
        """1 for the rows of a level that lie inside the audio, 0 for the padding at the end of the window"""
        s = self.s
        r = s.n("Range", [s.n("Squeeze", [first], out + "_a"), s.n("Squeeze", [s.n("Add", [first, rows], out + "_e")], out + "_b"), self.b.const("sc_1", 1)], out + "_i")
        return s.n("Reshape", [s.n("Cast", [s.n("Less", [r, count], out + "_l")], out + "_f", to=TP.FLOAT), shape], out)

    def rows(self, x, axis, out):
        a = self.b.const(f"ax{axis}", [axis])
        return self.s.n("Slice", [self.s.n("Shape", [x], out + "_shape"), a, self.b.const(f"ax{axis}_e", [axis + 1]), "ax0"], out)

    def half(self, x, out):
        return self.s.n("Div", [self.s.n("Add", [x, "i1"], out + "_1"), "i2"], out)

    def frontend(self):
        """mel -> 40 ms rows of the new frames [1,2 Tq,768]; causal convolutions, two cached frames of lead-in are enough"""
        b, s, c = self.b, self.s, self.b.const
        W = "g_model.encoder.encoder_embed."
        s.n("Min", ["ru_from", "i2"], "g_lead")
        s.n("Mul", [s.n("Sub", ["ru_from", "g_lead"], "g_first"), "i8"], "g_m0")
        mel = s.n("Slice", ["audio_signal", s.n("Concat", [c("g_ch0", [128]), "g_m0"], "g_from", axis=0), c("g_to", [192, 1 << 40]), "ax12"], "g_mel")
        c("sh_v", [1, 1, -1, 1]), c("axm1", [-1])
        x = s.n("Unsqueeze", [s.n("Transpose", [mel], "g_mt", perm=[0, 2, 1]), "ax1"], "g_x0")
        first, count, n = "g_m0", "length", self.rows(x, 2, "g_r0")
        x = s.n("Mul", [x, self.valid(first, n, count, "g_ok0", "sh_v")], "g_x0v")
        for k, (pads, stride) in enumerate((([2, 1, 0, 1], 1), ([1, 0, 1, 0], 2), ([1, 0, 1, 0], 2)), 1):
            x = s.n("Conv", [x, b.weight(f"{W}conv{k}.weight"), b.weight(f"{W}conv{k}.bias")], f"g_c{k}", kernel_shape=[3, 3], pads=pads, strides=[stride, stride])
            x = self.silu(x, f"g_c{k}a")
            if k > 1:
                first, count = s.n("Div", [first, "i2"], f"g_f{k}"), self.half(count, f"g_l{k}")
            x = s.n("Mul", [x, self.valid(first, self.rows(x, 2, f"g_r{k}"), count, f"g_ok{k}", "sh_v")], f"g_x{k}")
        # rows are counted from the first cached one of this branch, which may be later than the start of the window
        s.n("Sub", [count, s.n("Mul", [s.n("Sub", ["ru_from", "ru_own"], "g_skip"), "i2"], "g_skip2")], "g_count40")
        bias = next(i for i in b.by["g_/encoder_embed/convnext/Add_6_output_0"].input if i in b.src)
        c("g_dw_bias", self.value(bias).reshape(-1), F32)
        y = s.n("Conv", [x, b.weight(W + "convnext.depthwise_conv.weight"), "g_dw_bias"], "g_dw", kernel_shape=[3, 3], pads=[2, 1, 0, 1], group=64)
        y = s.n("Transpose", [y], "g_dwt", perm=[0, 2, 3, 1])
        for k, (node, add) in enumerate((("MatMul_output_0", "Add_7_output_0"), ("MatMul_1_output_0", "Add_8_output_0"))):
            n = onnx.NodeProto()
            n.CopyFrom(b.by["g_/encoder_embed/convnext/" + node])
            n.input[0], n.output[0], n.name = y, f"g_pw{k}m", f"g_pw{k}m"
            for i in n.input[1:]:
                b.weight(i)
            s.nodes.append(n)
            y = s.n("Add", [f"g_pw{k}m", b.weight(next(i for i in b.by["g_/encoder_embed/convnext/" + add].input if i in b.src))], f"g_pw{k}")
            if k == 0:
                y = self.silu(y, "g_pw0a")
        y = s.n("Add", [s.n("Transpose", [x], "g_xt", perm=[0, 2, 1, 3]), s.n("Transpose", [y], "g_yt", perm=[0, 1, 3, 2])], "g_front")     # [1,T,64,F]
        y = self.linear(s.n("Reshape", [y, c("sh_front", [1, -1, 960])], "g_front_r"), "/encoder_embed/out", "g_embed")
        total = self.rows(y, 1, "g_r4")
        y = s.n("Mul", [y, s.n("Reshape", ["g_ok3", c("sh_vt", [1, -1, 1])], "g_ok3t")], "g_embed_v")
        s.n("Mul", ["g_lead", "i2"], "g_drop")
        y = s.n("Slice", [y, "g_drop", "big", "i1"], "g_embed_n")
        s.n("Sub", [total, "g_drop"], "g_rows")                                                                                     # rows to return
        s.n("Concat", [c("z4", [0, 0, 0, 0]), s.n("Mod", ["g_rows", "i2"], "g_odd"), "i0"], "g_even_pad", axis=0)
        y = s.n("Pad", [y, "g_even_pad"], "g_even")
        s.n("Mul", ["ru_own", "i2"], "g_Tc2"), s.n("Add", [self.rows(y, 1, "g_Tq2"), "g_Tc2"], "g_Tk2")
        s.n("Div", ["g_Tk2", "i2"], "g_Tk1"), self.half("g_count40", "g_count80")
        for k, count in (("2", "g_count40"), ("1", "g_count80")):
            ok = self.valid("i0", "g_Tk" + k, count, "g_key_ok" + k, "axm1")
            s.n("Mul", [s.n("Sub", [ok, c("one", 1.0, F32)], "g_key_no" + k), c("g_inf", 1e9, F32)], "g_mask" + k)
        return y

    def rope(self, x, positions, out, heads, perm):
        """x [1,T,2*heads*16] (all first coordinates, then all second ones) -> rotated, [heads,T,32] or [heads,32,T]"""
        s = self.s
        s.n("Split", [s.n("Reshape", [x, self.b.const(f"g_sh_r{heads}", [-1, 2, heads, 16])], out + "_r")], [out + "_0", out + "_1"], axis=1)
        cos, sin = "g_cos" + positions, "g_sin" + positions
        m = lambda a, t, o: s.n("Mul", [out + a, t], out + o)
        y0 = s.n("Sub", [m("_0", cos, "_0c"), m("_1", sin, "_1s")], out + "_y0")
        y1 = s.n("Add", [m("_0", sin, "_0s"), m("_1", cos, "_1c")], out + "_y1")
        y = s.n("Reshape", [s.n("Concat", [y0, y1], out + "_y", axis=3), self.b.const(f"g_sh_h{heads}", [-1, heads, 32])], out + "_yr")
        return s.n("Transpose", [y], out, perm=perm)

    def stage(self, x, index, layers, width, heads, rows):
        b, s, c = self.b, self.s, self.b.const
        e, k_ = f"/encoders.{index}", str(rows)
        scale = lambda name, out, default=1.0: c(out, self.value(next(i for i in b.by[f"g_{e}/{name}_output_0"].input if i in b.src or b.by.get(i) is not None and b.by[i].op_type == "Identity")).reshape(-1), F32)
        residual = x
        x = self.linear(x, e + "/proj", f"g{index}_in")
        bypass = s.n("Mul", [x, scale("Mul", f"g{index}_rs0")], f"g{index}_by0")
        x = s.n("Mul", [x, scale("Mul_1", f"g{index}_is")], f"g{index}_x0")
        half = heads * 16
        per_head = np.arange(heads * 32).reshape(heads, 16, 2)
        order = per_head.transpose(2, 0, 1).reshape(-1)                                   # first coordinates of all heads, then the second ones
        qk_rows = np.concatenate([order, order + heads * 32])
        cache_w = {"k": heads * 32, "v": heads * 32, "c": width}

        def with_cache(kind, i, value, p):
            s.n("Reshape", [value, c(f"g_sh_{kind}{index}", [1, -1, rows * cache_w[kind]])], f"ru_new_{kind}{index}_{i:02}__else")
            old = f"ru_cache_{kind}{index}_{i:02}"
            if rows > 1:
                old = s.n("Reshape", [old, c(f"g_sh_{kind}{index}w", [1, -1, cache_w[kind]])], p + kind + "_oldr")
            return s.n("Concat", [old, value], p + kind + "_all", axis=1)

        for i in range(layers):
            l, p = f"{e}/layers.{i}", f"g{index}_{i}_"
            path = l[1:].replace("/", ".")

            def ff(x, n):
                y = self.silu(self.linear(x, f"{l}/feed_forward{n}/in_proj", p + f"f{n}a"), p + f"f{n}b")
                return s.n("Add", [x, self.linear(y, f"{l}/feed_forward{n}/out_proj", p + f"f{n}c")], p + f"f{n}")

            start = x
            x = ff(x, 1)
            qk = self.linear(self.rms_norm(start, path + ".self_attn.in_norm", p + "an"), l + "/self_attn/qk_in_proj", p + "qk", rows=qk_rows)
            s.n("Split", [qk], [p + "q", p + "k"], axis=2)
            s.n("Split", [self.linear(x, l + "/self_attn/vg_in_proj", p + "vg")], [p + "v0", p + "gi", p + "go"], axis=2)
            v = s.n("Mul", [p + "v0", s.n("Sigmoid", [p + "gi"], p + "gis")], p + "v")
            k, v = with_cache("k", i, p + "k", p), with_cache("v", i, v, p)
            q = s.n("Mul", [self.rope(p + "q", k_ + "q", p + "qr", heads, [1, 0, 2]), c("g_qs", 32 ** -0.5, F32)], p + "qrs")
            a = s.n("Add", [s.n("MatMul", [q, self.rope(k, k_, p + "kr", heads, [1, 2, 0])], p + "sc"), "g_mask" + k_], p + "scm")
            v = s.n("Transpose", [s.n("Reshape", [v, f"g_sh_h{heads}"], p + "vr")], p + "vt", perm=[1, 0, 2])
            a = s.n("Transpose", [s.n("MatMul", [s.n("Softmax", [a], p + "at", axis=-1), v], p + "av")], p + "avt", perm=[1, 0, 2])
            a = s.n("Mul", [s.n("Reshape", [a, c(f"g_sh_o{heads}", [1, -1, heads * 32])], p + "avr"), s.n("Sigmoid", [p + "go"], p + "gos")], p + "ao")
            x = s.n("Add", [x, self.linear(a, l + "/self_attn/out_proj", p + "aout")], p + "xa")
            if index != 1:
                s.n("Split", [self.linear(x, l + "/conv_module/in_proj", p + "ci")], [p + "cx", p + "cg"], axis=2)
                y = with_cache("c", i, s.n("Mul", [p + "cx", "g_row_ok"], p + "cv"), p)
                mean = s.n("Div", [s.n("ReduceSum", [y, "i1"], p + "csum", keepdims=1), "g_count_f"], p + "cmean")
                mean = s.n("Mul", [mean, b.weight(f"g_model.encoder.encoder.{path}.conv_module.weighted_mean.weights")], p + "cmw")
                n = b.by[f"g_{l}/conv_module/Conv_output_0"]
                y = s.n("Slice", [y, "g_conv_from", "big", "i1"], p + "cs")                # the two rows before the new ones, zeros at the start of the window
                y = s.n("Pad", [s.n("Transpose", [y], p + "ct", perm=[0, 2, 1]), "g_conv_pad"], p + "cp")
                y = s.n("Conv", [y, b.weight(n.input[1]), b.weight(n.input[2])], p + "cd", kernel_shape=[5], pads=[0, 2], group=width)
                y = s.n("Mul", [s.n("Add", [s.n("Transpose", [y], p + "cdt", perm=[0, 2, 1]), mean], p + "cm"), s.n("Sigmoid", [p + "cg"], p + "cgs")], p + "co")
                x = s.n("Add", [x, self.linear(self.silu(y, p + "coa"), l + "/conv_module/out_proj", p + "cout")], p + "xc")
                x = ff(x, 2)
            x = s.n("Add", [start, s.n("Mul", [s.n("Sub", [x, start], p + "d"), c("quarter", 0.25, F32)], p + "dq")], p + "r")
            x = self.rms_norm(x, path + ".norm", p + "out")
            if index == 1 and i == layers - 1:
                x = self.blend(x)
            bypass = s.n("Add", [bypass, s.n("Mul", [x, scale(f"Mul_{i + 2}", f"g{index}_rs{i + 1}")], p + "by")], p + "bya")
        return s.n("Add", [residual, self.linear(bypass, e + "/proj_1", f"g{index}_back")], f"g{index}_res")

    def blend(self, x):
        """nothing of Parakeet goes into the Russian branch: the gate of the source was 1 for Russian"""
        return x

    def build(self):
        b, s, c = self.b, self.s, self.b.const
        x = self.frontend()
        for t in ("cos", "sin"):
            c("g_table_" + t, self.value(f"g_model.encoder.encoder.rope_bank.tables.ed32_S10000_b10000.{t}").reshape(-1, 1, 1, 16), F32)
            for k, first in (("2", "g_Tc2"), ("1", "ru_own")):
                s.n("Slice", [f"g_table_{t}", "i0", "g_Tk" + k, "ax0"], f"g_{t}{k}")
                s.n("Slice", [f"g_table_{t}", first, "g_Tk" + k, "ax0"], f"g_{t}{k}q")
        s.n("Slice", [s.n("Reshape", ["g_key_ok2", "sh_vt"], "g_key_okt"), "g_Tc2", "big", "i1"], "g_row_ok")
        s.n("Cast", [s.n("Max", ["g_count40", "i1"], "g_count_1")], "g_count_f", to=TP.FLOAT)
        s.n("Min", ["g_Tc2", "i2"], "g_conv_have"), s.n("Sub", ["g_Tc2", "g_conv_have"], "g_conv_from")
        s.n("Concat", ["z2", s.n("Sub", ["i2", "g_conv_have"], "g_conv_miss"), "z3"], "g_conv_pad", axis=0)
        x = self.stage(x, *self.STAGES[0])
        x = s.n("Reshape", [s.n("Mul", [x, "g_row_ok"], "g_s1v"), c("sh_80", [1, -1, 1536])], "g_s1")
        x = self.stage(x, *self.STAGES[1])
        x = self.stage(s.n("Reshape", [x, c("sh_40", [1, -1, 768])], "g_s2"), *self.STAGES[2])
        x = s.n("Slice", [x, "i0", "g_rows", "i1"], "g_cut")
        m = s.n("Add", [s.n("ReduceMean", [s.n("Mul", [x, x], "g_osq")], "g_oms", axes=[-1], keepdims=1), c("g_oeps", self.value(next(i for i in b.by["g_/out_norm/Add_output_0"].input if i in b.src)).reshape(-1), F32)], "g_oe")
        x = s.n("Mul", [x, s.n("Div", [c("g_oscale", self.value("g_model.encoder.encoder.out_norm.scale").reshape(-1), F32), s.n("Sqrt", [m], "g_ort")], "g_orc")], "g_onorm")
        x = self.linear(x, "/enc" if int(self.value("h_idx1")) == 0 else "/enc_1", "g_joint")
        s.n("Concat", ["z2", s.n("Mul", ["ru_from", "i2"], "g_from2"), c("g_padc", [0, WIDTH - 320]), "i0"], "g_out_pad", axis=0)
        x = s.n("Pad", [s.n("Transpose", [x], "g_joint_t", perm=[0, 2, 1]), "g_out_pad"], "g_out")
        b.weight("m_flag")
        s.n("Concat", [x, s.n("Expand", ["one_flag", s.n("Concat", ["i1", "i1", self.rows(x, 2, "g_total")], "g_flag_sh", axis=0)], "g_flag")], "outputs__else", axis=1)
        c("one_flag", np.ones((1, 1, 1)), F32)
        s.n("Add", ["g_count40", "g_skip2"], "encoded_lengths__else")


def names_read(nodes):
    out = set()
    for n in nodes:
        out.update(n.input)
        for a in n.attribute:
            if a.type == onnx.AttributeProto.GRAPH:
                out |= names_read(a.g.node) | {o.name for o in a.g.output}
    return out


def info(name, shape, t=TP.FLOAT):
    return h.make_tensor_value_info(name, t, shape)


def build_parakeet(source, target, codes, table):
    b = Builder(source, "", codes, table)
    s = b.main
    inputs = [info("audio_signal", [1, 128, "M"]), info("length", [1], TP.INT64)] + b.layer_caches("", range(24))
    b.frame_offsets(s)
    x = b.subsampling(s, b.normalized(s, "audio_signal"))
    x = b.layers(s, x, range(24), "")
    s.n("Concat", [b.const("z2", [0, 0]), "Tc", b.const("z3", [0, 0, 0])], "lead_pad", axis=0)
    s.n("Pad", [s.n("Transpose", [x], "x_ct", perm=[0, 2, 1]), "lead_pad"], "outputs")
    s.n("Identity", ["Tk"], "encoded_lengths")
    outputs = [info("outputs", [1, WIDTH, "T"]), info("encoded_lengths", [1], TP.INT64)] + [info(f"new_{k}{l:02}", [1, "Tq", WIDTH]) for l in range(24) for k in "kvg"]
    b.save("parakeet_encoder", inputs, outputs, target)


# How far the mean score of a frame for another language must lie above Russian for the branch of the other languages: nothing named; Russian named, for
# English and the other named languages; Russian named, for a language that was not (a German or Polish video must not come out in Cyrillic).
OPEN_MARGIN, NAMED_MARGIN, STRANGER_MARGIN = 3.0, 6.0, 12.0
# The language of the step before has a head start (optional input heard_russian [1]: 1 Russian, -1 another language, 0 nothing yet; the recognizer keeps
# it).  Single steps in the middle of a sentence lay 7 or 8 on the wrong side; over 4 s of speech the languages lie about 30 apart, so a real change of
# language still wins.  Russian after Russian, with Russian named; the same with nothing named; another language after another, with nothing named only:
# the first second of a Russian sentence is often taken for another language, and somebody who named Russian speaks it.  Decisions after 4 s, half of them
# in noise: Russian lost 0.6 % (named) and 1.9 % (nothing named), Ukrainian taken for Russian 0 % with nothing named.
NAMED_MEMORY, OPEN_MEMORY, OTHER_MEMORY = 10.0, 5.0, 10.0
# config.json, language.languages: slot i + 1 of the optional input language_vector [1, 26], slot 0 = the user named no language (the default)
LANGUAGES = ["bg", "cs", "da", "de", "el", "en", "es", "et", "fi", "fr", "hr", "hu", "it", "lt", "lv", "mt", "nl", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "uk"]


def language_choice(b, s, x, path):
    """Russian or not, from the output x of the fork layer.  path: .npz of fit_fork_language.py, a linear classifier per frame, W [1024, languages + 1], b,
    classes; the last class is "sil".  It is not Russian when another language scores higher over the speech frames by more than a margin per
    frame: NAMED_MARGIN or, for languages that were not named, STRANGER_MARGIN when the user named Russian (and no language the classifier does not know;
    English counts as named), OPEN_MARGIN otherwise; changed by the head start of the language of the step before (input heard_russian)."""
    d, c = np.load(path), b.const
    names = [str(n) for n in d["classes"]]
    languages = names[:-1]
    if names[-1] != "sil" or "ru" not in languages or "en" not in languages:
        sys.exit(f"{path}: expected the classes ru, en, other languages and, at the end, sil")
    slot = lambda n: LANGUAGES.index(n) + 1
    zero = c("m_zero", 0.0, F32)
    y = s.n("Add", [s.n("MatMul", [x, c("m_w", d["W"], F32)], "m_scores_0"), c("m_b", d["b"], F32)], "m_scores")
    s.n("Split", [y, c("m_split", [len(languages), 1])], ["m_languages", "m_silence"], axis=2)
    speech = s.n("Cast", [s.n("Greater", [s.n("ReduceMax", ["m_languages"], "m_best", axes=[2], keepdims=1), "m_silence"], "m_is_speech")], "m_speech", to=TP.FLOAT)
    total = s.n("ReduceSum", [s.n("Mul", ["m_languages", speech], "m_heard_scores"), "i1"], "m_total", keepdims=1)                 # [1,1,languages]
    frames = s.n("ReduceSum", [speech, "i1"], "m_frames", keepdims=1)
    ru = s.n("Gather", [total, c("m_ru", [languages.index("ru")])], "m_total_ru", axis=2)
    # what the user said: the first slot stands for "nothing named"
    share = lambda slots, out: s.n("ReduceSum", [s.n("Gather", ["language_vector", c(out + "_slots", slots)], out + "_0", axis=1), "i1"], out, keepdims=0)
    known = s.n("LessOrEqual", [share([0] + [slot(n) for n in LANGUAGES if n not in languages], "m_unknown"), zero], "m_known")
    named_ru = s.n("And", [known, s.n("Greater", [share([slot("ru")], "m_share_ru"), zero], "m_has_ru")], "m_named_ru")
    named = s.n("Add", [s.n("Gather", ["language_vector", c("m_slots", [slot(n) for n in languages])], "m_named_0", axis=1),
                        c("m_english", [[float(n == "en") for n in languages]], F32)], "m_named")
    stranger = s.n("LessOrEqual", [named, zero], "m_not_named")
    margin = s.n("Where", [stranger, c("m_stranger_margin", STRANGER_MARGIN, F32), c("m_margin", NAMED_MARGIN, F32)], "m_named_margins")
    margin = s.n("Where", [s.n("Reshape", [named_ru, c("m_shape", [1, 1])], "m_named_ru_2"), margin, c("m_open_margin", OPEN_MARGIN, F32)], "m_margins")
    # the language of the step before
    was_ru, was_other = s.n("Relu", ["heard_russian"], "m_was_ru"), s.n("Relu", [s.n("Neg", ["heard_russian"], "m_was_not")], "m_was_other")
    stay = s.n("Where", [named_ru, c("m_named_memory", NAMED_MEMORY, F32), c("m_open_memory", OPEN_MEMORY, F32)], "m_stay_ru")
    leave = s.n("Where", [named_ru, zero, c("m_other_memory", OTHER_MEMORY, F32)], "m_stay_other")
    start = s.n("Sub", [s.n("Mul", [was_ru, stay], "m_start_ru"), s.n("Mul", [was_other, leave], "m_start_other")], "m_head_start")
    others = s.n("Sub", [total, s.n("Mul", [s.n("Add", [margin, start], "m_needed"), frames], "m_ahead")], "m_others_0")
    others = s.n("Gather", [others, c("m_other_languages", [k for k, n in enumerate(languages) if n != "ru"])], "m_others", axis=2)
    other = s.n("ReduceMax", [others], "m_score_other", axes=[2], keepdims=1)
    # nobody speaks in the window: as before, and at the beginning the branch of the language the user named
    heard = s.n("Reshape", [s.n("Greater", [frames, zero], "m_heard_0"), "i1"], "m_heard")
    before = s.n("Greater", [s.n("Add", ["heard_russian", s.n("Mul", [s.n("Cast", [named_ru], "m_named_ru_f", to=TP.FLOAT), c("m_half", 0.5, F32)], "m_wait_0")], "m_wait_1"), zero], "m_wait_ru")
    s.n("Or", [s.n("And", [heard, s.n("Reshape", [s.n("Greater", [other, ru], "m_other_0"), "i1"], "m_other")], "m_rest_heard"),
               s.n("Not", [s.n("Or", [heard, before], "m_silent_ru")], "m_rest_silent")], "m_rest")


def build_alloy(source, target, codes, table, language=None):
    b = Builder(source, "p_", codes, table)
    s, c = b.main, b.const
    old = next(n for n in b.model.graph.node if n.op_type == "If")
    inputs = [info("audio_signal", [1, 192, "M"]), info("length", [1], TP.INT64)] + b.layer_caches("", range(FORK)) + b.layer_caches("top_", range(FORK, 24)) + [b.cache("cache_x", WIDTH)]
    ru = GigaBranch.cache_widths()
    inputs += [b.cache(f"ru_cache_{k}", width) for k, width in ru.items()]
    b.frame_offsets(s)
    new_x = b.layers(s, b.subsampling(s, b.normalized(s, "audio_signal")), range(FORK), "")
    s.n("Identity", [new_x], "new_x")
    tap = s.n("Concat", ["cache_x", "new_x"], "p_" + TAP, axis=1)                        # the fork layer of the whole window: language id, top layers
    # the language id sees the last 5 s and the new frames, as long as the cached context may be
    recent = s.n("Slice", [tap, s.n("Max", [s.n("Sub", ["Tc", c("cold", [COLD])], "recent_0"), "i0"], "recent_from"), "big", "i1"], "recent")
    c("language_vector", [[1.0] + [0.0] * len(LANGUAGES)], F32)
    inputs.append(info("language_vector", [1, len(LANGUAGES) + 1]))
    c("heard_russian", [0.0], F32)
    inputs.append(info("heard_russian", [1]))
    language_choice(b, s, recent, language)
    # A branch continues from its own cache, or starts 5 s back in the window when the last step took the other one
    def first_frame(sc, g, cache):
        sc.n("Slice", [sc.n("Shape", [cache], g + "own_shape"), "i1", "i2", "ax0"], g + "own")
        cold = sc.n("Where", [sc.n("Equal", [g + "own", "i0"], g + "is_cold"), sc.n("Min", ["Tc", "cold"], g + "cold_1"), "i0"], g + "cold")
        return sc.n("Sub", ["Tc", cold], g + "from")

    # Parakeet top
    t = Scope(b)
    first_frame(t, "top_", f"top_cache_k{FORK}")
    x = b.layers(t, t.n("Slice", [tap, "top_from", "big", "i1"], "top_x"), range(FORK, 24), "top_", "__then")
    t.n("Concat", [c("z2", [0, 0]), "top_from", c("z3", [0, 0, 0])], "top_pad", axis=0)
    x = t.n("Pad", [t.n("Transpose", [x], "top_ct", perm=[0, 2, 1]), "top_pad"], "top_whole")
    x = t.n("Resize", [x, "", c("m_scales", [1.0, 1.0, 2.0], F32)], "top_rep", mode="nearest", nearest_mode="floor", coordinate_transformation_mode="asymmetric")
    t.n("Pad", [x, c("m_padP", [0, 0, 0, 0, 1, 0])], "outputs__then", mode="constant")
    t.n("Mul", [t.n("Add", ["top_from", "top_Tq"], "top_total"), "i2"], "encoded_lengths__then")
    groups = [f"top_new_{k}{l}" for l in range(FORK, 24) for k in "kvg"]
    # GigaAM branch: its own cache; it leaves no activations of the Parakeet top behind, and the other way round
    other = Scope(b)
    first_frame(other, "ru_", "ru_cache_k0_00")
    GigaBranch(b, other).build()
    for n in groups:
        other.n("Identity", [c("none_1024", np.zeros((1, 0, WIDTH)), F32)], n + "__else")
    ru_new = [f"ru_new_{k}" for k in ru]
    for k, width in ru.items():
        t.n("Identity", [c(f"none_{width}", np.zeros((1, 0, width)), F32)], f"ru_new_{k}__then")
    order = ["outputs", "encoded_lengths"] + groups + ru_new
    typed = lambda n, suffix: info(n + suffix, None, TP.INT64 if n == "encoded_lengths" else TP.FLOAT)
    then = h.make_graph(t.nodes, "parakeet_top", [], [typed(n, "__then") for n in order])
    els = h.make_graph(other.nodes, "gigaam", [], [typed(n, "__else") for n in order])
    s.nodes.append(h.make_node("If", ["m_rest"], order, name="m_if", then_branch=then, else_branch=els))
    outputs = [info("outputs", [1, WIDTH + 1, "T"]), info("encoded_lengths", [1], TP.INT64)] + [info(f"new_{k}{l:02}", [1, "Tq", WIDTH]) for l in range(FORK) for k in "kvg"]
    outputs += [info("new_x", [1, "Tq", WIDTH])] + [info(n, [1, "top_Tq", WIDTH]) for n in groups]
    outputs += [info(f"ru_new_{k}", [1, "ru_Tq", width]) for k, width in ru.items()]
    b.save("alloy_encoder", inputs, outputs, target)


def add_log_mel(source, target):
    """nemo128.onnx with a second feature output, log_mel: the same frames before the per-window normalisation"""
    m = onnx.load(source)
    g = m.graph
    if any(o.name == "log_mel" for o in g.output):
        shutil.copy2(source, target)
        return
    raw = next(n.output[0] for n in g.node if n.op_type == "Transpose" and any(p.op_type == "Log" and n.input[0] in p.output for p in g.node))
    joined = next((n for n in g.node if n.output[0] == g.output[0].name and n.op_type == "Concat"), None)       # alloy: 64 more channels, never normalised
    g.node.append(h.make_node("Concat", [raw, joined.input[1]], ["log_mel"], axis=1) if joined else h.make_node("Identity", [raw], ["log_mel"]))
    g.output.append(info("log_mel", [1, 192 if joined else 128, "T"]))
    onnx.checker.check_model(m)
    onnx.save(m, target)


def int8_joint(source, target):
    """decoder_joint-model.onnx whose 4-bit matrices multiply 8-bit activations (accuracy_level 4) like the encoder's: 1.7x less CPU
    time per run, the logits differ by 1e-3 of their size"""
    m = onnx.load(source)

    def visit(g):
        for n in g.node:
            for x in n.attribute:
                if x.type == onnx.AttributeProto.GRAPH:
                    visit(x.g)
            if n.op_type == "MatMulNBits" and not any(x.name == "accuracy_level" for x in n.attribute):
                n.attribute.append(h.make_attribute("accuracy_level", 4))
    visit(m.graph)
    onnx.save(m, target)


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("source"), a.add_argument("target"), a.add_argument("--codes"), a.add_argument("--table", type=int, default=320)
    a.add_argument("--context", type=int, default=250, help="cached left context the recognizer keeps, in 80 ms frames (config.json: cached_left_frames)")
    a.add_argument("--weights", default="Parakeet Ultra", help="hybrid: the fine-tune of Parakeet the source holds (swap_parakeet.py), for config.json")
    a.add_argument("--language", help="hybrid, required: the language classifier of fit_fork_language.py")
    o = a.parse_args()
    if os.path.abspath(o.source) == os.path.abspath(o.target):
        sys.exit("the target folder must not be the source folder")
    source = os.path.join(o.source, "encoder-model.onnx")
    head = onnx.load(source, load_external_data=False)
    alloy = any(n.op_type == "If" and n.name == "m_if" for n in head.graph.node)
    if alloy and not o.language:
        sys.exit("the hybrid needs --language (fit_fork_language.py)")
    os.makedirs(o.target, exist_ok=True)
    encoder = os.path.join(o.target, "encoder-model.onnx")
    build_alloy(source, encoder, o.codes, o.table, o.language) if alloy else build_parakeet(source, encoder, o.codes, o.table)
    add_log_mel(os.path.join(o.source, "nemo128.onnx"), os.path.join(o.target, "nemo128.onnx"))
    int8_joint(os.path.join(o.source, "decoder_joint-model.onnx"), os.path.join(o.target, "decoder_joint-model.onnx"))
    with open(os.path.join(o.source, "config.json"), encoding="utf-8") as f:
        config = json.load(f)
    config["cached_left_frames"] = o.context
    if alloy:
        config["language"] = {"slots": len(LANGUAGES) + 1, "auto": 0, "languages": LANGUAGES}
        config["source"] = {
            "trunk": f"{o.weights} layers 0..{FORK - 1} (INT4)",
            "upper": f"GigaAM-v4 and its e2e RNN-T head (punctuation, capitals, digits) for Russian, or {o.weights} layers {FORK}..23 and its TDT head (INT4)"
                     " for every other language, English included",
            "language id": f"LDA on the frames of Parakeet layer {FORK - 1}: Russian against the languages the user named, or against all"}
        config["fresh_context_after_pause"] = 1         # GigaAM learned from single sentences: behind a finished one it misses the next
    with open(os.path.join(o.target, "config.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump(config, f, indent=2, ensure_ascii=False)
    for f in os.listdir(o.source):
        if not f.startswith("encoder-model.onnx") and os.path.isfile(os.path.join(o.source, f)) and not os.path.exists(os.path.join(o.target, f)):
            shutil.copy2(os.path.join(o.source, f), o.target)


if __name__ == "__main__":
    main()
