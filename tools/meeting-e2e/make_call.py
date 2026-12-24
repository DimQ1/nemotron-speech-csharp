"""The two sides of the synthetic calls: the first speaker talks into this computer's microphone, everybody else comes out
of the call. Raw 16 kHz mono PCM16 files of the same length plus the script of who says what.

    python make_call.py <folder of Piper voices> <output folder>      (run inside a Python that has piper-tts, numpy, scipy)
"""
import json
import pathlib
import sys

import numpy as np

SHOTS = pathlib.Path(__file__).resolve().parents[1] / "store-screenshots" / "ci"
sys.path.insert(0, str(SHOTS))
from make_audio import RATE, PiperVoice, speak  # noqa: E402


def main():
    voices_dir, out = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
    out.mkdir(parents=True, exist_ok=True)
    data = json.loads((SHOTS / "meetings.json").read_text(encoding="utf-8"))
    voices = {who: PiperVoice.load(voices_dir / f"{name}.onnx") for who, name in data["voices"].items()}
    noise = np.random.default_rng(1)
    for key in ("kickoff", "weekly"):
        turns = data["recordings"][key]["turns"]
        me, at, sides, script = turns[0][0], RATE // 2, {"room": [], "call": []}, []
        for who, text in turns:
            audio = speak(voices[who], text)
            sides["room" if who == me else "call"].append((at, audio))
            script.append({"who": who, "text": text, "start": at / RATE, "end": (at + len(audio)) / RATE})
            at += len(audio) + int(RATE * 1.0)
        for side, parts in sides.items():
            track = noise.normal(0, 0.0004, at + 2 * RATE)
            for start, audio in parts:
                track[start:start + len(audio)] += audio
            (np.clip(track, -1, 1) * 32767).astype("<i2").tofile(out / f"{key}-{side}.raw")
        (out / f"{key}.json").write_text(json.dumps(script, indent=1), encoding="utf-8")
        print(f"{key}: {at / RATE:.0f} s, {me} at the microphone")


if __name__ == "__main__":
    main()
