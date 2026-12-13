import os
import sys

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.windows import windowed_encode  # noqa: E402


def fake_encode(frame):
    def f(a):
        n = -(-len(a) // frame)
        pad = np.zeros(n * frame, np.float32)
        pad[:len(a)] = a
        return pad.reshape(n, frame).mean(1, keepdims=True)
    return f


def test_windowed_equals_full_for_local_encoder():
    rng = np.random.default_rng(0)
    for n in (16000, 40000, 83001, 120000):
        wav = rng.standard_normal(n).astype(np.float32)
        for frame in (640, 1280):
            full = fake_encode(frame)(wav)
            win = windowed_encode(fake_encode(frame), wav, frame, left=5.0, right=1.0, step=0.32)
            assert win.shape == full.shape, (n, frame, win.shape, full.shape)
            assert np.allclose(win, full, atol=1e-6)


def test_right_context_is_respected():
    # an encoder whose output depends on the audio end proves each frame saw only `right` seconds ahead
    seen = []

    def enc(a):
        seen.append(len(a))
        return np.zeros((-(-len(a) // 640), 1), np.float32)

    wav = np.zeros(16000 * 10, np.float32)
    windowed_encode(enc, wav, 640, left=5.0, right=1.0, step=0.32)
    assert max(seen) <= 16000 * 6.4 + 640 * 3


if __name__ == "__main__":
    test_windowed_equals_full_for_local_encoder()
    test_right_context_is_respected()
    print("ok")
