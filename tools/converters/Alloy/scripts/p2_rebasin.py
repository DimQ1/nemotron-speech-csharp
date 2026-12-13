"""Weight-matching (Git Re-Basin) proxy for Parakeet <-> Nemotron: how close are the two FastConformer encoders after the best channel permutation?
Matches the residual stream (one permutation for all layers) and the convolution-module channels (one per layer) by coordinate descent over
linear assignments on pointwise_conv1/2, depthwise_conv (the depthwise conv and its BatchNorm are folded into an unnamed tensor in the Parakeet graph, so they are left out; the named weights; the anonymous attention/FFN MatMuls are not used).
Reports the mean cosine of the matched weight matrices before and after, against a null (P layer l against N layer l+12: the same family, unrelated depth).
usage: p2_rebasin.py <P encoder onnx> <N encoder onnx> [--layers 24] [--iters 4]"""
import sys, os, argparse
import numpy as np
import onnx
from onnx import numpy_helper
from scipy.optimize import linear_sum_assignment

ap = argparse.ArgumentParser()
ap.add_argument("p"); ap.add_argument("n"); ap.add_argument("--layers", type=int, default=24); ap.add_argument("--iters", type=int, default=4)
ap.add_argument("--shift", type=int, default=0, help="pair P layer l with N layer (l+shift) mod L (null control: 12)")
a = ap.parse_args()


def load(path, prefix):
    m = onnx.load(path, load_external_data=False)      # the hard-linked .data files are refused by the onnx loader: read the wanted tensors by offset
    base = os.path.dirname(os.path.abspath(path))
    want = ("conv.pointwise_conv1.weight", "conv.pointwise_conv2.weight", "norm_conv.weight", "norm_self_att.weight", "norm_feed_forward1.weight")
    out = {}
    for i in m.graph.initializer:
        if i.name.startswith(prefix) and i.name.endswith(want):
            if i.external_data:
                e = {x.key: x.value for x in i.external_data}
                n = int(np.prod(i.dims))
                with open(os.path.join(base, e["location"]), "rb") as f:
                    f.seek(int(e.get("offset", 0)))
                    arr = np.frombuffer(f.read(n * 4), np.float32).reshape(list(i.dims))
            else:
                arr = numpy_helper.to_array(i)
            out[i.name[len(prefix):]] = arr.astype(np.float32)
    return out


P = load(a.p, "layers."); N = load(a.n, "enc.layers.")
L = a.layers


def W(d, l, k):
    return d[f"{l}.{k}"]


def get(d, l):
    return dict(pw1=W(d, l, "conv.pointwise_conv1.weight")[:, :, 0], pw2=W(d, l, "conv.pointwise_conv2.weight")[:, :, 0],
                nc=W(d, l, "norm_conv.weight"))


Pl = [get(P, l) for l in range(L)]
Nl = [get(N, (l + a.shift) % L) for l in range(L)]
D = 1024


def cos(x, y):
    return float((x * y).sum() / (np.linalg.norm(x) * np.linalg.norm(y) + 1e-12))


def report(tag, pi, sig):
    cs = {"pw1": [], "pw2": []}
    for l in range(L):
        p, n = Pl[l], Nl[l]
        s = sig[l]
        n1 = np.concatenate([n["pw1"][:D][s][:, pi], n["pw1"][D:][s][:, pi]], 0)
        cs["pw1"].append(cos(p["pw1"], n1))
        cs["pw2"].append(cos(p["pw2"], n["pw2"][pi][:, s]))
    print(tag, " ".join(f"{k} {np.mean(v):+.4f}" for k, v in cs.items()))
    return cs


ident = np.arange(D)
report("before (identity)", ident, [ident] * L)
pi = ident.copy(); sig = [ident.copy() for _ in range(L)]
for it in range(a.iters):
    for l in range(L):
        p, n = Pl[l], Nl[l]
        n1a, n1b, n2 = n["pw1"][:D][:, pi], n["pw1"][D:][:, pi], n["pw2"][pi]
        S = p["pw1"][:D] @ n1a.T + p["pw1"][D:] @ n1b.T + p["pw2"].T @ n2
        r, c = linear_sum_assignment(-S)
        sig[l] = c[np.argsort(r)]
    T = np.zeros((D, D), np.float64)
    for l in range(L):
        p, n = Pl[l], Nl[l]
        s = sig[l]
        T += p["pw1"][:D].T @ n["pw1"][:D][s] + p["pw1"][D:].T @ n["pw1"][D:][s] + p["pw2"] @ n["pw2"][:, s].T
    r, c = linear_sum_assignment(-T)
    pi = c[np.argsort(r)]
    report(f"iter {it + 1}", pi, sig)
print("done; shift", a.shift)
