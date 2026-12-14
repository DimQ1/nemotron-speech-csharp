"""Builds the ONNX files of a G-anchored hybrid (Parakeet trunk -> ridge adapter -> GigaAM upper stack) in the layout the
ParakeetTdtRecognizer expects: nemo128.onnx (preprocessor), encoder-model.onnx, decoder_joint-model.onnx, vocab.txt, config.json.

Pieces (everything is closed-form or copied; nothing is trained):
  preprocessor  = Parakeet's 128-mel (per-feature normalised) ++ GigaAM's 64 HTK log-mel (center=True so both have N/160+1 frames) -> [1,192,T]
  encoder       = Parakeet layers 0..L  ->  ridge adapter (Conv k=3 over time, edge padding)  ->  blended with GigaAM stage-1 layer l
                  by a language gate (LDA on the Parakeet frames, mean over the window)  ->  GigaAM layers l+1.. + stage 2 + both heads' enc
                  projections; the raw head's projection is the output (80 ms trunk, 40 ms output)
  decoder_joint = GigaAM RNN-T prediction net + joint wrapped as a TDT-style graph (duration logits: 1 = advance when the token is blank)
"""
from __future__ import annotations

import json
import os

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
from onnx import compose
from onnx.external_data_helper import load_external_data_for_model

P_TAP = "/layers.{L}/norm_out/LayerNormalization_output_0"
G_TAP = "/encoders.1/layers.{l}/norm/Mul_2_output_0"


def _consts(graph, **kw):
    for k, v in kw.items():
        graph.initializer.append(numpy_helper.from_array(np.asarray(v), k))


def _referenced_names(nodes):
    """Every tensor name a node list reads (subgraph bodies included)."""
    out = set()
    def walk(ns):
        for n in ns:
            out.update(n.input)
            for a in n.attribute:
                if a.type == onnx.AttributeProto.GRAPH:
                    out.update(i.name for i in a.g.initializer)
                    walk(a.g.node)
                elif a.type == onnx.AttributeProto.GRAPHS:
                    for g in a.graphs:
                        walk(g.node)
    walk(nodes)
    return out


def _load_external(model: onnx.ModelProto, base_dir: str):
    """Reads the external initializers of a (pruned) model into memory. onnx's own loader refuses a data file that has several hard
    links (the activation-tap copies of the weights are hard-linked), so the bytes are read by offset/length here."""
    handles = {}
    for t in model.graph.initializer:
        if t.data_location != onnx.TensorProto.EXTERNAL:
            continue
        info = {e.key: e.value for e in t.external_data}
        path = os.path.join(base_dir, info["location"])
        f = handles.get(path) or handles.setdefault(path, open(path, "rb"))
        f.seek(int(info.get("offset", 0)))
        length = int(info["length"]) if "length" in info else None
        t.raw_data = f.read(length) if length is not None else f.read()
        del t.external_data[:]
        t.data_location = onnx.TensorProto.DEFAULT
    for f in handles.values():
        f.close()


def prune_to(model: onnx.ModelProto, target: str) -> onnx.ModelProto:
    """Keeps only the nodes the tensor `target` depends on (and the initializers they read)."""
    g = model.graph
    producer = {o: n for n in g.node for o in n.output}
    need, stack, keep = set(), [target], set()
    while stack:
        t = stack.pop()
        if t in need:
            continue
        need.add(t)
        n = producer.get(t)
        if n is None:
            continue
        keep.add(id(n))
        for i in _referenced_names([n]):
            stack.append(i)
    nodes = [n for n in g.node if id(n) in keep]
    inits = [i for i in g.initializer if i.name in need]
    del g.node[:]
    g.node.extend(nodes)
    del g.initializer[:]
    g.initializer.extend(inits)
    del g.output[:]
    g.output.append(helper.make_tensor_value_info(target, TensorProto.FLOAT, None))
    del g.value_info[:]
    return model


def build_preprocessor(p_nemo: str, g_featurizer, dst: str):
    """g_featurizer = torchaudio MelSpectrogram of GigaAM (window + mel filter bank are copied from it)."""
    pm = onnx.load(p_nemo)
    g = pm.graph
    # rename Parakeet's feature output
    for n in g.node:
        for i, o in enumerate(n.output):
            if o == "features":
                n.output[i] = "p_features"
    del g.output[:]
    win = g_featurizer.spectrogram.window.numpy().astype(np.float32)           # periodic hann 320
    fb = g_featurizer.mel_scale.fb.numpy().astype(np.float32)                   # [161, 64]
    _consts(g, g_win=win, g_fb=fb, g_flen=np.array(320, dtype=np.int64), g_step=np.array(160, dtype=np.int64),
            g_pads=np.array([0, 0, 160, 0, 0, 160], dtype=np.int64), g_lo=np.array(1e-9, dtype=np.float32), g_hi=np.array(1e9, dtype=np.float32),
            g_ax1=np.array([1], dtype=np.int64))
    N = helper.make_node
    nodes = [
        N("Unsqueeze", ["waveforms", "g_ax1"], ["g_sig_ncl"], name="g_unsq"),                    # [1,1,N]
        N("Pad", ["g_sig_ncl", "g_pads"], ["g_padded_ncl"], mode="reflect", name="g_pad"),       # centre=True reflect pad
        N("Transpose", ["g_padded_ncl"], ["g_padded"], perm=[0, 2, 1], name="g_tr1"),           # [1,N+320,1]
        N("STFT", ["g_padded", "g_step", "g_win", "g_flen"], ["g_stft"], name="g_stft"),         # [1,T,161,2]
        N("ReduceSumSquare", ["g_stft"], ["g_pow"], axes=[-1], keepdims=0, name="g_pow"),      # [1,T,161]
        N("MatMul", ["g_pow", "g_fb"], ["g_mel"], name="g_mel"),                                 # [1,T,64]
        N("Clip", ["g_mel", "g_lo", "g_hi"], ["g_melc"], name="g_clip"),
        N("Log", ["g_melc"], ["g_logmel"], name="g_log"),
        N("Transpose", ["g_logmel"], ["g_features"], perm=[0, 2, 1], name="g_tr2"),             # [1,64,T]
        N("Concat", ["p_features", "g_features"], ["features"], axis=1, name="g_concat"),
    ]
    g.node.extend(nodes)
    g.output.append(helper.make_tensor_value_info("features", TensorProto.FLOAT, ["batch_size", 192, "T"]))
    g.output.append(helper.make_tensor_value_info("features_lens", TensorProto.INT64, ["batch_size"]))
    onnx.save(pm, dst)


HEAD_INDEX = {"e2e": 0, "raw": 1}      # order of the heads in the ONNX export (`onnx_fc: [e2e, raw]`)


def build_encoder(p_enc: str, g_enc: str, fit: dict, dst_dir: str, gate_scale: float | None = None, force_gate: float | None = None, head: str = "raw"):
    """fit: A [1024, 3*1024] (ridge, stack order x[t-1],x[t],x[t+1]), b [1024], w [1024], c, k, L, l."""
    fit = dict(fit)
    if force_gate is not None:                      # diagnostic variants: 1 = GigaAM only, 0 = Parakeet trunk + adapter only
        fit["w"] = np.zeros(1024, np.float32)
        fit["c"] = np.float32(30.0 if force_gate >= 0.5 else -30.0)
        fit["k"] = np.float32(1.0)
        gate_scale = None
    L, l = int(fit["L"]), int(fit["l"])
    p_tap, g_tap = "p_" + P_TAP.format(L=L), "g_" + G_TAP.format(l=l)
    pm = onnx.load(p_enc, load_external_data=False)
    pm = compose.add_prefix(pm, "p_")
    pm = prune_to(pm, p_tap)
    _load_external(pm, os.path.dirname(p_enc))
    gm = onnx.load(g_enc)
    gm = compose.add_prefix(gm, "g_")
    if max(o.version for o in pm.opset_import if o.domain == "") != max(o.version for o in gm.opset_import if o.domain == ""):
        print("warning: opset mismatch", [(o.domain, o.version) for o in pm.opset_import], [(o.domain, o.version) for o in gm.opset_import])

    graph = helper.make_graph([], "alloy_encoder", [], [])
    graph.node.extend(pm.graph.node)
    graph.initializer.extend(pm.graph.initializer)
    graph.node.extend(gm.graph.node)
    graph.initializer.extend(gm.graph.initializer)

    # Adapter weights: Conv1d kernel 3 over time, W3[o, i, k] = A[o, k*1024 + i]
    A = np.asarray(fit["A"], dtype=np.float32)
    W3 = np.ascontiguousarray(A.reshape(1024, 3, 1024).transpose(0, 2, 1))
    k = float(fit["k"]) if gate_scale is None else float(gate_scale)
    _consts(graph, h_w3=W3, h_b=np.asarray(fit["b"], np.float32), h_gw=np.asarray(fit["w"], np.float32).reshape(1024, 1),
            h_gc=np.asarray(fit["c"], np.float32), h_gk=np.asarray(k, np.float32), h_one=np.asarray(1.0, np.float32),
            h_s0=np.array([0], np.int64), h_s64=np.array([128], np.int64), h_e192=np.array([192], np.int64), h_ax1=np.array([1], np.int64),
            h_ax2=np.array([2], np.int64), h_pad1=np.array([0, 0, 1, 0, 0, 1], np.int64), h_pad3=np.array([0, 0, 0, 0, 0, 3], np.int64),
            h_zero=np.array([0], np.int64), h_idx1=np.array(HEAD_INDEX[head], np.int64), h_idx2=np.array(2, np.int64))
    N = helper.make_node
    nodes = [
        N("Slice", ["audio_signal", "h_s0", "h_s64", "h_ax1"], ["p_audio_signal"], name="h_slice_p"),
        N("Slice", ["audio_signal", "h_s64", "h_e192", "h_ax1"], ["g_audio_signal"], name="h_slice_g"),
        N("Identity", ["length"], ["p_length"], name="h_len_p"),
        N("Identity", ["length"], ["g_length"], name="h_len_g"),
    ]
    graph.node.extend(nodes)
    glue = [
        # adapter: [1,Tp,1024] -> [1,1024,Tp] -> edge pad -> conv k=3 -> [1,1024,Tp]
        N("Transpose", [p_tap], ["h_p_ct"], perm=[0, 2, 1], name="h_tr_p"),
        N("Pad", ["h_p_ct", "h_pad1"], ["h_p_pad"], mode="edge", name="h_pad_p"),
        N("Conv", ["h_p_pad", "h_w3", "h_b"], ["h_ap"], kernel_shape=[3], name="h_conv"),
        # align to the GigaAM trunk length (edge replicate, then cut)
        N("Transpose", [g_tap], ["h_g_ct"], perm=[0, 2, 1], name="h_tr_g"),
        N("Shape", ["h_g_ct"], ["h_gshape"], name="h_shape_g"),
        N("Gather", ["h_gshape", "h_idx2"], ["h_gdim"], axis=0, name="h_gather_len"),
        N("Pad", ["h_ap", "h_pad3"], ["h_ap_pad"], mode="edge", name="h_pad_ap"),
        N("Unsqueeze", ["h_gdim", "h_zero"], ["h_gdim1"], name="h_unsq_len"),
        N("Slice", ["h_ap_pad", "h_zero", "h_gdim1", "h_ax2"], ["h_ap_al"], name="h_slice_al"),
        # language gate on the Parakeet frames: mean over time of (w.x + c)
        N("MatMul", [p_tap, "h_gw"], ["h_sc"], name="h_gate_mm"),                         # [1,Tp,1]
        N("Add", ["h_sc", "h_gc"], ["h_sc2"], name="h_gate_add"),
        N("ReduceMean", ["h_sc2"], ["h_scm"], axes=[1], keepdims=1, name="h_gate_mean"),   # [1,1,1]
        N("Mul", ["h_scm", "h_gk"], ["h_scz"], name="h_gate_k"),
        N("Sigmoid", ["h_scz"], ["h_gate"], name="h_gate_sig"),                            # weight of GigaAM's own features
        # mix = ap + gate * (g - ap)   in [1,1024,T]
        N("Sub", ["h_g_ct", "h_ap_al"], ["h_diff"], name="h_mix_sub"),
        N("Mul", ["h_diff", "h_gate"], ["h_gdiff"], name="h_mix_mul"),
        N("Add", ["h_ap_al", "h_gdiff"], ["h_mix_ct"], name="h_mix_add"),
        N("Transpose", ["h_mix_ct"], ["h_mix"], perm=[0, 2, 1], name="h_mix_tr"),
    ]
    graph.node.extend(glue)
    # every consumer of GigaAM's stage-1 layer-l output now reads the mix (the mix itself reads the original tensor)
    for n in graph.node:
        if n.name.startswith("h_"):
            continue
        for i, name in enumerate(n.input):
            if name == g_tap:
                n.input[i] = "h_mix"
    tail = [
        N("Gather", ["g_head_outputs", "h_idx1"], ["h_raw"], axis=0, name="h_head_raw"),    # [1,T,320], the chosen head's enc projection
        N("Transpose", ["h_raw"], ["outputs"], perm=[0, 2, 1], name="h_out_tr"),            # [1,320,T]
        N("Identity", ["g_encoded_len"], ["encoded_lengths"], name="h_out_len"),
    ]
    graph.node.extend(tail)
    graph.input.append(helper.make_tensor_value_info("audio_signal", TensorProto.FLOAT, ["batch_size", 192, "seq_len"]))
    graph.input.append(helper.make_tensor_value_info("length", TensorProto.INT64, ["batch_size"]))
    graph.output.append(helper.make_tensor_value_info("outputs", TensorProto.FLOAT, ["batch_size", 320, "frames"]))
    graph.output.append(helper.make_tensor_value_info("encoded_lengths", TensorProto.INT64, ["batch_size"]))
    # the g_ graph's own inputs/outputs are produced by the glue now; its value_info is dropped to avoid stale shapes
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", max(o.version for o in gm.opset_import if o.domain == ""))])
    model.ir_version = max(pm.ir_version, gm.ir_version)
    os.makedirs(dst_dir, exist_ok=True)
    onnx.save_model(model, os.path.join(dst_dir, "encoder-model.onnx"), save_as_external_data=True, all_tensors_to_one_file=True,
                    location="encoder-model.onnx.data", size_threshold=1024)


def build_decoder_joint(head, blank_id: int, dst: str, n_dur: int = 2):
    """TDT-style shim of an RNN-T head. States keep the recognizer's [2,1,640] shape (the single LSTM layer uses the first 320)."""
    import torch
    from torch import nn

    class Shim(nn.Module):
        def __init__(self):
            super().__init__()
            self.embed, self.lstm, self.pred, self.out = head.decoder.embed, head.decoder.lstm, head.joint.pred, head.joint.joint_net[1]

        def forward(self, encoder_outputs, targets, target_length, input_states_1, input_states_2):
            hd = self.lstm.hidden_size
            e = self.embed(targets.long())                                              # [1,1,320]
            e = torch.where((targets == blank_id)[..., None], torch.zeros_like(e), e)
            h0, c0 = input_states_1[:1, :, :hd].contiguous(), input_states_2[:1, :, :hd].contiguous()
            g, (h1, c1) = self.lstm(e.transpose(0, 1), (h0, c0))                        # g [1,1,320]
            pred = self.pred(g.transpose(0, 1))                                          # [1,1,320]
            enc = encoder_outputs.transpose(1, 2)                                        # [1,1,320] (already the joint's enc projection)
            logits = self.out(torch.relu(enc + pred))                                    # [1,1,1025]
            is_blank = (logits.argmax(-1) == blank_id).float()[..., None]               # [1,1,1]
            dur = torch.cat([1 - is_blank, is_blank] + [torch.full_like(is_blank, -1e4)] * (n_dur - 2), -1)
            outputs = torch.cat([logits, dur], -1)[:, None]                              # [1,1,1,1025+n_dur]
            pad = torch.zeros(2, 1, 640 - hd)
            h_out = torch.cat([torch.cat([h1, pad[:1]], -1), torch.zeros(1, 1, 640)], 0)
            c_out = torch.cat([torch.cat([c1, pad[:1]], -1), torch.zeros(1, 1, 640)], 0)
            return outputs, target_length, h_out, c_out

    m = Shim().eval()
    args = (torch.zeros(1, 320, 1), torch.zeros(1, 1, dtype=torch.int32), torch.ones(1, dtype=torch.int32), torch.zeros(2, 1, 640), torch.zeros(2, 1, 640))
    torch.onnx.export(m, args, dst, input_names=["encoder_outputs", "targets", "target_length", "input_states_1", "input_states_2"],
                      output_names=["outputs", "prednet_lengths", "output_states_1", "output_states_2"], opset_version=17, dynamo=False)


def write_vocab(sp_model: str, dst: str):
    import sentencepiece as spm
    sp = spm.SentencePieceProcessor(model_file=sp_model)
    n = sp.get_piece_size()
    lines = [f"{sp.id_to_piece(i)} {i}" for i in range(n)]
    lines.append(f"<blk> {n}")
    with open(dst, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    return n + 1
