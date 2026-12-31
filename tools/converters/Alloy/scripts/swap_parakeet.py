"""Puts another fine-tune of Parakeet into the hybrid: everything of Parakeet that is not a 4-bit matrix (norms, position biases, depthwise convolutions
with their folded batch norm, the whole decoder).  The 4-bit matrices of the encoder come afterwards from calibrate_int4.py, see cached_encoder.py --codes.

Every fp32 initializer of Parakeet in the hybrid is first traced back to the weights it was made from: the same computation on <old weights> has to give
it.  Then the computation is done on <new weights>.  An initializer that cannot be traced stops the script, so nothing old stays behind unnoticed.

usage: python swap_parakeet.py <hybrid export> <old weights.safetensors> <new weights.safetensors> <new hybrid folder>
  weights in the Hugging Face layout (moondream/parakeet-ultra, FluidVoice-Labs/fluid-speech-pro); the same shapes and vocabulary
"""
import os
import re
import shutil
import sys

import numpy as np
import onnx
from onnx import numpy_helper as nh
from safetensors import safe_open

SAME = 2e-3                 # largest difference to the traced weights, relative to the largest value: they may be stored in half precision
BATCH_NORM_EPSILON = 1e-5


class Weights:
    def __init__(self, path):
        self.file = safe_open(path, "np")
        self.names = set(self.file.keys())

    def __getitem__(self, name):
        return self.file.get_tensor(name).astype(np.float32)


def computations(names):
    """name of the result -> function of the weights: every way a Parakeet tensor gets into the export"""
    made = {}
    for n in names:
        if n.startswith("vad_head.") or "running" in n or "num_batches" in n:
            continue
        made[n] = lambda w, n=n: w[n]
        made[n + " transposed"] = lambda w, n=n: w[n].T if w[n].ndim == 2 else w[n]
    for layer in sorted({int(m[1]) for n in names if (m := re.match(r"encoder\.layers\.(\d+)\.", n))}):
        conv = f"encoder.layers.{layer}.conv."
        scale = lambda w, c=conv: w[c + "norm.weight"] / np.sqrt(w[c + "norm.running_var"] + BATCH_NORM_EPSILON)
        made[conv + "folded weight"] = lambda w, c=conv, s=scale: w[c + "depthwise_conv.weight"] * s(w)[:, None, None]
        made[conv + "folded bias"] = lambda w, c=conv, s=scale: w[c + "norm.bias"] - w[c + "norm.running_mean"] * s(w)

    def gates(x):           # input, forget, cell, output -> the order of ONNX: input, output, forget, cell
        i, f, c, o = np.split(x, 4)
        return np.concatenate([i, o, f, c])
    for layer in (0, 1):
        for kind in ("ih", "hh"):
            made[f"lstm {kind} {layer}"] = lambda w, n=f"decoder.lstm.weight_{kind}_l{layer}": gates(w[n])[None]
        made[f"lstm bias {layer}"] = lambda w, k=layer: np.concatenate([gates(w[f"decoder.lstm.bias_{x}_l{k}"]) for x in ("ih", "hh")])[None]
    return made


def swap(model, old, new):
    made = computations(old.names)
    by_shape = {}
    for name, f in made.items():
        x = f(old)
        by_shape.setdefault(x.shape, []).append((name, x))
    worst, moved, count = 0.0, 0.0, 0
    for i in model.graph.initializer:
        if i.data_type != onnx.TensorProto.FLOAT or not i.name.startswith(("p_", "pd_")) or np.prod(i.dims or [1]) < 256 or "Q4" in i.name or "scales" in i.name:
            continue
        x = nh.to_array(i)
        found = [(np.abs(x - y).max() / np.abs(x).max(), n) for n, y in by_shape.get(x.shape, [])]
        error, name = min(found, default=(np.inf, "nothing of this shape"))
        if error > SAME:
            sys.exit(f"{i.name} {x.shape} is not made from the old weights (closest: {name}, {error:.1e})")
        y = np.ascontiguousarray(made[name](new), np.float32)
        worst, moved, count = max(worst, error), max(moved, np.abs(x - y).max() / np.abs(x).max()), count + 1
        i.CopyFrom(nh.from_array(y, i.name))
    print(f"{count} tensors: traced to the old weights within {worst:.1e}, changed by up to {moved:.1e}")


def main():
    if len(sys.argv) != 5:
        sys.exit(__doc__)
    source, target = sys.argv[1], sys.argv[4]
    old, new = Weights(sys.argv[2]), Weights(sys.argv[3])
    os.makedirs(target, exist_ok=True)
    encoder = onnx.load(os.path.join(source, "encoder-model.onnx"))
    swap(encoder, old, new)
    onnx.save(encoder, os.path.join(target, "encoder-model.onnx"), save_as_external_data=True, location="encoder-model.onnx.data", size_threshold=1024)
    decoder = onnx.load(os.path.join(source, "decoder_joint-model.onnx"))
    swap(decoder, old, new)
    onnx.save(decoder, os.path.join(target, "decoder_joint-model.onnx"))
    for f in ("nemo128.onnx", "vocab.txt", "config.json"):
        shutil.copy2(os.path.join(source, f), os.path.join(target, f))


if __name__ == "__main__":
    main()
