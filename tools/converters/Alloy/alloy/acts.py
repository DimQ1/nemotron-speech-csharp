"""Activation store: per (set, lang, tag) one concatenated float16 matrix + frame offsets + clip names (+ optional texts)."""
from __future__ import annotations

import json
import os

import numpy as np

from .common import STATS


def path(which: str, lang: str, tag: str) -> str:
    d = os.path.join(STATS, "act")
    os.makedirs(d, exist_ok=True)
    return os.path.join(d, f"{which}_{lang}_{tag}")


def save(which, lang, tag, names, mats: list[np.ndarray]):
    off = np.concatenate([[0], np.cumsum([m.shape[0] for m in mats])]).astype(np.int64)
    np.savez(path(which, lang, tag) + ".npz", h=np.concatenate(mats).astype(np.float16), off=off, names=np.array(names))


def exists(which, lang, tag) -> bool:
    return os.path.exists(path(which, lang, tag) + ".npz")


class Acts:
    def __init__(self, which, lang, tag):
        z = np.load(path(which, lang, tag) + ".npz")
        self.h, self.off, self.names = z["h"], z["off"], [str(n) for n in z["names"]]

    def __len__(self):
        return len(self.names)

    def clip(self, i) -> np.ndarray:
        return self.h[self.off[i]:self.off[i + 1]].astype(np.float32)

    def all(self) -> list[np.ndarray]:
        return [self.clip(i) for i in range(len(self))]
