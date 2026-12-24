"""ReDimNet2 / ReDimNet2+ as a small, fast ONNX file for processors: the same vectors, about half the time, memory and size.

    python optimize.py --source <clone of redimnet2> --checkpoint <file> --calibration <folder with 16 kHz wav files, 3 s each> --output <folder> --id redimnet2-plus

Nothing is trained. What happens, in this order; every step up to 5 is exact (checked here, cosine 0.9999 and more to PyTorch):

  1. rates      A late stage works on half or a quarter of the frames and repeats its output to the full rate, the next stage squeezes it again. A strided
                convolution over repeated frames is the convolution with summed taps over the short ones, so nothing is repeated between the stages.
  2. norms      A BatchNorm behind a convolution goes into it. The one behind the ReLU of a block, n(x) = k x + b, goes into the 3x3 convolution behind it: k into
                its weights, b through it and the last 1x1 into the bias. The picture is padded with zeros of n, not of x, so its first and last row and frame
                need a constant of their own (border). This matters for INT8: in n every channel has another zero, one 8-bit scale cannot hold that.
  3. silence    Hidden units whose ReLU never opens (weight decay has pushed them down: 7 % of b6+) are left out, their constant stays in the bias.
  4. levels     ReLU, depthwise convolutions and sums let a positive factor per channel through, so all channels of a tensor get the same range.
  5. sums       The weighted sum of the stage outputs without the copy into one large tensor.
  6. INT8       The convolutions of the pictures (nine tenths of the work): 8-bit weights per channel, 8-bit activations with the range of the least squared
                error on the calibration windows; the mean error of every block is taken out of the bias of its last convolution, block by block.
  7. float16    The other weights are stored in half precision and become float32 again when the session is made. The spectrum keeps its full kernel.

The 8-bit weights are unsigned: with signed ones the multiplication of processors without VNNI overflows. The vectors are the same bit for bit.
"""
import argparse, copy, json, re, sys, wave
from collections import defaultdict
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
import torch.nn as nn
import torch.nn.functional as F
from onnx import helper, numpy_helper
from onnxruntime.quantization import CalibrationDataReader, QuantFormat, QuantType, quantize_static

import export as E

LEVEL = 0.9999          # quantile of |x| that becomes the range of a channel ...
PEAK = 4                # ... but its largest value never lies further out than this: a unit that hardly ever answers has the quantile 0 and would be blown up


# ---------------------------------------------------------------- the equal network (steps 1, 2, 5)

def fold(conv, bn):
    """convolution + BatchNorm -> convolution"""
    k = bn.weight / torch.sqrt(bn.running_var + bn.eps)
    n = copy.deepcopy(conv)
    n.weight.data = conv.weight * k.reshape([-1] + [1] * (conv.weight.dim() - 1))
    n.bias = nn.Parameter((conv.bias if conv.bias is not None else 0) * k + bn.bias - bn.running_mean * k, False)
    return n


class Block(nn.Module):
    """[3x3 depthwise d1 > 1x1 p1 > ReLU > norm > 3x3 depthwise d2 > 1x1 p2 > + input > ReLU] with the norm inside d2 and p2"""

    def __init__(self, b):
        super().__init__()
        assert isinstance(b.se, nn.Identity) and isinstance(b.downsample, nn.Identity)
        self.d1, self.p1, self.d2 = copy.deepcopy(b.conv1), copy.deepcopy(b.conv1pw), copy.deepcopy(b.conv2)
        self.p2 = fold(b.conv2pw, b.bn2) if isinstance(b.bn2, nn.BatchNorm2d) else copy.deepcopy(b.conv2pw)
        k = b.bn1.weight / torch.sqrt(b.bn1.running_var + b.bn1.eps)
        self.c = b.bn1.bias - b.bn1.running_mean * k                              # n(x) = k x + c
        w, v = b.conv2.weight[:, 0], self.p2.weight[:, :, 0, 0]
        t = []
        for row in range(3):                                                       # what the padding lacks: [first / inner / last row][first / inner / last frame]
            for frame in range(3):
                m = torch.zeros(3, 3, device=w.device)
                if row != 1: m[row] = 1
                if frame != 1: m[:, frame] = 1
                t.append(-(v @ (self.c * (w * m).sum((1, 2)))))
        self.border = nn.Parameter(torch.stack(t).reshape(3, 3, -1), False)
        self.d2.weight.data = b.conv2.weight * k[:, None, None, None]
        self.d2.bias = None
        b0 = b.conv2.bias if b.conv2.bias is not None else torch.zeros_like(self.c)
        self.p2.bias.data = self.p2.bias + v @ (b0 + self.c * w.sum((1, 2)))
        self.see = lambda place, x: x                                              # observes or rounds a tensor
        self.weight = lambda c: c.weight

    def picture(self, f, t):
        e = self.border[1][:, :, None].expand(3, -1, f).clone()
        e[:, :, 0], e[:, :, -1] = self.border[0], self.border[2]
        e = e[:, None, :, :, None]
        return torch.cat([e[0], e[1].expand(1, -1, f, t - 2), e[2]], 3)

    def conv(self, c, x): return F.conv2d(x, self.weight(c), c.bias, c.stride, c.padding, 1, c.groups)

    def forward(self, x):
        x = self.see("x", x)
        r = self.see("p1", torch.relu(self.conv(self.p1, self.see("d1", self.conv(self.d1, x)))))
        y = self.see("e", self.see("p2", self.conv(self.p2, self.see("d2", self.conv(self.d2, r)))))
        return torch.relu(x + self.see("e", y + self.picture(*y.shape[2:])))


class Stage(nn.Module):
    def __init__(self, stage, stride, rates):
        super().__init__()
        parts = list(stage)
        w = torch.softmax(parts[0].w, 1)
        self.w = nn.ParameterList([nn.Parameter(w[:, i].clone(), False) for i in range(w.shape[1])])
        self.f, self.c, conv = parts[1].f, parts[1].c, parts[2]
        self.rates, self.bias, self.cs = rates, nn.Parameter(conv.bias.clone(), False), nn.ModuleDict()
        for u in sorted(set(rates)):
            k = conv.weight
            n = nn.Conv2d(conv.in_channels, conv.out_channels, (k.shape[2], stride // u), (k.shape[2], stride // u), 0, 1, conv.groups, False)
            n.weight.data = k.reshape(*k.shape[:3], stride // u, u).sum(-1).clone()
            self.cs[str(u)] = n
        self.blocks = nn.ModuleList([Block(x.conv_block) for x in parts if type(x).__name__ == "ConvBlock2d"])
        last = [x for x in parts if type(x).__name__ == "Sequential" and isinstance(x[0], nn.Conv2d)]
        self.last = fold(last[0][0], last[0][1]) if last else None
        self.level = None
        self.time = next((copy.deepcopy(x) for x in parts if type(x).__name__ == "TimeContextBlock1d"), None)
        self.norm = next((copy.deepcopy(x) for x in parts if isinstance(x, nn.GroupNorm)), None)
        for t in self.time.tcm if self.time is not None else ():
            if hasattr(t, "dwconvs") and len(t.dwconvs) == 1 and isinstance(t.norm, nn.BatchNorm1d):
                t.dwconvs[0], t.norm = fold(t.dwconvs[0], t.norm), nn.Identity()
        self.see, self.weight = (lambda place, x: x), (lambda c: c.weight)

    def forward(self, xs):
        y = None
        for u in sorted(set(self.rates)):
            s = None
            for x, w, r in zip(xs, self.w, self.rates):
                if r == u:
                    v = x * w if len(xs) > 1 else x
                    s = v if s is None else s + v
            b, _, t = s.shape
            v = self.cs[str(u)](s.reshape(b, self.f, self.c, t).permute(0, 2, 1, 3))
            y = v if y is None else y + v
        y = y + self.bias[None, :, None, None]
        for b in self.blocks: y = b(y)
        if self.last is not None: y = F.conv2d(self.see("last", y), self.weight(self.last), self.last.bias)
        elif self.level is not None: y = y * self.level
        b, c, f, t = y.shape
        y = y.permute(0, 2, 1, 3).reshape(b, c * f, t)
        if self.time is not None: y = self.time(y)
        return self.norm(y) if self.norm is not None else y


class Fast(nn.Module):
    def __init__(self, m):
        super().__init__()
        b = m.backbone
        assert m.bn2 is None
        self.spec, self.stem, self.g0 = copy.deepcopy(m.spec), copy.deepcopy(b.stem), copy.deepcopy(b.stem_gnorm) if b.agg_gnorm else None
        self.stride, rates, total, stages = b.time_stride, [1], 1, []
        for i, s in enumerate(b.stages_setup):
            total *= s[0][1]
            stages.append(Stage(getattr(b, f"stage{i}"), total, list(rates)))
            rates.append(total)
        self.stages, self.rates = nn.ModuleList(stages), rates
        w = torch.softmax(b.fin_wght1d.w, 1)
        self.w = nn.ParameterList([nn.Parameter(w[:, i].clone(), False) for i in range(w.shape[1])])
        self.f2d, self.head, self.pool, self.bn, self.linear = (copy.deepcopy(x) for x in (b.fin_to2d, b.head, m.pool, m.bn, m.linear))

    def forward(self, x):
        x = self.spec(x)
        x = x.unsqueeze(1) if x.dim() == 3 else x
        x = self.stem(x[:, :, :, :(x.shape[-1] // self.stride) * self.stride])
        xs = [self.g0(x) if self.g0 is not None else x]
        for s in self.stages: xs.append(s(xs))
        y, rate = None, None
        for u in sorted(set(self.rates), reverse=True):
            if y is not None: y = F.interpolate(y, scale_factor=float(rate // u), mode="nearest")
            for v, w, q in zip(xs, self.w, self.rates):
                if q == u: y = v * w if y is None else y + v * w
            rate = u
        y = self.head(self.f2d(y))
        y = y.reshape(y.shape[0], y.shape[1] * y.shape[2], y.shape[3]) if y.dim() == 4 else y
        return self.linear(self.bn(self.pool(y)))

    def all_blocks(self): return [(si, bi, b) for si, st in enumerate(self.stages) for bi, b in enumerate(st.blocks)]


# ---------------------------------------------------------------- silent units and levels (steps 3, 4)

def drop_silent(net, windows):
    top = {}
    def rec(key, v):
        a = v.amax((0, 2, 3))
        top[key] = torch.maximum(top[key], a) if key in top else a
        return v
    for si, bi, b in net.all_blocks(): b.see = lambda place, v, key=(si, bi): rec(key, v) if place == "p1" else v
    for x in windows: net(x)
    for _, _, b in net.all_blocks(): b.see = lambda place, v: v
    total = gone = 0
    for si, bi, b in net.all_blocks():
        k = top[(si, bi)] > 0
        total, gone, n = total + len(k), gone + int((~k).sum()), int(k.sum())     # x = 0 there: all they say is the constant c, which the bias and the border already hold
        def cut(c, rows, cols, groups):
            z = nn.Conv2d(n if cols else c.in_channels, n if rows else c.out_channels, c.kernel_size, c.stride, c.padding, 1, n if groups else 1, c.bias is not None)
            w = c.weight[k] if rows else c.weight
            z.weight.data = (w[:, k] if cols and not groups else w).clone()
            if c.bias is not None: z.bias.data = (c.bias[k] if rows else c.bias).clone()
            return z
        b.p1, b.d2, b.p2 = cut(b.p1, True, False, False), cut(b.d2, True, True, True), cut(b.p2, False, True, False)
    print(f"silent units left out: {gone} of {total}")


def level(net, windows):
    got = {}
    def rec(key, v):
        a = v.abs().permute(1, 0, 2, 3).reshape(v.shape[1], -1)
        a = torch.maximum(a.kthvalue(max(1, int(LEVEL * a.shape[1])), 1).values, a.amax(1) / PEAK)
        got[key] = torch.maximum(got[key], a) if key in got else a
        return v
    hooks = []
    for si, bi, b in net.all_blocks(): b.see = lambda place, v, key=(si, bi): rec((*key, place), v) if place in ("x", "d1", "p1", "d2") else v
    for si, st in enumerate(net.stages):
        if len(st.blocks): hooks.append(st.blocks[-1].register_forward_hook(lambda m, i, o, si=si: rec((si, "out"), o)))
    for x in windows: net(x)
    for h in hooks: h.remove()
    norm = lambda v: 1 / v.clamp(min=v.max() * 1e-4)
    col = lambda v: v[:, None, None, None]
    for si, st in enumerate(net.stages):
        if not len(st.blocks): continue
        s = norm(torch.stack([got[(si, bi, "x")] for bi in range(len(st.blocks))] + [got[(si, "out")]]).max(0).values)      # the stream of a stage: one factor per channel
        for c in st.cs.values(): c.weight.data *= col(s)
        st.bias.data *= s
        for bi, b in enumerate(st.blocks):
            a, r, d = (norm(got[(si, bi, p)]) for p in ("d1", "p1", "d2"))
            b.d1.weight.data *= col(a / s)
            if b.d1.bias is not None: b.d1.bias.data *= a
            b.p1.weight.data *= col(r) / a[None, :, None, None]; b.p1.bias.data *= r
            b.d2.weight.data *= col(d / r)
            b.p2.weight.data *= col(s) / d[None, :, None, None]; b.p2.bias.data *= s
            b.border.data *= s
            b.see = lambda place, v: v
        if st.last is not None: st.last.weight.data /= s[None, :, None, None]
        else: st.level = nn.Parameter((1 / s)[None, :, None, None], False)


# ---------------------------------------------------------------- 8 bits (step 6)

def weight8(w):
    s = (w.abs().flatten(1).max(1).values.clamp(min=1e-12) / 127).reshape(-1, *[1] * (w.dim() - 1))
    return (w / s).round().clamp(-127, 127) * s


def ranges(net, windows):
    """tensor -> (low, high): the range with the least squared error of 256 steps"""
    seen, span, pick = defaultdict(list), {}, torch.Generator(windows[0].device).manual_seed(0)
    def look(key):
        def f(place, v):
            if place != "p2":
                x = v.flatten()
                seen[(*key, place)].append(x[torch.randint(len(x), (20000,), device=x.device, generator=pick)])
                a = span.get((*key, place), (0.0, 0.0))
                span[(*key, place)] = (min(a[0], float(x.min())), max(a[1], float(x.max())))
            return v
        return f
    for si, bi, b in net.all_blocks(): b.see = look((si, bi))
    for si, st in enumerate(net.stages): st.see = look((si,))
    for x in windows: net(x)
    out = {}
    for key, v in seen.items():
        v, (lo, hi), best = torch.cat(v), span[key], None
        for a in torch.linspace(1, .1, 46).tolist():
            for b in ((a,) if lo >= 0 else (a, min(1.0, a * 1.3), a * .75)):
                l, h = min(lo * b, 0.0), max(hi * a, 1e-6)
                d = (h - l) / 255
                e = float((v.clamp(l, h).div(d).round().mul(d) - v).square().mean())
                if best is None or e < best[0]: best = (e, l, h)
        out[key] = best[1:]
    return out


def round8(v, r):
    d = (r[1] - r[0]) / 255
    z = round(-r[0] / d)
    return ((v / d).round() + z).clamp(0, 255).sub(z).mul(d)


def correct_bias(net, use, batches):
    """the mean of what every block adds, with 8 bits, brought back to the mean without them; block by block, each behind the already corrected ones"""
    got = defaultdict(list)
    def listen(key, then): return lambda place, v: (got[key].append(v.mean((0, 2, 3))), v)[1] if place == "p2" else then(place, v)
    for si, bi, b in net.all_blocks(): b.see = listen((si, bi), lambda place, v: v)
    for si, st in enumerate(net.stages): st.see = lambda place, v: v
    for x in batches: net(x)
    want = {k: torch.stack(v).mean(0) for k, v in got.items()}
    for si, bi, b in net.all_blocks(): b.see, b.weight = (lambda place, v, key=(si, bi): v if place == "p2" else round8(v, use[(*key, place)])), lambda c: weight8(c.weight)
    for si, st in enumerate(net.stages): st.see, st.weight = (lambda place, v, si=si: round8(v, use[(si, place)])), lambda c: weight8(c.weight)
    for si, bi, b in net.all_blocks():
        keep = b.see
        got.clear()
        b.see = listen((si, bi), keep)
        for x in batches: net(x)
        b.see = keep
        b.p2.bias.data -= torch.stack(got[(si, bi)]).mean(0) - want[(si, bi)]


# ---------------------------------------------------------------- the file

class Plain(nn.Module):
    """a block for the export: only the border of the picture is added to, the inside is copied"""

    def __init__(self, b, f):
        super().__init__()
        self.d1, self.p1, self.d2, self.p2 = b.d1, b.p1, b.d2, b.p2
        e = b.picture(f, 3)
        p = lambda v: nn.Parameter(v.clone(), False)
        self.top, self.bottom, self.first, self.last = p(e[:, :, :1, 1:2]), p(e[:, :, -1:, 1:2]), p(e[..., :1] - e[..., 1:2]), p(e[..., 2:] - e[..., 1:2])

    def forward(self, x):
        y = self.p2(self.d2(torch.relu(self.p1(self.d1(x)))))
        y = torch.cat([y[:, :, :1] + self.top, y[:, :, 1:-1], y[:, :, -1:] + self.bottom], 2)
        return torch.relu(x + torch.cat([y[..., :1] + self.first, y[..., 1:-1], y[..., -1:] + self.last], 3))


class Windows(CalibrationDataReader):
    def __init__(self, xs): self.it = iter([{"audio": x.cpu().numpy()} for x in xs])
    def get_next(self): return next(self.it, None)


def write(net, use, windows, path):
    rows, hooks = {}, []
    for si, st in enumerate(net.stages):
        if len(st.blocks): hooks.append(st.blocks[0].register_forward_pre_hook(lambda m, i, si=si: rows.__setitem__(si, i[0].shape[2])))
        st.see, st.weight = (lambda place, v: v), (lambda c: c.weight)
    for _, _, b in net.all_blocks(): b.see, b.weight = (lambda place, v: v), (lambda c: c.weight)
    net(windows[0])
    for h in hooks: h.remove()
    for si, st in enumerate(net.stages): st.blocks = nn.ModuleList([Plain(b, rows[si]) for b in st.blocks])
    net = net.cpu().eval()
    front = net.spec.torchfbank
    for i, c in enumerate(front):
        if isinstance(c, E.MelSpec): front[i] = E.ConvMel(c).eval()
    plain = path.with_suffix(".float.onnx")
    torch.onnx.export(net, (torch.from_numpy(E.test_audio(3, 0)),), str(plain), input_names=["audio"], output_names=["embedding"],
                      dynamic_axes={"audio": {1: "n"}}, opset_version=17, dynamo=False, do_constant_folding=True)
    E.zero_tiny_weights(plain)
    graph, over, nodes, blocks = onnx.load(plain).graph, {}, [], defaultdict(list)
    def fix(tensor, r): over[tensor] = [{"rmin": np.float32(r[0]), "rmax": np.float32(r[1]), "quant_type": QuantType.QUInt8}]
    for n in graph.node:
        if k := re.match(r"/stages\.(\d+)/blocks\.(\d+)/(.*)", n.name): blocks[(int(k[1]), int(k[2]))].append((k[3], n))
        if k := re.match(r"/stages\.(\d+)/last/Conv", n.name) or re.match(r"/stages\.(\d+)/Conv", n.name):
            if (int(k[1]), "last") in use and n.input[1].endswith("last.weight"): fix(n.input[0], use[(int(k[1]), "last")]); nodes.append(n.name)
    for (si, bi), part in blocks.items():
        by, r = dict(part), lambda place: use[(si, bi, place)]
        relu = [n for _, n in part if n.op_type == "Relu"]
        fix(by["d1/Conv"].input[0], r("x")); fix(by["d1/Conv"].output[0], r("d1")); fix(relu[0].output[0], r("p1")); fix(by["d2/Conv"].output[0], r("d2"))
        for n in [by["p2/Conv"]] + [n for _, n in part if n.op_type in ("Slice", "Concat", "Add")]:      # one scale from the last convolution to the sum: the inside is only copied
            if n.output[0] != relu[1].input[0]: fix(n.output[0], r("e"))
        if (si, bi + 1, "x") not in use and (si, "last") not in use: fix(relu[1].output[0], (0.0, r("x")[1] * 1.2))
        nodes += [n.name for _, n in part if n.op_type in ("Conv", "Relu", "Add", "Slice", "Concat")]
    quantize_static(str(plain), str(path), Windows(windows[:2]), quant_format=QuantFormat.QDQ, nodes_to_quantize=nodes, op_types_to_quantize=["Conv", "Relu", "Add", "Slice", "Concat"],
                    per_channel=True, activation_type=QuantType.QUInt8, weight_type=QuantType.QInt8,
                    extra_options={"ActivationSymmetric": False, "WeightSymmetric": True, "TensorQuantOverrides": over})
    plain.unlink()


def finish(path):
    """8-bit weights unsigned, the others in half precision"""
    m = onnx.load(path)
    init = {i.name: i for i in m.graph.initializer}
    for d in m.graph.node:
        if d.op_type == "DequantizeLinear" and d.input[0] in init and init[d.input[0]].data_type == onnx.TensorProto.INT8:
            for t in (d.input[0], d.input[2]): init[t].CopyFrom(numpy_helper.from_array((numpy_helper.to_array(init[t]).astype(np.int16) + 128).astype(np.uint8), t))
    casts = []
    for i in m.graph.initializer:
        if i.data_type != onnx.TensorProto.FLOAT or np.prod(i.dims) < 4096 or "spec" in i.name: continue
        h = numpy_helper.to_array(i).astype(np.float16)
        if not np.isfinite(h).all(): continue
        name = i.name
        i.CopyFrom(numpy_helper.from_array(h, name + "_half"))
        casts.append(helper.make_node("Cast", [name + "_half"], [name], name=name + "_float", to=onnx.TensorProto.FLOAT))
    for n in reversed(casts): m.graph.node.insert(0, n)
    del m.graph.value_info[:]
    onnx.checker.check_model(m)
    onnx.save(m, path)


def read(folder, device):
    out = []
    for f in sorted(folder.glob("*.wav")):
        with wave.open(str(f)) as w:
            assert w.getframerate() == 16000 and w.getnchannels() == 1 and w.getnframes() >= 48000, f
            out.append(torch.from_numpy(np.frombuffer(w.readframes(48000), np.int16).astype(np.float32)[None] / 32768).to(device))
    return out


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--source", type=Path, required=True)
    p.add_argument("--checkpoint", type=Path, required=True)
    p.add_argument("--calibration", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--id", required=True)
    p.add_argument("--device", default="cuda" if torch.cuda.is_available() else "cpu")
    a = p.parse_args()
    torch.set_grad_enabled(False)
    windows = read(a.calibration, a.device)
    order = np.random.default_rng(0).permutation(len(windows))
    windows = [windows[i] for i in order]
    batches = [torch.cat(windows[i:i + 10]) for i in range(0, len(windows), 10)]
    model = E.load(a.source, a.checkpoint).to(a.device)
    cos = lambda net, x=None: min(float(c) for b in batches for c in F.cosine_similarity(net(b), model(b)))
    net = Fast(model).eval()
    print(f"equal network: worst cosine {cos(net):.6f}")
    drop_silent(net, batches)
    level(net, windows)
    exact = cos(net)
    print(f"without silent units, levelled: {exact:.6f}")
    assert exact > .9999
    use = ranges(net, windows)
    correct_bias(net, use, batches)
    print(f"8 bits, simulated: {cos(net):.4f}")
    a.output.mkdir(parents=True, exist_ok=True)
    path = a.output / "model.onnx"
    write(net, use, windows, path)
    finish(path)
    s = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    c = []
    for x in windows + [torch.from_numpy(E.test_audio(t, t)).to(a.device) for t in (1, 2, 5)]:
        u, v = model(x)[0].cpu().numpy(), s.run(None, {"audio": x.cpu().numpy()})[0][0]
        c.append(float(u @ v / np.linalg.norm(u) / np.linalg.norm(v)))
    print(f"the file, {path.stat().st_size / 1e6:.1f} MB: cosine to PyTorch mean {np.mean(c[:-3]):.4f}, worst {min(c[:-3]):.4f}; 1, 2 and 5 s: " + " ".join(f"{v:.4f}" for v in c[-3:]))
    (a.output / "speaker_model.json").write_text(json.dumps({"id": a.id, "dim": len(u), "features": "waveform"}, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
