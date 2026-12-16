#!/usr/bin/env python3
"""Probe one MoE layer of a safetensors checkpoint for compression headroom.

Answers, on real weights, the questions every MoE compression plan needs:

  1. Are the experts redundant with each other?           (merge / prune headroom)
  2. Is an expert low rank?                               (SVD headroom)
  3. How much does group-wise INT4 cost, per block size?  (bit-width axis)
  4. Is the INT4 error itself structured?                 (residual low rank)
  5. How sparse is relu^2 on real weights?                (activation sparsity)

Only the tensors of the requested layer are read, so probing a 67 GB checkpoint
costs 2.5 GB, not the whole file: the tool fetches the safetensors header and then
range-requests the two expert tensors.

Examples:
  # remote: header + one layer over HTTP range requests
  python tools/converters/NemotronTranscribe/probe_moe_layer.py \\
      --repo nvidia/NVIDIA-Nemotron-3.5-Transcribe-30B-A4B --layer 1

  # local full checkpoint
  python probe_moe_layer.py --file model.safetensors --layer 1

Measured on NVIDIA-Nemotron-3.5-Transcribe-30B-A4B layer 1 (128 experts, hidden
2688, intermediate 1856): experts are orthogonal (effective dimension 127.1 of
128), full rank (rank@99% = 1489 of 1856), INT4 block-16 costs 10.2% of the
expert output and block-128 costs 14.3%, and the INT4 residual is nearly full
rank. See README.md for what that means for a size budget.
"""
import argparse
import json
import os
import struct
import sys
import urllib.request
from concurrent.futures import ThreadPoolExecutor

import numpy as np

CHUNK = 8 << 20
WORKERS = 8
BLOCKS = (16, 32, 64, 128)


def http_range(url, start, end, tries=4):
    for attempt in range(tries):
        try:
            req = urllib.request.Request(url, headers={"Range": f"bytes={start}-{end}"})
            with urllib.request.urlopen(req, timeout=180) as r:
                data = r.read()
            if len(data) != end - start + 1:
                raise IOError("short read")
            return data
        except Exception:  # noqa: BLE001 - CDN hiccups are normal on long ranges
            if attempt == tries - 1:
                raise
    return b""


class Checkpoint:
    """Random access to tensors of a safetensors checkpoint, local or remote."""

    def __init__(self, path=None, repo=None, revision="main", header=None, raw_dir=None):
        self.local = path if path and os.path.exists(path) else None
        self.header_path = header
        self.raw_dir = raw_dir
        self.url = None
        if self.local:
            with open(self.local, "rb") as f:
                self._parse(f.read(8), lambda: f.read(self._header_len))
        elif header and raw_dir:
            with open(header, "rb") as f:
                raw = f.read()
            n = struct.unpack("<Q", raw[:8])[0]
            self._parse(raw[:8], lambda: raw[8 : 8 + n])
        else:
            if not repo or not path:
                raise SystemExit("pass --file (local), --header/--raw-dir, or --repo with --file")
            self.url = f"https://huggingface.co/{repo}/resolve/{revision}/{path}"
            self._parse(http_range(self.url, 0, 7), lambda: http_range(self.url, 8, 8 + self._header_len - 1))
        self.base = 8 + self._header_len

    def _parse(self, prefix, read_header):
        self._header_len = struct.unpack("<Q", prefix)[0]
        self.header = json.loads(read_header().decode("utf-8"))
        self.header.pop("__metadata__", None)

    def names(self, pattern):
        return [k for k in self.header if pattern in k]

    def tensor(self, name):
        entry = self.header[name]
        a, b = entry["data_offsets"]
        if self.local:
            with open(self.local, "rb") as f:
                f.seek(self.base + a)
                raw = f.read(b - a)
        elif self.raw_dir:
            path = os.path.join(self.raw_dir, name.replace(".", "_") + ".bf16")
            if not os.path.exists(path):
                raise SystemExit(f"missing raw dump {path}")
            raw = open(path, "rb").read()
        else:
            jobs = [(o, min(o + CHUNK, b - a)) for o in range(0, b - a, CHUNK)]
            with ThreadPoolExecutor(WORKERS) as pool:
                futs = [pool.submit(http_range, self.url, self.base + a + s, self.base + a + e - 1) for s, e in jobs]
                raw = b"".join(f.result() for f in futs)
        dtype = entry["dtype"]
        if dtype == "BF16":
            arr = (np.frombuffer(raw, dtype=np.uint16).astype(np.uint32) << 16).view(np.float32)
        elif dtype == "F32":
            arr = np.frombuffer(raw, dtype=np.float32)
        elif dtype == "F16":
            arr = np.frombuffer(raw, dtype=np.float16).astype(np.float32)
        else:
            raise SystemExit(f"{name}: unsupported dtype {dtype}")
        return arr.reshape(entry["shape"])


def quant_int4(W, block):
    """RTN, symmetric, one scale per block - the layout ORT MatMulNBits expects."""
    flat = W.reshape(-1)
    pad = (-flat.size) % block
    if pad:
        flat = np.concatenate([flat, np.zeros(pad, np.float32)])
    g = flat.reshape(-1, block)
    scale = np.maximum(np.abs(g).max(1) / 7.0, 1e-8)
    return (np.clip(np.rint(g / scale[:, None]), -8, 7) * scale[:, None]).reshape(-1)[: W.size].reshape(W.shape)


def rel(a, b):
    return float(np.linalg.norm(a - b) / np.linalg.norm(a))


def redundancy(A, tag):
    """Cosine between experts and the effective dimension of the expert bank."""
    E = A.shape[0]
    flat = A.shape[1] * A.shape[2]
    R = A.reshape(E, flat)
    G = np.zeros((E, E), np.float64)
    step = 1 << 20
    for o in range(0, flat, step):
        chunk = np.ascontiguousarray(R[:, o : o + step])
        G += chunk.astype(np.float64) @ chunk.T
    d = np.sqrt(np.diag(G))
    d[d == 0] = 1.0
    C = G / np.outer(d, d)
    off = C[~np.eye(E, dtype=bool)]
    w = np.clip(np.linalg.eigvalsh(C), 0, None)
    p = w / w.sum()
    p = p[p > 1e-12]
    eff = float(np.exp(-(p * np.log(p)).sum()))
    print(f"   [{tag}] cosine between experts: median {np.median(off):+.4f} p99 {np.percentile(off, 99):+.4f} "
          f"max {off.max():+.4f} | effective dimension {eff:.1f} of {E}")
    return eff


def main():
    ap = argparse.ArgumentParser()
    src = ap.add_argument_group("checkpoint")
    src.add_argument("--file", default="model.safetensors", help="safetensors file (local path or name inside --repo)")
    src.add_argument("--repo", help="Hugging Face repo id for a remote checkpoint")
    src.add_argument("--revision", default="main")
    src.add_argument("--header", help="cached header file (8-byte length + JSON) to avoid refetching it")
    src.add_argument("--raw-dir", help="directory of pre-fetched <tensor>.bf16 dumps")
    ap.add_argument("--layer", type=int, default=1)
    ap.add_argument("--experts", type=int, default=3, help="how many experts get the per-expert tests")
    a = ap.parse_args()

    ck = Checkpoint(a.file, a.repo, a.revision, a.header, a.raw_dir)
    prefix = f"layers.{a.layer}."
    up_name = next(n for n in ck.names(prefix) if n.endswith("experts.gate_and_up_projs"))
    dn_name = next(n for n in ck.names(prefix) if n.endswith("experts.down_projs"))
    up = ck.tensor(up_name)
    dn = ck.tensor(dn_name)
    E, H, I = up.shape
    print(f"layer {a.layer}: {E} experts, hidden {H}, intermediate {I}")
    print(f"   {up_name} {up.shape}\n   {dn_name} {dn.shape}")

    gate = [n for n in ck.names(prefix) if n.endswith("gate.weight")]
    if gate:
        norms = np.linalg.norm(ck.tensor(gate[0]), axis=1)
        print(f"   router row norms: min {norms.min():.3f} med {np.median(norms):.3f} max {norms.max():.3f}"
              f" ({norms.max()/norms.min():.2f}x spread decides which experts win the top-k)")

    print("\n1) redundancy between experts - can experts be merged or pruned?")
    redundancy(up, "up")
    redundancy(dn, "down")

    picks = np.unique(np.linspace(0, E - 1, min(a.experts, E)).astype(int))
    print("\n2) per-expert rank - can an expert be factorised or low-rank compressed?")
    for e in picks:
        s = np.linalg.svd(up[e].astype(np.float64), compute_uv=False)
        en = np.cumsum(s**2) / (s**2).sum()
        r99 = int(np.searchsorted(en, 0.99)) + 1
        cells = " ".join(f"r{r}={np.sqrt(max(1 - en[r - 1], 0)) * 100:4.1f}%" for r in (128, 256, 512) if r <= I)
        print(f"   expert {e:3d}: rank@99% {r99:4d} of {I} | weight error {cells}")

    print("\n3) group-wise INT4 - functional error of one expert on unit-RMS hidden states")
    rng = np.random.default_rng(0)
    X = rng.standard_normal((1024, H)).astype(np.float32)
    blocks = [b for b in BLOCKS if H % b == 0 and I % b == 0]
    bad = [b for b in BLOCKS if b not in blocks]
    for e in picks:
        y = (np.maximum(X @ up[e], 0) ** 2) @ dn[e]
        cells = []
        for b in blocks:
            yq = (np.maximum(X @ quant_int4(up[e], b), 0) ** 2) @ quant_int4(dn[e], b)
            cells.append(f"b{b}={rel(y, yq) * 100:5.2f}%")
        print(f"   expert {e:3d}: " + "  ".join(cells))
    if bad:
        print(f"   blocks that do not divide {H} and {I}: {bad} - a quantizer using them must pad or reject")

    print("\n4) is the INT4 error structured? - share of residual energy a rank-r correction recovers")
    e = picks[0]
    sv = np.linalg.svd((up[e] - quant_int4(up[e], blocks[0])).astype(np.float64), compute_uv=False)
    en = np.cumsum(sv**2) / (sv**2).sum()
    print("   " + "  ".join(f"r{r}={en[r - 1] * 100:.1f}%" for r in (32, 64, 128, 256) if r <= len(sv)))

    print("\n5) relu^2 activation sparsity")
    pre = X @ up[e]
    print(f"   negative pre-activations {(pre < 0).mean() * 100:.1f}% | output rms "
          f"{((np.maximum(pre, 0) ** 2) @ dn[e]).std():.3f} vs input 1.000")


if __name__ == "__main__":
    sys.exit(main())
