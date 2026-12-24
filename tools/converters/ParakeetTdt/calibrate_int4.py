"""4-bit weights of a Parakeet TDT encoder chosen on real activations instead of by rounding (input of cached_encoder.py --codes).

For every matrix W [N,K] the codes and the block scales minimise  tr((W - Wq) H (W - Wq)')  with H = E[(x - m)(x - m)'], the
covariance of the inputs x the layer really gets, measured layer by layer behind the layers that are already quantised:

  1. GPTQ: column by column, the rounding error of a column is pushed into the columns still to come (scales by a small search);
  2. twice: block scales by least squares for the given codes, then one pass of coordinate descent over the codes;
  3. the constant part of the error, (W - Wq) m, goes into the bias input of MatMulNBits.

Closed form, no gradient training.  The codes are not reproducible bit for bit (a rounding decided the other way changes the ones after
it), their error is.  Do not use GPTQWeightOnlyQuantConfig of ONNX Runtime 1.32 for this: its error propagation reads
the wrong triangle of the factor, so the result is plain rounding with worse scales.

usage: python calibrate_int4.py <out.safetensors> --weights <model.safetensors | model_weights.ckpt> --audio <folder> [--block 32]
  --weights  Hugging Face layout (moondream/parakeet-ultra) or the checkpoint inside a .nemo file (read with weights_only)
  --audio    *.wav, 16 kHz mono, searched recursively; the first 8 s of every file.  About 500 clips (45 minutes) in all languages of the model
  --block    values per scale: 32 for Parakeet INT4, 64 for the hybrid
Needs a CUDA GPU (about 6 GB, 20 minutes for 500 clips); the audio must not contain clips the result is evaluated on.
"""
import argparse
import glob
import math
import os
import re
import time

import numpy as np
import torch
import torch.nn.functional as F

LAYERS, D, HEADS, DK = 24, 1024, 8, 128
NEMO_NAMES = [
    (r"^encoder\.pre_encode\.conv\.(\d+)\.", r"encoder.subsampling.layers.\1."), (r"^encoder\.pre_encode\.out\.", "encoder.subsampling.linear."),
    (r"^(encoder\.layers\.\d+\.self_attn)\.linear_([qkv])\.", r"\1.\2_proj."), (r"^(encoder\.layers\.\d+\.self_attn)\.linear_out\.", r"\1.o_proj."),
    (r"^(encoder\.layers\.\d+\.self_attn)\.linear_pos\.", r"\1.relative_k_proj."), (r"^(encoder\.layers\.\d+\.self_attn)\.pos_bias_([uv])$", r"\1.bias_\2"),
    (r"^(encoder\.layers\.\d+\.conv)\.batch_norm\.", r"\1.norm."), (r"^joint\.enc\.", "encoder_projector.")]


def load_weights(path):
    if path.endswith(".safetensors"):
        from safetensors.torch import load_file
        sd = load_file(path)
    else:
        sd = torch.load(path, map_location="cpu", weights_only=True, mmap=True)
    out = {}
    for k, v in sd.items():
        for a, b in NEMO_NAMES:
            if re.match(a, k):
                k = re.sub(a, b, k)
                break
        if v.is_floating_point() and k.startswith(("encoder.", "encoder_projector.")):
            out[k] = v.float().cuda()
    return out


def mel_filters():
    """slaney filters of librosa.filters.mel(sr=16000, n_fft=512, n_mels=128)"""
    hz = lambda m: np.where(m < 15, m * 200 / 3, 1000 * np.exp((m - 15) * np.log(6.4) / 27))
    top = 15 + np.log(8.0) * 27 / np.log(6.4)
    f = hz(np.linspace(0, top, 130))
    bins = np.linspace(0, 8000, 257)
    up, down = (bins[:, None] - f[None, :-2]) / np.diff(f)[None, :-1], (f[None, 2:] - bins[:, None]) / np.diff(f)[None, 1:]
    return np.maximum(0, np.minimum(up, down)) * (2 / (f[2:] - f[:-2]))[None]


def features(clips):
    """normalised log-mel [B,T,128] as nemo128.onnx computes it, and the frame counts"""
    x = np.zeros((len(clips), max(map(len, clips)) + 512), np.float32)
    for i, w in enumerate(clips):
        x[i, :len(w) + 512] = np.pad(np.concatenate([w[:1], w[1:] - np.float32(0.97) * w[:-1]]), 256, mode="reflect")
    window = torch.zeros(512, device="cuda")
    window[56:456] = torch.hann_window(400, periodic=False, device="cuda")
    s = torch.fft.rfft(torch.from_numpy(x).cuda().unfold(1, 512, 160) * window)
    m = torch.log((s.real.square() + s.imag.square()) @ torch.tensor(mel_filters(), dtype=torch.float32, device="cuda") + 2.0 ** -24)
    n = torch.tensor([len(w) // 160 + 1 for w in clips], device="cuda")
    ok = (torch.arange(m.shape[1], device="cuda")[None] < n[:, None])[..., None]
    count = n[:, None, None].float()
    mean = (m * ok).sum(1, keepdim=True) / count
    std = (((m - mean) * ok).square().sum(1, keepdim=True) / (count - 1)).sqrt()
    return (m - mean) / (std + 1e-5) * ok, n


def subsample(sd, m, n):
    """[B,T,128] -> [B,T/8,1024] and the frame counts"""
    w = [(sd[f"encoder.subsampling.layers.{i}.weight"], sd[f"encoder.subsampling.layers.{i}.bias"]) for i in (0, 2, 3, 5, 6)]
    mask = lambda x, n: x * (torch.arange(x.shape[2], device="cuda")[None] < n[:, None])[:, None, :, None]
    n = (n - 1) // 2 + 1
    x = mask(F.relu(F.conv2d(m[:, None], *w[0], stride=2, padding=1)), n)
    for k in (1, 3):
        n = (n - 1) // 2 + 1
        x = mask(F.relu(F.conv2d(mask(F.conv2d(x, *w[k], stride=2, padding=1, groups=256), n), *w[k + 1])), n)
    x = x.transpose(1, 2).flatten(2)
    return F.linear(x, sd["encoder.subsampling.linear.weight"], sd["encoder.subsampling.linear.bias"]), n


def block_scale(w, d):
    """scale of one block w [N,b]: the one of 11 that rounds best, weighted with the diagonal d of H"""
    hi, lo = w.amax(1), w.amin(1)
    s = torch.where(hi.abs() > lo.abs(), hi, lo) / -8
    s = torch.where(s.abs() < 1e-9, torch.full_like(s, 1e-9), s)[None] * torch.linspace(0.6, 1, 11, device="cuda")[:, None]
    q = torch.round(w[None] / s[..., None] + 8).clamp(0, 15)
    e = (((q - 8) * s[..., None] - w[None]).square() * d).sum(2)
    return s.gather(0, e.argmin(0)[None])[0]


def quantise(W, H, block, sweeps=2):
    """W [N,K], H [K,K] -> codes [N,K] (8 is zero), scales [N,blocks]"""
    N, K = W.shape
    H = H + torch.diag((H.diagonal() <= 0).double() + 0.01 * H.diagonal().mean())
    U = torch.linalg.cholesky(torch.cholesky_inverse(torch.linalg.cholesky(H)), upper=True).float()
    H = H.float()
    diagonal, blocks = H.diagonal(), math.ceil(K / block)
    w, q, s = W.clone(), torch.empty_like(W), torch.empty(N, blocks, device="cuda")
    for b in range(blocks):
        i, j = b * block, min(K, (b + 1) * block)
        s[:, b] = block_scale(w[:, i:j], diagonal[i:j])
        E = torch.empty(N, j - i, device="cuda")
        for k in range(i, j):
            q[:, k] = torch.round(w[:, k] / s[:, b] + 8).clamp(0, 15)
            E[:, k - i] = (w[:, k] - (q[:, k] - 8) * s[:, b]) / U[k, k]
            w[:, k:j] -= torch.outer(E[:, k - i], U[k, k:j])
        w[:, j:] -= E @ U[i:j, j:]
    of = torch.arange(K, device="cuda") // block
    for _ in range(sweeps):
        A = q - 8                                                          # least squares: per row one unknown per block
        rhs = torch.zeros(N, blocks, device="cuda").index_add_(1, of, A * (W @ H))
        M = torch.empty(N, blocks, blocks, device="cuda")
        for b in range(blocks):
            i, j = b * block, min(K, (b + 1) * block)
            M[:, b] = torch.zeros(N, blocks, device="cuda").index_add_(1, of, (A[:, i:j] @ H[i:j]) * A)
        M += torch.diag_embed(1e-4 * M.diagonal(dim1=1, dim2=2) + 1e-12)
        new, info = torch.linalg.solve_ex(M, rhs)
        sane = (info == 0) & torch.isfinite(new).all(1) & ((new / s).amin(1) > 0.3) & ((new / s).amax(1) < 3)
        s = torch.where(sane[:, None], new, s)
        G = (W - (q - 8) * s[:, of]) @ H                                   # coordinate descent over the codes
        for k in range(K):
            c = torch.round(q[:, k] + G[:, k] / (diagonal[k] * s[:, k // block])).clamp(0, 15)
            G -= torch.outer((c - q[:, k]) * s[:, k // block], H[k])
            q[:, k] = c
    return q, s


class Calibration:
    """Runs the encoder over the clips layer by layer; every matrix is replaced by its 4-bit version before the next one is measured."""

    def __init__(self, sd, clips, block, batch=24):
        self.sd, self.block, self.out, self.ratio = sd, block, {}, []
        self.X, self.ok = [], []                                          # activations [B,T,1024] and the frames that are audio
        clips = sorted(clips, key=len)
        for i in range(0, len(clips), batch):
            x, n = subsample(sd, *features(clips[i:i + batch]))
            self.X.append(x.half())
            self.ok.append(torch.arange(x.shape[1], device="cuda")[None] < n[:, None])

    def covariance(self, f, width):
        S, m, n = torch.zeros(width, width, device="cuda", dtype=torch.float64), torch.zeros(width, device="cuda", dtype=torch.float64), 0
        for x, ok in zip(self.X, self.ok):
            y = f(x.float(), ok)[ok].float()
            S += (y.t() @ y).double()
            m += y.sum(0).double()
            n += len(y)
        return S / n - torch.outer(m / n, m / n), m / n

    def solve(self, name, H, mean=None):
        w = self.sd[name].reshape(self.sd[name].shape[:2])
        q, s = quantise(w, H, self.block)
        N, K = q.shape
        wq = (q - 8) * s[:, torch.arange(K, device="cuda") // self.block]
        c = F.pad(q, (0, -K % self.block), value=8).to(torch.uint8).reshape(N, -1, self.block)
        self.out[name + ".q4"], self.out[name + ".s"] = c[..., 0::2] | (c[..., 1::2] << 4), s                     # packed as in MatMulNBits
        self.out[name + ".z"] = torch.full(s.shape, 8, dtype=torch.uint8)
        if mean is None:
            return wq, None
        bias = (w - wq) @ mean.float()
        if name.startswith("encoder_projector."):
            self.out["encoder_projector.bias"] = self.sd["encoder_projector.bias"] + bias
        else:
            self.out[name + ".nbias"] = bias
        return wq, bias

    def update(self, f):
        for i, (x, ok) in enumerate(zip(self.X, self.ok)):
            self.X[i] = f(x.float(), ok).half()

    def layer(self, l):
        sd, p = self.sd, f"encoder.layers.{l}."
        norm = lambda x, name: F.layer_norm(x, (D,), sd[f"{p}{name}.weight"], sd[f"{p}{name}.bias"], 1e-5)

        def feed_forward(k):
            n, name = f"norm_feed_forward{k}", f"{p}feed_forward{k}.linear"
            first = self.solve(name + "1.weight", *self.covariance(lambda x, ok: norm(x, n), D))
            up = lambda x: F.silu(F.linear(norm(x, n), *first))
            second = self.solve(name + "2.weight", *self.covariance(lambda x, ok: up(x), 4 * D))
            self.update(lambda x, ok: x + 0.5 * F.linear(up(x), *second))

        feed_forward(1)

        def positions(reach):
            r = torch.arange(-reach, reach + 1, device="cuda", dtype=torch.float32)[:, None]
            r = r * torch.exp(torch.arange(0, D, 2, device="cuda", dtype=torch.float32) * -(math.log(10000.0) / D))
            return torch.stack([torch.sin(r), torch.cos(r)], 2).flatten(1)
        seen = positions(100)                                             # the positional projection sees sinusoids, not audio
        relative, _ = self.solve(p + "self_attn.relative_k_proj.weight", (seen.t() @ seen / len(seen)).double())
        stats = self.covariance(lambda x, ok: norm(x, "norm_self_att"), D)
        qkv = [self.solve(f"{p}self_attn.{a}_proj.weight", *stats) for a in "qkv"]
        u, v = (sd[f"{p}self_attn.bias_{a}"].reshape(1, HEADS, 1, DK) for a in "uv")

        def attention(x, ok):
            B, T, _ = x.shape
            y = norm(x, "norm_self_att")
            q, k, w = (F.linear(y, *a).view(B, T, HEADS, DK).transpose(1, 2) for a in qkv)
            r = torch.matmul(q + v, (positions(T - 1) @ relative.t()).view(-1, HEADS, DK).permute(1, 2, 0))
            r = F.pad(r.flip(3), (1, 0)).reshape(B, HEADS, 2 * T, T)[:, :, 1:].reshape(B, HEADS, T, 2 * T - 1)[..., :T]
            hidden = torch.zeros(B, 1, 1, T, device="cuda").masked_fill(~ok[:, None, None], -1e30)
            return F.scaled_dot_product_attention(q + u, k, w, attn_mask=r / DK ** 0.5 + hidden).transpose(1, 2).reshape(B, T, D)

        o = self.solve(p + "self_attn.o_proj.weight", *self.covariance(attention, D))
        self.update(lambda x, ok: x + F.linear(attention(x, ok), *o))

        s = sd[p + "conv.norm.weight"] / torch.sqrt(sd[p + "conv.norm.running_var"] + 1e-5)                         # batch norm folded in
        depthwise = sd[p + "conv.depthwise_conv.weight"] * s[:, None, None], sd[p + "conv.norm.bias"] - sd[p + "conv.norm.running_mean"] * s
        first = self.solve(p + "conv.pointwise_conv1.weight", *self.covariance(lambda x, ok: norm(x, "norm_conv"), D))

        def convolved(x, ok):
            y = F.glu(F.linear(norm(x, "norm_conv"), *first), -1) * ok[..., None]
            return F.silu(F.conv1d(y.transpose(1, 2), *depthwise, padding=4, groups=D).transpose(1, 2))

        second = self.solve(p + "conv.pointwise_conv2.weight", *self.covariance(convolved, D))
        self.update(lambda x, ok: x + F.linear(convolved(x, ok), *second))
        feed_forward(2)
        self.update(lambda x, ok: norm(x, "norm_out"))


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("target"), a.add_argument("--weights", required=True), a.add_argument("--audio", required=True), a.add_argument("--block", type=int, default=32)
    a.add_argument("--layers", type=int, default=LAYERS, help="stop after this many layers (a test)")
    o = a.parse_args()
    import soundfile as sf
    from safetensors.torch import save_file
    torch.set_grad_enabled(False)
    torch.backends.cudnn.enabled = False                                  # it compiles a kernel for every new input length
    files = sorted(glob.glob(os.path.join(o.audio, "**", "*.wav"), recursive=True))
    clips = [sf.read(f, dtype="float32", frames=8 * 16000)[0] for f in files]
    print(f"{len(clips)} clips, {sum(map(len, clips)) / 16000:.0f} s", flush=True)
    c = Calibration(load_weights(o.weights), clips, o.block)
    for l in range(o.layers):
        t = time.time()
        c.layer(l)
        print(f"layer {l}: {time.time() - t:.0f} s", flush=True)
    if o.layers == LAYERS:
        c.solve("encoder_projector.weight", *c.covariance(lambda x, ok: x, D))
    save_file({k: v.contiguous().cpu() for k, v in c.out.items()}, o.target)


if __name__ == "__main__":
    main()
