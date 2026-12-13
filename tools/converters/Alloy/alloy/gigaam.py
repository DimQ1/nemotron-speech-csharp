"""GigaAM-v4 (RNN-T, dual head e2e/raw) adapter over the open-source `gigaam` package (MIT; Zapformer parts Apache-2.0).

Weights come from the HF safetensors (no pickle). The package's own load_model() is never used (it unpickles a CDN checkpoint)."""
from __future__ import annotations

import json
import os
import sys

import numpy as np
import torch
from omegaconf import OmegaConf
from safetensors.torch import load_file

GIGA_ROOT = os.environ.get("ALLOY_GIGAAM_SRC", r"E:\Learn\nemotron-speech-csharp\work\gigaam-eval\dl\GigaAM")
GIGA_HF = os.environ.get("ALLOY_GIGAAM_HF", r"E:\Learn\nemotron-speech-csharp\work\gigaam-eval\hf")


class GigaAM:
    FRAME_MS = 40
    HID = 768
    ZDIM = 320

    def __init__(self, threads: int = 10):
        if GIGA_ROOT not in sys.path:
            sys.path.insert(0, GIGA_ROOT)
        torch.set_num_threads(threads)
        from gigaam import GigaAMDualASR
        cfg = OmegaConf.create(json.load(open(os.path.join(GIGA_HF, "config.json")))["cfg"])
        for d in cfg.decodings.values():
            d.model_path = os.path.join(GIGA_HF, os.path.basename(d.model_path))
        cfg.encoder_autocast_dtype = "float32"
        cfg.model_name = "v4_rnnt"
        sd = load_file(os.path.join(GIGA_HF, "model.safetensors"))
        sd = {(k[len("model."):] if k.startswith("model.") else k): v.float() for k, v in sd.items()}
        m = GigaAMDualASR(cfg)
        m.default_language = None
        m.load_state_dict(sd, strict=False)
        self.model = m.eval()
        self.heads = self.model.heads
        self.W, self.b, self.W_pinv = {}, {}, {}
        for name in ("raw", "e2e"):
            lin = self.heads[name].joint.enc
            w = lin.weight.detach().double().numpy()            # [320, 768]: z = h w^T + b
            self.W[name] = w.T.astype(np.float32)               # [768, 320] so that z = h @ W + b like Parakeet
            self.b[name] = lin.bias.detach().numpy().astype(np.float32)
            self.W_pinv[name] = np.linalg.pinv(w.T).astype(np.float32)  # [320, 768]

    def to_z(self, h: np.ndarray, head: str = "raw") -> np.ndarray:
        return h @ self.W[head] + self.b[head]

    def h_from_z(self, z: np.ndarray, head: str = "raw") -> np.ndarray:
        return ((z - self.b[head]) @ self.W_pinv[head]).astype(np.float32)

    @torch.inference_mode()
    def encode(self, wav: np.ndarray, future_ms: int | None = None) -> np.ndarray:
        """Encoder output after out_norm [T, 768]; future_ms None = full attention, else block attention (160/320/640)."""
        x = torch.from_numpy(np.ascontiguousarray(wav))[None]
        enc, _ = self.model.forward(x, torch.tensor([x.shape[1]]), future_context_ms=future_ms or None)
        return enc[0].T.contiguous().numpy()

    @torch.inference_mode()
    def decode(self, h: np.ndarray, head: str = "raw") -> str:
        enc = torch.from_numpy(np.ascontiguousarray(h.T))[None].float()
        out = self.model._decode(enc, torch.tensor([h.shape[0]]), torch.tensor([h.shape[0] * 640]))
        return out[head][0][0]
