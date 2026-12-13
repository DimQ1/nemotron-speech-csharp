"""Multilingual hybrid "alloy-pgm" (phase 2, variant A): the phase-1 hybrid (Parakeet layers 0..19 -> ridge adapter -> GigaAM upper stack; ru + en) PLUS the Parakeet's own
top (layers 20..23 + its TDT head) for every other language, selected by a closed-form language id (LDA on the Parakeet layer-19 frames, mean over the window).

Everything is assembled from existing weights; nothing is trained.  One encoder per window: an ONNX `If` runs EITHER the GigaAM branch (en, ru) OR the Parakeet top (other languages).

Interface (so that ParakeetTdtRecognizer loads it unchanged, only config.json geometry):
  encoder out  [1, 1025, T40]  channels 0..1023 = the branch's frame (GigaAM: its 320-d joint input, zero padded; Parakeet: the 1024-d encoder output, each 80 ms frame repeated twice),
                                channel 1024 = branch flag (1 = GigaAM, 0 = Parakeet)
  decoder_joint: reads the flag and runs EITHER GigaAM's prediction net + joint OR Parakeet's decoder_joint (ONNX `If`); one merged vocabulary (Parakeet ids 0..8192 with <blk> 8192, GigaAM
  tokens 8193..9216, GigaAM's blank shares id 8192); durations are in 40 ms units (Parakeet's d becomes 2d).
"""
from __future__ import annotations

import os

import numpy as np
import onnx
from onnx import TensorProto, compose, helper, numpy_helper

from .hybrid_build import P_TAP, _consts, _load_external, _referenced_names

N = helper.make_node
NEG = -1.0e4


def _producers(nodes):
    return {o: n for n in nodes for o in n.output if o}


def toposort(nodes):
    """stable topological order (ORT wants subgraph bodies ordered); inputs nobody in the list produces are outer-scope values"""
    prod = {}
    for k, n in enumerate(nodes):
        for o in n.output:
            if o:
                prod[o] = k
    state, order = [0] * len(nodes), []
    import sys
    sys.setrecursionlimit(max(10000, len(nodes) * 4))
    def visit(k):
        stack = [(k, iter(_referenced_names([nodes[k]])))]
        state[k] = 1
        while stack:
            cur, it = stack[-1]
            for i in it:
                j = prod.get(i)
                if j is not None and state[j] == 0:
                    state[j] = 1
                    stack.append((j, iter(_referenced_names([nodes[j]]))))
                    break
            else:
                state[cur] = 2
                order.append(nodes[cur])
                stack.pop()
    for k in range(len(nodes)):
        if state[k] == 0:
            visit(k)
    return order


def descendants(nodes, seeds):
    """names of tensors that depend on any of `seeds`, and the ids of the nodes that compute them"""
    dep = set(seeds)
    ids = set()
    for n in nodes:                                  # nodes are in topological order
        if any(i in dep for i in _referenced_names([n])):
            ids.add(id(n))
            dep.update(o for o in n.output if o)
    return dep, ids


def ancestors(nodes, targets):
    prod = _producers(nodes)
    need, ids, stack = set(), set(), list(targets)
    while stack:
        t = stack.pop()
        if t in need:
            continue
        need.add(t)
        n = prod.get(t)
        if n is None:
            continue
        ids.add(id(n))
        stack.extend(_referenced_names([n]))
    return need, ids


def append_parakeet_top(host: onnx.ModelProto, p_enc: str, tap_layer: int = 19):
    """Adds the nodes of the Parakeet encoder that depend on the layer-`tap_layer` tap (the same tensor the host already computes) to the host graph, with the p_ prefix.
    Returns the name of the Parakeet encoder output tensor ([1,1024,T80]) and of its lengths."""
    um = onnx.load(p_enc, load_external_data=False)
    um = compose.add_prefix(um, "p_")
    tap = "p_" + P_TAP.format(L=tap_layer)
    un = list(um.graph.node)
    dep, ids = descendants(un, [tap])
    have = {o for n in host.graph.node for o in n.output} | {i.name for i in host.graph.initializer} | {i.name for i in host.graph.input}
    # tensors the descendants read that the host does not have: pull in their (non-descendant) ancestors
    prod = _producers(un)
    uinit = {i.name: i for i in um.graph.initializer}
    want_nodes, want_inits = [n for n in un if id(n) in ids], set()
    extra = []
    seen = set(o for n in want_nodes for o in n.output)
    stack = [i for n in want_nodes for i in _referenced_names([n]) if i not in seen] + ["p_encoded_lengths"]
    done = set()
    while stack:
        t = stack.pop()
        if t in done or t in dep:
            continue
        done.add(t)
        if t in have:
            continue
        if t in uinit:
            want_inits.add(t)
            continue
        n = prod.get(t)
        if n is None or id(n) in {id(x) for x in extra}:
            continue
        extra.append(n)
        stack.extend(_referenced_names([n]))
    order = {id(n): k for k, n in enumerate(un)}
    new_nodes = sorted(extra + want_nodes, key=lambda n: order[id(n)])
    for n in new_nodes:
        want_inits.update(i for i in _referenced_names([n]) if i in uinit)
    sub = onnx.ModelProto()
    sub.CopyFrom(um)
    del sub.graph.node[:]
    sub.graph.node.extend(new_nodes)
    keep = [uinit[k] for k in want_inits if k not in have]
    del sub.graph.initializer[:]
    sub.graph.initializer.extend(keep)
    _load_external(sub, os.path.dirname(p_enc))
    host.graph.node.extend(sub.graph.node)
    host.graph.initializer.extend(sub.graph.initializer)
    outs = {o.name for o in um.graph.output}
    return sorted(outs)


def build_encoder_multi(pg_dir: str, p_enc: str, langid: dict, dst_dir: str):
    """pg_dir = fp32 folder of the phase-1 hybrid (encoder-model.onnx with the P trunk pruned at layer 19 and the G part).
    langid: W [1024, 3], b [3] (classes: en, ru, rest)."""
    host = onnx.load(os.path.join(pg_dir, "encoder-model.onnx"))
    g = host.graph
    outs = append_parakeet_top(host, p_enc)
    p_out = "p_outputs"
    p_len = "p_encoded_lengths"
    assert p_out in outs, outs
    # the phase-1 glue ends in `outputs` / `encoded_lengths`: rename them, they are the GigaAM branch result
    for n in g.node:
        for i, o in enumerate(n.output):
            if o == "outputs":
                n.output[i] = "m_g_raw"
            elif o == "encoded_lengths":
                n.output[i] = "m_g_len"
    del g.output[:]
    tap = "p_" + P_TAP.format(L=19)
    _consts(g, m_lw=np.asarray(langid["W"], np.float32).reshape(1024, -1), m_lb=np.asarray(langid["b"], np.float32).reshape(1, 1, -1),
            m_two=np.array(2, np.int64), m_shape1=np.array([1], np.int64), m_scales=np.array([1.0, 1.0, 2.0], np.float32),
            m_padP=np.array([0, 0, 0, 0, 1, 0], np.int64), m_padG=np.array([0, 0, 0, 0, 705, 0], np.int64),
            m_flag=np.concatenate([np.zeros(1024), np.ones(1)]).astype(np.float32).reshape(1, 1025, 1), m_two_i=np.array(2, np.int64))
    nodes = [
        N("MatMul", [tap, "m_lw"], ["m_sc0"], name="m_lang_mm"),                         # [1,T,K]
        N("Add", ["m_sc0", "m_lb"], ["m_sc1"], name="m_lang_add"),
        N("ReduceMean", ["m_sc1"], ["m_sc2"], axes=[1], keepdims=1, name="m_lang_mean"),     # [1,1,K]
        N("ArgMax", ["m_sc2"], ["m_cls"], axis=2, keepdims=0, name="m_lang_argmax"),        # [1,1]
        N("Equal", ["m_cls", "m_two"], ["m_rest2"], name="m_lang_eq"),                       # [1,1] bool: class 2 = every other language
        N("Reshape", ["m_rest2", "m_shape1"], ["m_rest"], name="m_lang_rs"),                # [1]
        # Parakeet branch: [1,1024,T80] -> repeat each frame -> [1,1024,2*T80] -> + flag channel 0
        N("Resize", [p_out, "", "m_scales"], ["m_p_rep"], mode="nearest", nearest_mode="floor", coordinate_transformation_mode="asymmetric", name="m_p_resize"),
        N("Pad", ["m_p_rep", "m_padP"], ["m_p_branch"], mode="constant", name="m_p_pad"),
        N("Mul", [p_len, "m_two_i"], ["m_p_len"], name="m_p_len2"),
        # GigaAM branch: [1,320,T40] -> zero pad to 1024 -> + flag channel 1
        N("Pad", ["m_g_raw", "m_padG"], ["m_g_pad"], mode="constant", name="m_g_pad"),
        N("Add", ["m_g_pad", "m_flag"], ["m_g_branch"], name="m_g_flag"),
        # flat merge (turned into an If by to_if)
        N("Where", ["m_rest", "m_p_branch", "m_g_branch"], ["outputs"], name="m_sel"),
        N("Where", ["m_rest", "m_p_len", "m_g_len"], ["encoded_lengths"], name="m_sel_len"),
    ]
    g.node.extend(nodes)
    g.output.append(helper.make_tensor_value_info("outputs", TensorProto.FLOAT, ["batch_size", 1025, "frames"]))
    g.output.append(helper.make_tensor_value_info("encoded_lengths", TensorProto.INT64, ["batch_size"]))
    del g.value_info[:]
    os.makedirs(dst_dir, exist_ok=True)
    onnx.save_model(host, os.path.join(dst_dir, "encoder-model.onnx"), save_as_external_data=True, all_tensors_to_one_file=True,
                    location="encoder-model.onnx.data", size_threshold=1024)


def to_if(model: onnx.ModelProto, cond: str, pairs: list[tuple[str, str, str]]):
    """Turns flat selections into ONE `If`.  pairs = [(result name, then tensor, else tensor)]: the flat model computes both branches; here every node that only the THEN
    (resp. ELSE) result needs is moved into the matching subgraph, the shared nodes stay outside.  Select nodes (Where) producing the results are removed."""
    g = model.graph
    nodes = list(g.node)
    sel = {n.output[0]: n for n in nodes if n.op_type == "Where" and n.output[0] in {p[0] for p in pairs}}
    base = [n for n in nodes if id(n) not in {id(x) for x in sel.values()}]
    thn, els = [p[1] for p in pairs], [p[2] for p in pairs]
    dt = {p[0]: (p[3] if len(p) > 3 else TensorProto.FLOAT) for p in pairs}
    _, ids_t = ancestors(base, thn)
    _, ids_e = ancestors(base, els)
    _, ids_c = ancestors(base, [cond])
    only_t = ids_t - ids_e - ids_c
    only_e = ids_e - ids_t - ids_c
    # the condition and everything it needs stay outside; shared nodes stay outside
    keep = [n for n in base if id(n) not in only_t and id(n) not in only_e]
    tn = [n for n in base if id(n) in only_t]
    en = [n for n in base if id(n) in only_e]
    def sub(name, body, outs):
        return helper.make_graph(body, name, [], [helper.make_tensor_value_info(o, dt[o.rsplit("__", 1)[0]], None) for o in outs])
    tn, en = toposort(tn), toposort(en)
    t_g = sub("then_branch", tn + [N("Identity", [p[1]], [f"{p[0]}__then"], name=f"{p[0]}__id_t") for p in pairs], [f"{p[0]}__then" for p in pairs])
    e_g = sub("else_branch", en + [N("Identity", [p[2]], [f"{p[0]}__else"], name=f"{p[0]}__id_e") for p in pairs], [f"{p[0]}__else" for p in pairs])
    if_node = N("If", [cond], [p[0] for p in pairs], name="m_if", then_branch=t_g, else_branch=e_g)
    del g.node[:]
    g.node.extend(toposort(keep) + [if_node])
    print(f"If: {len(tn)} nodes in then, {len(en)} in else, {len(keep)} outside")


P_VOCAB = 8193          # Parakeet ids 0..8192, <blk> = 8192
G_TOKENS = 1024         # GigaAM tokens; its blank (id 1024) shares the id 8192
VOCAB = P_VOCAB + G_TOKENS
N_DUR = 9


def _prefixed(path: str, prefix: str) -> onnx.ModelProto:
    return compose.add_prefix(onnx.load(path), prefix)


def build_decoder_multi(p_dec: str, g_dec: str, dst: str):
    """p_dec = Parakeet decoder_joint-model.onnx, g_dec = the phase-1 GigaAM shim decoder_joint-model.onnx (inputs [1,320,1] ...). Flat graph with Where merges, then to_if."""
    pm, gm = _prefixed(p_dec, "pd_"), _prefixed(g_dec, "gd_")
    g = helper.make_graph([], "alloy_decoder_joint", [], [])
    for m in (pm, gm):
        g.node.extend(m.graph.node)
        g.initializer.extend(m.graph.initializer)
    _consts(g, d_i1024=np.array(1024, np.int64), d_ax1=np.array([1], np.int64), d_s0=np.array([0], np.int64), d_s1024=np.array([1024], np.int64), d_s320=np.array([320], np.int64),
            d_half=np.array(0.5, np.float32), d_shape1=np.array([1], np.int64), d_pv=np.array(P_VOCAB, np.int32), d_blank=np.array(8192, np.int32), d_gblank=np.array(1024, np.int32),
            d_goff=np.array(P_VOCAB, np.int32), d_ax3=np.array([3], np.int64),
            d_fill_p=np.full((1, 1, 1, 8192), NEG, np.float32), d_fill_g=np.full((1, 1, 1, G_TOKENS), NEG, np.float32), d_neg1=np.full((1, 1, 1, 1), NEG, np.float32),
            d_fill_gd=np.full((1, 1, 1, N_DUR - 2), NEG, np.float32), d_cl0=np.array(0, np.int32), d_cl1=np.array(1024, np.int32))

    def sl(x, a, b, name, out):                   # slice on axis 3
        _consts(g, **{name + "_a": np.array([a], np.int64), name + "_b": np.array([b], np.int64)})
        return N("Slice", [x, name + "_a", name + "_b", "d_ax3"], [out], name=name)
    nodes = [
        N("Gather", ["encoder_outputs", "d_i1024"], ["d_flag3"], axis=1, name="d_flag"),            # [1,N]
        N("ReduceMean", ["d_flag3"], ["d_flag4"], keepdims=0, name="d_flag_mean"),                  # scalar
        N("Greater", ["d_flag4", "d_half"], ["d_is_g0"], name="d_gt_flag"),
        N("Reshape", ["d_is_g0", "d_shape1"], ["d_is_g"], name="d_is_g_rs"),
        N("Slice", ["encoder_outputs", "d_s0", "d_s1024", "d_ax1"], ["pd_encoder_outputs"], name="d_slice_p"),
        N("Slice", ["encoder_outputs", "d_s0", "d_s320", "d_ax1"], ["gd_encoder_outputs"], name="d_slice_g"),
        N("GreaterOrEqual", ["targets", "d_pv"], ["d_t_big"], name="d_t_big"),
        N("Where", ["d_t_big", "d_blank", "targets"], ["pd_targets"], name="d_t_p"),
        N("Equal", ["targets", "d_blank"], ["d_t_isblank"], name="d_t_isblank"),
        N("Sub", ["targets", "d_goff"], ["d_t_shift"], name="d_t_shift"),
        N("Where", ["d_t_isblank", "d_gblank", "d_t_shift"], ["d_t_g0"], name="d_t_g0"),
        N("Clip", ["d_t_g0", "d_cl0", "d_cl1"], ["gd_targets"], name="d_t_g_clip"),
        N("Identity", ["target_length"], ["pd_target_length"], name="d_tl_p"),
        N("Identity", ["target_length"], ["gd_target_length"], name="d_tl_g"),
        N("Identity", ["input_states_1"], ["pd_input_states_1"], name="d_s1_p"),
        N("Identity", ["input_states_2"], ["pd_input_states_2"], name="d_s2_p"),
        N("Identity", ["input_states_1"], ["gd_input_states_1"], name="d_s1_g"),
        N("Identity", ["input_states_2"], ["gd_input_states_2"], name="d_s2_g"),
        sl("pd_outputs", 0, P_VOCAB, "d_pl", "d_p_tok"),
        sl("pd_outputs", P_VOCAB, P_VOCAB + 1, "d_pd0", "d_p_d0"), sl("pd_outputs", P_VOCAB + 1, P_VOCAB + 2, "d_pd1", "d_p_d1"),
        sl("pd_outputs", P_VOCAB + 2, P_VOCAB + 3, "d_pd2", "d_p_d2"), sl("pd_outputs", P_VOCAB + 3, P_VOCAB + 4, "d_pd3", "d_p_d3"),
        sl("pd_outputs", P_VOCAB + 4, P_VOCAB + 5, "d_pd4", "d_p_d4"),
        N("Concat", ["d_p_tok", "d_fill_g", "d_p_d0", "d_neg1", "d_p_d1", "d_neg1", "d_p_d2", "d_neg1", "d_p_d3", "d_neg1", "d_p_d4"], ["m_vec_p"], axis=3, name="d_cat_p"),
        sl("gd_outputs", 0, G_TOKENS, "d_gt", "d_g_tok"), sl("gd_outputs", G_TOKENS, G_TOKENS + 1, "d_gb", "d_g_blank"), sl("gd_outputs", G_TOKENS + 1, G_TOKENS + 3, "d_gdur", "d_g_dur"),
        N("Concat", ["d_fill_p", "d_g_blank", "d_g_tok", "d_g_dur", "d_fill_gd"], ["m_vec_g"], axis=3, name="d_cat_g"),
        N("Where", ["d_is_g", "m_vec_g", "m_vec_p"], ["outputs"], name="m_sel_out"),
        N("Where", ["d_is_g", "gd_prednet_lengths", "pd_prednet_lengths"], ["prednet_lengths"], name="m_sel_len"),
        N("Where", ["d_is_g", "gd_output_states_1", "pd_output_states_1"], ["output_states_1"], name="m_sel_s1"),
        N("Where", ["d_is_g", "gd_output_states_2", "pd_output_states_2"], ["output_states_2"], name="m_sel_s2"),
    ]
    g.node.extend(nodes)
    g.input.append(helper.make_tensor_value_info("encoder_outputs", TensorProto.FLOAT, [1, 1025, 1]))
    g.input.append(helper.make_tensor_value_info("targets", TensorProto.INT32, [1, 1]))
    g.input.append(helper.make_tensor_value_info("target_length", TensorProto.INT32, [1]))
    g.input.append(helper.make_tensor_value_info("input_states_1", TensorProto.FLOAT, [2, 1, 640]))
    g.input.append(helper.make_tensor_value_info("input_states_2", TensorProto.FLOAT, [2, 1, 640]))
    g.output.append(helper.make_tensor_value_info("outputs", TensorProto.FLOAT, [1, 1, 1, VOCAB + N_DUR]))
    g.output.append(helper.make_tensor_value_info("prednet_lengths", TensorProto.INT32, [1]))
    g.output.append(helper.make_tensor_value_info("output_states_1", TensorProto.FLOAT, [2, 1, 640]))
    g.output.append(helper.make_tensor_value_info("output_states_2", TensorProto.FLOAT, [2, 1, 640]))
    model = helper.make_model(g, opset_imports=[helper.make_opsetid("", 17)])
    model.ir_version = max(pm.ir_version, gm.ir_version)
    to_if(model, "d_is_g", [("outputs", "m_vec_g", "m_vec_p", TensorProto.FLOAT), ("prednet_lengths", "gd_prednet_lengths", "pd_prednet_lengths", TensorProto.INT32),
                            ("output_states_1", "gd_output_states_1", "pd_output_states_1", TensorProto.FLOAT), ("output_states_2", "gd_output_states_2", "pd_output_states_2", TensorProto.FLOAT)])
    onnx.save(model, dst)
