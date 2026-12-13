"""Emulation of the Parakeet recognizer's buffered windows for any full-attention encoder: every committed frame is computed with at most
`left` seconds of left context and exactly `right` seconds of right context (the audio that has arrived `right` seconds after the frame),
the last frames of a clip (flush) with the audio end as right context. Frame step is `frame_samples` (640 for GigaAM, 1280 for Parakeet)."""
from __future__ import annotations

import numpy as np

SR = 16000


def windowed_encode(encode_fn, wav: np.ndarray, frame_samples: int, left: float = 5.0, right: float = 1.0, step: float = 0.32, out_ratio: int = 1) -> np.ndarray:
    """encode_fn(audio) -> frames [T, D] for the whole given audio with full attention. Returns the concatenated committed frames.
    out_ratio = encoder frames per `frame_samples` window-alignment unit (2 for a 40 ms encoder on the 80 ms grid of the hybrid)."""
    n = len(wav)
    step_s = int(step * SR)
    right_s = int(right * SR)
    left_s = int(left * SR)
    out: list[np.ndarray] = []
    committed = 0                                    # frames already committed
    t = 0
    while committed * frame_samples < n:
        t = min(n, t + step_s)
        flush = t >= n
        safe_end = t if flush else t - right_s       # frames that end before safe_end have their full right context
        last = (-(-n // frame_samples)) if flush else safe_end // frame_samples
        if last <= committed:
            if flush:
                break
            continue
        start_sample = max(0, committed * frame_samples - left_s)
        ws = (start_sample // frame_samples) * frame_samples      # keep the window frame-aligned
        h = encode_fn(wav[ws:t])
        a = (committed - ws // frame_samples) * out_ratio
        b = min((last - ws // frame_samples) * out_ratio, len(h))
        out.append(h[a:b])
        committed = ws // frame_samples + b // out_ratio
        if flush:
            break
    return np.concatenate(out, 0) if out else np.zeros((0, 1), np.float32)
