"""Parakeet TDT (v3 / Ultra) adapter: nemo128 preprocessor, encoder, decoder_joint, greedy TDT decoding, the shared layer Z.

Z is the input of the joint after its encoder projection: z = h W + b (640 numbers per 80 ms frame)."""
from __future__ import annotations

import json
import os

import numpy as np
import onnx
import onnxruntime as ort
from onnx import numpy_helper


def _opts(threads: int) -> ort.SessionOptions:
    o = ort.SessionOptions()
    o.intra_op_num_threads = threads
    o.log_severity_level = 3
    return o


class Parakeet:
    FRAME_MS = 80
    HID = 1024
    ZDIM = 640

    def __init__(self, folder: str, threads: int = 8, load_encoder: bool = True):
        self.folder = folder
        self.pre = ort.InferenceSession(os.path.join(folder, "nemo128.onnx"), _opts(threads), providers=["CPUExecutionProvider"])
        self.enc = (ort.InferenceSession(os.path.join(folder, "encoder-model.onnx"), _opts(threads), providers=["CPUExecutionProvider"])
                    if load_encoder else None)
        self.dec = ort.InferenceSession(os.path.join(folder, "decoder_joint-model.onnx"), _opts(1), providers=["CPUExecutionProvider"])
        m = onnx.load(os.path.join(folder, "decoder_joint-model.onnx"), load_external_data=True)
        inits = {i.name: numpy_helper.to_array(i) for i in m.graph.initializer}
        self.W = inits["onnx::MatMul_228"].astype(np.float32)      # [1024, 640]
        self.b = inits["joint.enc.bias"].astype(np.float32)        # [640]
        self.W_pinv = np.linalg.pinv(self.W.astype(np.float64)).astype(np.float32)   # [640, 1024], W_pinv @ ... see h_from_z
        self.vocab: dict[int, str] = {}
        self.blank = -1
        for line in open(os.path.join(folder, "vocab.txt"), encoding="utf-8"):
            line = line.rstrip("\n")
            if not line.strip():
                continue
            sep = line.rfind(" ")
            raw, i = line[:sep], int(line[sep + 1:])
            if raw == "<blk>":
                self.blank = i
            self.vocab[i] = raw
        self.nvocab = len(self.vocab)
        self.max_tokens_per_step = 10

    # --- features / encoder
    def features(self, wav: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        f, fl = self.pre.run(None, {"waveforms": wav[None].astype(np.float32), "waveforms_lens": np.array([len(wav)], dtype=np.int64)})
        return f, fl

    def encode_features(self, feats: np.ndarray, flen: np.ndarray) -> np.ndarray:
        out, _ = self.enc.run(None, {"audio_signal": feats, "length": flen})
        return out[0].T.copy()          # [T, 1024]

    def encode(self, wav: np.ndarray) -> np.ndarray:
        f, fl = self.features(wav)
        return self.encode_features(f, fl)

    # --- Z space
    def to_z(self, h: np.ndarray) -> np.ndarray:
        return h @ self.W + self.b

    def h_from_z(self, z: np.ndarray) -> np.ndarray:
        """A 1024-d encoder output whose projection is exactly z (right inverse of W: h W + b = z)."""
        return (z - self.b) @ self.W_pinv

    # --- decoding
    def decode(self, h: np.ndarray) -> str:
        """Greedy TDT over encoder frames h [T, 1024] (mirrors ParakeetTdtRecognizer.DecodeFrames / onnx-asr)."""
        h = np.ascontiguousarray(h, dtype=np.float32)
        T = h.shape[0]
        s1 = np.zeros((2, 1, 640), np.float32)
        s2 = np.zeros((2, 1, 640), np.float32)
        last = self.blank
        toks: list[int] = []
        t = 0
        emitted = 0
        tl = np.array([1], dtype=np.int32)
        while t < T:
            out = self.dec.run(None, {"encoder_outputs": h[t].reshape(1, -1, 1), "targets": np.array([[last]], dtype=np.int32),
                                      "target_length": tl, "input_states_1": s1, "input_states_2": s2})
            logits = out[0].reshape(-1)
            tok = int(np.argmax(logits[: self.nvocab]))
            dur = int(np.argmax(logits[self.nvocab:]))
            if tok != self.blank:
                toks.append(tok)
                s1, s2 = out[2], out[3]
                last = tok
                emitted += 1
            if dur > 0:
                t += dur
                emitted = 0
            elif tok == self.blank or emitted >= self.max_tokens_per_step:
                t += 1
                emitted = 0
        return self.text(toks)

    def text(self, toks: list[int]) -> str:
        parts = []
        for i in toks:
            raw = self.vocab[i]
            if raw.startswith("<") and raw.endswith(">"):
                continue
            parts.append(raw.replace("▁", " "))
        return "".join(parts).strip()
