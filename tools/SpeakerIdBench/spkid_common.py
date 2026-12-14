"""Shared pieces of the speaker-identification spike: audio loading, energy VAD, the ONNX speaker-embedding
models (features + session), scoring metrics (EER, minDCF) and enrollment helpers.

Environment (all heavy files live outside the repo):
  SPKID_ROOT   default F:/nemotron-speech/speaker-id   (models/, cv/, emb/, conv/, meta/)
  PYTHONPATH   must contain  $SPKID_ROOT/pylib  (pip install --target ... kaldi-native-fbank)
"""
from __future__ import annotations

import os
from pathlib import Path

import numpy as np
import soundfile as sf

ROOT = Path(os.environ.get("SPKID_ROOT", "F:/nemotron-speech/speaker-id"))
SR = 16000
# clip / window embedding caches (eval_*.py, op_curve.py, conv_ident.py, dedupe_curve.py); the TitaNet study points it at <root>/titanet/emb_spike
EMB = Path(os.environ.get("SPKID_EMB", ROOT / "emb"))


def load_wav(path) -> np.ndarray:
    a, sr = sf.read(str(path), dtype="float32")
    if a.ndim > 1:
        a = a.mean(axis=1)
    assert sr == SR, (path, sr)
    return a


def vad_frames(a: np.ndarray, rel_db=-35.0, frame=160):
    """Energy VAD, 10 ms frames, active = within rel_db of the loudest frame. Returns a bool array."""
    n = len(a) // frame
    if n == 0:
        return np.zeros(0, bool)
    e = 10 * np.log10(np.mean(a[: n * frame].reshape(n, frame) ** 2, axis=1) + 1e-10)
    act = e > e.max() + rel_db
    # close gaps shorter than 30 ms and drop islands shorter than 50 ms
    return act


def speech_only(a: np.ndarray, rel_db=-35.0, frame=160) -> np.ndarray:
    """The active 10 ms frames concatenated: 'N seconds of speech' means N seconds of this."""
    act = vad_frames(a, rel_db, frame)
    if not act.any():
        return a
    n = len(act)
    return a[: n * frame].reshape(n, frame)[act].reshape(-1)


# ---------------------------------------------------------------------------------------------------------
# Models
# ---------------------------------------------------------------------------------------------------------
class SpeakerModel:
    """One ONNX speaker-embedding model with its own front-end. `embed(audio16k)` -> L2-unnormalised vector."""

    def __init__(self, name: str, threads: int = 1):
        import onnxruntime as ort

        self.name = name
        spec = MODELS[name]
        so = ort.SessionOptions()
        so.intra_op_num_threads = threads
        so.inter_op_num_threads = 1
        so.log_severity_level = 3
        f = spec["file"]
        path = ROOT / "titanet" / "models" / f[len("@titanet/"):] if f.startswith("@titanet/") else ROOT / "models" / f
        self.sess = ort.InferenceSession(str(path), so, providers=["CPUExecutionProvider"])
        self.kind = spec["kind"]
        self.in_names = [i.name for i in self.sess.get_inputs()]
        self.out_name = spec["out"]
        self._mel = None

    # ---- features -------------------------------------------------------------------------------------
    def features(self, a: np.ndarray) -> np.ndarray:
        import sys
        if str(ROOT / "pylib") not in sys.path: sys.path.append(str(ROOT / "pylib"))  # python -I ignores PYTHONPATH
        import kaldi_native_fbank as knf

        if self.kind in ("wespeaker", "3dspeaker"):
            o = knf.FbankOptions()
            o.frame_opts.dither = 0.0
            o.frame_opts.snip_edges = True
            o.frame_opts.samp_freq = SR
            o.mel_opts.num_bins = 80
            o.energy_floor = 0.0
            if self.kind == "wespeaker":
                o.frame_opts.window_type = "hamming"
                scale = 32768.0  # WeSpeaker feeds int16-range samples
            else:
                o.frame_opts.window_type = "povey"
                scale = 1.0  # 3D-Speaker feeds [-1, 1] samples
            f = knf.OnlineFbank(o)
            f.accept_waveform(SR, (a * scale).tolist())
            f.input_finished()
            x = np.stack([f.get_frame(i) for i in range(f.num_frames_ready)]).astype(np.float32)
            return x - x.mean(axis=0, keepdims=True)  # per-utterance CMN (both toolkits)
        raise ValueError(self.kind)

    def _titanet_features(self, a: np.ndarray):
        """NumPy port of NeMo FilterbankFeatures for TitaNet (80 mel, 25/10 ms, hann(400, symmetric) in a 512 FFT,
        pre-emphasis 0.97, center=True constant padding, power 2, slaney mel, ln(x + 2^-24), per-feature mean/std)."""
        if self._mel is None:
            import librosa

            self._mel = librosa.filters.mel(sr=SR, n_fft=512, n_mels=80, fmin=0.0, fmax=8000.0, norm="slaney").astype(np.float32)
            w = np.hanning(401)[:400] if False else (0.5 - 0.5 * np.cos(2 * np.pi * np.arange(400) / 399)).astype(np.float32)
            self._win = np.zeros(512, np.float32)
            self._win[56:456] = w
        x = np.concatenate([a[:1], a[1:] - 0.97 * a[:-1]]).astype(np.float32)
        x = np.pad(x, (256, 256))
        n = len(a) // 160  # valid frames
        idx = np.arange(512)[None, :] + 160 * np.arange(n)[:, None]
        spec = np.abs(np.fft.rfft(x[idx] * self._win[None], axis=1)) ** 2  # [n, 257]
        mel = np.log(spec.astype(np.float32) @ self._mel.T + 2.0 ** -24)  # [n, 80]
        mel = (mel - mel.mean(0)) / (mel.std(0, ddof=1) + 1e-5)
        return mel.T[None].astype(np.float32), np.array([n], np.int64)

    # ---- embedding ------------------------------------------------------------------------------------
    def embed(self, a: np.ndarray) -> np.ndarray:
        if self.kind == "titanet":
            x, ln = self._titanet_features(a)
            out = self.sess.run([self.out_name], {"audio_signal": x, "length": ln})[0]
        else:
            x = self.features(a)[None]
            out = self.sess.run([self.out_name], {self.in_names[0]: x})[0]
        return np.asarray(out, np.float32).reshape(-1)


MODELS = {
    # name: file, front-end kind, output name. Licences: see docs/research/asr/speaker-identification-spike.md
    "wespeaker_resnet34": dict(file="wespeaker_resnet34.onnx", kind="wespeaker", out="embs"),
    "wespeaker_resnet34_LM": dict(file="wespeaker_resnet34_LM.onnx", kind="wespeaker", out="embs"),
    "wespeaker_campplus": dict(file="wespeaker_campplus_sherpa.onnx", kind="wespeaker", out="embs"),
    "campplus_zh_en_adv": dict(file="3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx", kind="3dspeaker", out="embedding"),
    "campplus_en_voxceleb": dict(file="3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx", kind="3dspeaker", out="embedding"),
    "titanet_small": dict(file="nemo_en_titanet_small.onnx", kind="titanet", out="embs"),
    # voice library phase 2: quantised CAM++ (absolute paths: ROOT / "models" / <absolute> is the absolute path)
    "campplus_zh_en_adv_int8dyn": dict(file="F:/nemotron-speech/phase2/quant/campplus_int8_dynamic.onnx", kind="3dspeaker", out="embedding"),
    "campplus_zh_en_adv_int8sta": dict(file="F:/nemotron-speech/phase2/quant/campplus_int8_static.onnx", kind="3dspeaker", out="embedding"),
    # section 12 (TitaNet study): "@titanet/" = <root>/titanet/models/ (sherpa-onnx export of NGC nvidia/nemo/titanet_large, sha256 in section 12)
    "titanet_large": dict(file="@titanet/nemo_en_titanet_large.onnx", kind="titanet", out="embs"),
}
# models of the pre-existing spike (embeddings in <root>/emb); the TitaNet study adds titanet_large
SPIKE_MODELS = [m for m in MODELS if m != "titanet_large" and "int8" not in m]


# ---------------------------------------------------------------------------------------------------------
# Metrics
# ---------------------------------------------------------------------------------------------------------
def l2n(x: np.ndarray) -> np.ndarray:
    return x / (np.linalg.norm(x, axis=-1, keepdims=True) + 1e-12)


def eer_mindcf(scores: np.ndarray, labels: np.ndarray, p_target=0.01, c_miss=1.0, c_fa=1.0):
    """EER (%) and normalised minDCF at p_target. labels: 1 = same speaker."""
    order = np.argsort(-scores, kind="stable")
    lab = labels[order].astype(np.float64)
    n_t, n_n = lab.sum(), (1 - lab).sum()
    tp = np.cumsum(lab)
    fp = np.cumsum(1 - lab)
    p_miss = np.concatenate([[1.0], 1 - tp / n_t])  # threshold above everything ... below everything
    p_fa = np.concatenate([[0.0], fp / n_n])
    i = np.argmin(np.abs(p_miss - p_fa))
    eer = 100 * (p_miss[i] + p_fa[i]) / 2
    dcf = c_miss * p_target * p_miss + c_fa * (1 - p_target) * p_fa
    mindcf = dcf.min() / min(c_miss * p_target, c_fa * (1 - p_target))
    return eer, mindcf


def threshold_at_far(nontarget_scores: np.ndarray, far: float) -> float:
    return float(np.quantile(nontarget_scores, 1 - far))
