"""Pieces of the hybrid builder that can be checked without any model: graph pruning and the adapter's Conv layout (= ridge on stacked frames)."""
import os
import sys

import numpy as np
import onnx
import onnxruntime as ort
from onnx import TensorProto as TP, helper as h, numpy_helper as nh

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy import fuse, hybrid_build as hb


def test_prune_keeps_only_the_dependencies():
    nodes = [h.make_node("Add", ["x", "w1"], ["a"]), h.make_node("Mul", ["a", "w2"], ["b"]), h.make_node("Sub", ["x", "w3"], ["c"])]
    g = h.make_graph(nodes, "g", [h.make_tensor_value_info("x", TP.FLOAT, [2])], [h.make_tensor_value_info("c", TP.FLOAT, [2])],
                     [nh.from_array(np.ones(2, np.float32), n) for n in ("w1", "w2", "w3")])
    m = hb.prune_to(h.make_model(g), "b")
    assert [n.op_type for n in m.graph.node] == ["Add", "Mul"]
    assert {i.name for i in m.graph.initializer} == {"w1", "w2"}
    assert [o.name for o in m.graph.output] == ["b"]


def test_conv_adapter_equals_ridge_on_stacked_frames():
    rng = np.random.default_rng(3)
    T, D = 9, 6
    x = rng.normal(size=(T, D)).astype(np.float32)
    A = rng.normal(size=(D, 3 * D)).astype(np.float32)        # ridge output: z = A @ stack(x) + b, stack = [x[t-1], x[t], x[t+1]]
    b = rng.normal(size=D).astype(np.float32)
    want = fuse.stack_context(x, 1, ratio=1) @ A.T + b
    W3 = np.ascontiguousarray(A.reshape(D, 3, D).transpose(0, 2, 1))      # same expression as in build_encoder
    nodes = [h.make_node("Transpose", ["x"], ["ct"], perm=[0, 2, 1]), h.make_node("Pad", ["ct", "pads"], ["p"], mode="edge"),
             h.make_node("Conv", ["p", "w", "b"], ["y"], kernel_shape=[3]), h.make_node("Transpose", ["y"], ["out"], perm=[0, 2, 1])]
    g = h.make_graph(nodes, "g", [h.make_tensor_value_info("x", TP.FLOAT, [1, None, D])], [h.make_tensor_value_info("out", TP.FLOAT, None)],
                     [nh.from_array(np.array([0, 0, 1, 0, 0, 1], np.int64), "pads"), nh.from_array(W3, "w"), nh.from_array(b, "b")])
    m = h.make_model(g, opset_imports=[h.make_opsetid("", 17)])
    m.ir_version = 9
    got = ort.InferenceSession(m.SerializeToString(), providers=["CPUExecutionProvider"]).run(None, {"x": x[None]})[0][0]
    assert np.allclose(got, want, atol=1e-4)
