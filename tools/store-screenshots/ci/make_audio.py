"""Synthetic meetings: every turn of meetings.json is spoken by an offline Piper voice; 16 kHz mono PCM16 WAV files.

    python make_audio.py <folder of Piper voices> <output folder>
"""
import json
import pathlib
import sys
import wave

import numpy as np
from piper import PiperVoice
from scipy.signal import resample_poly

RATE = 16000
# The live recording reads the file in a loop: enough silence at the end that it never starts over.
TAIL_SECONDS = {"weekly": 900}


def speak(voice, text):
    chunks = list(voice.synthesize(text))
    rate = chunks[0].sample_rate
    audio = np.concatenate([c.audio_float_array for c in chunks])
    return resample_poly(audio, RATE, rate) if rate != RATE else audio


def main():
    voices_dir, out = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
    out.mkdir(parents=True, exist_ok=True)
    data = json.loads((pathlib.Path(__file__).parent / "meetings.json").read_text(encoding="utf-8"))
    voices = {who: PiperVoice.load(voices_dir / f"{name}.onnx") for who, name in data["voices"].items()}
    noise = np.random.default_rng(1)
    for key, recording in data["recordings"].items():
        if key == "weeklyB":
            continue
        parts = [np.zeros(RATE)]
        for who, text in recording["turns"]:
            parts.append(speak(voices[who], text))
            parts.append(np.zeros(int(RATE * 1.5)))
        parts.append(np.zeros(RATE * TAIL_SECONDS.get(key, 1)))
        audio = np.concatenate(parts)
        audio = audio + noise.normal(0, 0.0004, len(audio))  # a quiet room, not digital silence
        with wave.open(str(out / f"{key}.wav"), "wb") as f:
            f.setnchannels(1)
            f.setsampwidth(2)
            f.setframerate(RATE)
            f.writeframes((np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes())
        print(f"{key}: {len(audio) / RATE - TAIL_SECONDS.get(key, 1):.1f} s of talk")


if __name__ == "__main__":
    main()
