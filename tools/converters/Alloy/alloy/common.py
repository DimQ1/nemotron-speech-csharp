"""Paths, datasets and the WerEval-identical text normaliser / WER (tools/WerEval/Program.cs Tokenize)."""
from __future__ import annotations

import os
import re
import unicodedata
from dataclasses import dataclass

import numpy as np
import soundfile as sf

REPO_MAIN = os.environ.get("ALLOY_REPO_MAIN", r"E:\Learn\nemotron-speech-csharp")
WORK = os.environ.get("ALLOY_WORK", os.path.join(REPO_MAIN, "work", "alloy"))
MODELS = os.environ.get("ALLOY_MODELS", os.path.join(REPO_MAIN, "models", "asr"))
TEST_AUDIO = os.environ.get("ALLOY_TEST_AUDIO", os.path.join(REPO_MAIN, "Test-Audio", "cv17"))
DATA = os.path.join(WORK, "data")
STATS = os.path.join(WORK, "stats")
OUT = os.path.join(WORK, "out")

PHASE2 = os.path.join(WORK, "phase2")


def _test_dir(lang: str) -> str:
    d = os.path.join(TEST_AUDIO, lang)
    return d if os.path.isdir(d) else os.path.join(PHASE2, "test", lang)    # phase 2 added languages live outside the shared Test-Audio


def _dev_dir(lang: str) -> str:
    d = os.path.join(DATA, "dev", lang)
    p2 = os.path.join(PHASE2, "dev", lang)
    return d if (os.path.isdir(d) and not os.path.isdir(p2)) else p2 if os.path.isdir(p2) else d


SET_DIRS = {
    "test": _test_dir,
    "dev": _dev_dir,
    "cal": lambda lang: os.path.join(DATA, "cal", lang),
    "dev2": lambda lang: os.path.join(DATA, "dev2", lang),    # more English rows of the test split beyond TEST and DEV (selection of the en variants)
    "cal2": lambda lang: os.path.join(DATA, "cal2", lang),    # more English validation rows
}

_TAG = re.compile(r"<[^>\s]+>")


def tokenize(text: str) -> list[str]:
    """Lower-case, strip <...> tags, split on runs of non letter/number characters (WerEval)."""
    t = _TAG.sub(" ", text.lower())
    out, cur = [], []
    for ch in t:
        if unicodedata.category(ch)[0] in ("L", "N"):
            cur.append(ch)
        elif cur:
            out.append("".join(cur))
            cur = []
    if cur:
        out.append("".join(cur))
    return out


def levenshtein(a: list, b: list) -> int:
    prev = list(range(len(b) + 1))
    for i in range(1, len(a) + 1):
        cur = [i] + [0] * len(b)
        ai = a[i - 1]
        for j in range(1, len(b) + 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (0 if ai == b[j - 1] else 1))
        prev = cur
    return prev[len(b)]


def wer(refs: list[str], hyps: list[str]) -> tuple[float, int, int]:
    """Micro-averaged WER in percent, errors, reference words."""
    err = n = 0
    for r, h in zip(refs, hyps):
        rt = tokenize(r)
        err += levenshtein(rt, tokenize(h))
        n += len(rt)
    return 100.0 * err / max(n, 1), err, n


def per_file_errors(refs: list[str], hyps: list[str]) -> np.ndarray:
    return np.array([levenshtein(tokenize(r), tokenize(h)) for r, h in zip(refs, hyps)])


def sign_test(err_a: np.ndarray, err_b: np.ndarray) -> tuple[int, int, float]:
    """Per-file sign test, a vs b: (files where a better, files where b better, two-sided p)."""
    from math import comb

    wa = int((err_a < err_b).sum())
    wb = int((err_a > err_b).sum())
    n = wa + wb
    if n == 0:
        return wa, wb, 1.0
    k = min(wa, wb)
    p = min(1.0, 2 * sum(comb(n, i) for i in range(k + 1)) / 2**n)
    return wa, wb, p


@dataclass
class Clip:
    name: str
    wav: np.ndarray  # float32 mono 16 kHz
    ref: str


def clip_names(which: str, lang: str, limit: int | None = None) -> list[str]:
    d = SET_DIRS[which](lang)
    names = sorted(f[:-4] for f in os.listdir(d) if f.endswith(".wav"))
    return names[:limit] if limit else names


def load_clip(which: str, lang: str, name: str) -> Clip:
    d = SET_DIRS[which](lang)
    wav, sr = sf.read(os.path.join(d, name + ".wav"), dtype="float32")
    assert sr == 16000, sr
    if wav.ndim > 1:
        wav = wav.mean(1)
    p = os.path.join(d, name + ".txt")
    ref = open(p, encoding="utf-8").read().strip() if os.path.exists(p) else ""
    return Clip(name, wav, ref)


def clips(which: str, lang: str, limit: int | None = None):
    for n in clip_names(which, lang, limit):
        yield load_clip(which, lang, n)
