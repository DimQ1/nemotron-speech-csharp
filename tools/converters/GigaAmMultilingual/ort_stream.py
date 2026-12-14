"""Reference streaming decoder over the exported graphs with Python ONNX Runtime (parity and speed checks).

The mel front end here is the upstream torchaudio one; the product's C# recognizer has its own (checked against it).
"""
from __future__ import annotations

import json
import time
from pathlib import Path

import numpy as np
import onnxruntime as ort


class OrtStream:
    def __init__(self, folder, chunk_frames=16, head="e2e", threads=4, language="auto", provider="CPUExecutionProvider"):
        folder = Path(folder)
        self.cfg = json.loads((folder / "config.json").read_text(encoding="utf-8"))
        so = ort.SessionOptions()
        so.intra_op_num_threads = threads
        so.inter_op_num_threads = 1
        so.log_severity_level = 3
        self.enc = ort.InferenceSession(str(folder / self.cfg["encoder"]["file"]), so, providers=[provider])
        h = self.cfg["heads"][head]
        so2 = ort.SessionOptions()
        so2.intra_op_num_threads = 1
        so2.log_severity_level = 3
        self.dec = ort.InferenceSession(str(folder / h["decoder"]), so2, providers=["CPUExecutionProvider"])
        self.joint = ort.InferenceSession(str(folder / h["joint"]), so2, providers=["CPUExecutionProvider"])
        self.vocab = (folder / h["vocab"]).read_text(encoding="utf-8").split("\n")[:-1]
        self.blank = h["blank_id"]
        self.max_symbols = h["max_symbols_per_step"]
        self.enc_out = h["enc_output"]
        self.chunk = chunk_frames
        self.language = language
        self.in_names = [i.name for i in self.enc.get_inputs()]
        self.out_names = [o.name for o in self.enc.get_outputs()]
        self.caches0 = [np.zeros(c["shape"], np.float32) for c in self.cfg["encoder"]["caches"]]
        self.step_times = []
        self.reset()

    def language_vector(self):
        lang = self.cfg["language"]
        v = np.zeros((1, lang["slots"]), np.float32)
        code = lang["aliases"].get(self.language, self.language)
        slot = 0 if code == "auto" else lang["languages"].index(code) + 1
        v[0, slot] = 1.0
        return v

    def reset(self):
        self.caches = [c.copy() for c in self.caches0]
        self.valid = 0
        self.pending = np.zeros((0, 64), np.float32)
        self.tokens = []
        self.last = self.blank
        self.h = np.zeros((1, 1, 320), np.float32)
        self.c = np.zeros((1, 1, 320), np.float32)
        self.pred = None
        self.text = ""
        self.lang_vec = self.language_vector()

    def _predict(self):
        pred, h, c = self.dec.run(None, {"token": np.array([[self.last]], np.int64), "h": self.h, "c": self.c})
        return pred, h, c

    def _decode(self, enc):
        frames = enc.shape[1]
        f = 0
        symbols = 0
        out = []
        if self.pred is None:
            self.pred = self._predict()
        while f < frames:
            logits = self.joint.run(None, {"enc": enc[:, f:f + 1], "pred": self.pred[0]})[0][0, 0]
            tok = int(np.argmax(logits))
            if tok == self.blank:
                f += 1
                symbols = 0
                continue
            out.append((tok, f))
            self.last = tok
            self.h, self.c = self.pred[1], self.pred[2]
            self.pred = self._predict()
            symbols += 1
            if symbols >= self.max_symbols:
                f += 1
                symbols = 0
        return out

    def run_step(self, mel, mel_len):
        size = 4 * self.chunk
        padded = np.zeros((1, size, 64), np.float32)
        padded[0, :mel_len] = mel
        feeds = {"mel": padded, "mel_len": np.array([mel_len], np.int64), "cache_valid": np.array([self.valid], np.int64),
                 "language_vector": self.lang_vec}
        for name, value in zip(self.in_names[4:], self.caches):
            feeds[name] = value
        t0 = time.perf_counter()
        outs = self.enc.run(None, feeds)
        self.step_times.append(time.perf_counter() - t0)
        by = dict(zip(self.out_names, outs))
        enc_len = int(by["encoded_len"][0])
        self.caches = outs[len(self.out_names) - len(self.caches):]
        self.valid = min(self.valid + enc_len, self.cfg["left_context_frames"])
        toks = self._decode(by[self.enc_out][:, :enc_len])
        self.tokens += [t for t, _ in toks]
        return toks

    def feed_mel(self, mel, final=False):
        """mel: [F, 64] new mel frames; runs every complete chunk, with ``final`` also the padded remainder."""
        self.pending = np.concatenate([self.pending, mel])
        size = 4 * self.chunk
        while len(self.pending) >= size:
            self.run_step(self.pending[:size], size)
            self.pending = self.pending[size:]
        if final and len(self.pending):
            self.run_step(self.pending, len(self.pending))
            self.pending = self.pending[:0]

    def text_now(self):
        return "".join(self.vocab[t] for t in self.tokens if t < len(self.vocab) and t != 0).replace("▁", " ")
