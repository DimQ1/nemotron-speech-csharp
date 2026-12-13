"""Small ONNX graph edits: extra outputs (activation taps) and a tensor override input, without copying external weight files."""
from __future__ import annotations

import os

import onnx
from onnx import TensorProto, helper


def layer_tensor(k: int) -> str:
    """Output of Parakeet encoder layer k (0-based): the tensor the next layer consumes, [1, T, 1024]."""
    return f"/layers.{k}/norm_out/LayerNormalization_output_0"


def link_external(src_dir: str, dst_dir: str, files: list[str]):
    os.makedirs(dst_dir, exist_ok=True)
    for f in files:
        d = os.path.join(dst_dir, f)
        if not os.path.exists(d):
            try:
                os.link(os.path.join(src_dir, f), d)          # NTFS hard link: no copy of the 2.4 GB weights
            except OSError:
                import shutil
                shutil.copy2(os.path.join(src_dir, f), d)


def add_taps_and_override(src_model: str, dst_model: str, tap_layers: list[int], override_layer: int | None = None, width: int = 1024):
    """Graph with extra outputs tap_<k> = layer k output (transposed to [T, 1024] is left to the caller) and, if override_layer is
    given, an input `ovr` [1, T, width] that replaces the layer's output for every consumer."""
    m = onnx.load(src_model, load_external_data=False)
    g = m.graph
    for k in tap_layers:
        t = layer_tensor(k)
        g.output.append(helper.make_tensor_value_info(t, TensorProto.FLOAT, None))
    if override_layer is not None:
        old = layer_tensor(override_layer)
        new = f"ovr_replaced_{override_layer}"
        for n in g.node:
            for i, name in enumerate(n.input):
                if name == old:
                    n.input[i] = "ovr"
        g.input.append(helper.make_tensor_value_info("ovr", TensorProto.FLOAT, [1, None, width]))
        # keep the original tensor produced (and tappable) but unused downstream
    d = os.path.dirname(dst_model)
    os.makedirs(d, exist_ok=True)
    onnx.save_model(m, dst_model)
    return dst_model
