"""Nemotron 3.5 ASR streaming (cache-aware, c056 / c112) adapter: Python re-implementation of the chunk loop of NemotronRnntEngine
(faithful mel of GenAI: 56 zeros after each chunk, 9 cached mel rows, caches carried), RNN-T greedy decoding, the joint's z."""
from __future__ import annotations

import json
import os

import librosa
import numpy as np
import onnx
import onnxruntime as ort
from onnx import numpy_helper


def _opts(threads):
    o = ort.SessionOptions()
    o.intra_op_num_threads = threads
    o.log_severity_level = 3
    return o


class Nemotron:
    FRAME_MS = 80
    HID = 1024
    ZDIM = 640

    def __init__(self, folder: str, threads: int = 8, lang_id: int = 0):
        self.folder = folder
        cfg = json.load(open(os.path.join(folder, "genai_config.json")))["model"]
        self.chunk_samples = cfg["chunk_samples"]
        self.blank = cfg["blank_id"]
        self.max_symbols = cfg["max_symbols_per_step"]
        self.cache_rows = cfg["pre_encode_cache_size"]
        self.preemph = cfg["preemph"]
        self.log_eps = cfg["log_eps"]
        self.n_fft, self.hop, self.win, self.nmel = cfg["fft_size"], cfg["hop_length"], cfg["win_length"], cfg["num_mels"]
        self.lang_id = lang_id
        self.enc = ort.InferenceSession(os.path.join(folder, "encoder.onnx"), _opts(threads), providers=["CPUExecutionProvider"])
        self.dec = ort.InferenceSession(os.path.join(folder, "decoder.onnx"), _opts(1), providers=["CPUExecutionProvider"])
        self.joint = ort.InferenceSession(os.path.join(folder, "joint.onnx"), _opts(1), providers=["CPUExecutionProvider"])
        m = onnx.load(os.path.join(folder, "joint.onnx"), load_external_data=True)
        ini = {i.name: numpy_helper.to_array(i) for i in m.graph.initializer}
        self.W = ini["onnx::MatMul_24"].astype(np.float32)
        self.b = ini["joint.enc.bias"].astype(np.float32)
        self.mel_fb = librosa.filters.mel(sr=16000, n_fft=self.n_fft, n_mels=self.nmel, fmin=0, fmax=8000, htk=False, norm="slaney").astype(np.float32)
        self.window = np.hanning(self.win + 1)[:-1].astype(np.float32) if False else np.hanning(self.win).astype(np.float32)
        self.vocab = {}
        for i, line in enumerate(open(os.path.join(folder, "vocab.txt"), encoding="utf-8")):
            self.vocab[i] = line.rstrip("\n")
        ei = {i.name: i for i in self.enc.get_inputs()}
        self.cache_channel_shape = ei["cache_last_channel"].shape
        self.cache_time_shape = ei["cache_last_time"].shape
        self.frames_per_chunk = self.enc.get_outputs()[0].shape[1]

    def _mel_chunk(self, pre: np.ndarray, overlap: np.ndarray) -> np.ndarray:
        """pre: pre-emphasised chunk [chunk_samples]; overlap: last 256 pre-emphasised samples of the stream."""
        buf = np.concatenate([overlap, pre, np.zeros(self.n_fft - self.win // 1 if False else 56, np.float32)])
        nfr = (len(overlap) + len(pre) - self.win) // self.hop + 1
        off = (self.n_fft - self.win) // 2
        frames = np.zeros((nfr, self.n_fft), np.float32)
        idx = np.arange(nfr)[:, None] * self.hop + off + np.arange(self.win)[None]
        frames[:, off:off + self.win] = buf[idx] * self.window[None]
        # NeMo-style: window sits inside the FFT frame centered; the frame itself starts at i*hop
        spec = np.abs(np.fft.rfft(frames[:, off:off + self.win], n=self.n_fft, axis=1)) ** 2
        mel = spec @ self.mel_fb.T
        return np.log(mel + self.log_eps).astype(np.float32)          # [nfr, 128]

    def encode(self, wav: np.ndarray, lang_id: int | None = None) -> np.ndarray:
        lang_id = self.lang_id if lang_id is None else lang_id
        n = len(wav)
        total = -(-n // self.chunk_samples) * self.chunk_samples
        x = np.zeros(total, np.float32)
        x[:n] = wav
        pre = np.empty_like(x)
        pre[0] = x[0]
        pre[1:] = x[1:] - self.preemph * x[:-1]
        overlap = np.zeros(self.n_fft // 2, np.float32)
        cache = np.zeros((self.cache_rows, self.nmel), np.float32)
        ch = np.zeros(self.cache_channel_shape, np.float32)
        ct = np.zeros(self.cache_time_shape, np.float32)
        cl = np.zeros([1], np.int64)
        outs = []
        for s in range(0, total, self.chunk_samples):
            c = pre[s:s + self.chunk_samples]
            mel = self._mel_chunk(c, overlap)
            overlap = c[-(self.n_fft // 2):].copy()
            sig = np.concatenate([cache, mel], 0)[None]            # [1, 121, 128]
            cache = sig[0, -self.cache_rows:].copy()
            o = self.enc.run(None, {"audio_signal": sig, "length": np.array([sig.shape[1]], np.int64),
                                    "cache_last_channel": ch, "cache_last_time": ct, "cache_last_channel_len": cl,
                                    "lang_id": np.array([lang_id], np.int64)})
            outs.append(o[0][0])
            ch, ct, cl = o[2], o[3], o[4]
        h = np.concatenate(outs, 0)
        return h[: -(-n // (self.hop * 8))] if False else h

    def to_z(self, h):
        return h @ self.W + self.b

    def decode(self, h: np.ndarray) -> str:
        hs = np.zeros((2, 1, 640), np.float32)
        cs = np.zeros((2, 1, 640), np.float32)
        last = self.blank
        toks = []
        cache = {}
        for t in range(h.shape[0]):
            sym = 0
            while sym < self.max_symbols:
                d = self.dec.run(None, {"targets": np.array([[last]], np.int64), "h_in": hs, "c_in": cs})
                dec_out = d[0].transpose(0, 2, 1)                       # [1,1,640]
                lp = self.joint.run(None, {"encoder_output": h[t].reshape(1, 1, -1), "decoder_output": dec_out})[0].reshape(-1)
                k = int(np.argmax(lp))
                if k == self.blank:
                    break
                toks.append(k)
                last, hs, cs = k, d[1], d[2]
                sym += 1
        return self.text(toks)

    def text(self, toks):
        out = []
        for i in toks:
            p = self.vocab.get(i, "")
            if p.startswith("<") and p.endswith(">"):
                continue
            out.append(p.replace("▁", " "))
        return "".join(out).strip()
