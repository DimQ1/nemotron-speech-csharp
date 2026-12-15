"""Shared pieces of the accuracy study ru/en (docs/research/asr/speaker-identification-spike.md section 14): the hybrid model session,
the degradations (noise, babble, call codec through ffmpeg in a child process, reverberation, overlap), window quality features.

Everything heavy lives under F:/nemotron-speech/speaker-id/accuracy (not in git). The hybrid output is concat(a, b)/sqrt(2) of the
L2-normalised CAM++ (192) and TitaNet-small (192) vectors, so one run gives both halves.
"""
from __future__ import annotations

import os, subprocess, sys, zlib
from pathlib import Path

import numpy as np

HERE = Path(__file__).parent
sys.path.insert(0, str(HERE.parent))           # spkid_common, eval_ident
import spkid_common as S                       # noqa: E402

ROOT = S.ROOT
ACC = ROOT / "accuracy"
SR = S.SR
HYBRID = ROOT / "hybrid" / "campp-titanet-s-hybrid-onnx" / "model.onnx"
BIG = ROOT / "big"

# optional packages installed with `pip install --target F:/.../accuracy/pylib` (imageio-ffmpeg for the ffmpeg binary, pyroomacoustics);
# appended at the END of sys.path so the environment's numpy / scipy win.
sys.path.append(str(ACC / "pylib"))


class Hybrid:
    """The hybrid ONNX graph on the CPU (plain ONNX Runtime, batch 1)."""

    def __init__(self, threads: int = 1):
        import onnxruntime as ort
        so = ort.SessionOptions(); so.intra_op_num_threads = threads; so.inter_op_num_threads = 1; so.log_severity_level = 3
        self.sess = ort.InferenceSession(str(HYBRID), so, providers=["CPUExecutionProvider"])

    def embed(self, a: np.ndarray) -> np.ndarray:
        a = np.asarray(a, np.float32)
        if len(a) < 8000:                       # the app's minimum is 0.5 s
            a = np.pad(a, (0, 8000 - len(a)))
        return self.sess.run(["embedding"], {"waveform": a[None]})[0][0].astype(np.float32)


def seed_of(key: str) -> np.random.Generator:
    return np.random.default_rng(zlib.crc32(key.encode()))


def add_at_snr(x: np.ndarray, noise: np.ndarray, snr_db: float) -> np.ndarray:
    """x + noise scaled so that rms(x) / rms(noise) = snr_db (noise is unit-rms or any scale)."""
    n = noise[: len(x)]
    if len(n) < len(x):
        n = np.pad(n, (0, len(x) - len(n)), mode="wrap")
    rx = np.sqrt(np.mean(x ** 2)) + 1e-9
    rn = np.sqrt(np.mean(n ** 2)) + 1e-9
    return (x + n * (rx / rn) * 10 ** (-snr_db / 20)).astype(np.float32)


def pink10(seg: np.ndarray, key: str, snr: float = 10.0) -> np.ndarray:
    from eval_ident import pink_noise
    return add_at_snr(seg, pink_noise(len(seg), seed_of(key + "|pink")), snr)


# ----------------------------------------------------------------------------------------------------- call codec (ffmpeg child process)
_FFMPEG = None


def ffmpeg_exe() -> str:
    global _FFMPEG
    if _FFMPEG is None:
        import imageio_ffmpeg
        _FFMPEG = imageio_ffmpeg.get_ffmpeg_exe()
    return _FFMPEG


CODECS = {
    # a wideband call: Opus 16 kbit/s, VoIP mode, 16 kHz (Teams / Meet / Discord class on a bad link)
    "call_wb": dict(rate=16000, kbps=16),
    # a narrow-band call: band-limited to 4 kHz (8 kHz sampling), Opus 12 kbit/s (phone class), back to 16 kHz
    "call_nb": dict(rate=8000, kbps=12),
}


def codec(x: np.ndarray, kind: str) -> np.ndarray:
    c = CODECS[kind]
    raw = np.asarray(x, np.float32).tobytes()
    enc = subprocess.run(
        [ffmpeg_exe(), "-loglevel", "error", "-f", "f32le", "-ar", "16000", "-ac", "1", "-i", "pipe:0", "-ar", str(c["rate"]),
         "-c:a", "libopus", "-b:a", f"{c['kbps']}k", "-application", "voip", "-f", "ogg", "pipe:1"],
        input=raw, capture_output=True, check=True).stdout
    dec = subprocess.run(
        [ffmpeg_exe(), "-loglevel", "error", "-i", "pipe:0", "-f", "f32le", "-ar", "16000", "-ac", "1", "pipe:1"],
        input=enc, capture_output=True, check=True).stdout
    y = np.frombuffer(dec, np.float32)
    if len(y) < len(x):
        y = np.pad(y, (0, len(x) - len(y)))
    return y[: len(x)].copy()


def codec_batch(segs: list[np.ndarray], kind: str, gap: float = 0.5) -> list[np.ndarray]:
    """Many segments through ONE encode / decode pair (the child-process start costs 0.6 s on Windows): segments are joined with `gap` s of
    digital silence, as a call that starts after a pause, and cut apart again at the known offsets (the Opus pre-skip is removed by the decoder)."""
    g = np.zeros(int(gap * SR), np.float32)
    joined = np.concatenate([np.concatenate([g, s]) for s in segs] + [g])
    y = codec(joined, kind)
    out, pos = [], len(g)
    for s in segs:
        out.append(y[pos: pos + len(s)].copy()); pos += len(s) + len(g)
    return out


# ----------------------------------------------------------------------------------------------------- reverberation
_RIRS = None


def rir_bank() -> list[np.ndarray]:
    """300 simulated shoebox RIRs (image method, pyroomacoustics), RT60 0.2 to 0.9 s, source 0.5 to 3 m from the microphone; cached."""
    global _RIRS
    if _RIRS is not None:
        return _RIRS
    f = ACC / "rir_bank.npz"
    if f.exists():
        z = np.load(f, allow_pickle=True); _RIRS = [z[k] for k in sorted(z.files, key=int)]; return _RIRS
    import pyroomacoustics as pra
    rng = np.random.default_rng(1234); out = []
    while len(out) < 300:
        dims = [rng.uniform(3, 10), rng.uniform(3, 8), rng.uniform(2.4, 4.0)]
        rt60 = rng.uniform(0.2, 0.9)
        try:
            e_abs, max_order = pra.inverse_sabine(rt60, dims)
        except Exception:
            continue
        room = pra.ShoeBox(dims, fs=SR, materials=pra.Material(e_abs), max_order=min(max_order, 40))
        for _ in range(20):
            src = [rng.uniform(0.5, d - 0.5) for d in dims]; mic = [rng.uniform(0.5, d - 0.5) for d in dims]
            dist = np.linalg.norm(np.array(src) - np.array(mic))
            if 0.5 <= dist <= 3.0: break
        else:
            continue
        room.add_source(src); room.add_microphone(mic)
        room.compute_rir()
        h = np.asarray(room.rir[0][0], np.float32)
        d0 = int(np.argmax(np.abs(h)))            # align the direct path to the start, keep the tail
        h = h[d0: d0 + int(1.2 * SR)]
        out.append((h / (np.linalg.norm(h) + 1e-9)).astype(np.float32))
    np.savez(f, **{str(i): h for i, h in enumerate(out)})
    _RIRS = out
    return out


def reverb(x: np.ndarray, key: str) -> np.ndarray:
    from scipy.signal import fftconvolve
    bank = rir_bank(); h = bank[zlib.crc32((key + "|rir").encode()) % len(bank)]
    y = fftconvolve(x, h)[: len(x)].astype(np.float32)
    return (y * (np.sqrt(np.mean(x ** 2)) + 1e-9) / (np.sqrt(np.mean(y ** 2)) + 1e-9)).astype(np.float32)


# ----------------------------------------------------------------------------------------------------- babble / overlap (other CV speakers)
_POOL: dict[str, list[np.ndarray]] = {}


def speech_pool(lang: str, n: int = 240) -> list[np.ndarray]:
    """Speech-only clips of impostor-only (single-clip) TEST+DEV clients of the language, used as babble and as the second speaker of an overlap."""
    if lang in _POOL:
        return _POOL[lang]
    import json
    sel = json.load(open(BIG / "selected.json"))[lang]
    rng = np.random.default_rng(77)
    cl = [c for c in sorted(sel) if sel[c]["kind"] == "single"]
    rng.shuffle(cl)
    pool = []
    for c in cl:
        s, r = sel[c]["rows"][0]
        f = BIG / "cv" / lang / f"{c}_{s[0]}{r}.flac"
        if f.exists():
            pool.append(S.speech_only(S.load_wav(f)).astype(np.float32))
        if len(pool) >= n: break
    _POOL[lang] = pool
    return pool


def babble10(seg: np.ndarray, key: str, lang: str, snr: float = 10.0, talkers: int = 4) -> np.ndarray:
    pool = speech_pool(lang); rng = seed_of(key + "|babble")
    mix = np.zeros(len(seg), np.float32)
    for _ in range(talkers):
        s = pool[int(rng.integers(len(pool)))]
        off = int(rng.integers(max(1, len(s) - 1))) if len(s) > len(seg) else 0
        t = np.resize(s[off:], len(seg)).astype(np.float32)
        mix += t / (np.sqrt(np.mean(t ** 2)) + 1e-9)
    return add_at_snr(seg, mix, snr)


def overlap(seg: np.ndarray, key: str, lang: str, frac: float, sir: float = 0.0) -> np.ndarray:
    """A diarizer window that touches an overlap region: a second speaker at `sir` dB talks over a stretch of `frac` of the window (start or end)."""
    pool = speech_pool(lang); rng = seed_of(key + "|ovl")
    other = pool[int(rng.integers(len(pool)))]
    n = int(len(seg) * frac)
    if n < 160: return seg
    o = np.resize(other, n).astype(np.float32)
    out = seg.copy()
    sl = slice(0, n) if rng.random() < 0.5 else slice(len(seg) - n, len(seg))
    out[sl] = add_at_snr(seg[sl], o, sir)
    return out


# ----------------------------------------------------------------------------------------------------- quality features of a window
def quality(a: np.ndarray) -> np.ndarray:
    """[rms dBFS, dynamic range dB (p90 - p10 of the 10 ms frame energies), spectral-flatness-based noisiness (0 tonal .. 1 white)] of one window."""
    n = len(a) // 160
    fr = a[: n * 160].reshape(n, 160)
    e = 10 * np.log10(np.mean(fr ** 2, axis=1) + 1e-10)
    spec = np.abs(np.fft.rfft(fr * np.hanning(160), axis=1)) ** 2 + 1e-12
    flat = np.exp(np.mean(np.log(spec), axis=1)) / np.mean(spec, axis=1)
    return np.array([10 * np.log10(np.mean(a ** 2) + 1e-10), np.percentile(e, 90) - np.percentile(e, 10), np.median(flat)], np.float32)


# ----------------------------------------------------------------------------------------------------- clients
def clip_path(lang: str, client: str, row) -> Path:
    s, r = row
    return BIG / "cv" / lang / f"{client}_{s[0]}{r}.flac"


def client_audio(lang: str, client: str, v: dict):
    """(enrolment clips, probe audio) as embed_big.py cuts them: speech-only frames; en enrols clip 1, ru clips 1-3; the probe is the
    concatenation of the remaining clips (a single-clip client: its clip)."""
    clips = [S.speech_only(S.load_wav(clip_path(lang, client, r))) for r in v["rows"] if clip_path(lang, client, r).exists()]
    if v["kind"] == "single":
        return [], clips[0]
    n = 1 if lang == "en" else 3
    return clips[:n], np.concatenate(clips[n:]) if len(clips) > n else np.zeros(0, np.float32)
