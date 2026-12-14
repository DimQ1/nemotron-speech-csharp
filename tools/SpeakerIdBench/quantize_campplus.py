"""INT8 versions of CAM++ zh-en advanced for the voice library phase 2 (accepted only if the measurements say so, see
docs/research/asr/voice-library-phase2-embedder.md).
  PYTHONPATH=F:/nemotron-speech/speaker-id/pylib python quantize_campplus.py [--out F:/nemotron-speech/phase2/quant]
dynamic : onnxruntime.quantization.quantize_dynamic, QInt8 weights (activations quantised at run time)
static  : quantize_static (QDQ, per-channel weights, QInt8 weights / QUInt8 activations), calibrated with --calib windows of
          3 s of speech-only audio from DEV clients of the spike data (en + ru), the same Kaldi features as the reference path
"""
import argparse, json, sys, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from onnxruntime.quantization import CalibrationDataReader, QuantFormat, QuantType, quantize_dynamic, quantize_static

ap = argparse.ArgumentParser()
ap.add_argument("--out", default="F:/nemotron-speech/phase2/quant"); ap.add_argument("--calib", type=int, default=200)
a = ap.parse_args()
out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
src = S.ROOT / "models" / S.MODELS["campplus_zh_en_adv"]["file"]

quantize_dynamic(str(src), str(out / "campplus_int8_dynamic.onnx"), weight_type=QuantType.QInt8)
print("dynamic ->", (out / "campplus_int8_dynamic.onnx").stat().st_size)


class Reader(CalibrationDataReader):
    def __init__(self):
        mod = S.SpeakerModel("campplus_zh_en_adv", 1)
        self.name = mod.in_names[0]
        files = sorted((S.ROOT / "cv").glob("*/*.wav"))
        rng = np.random.default_rng(0)
        dev = [f for f in files if zlib.crc32(f.stem.encode()) % 2 == 0]
        rng.shuffle(dev)
        feats = []
        for f in dev[: a.calib * 2]:
            x = S.speech_only(S.load_wav(f))
            if len(x) < 3 * S.SR: continue
            start = int(rng.integers(0, len(x) - 3 * S.SR + 1))
            feats.append(mod.features(x[start:start + 3 * S.SR])[None])
            if len(feats) >= a.calib: break
        print("calibration windows", len(feats))
        self.it = iter(feats)

    def get_next(self):
        x = next(self.it, None)
        return None if x is None else {self.name: x}


quantize_static(str(src), str(out / "campplus_int8_static.onnx"), Reader(), quant_format=QuantFormat.QDQ, per_channel=True,
                weight_type=QuantType.QInt8, activation_type=QuantType.QUInt8)
print("static ->", (out / "campplus_int8_static.onnx").stat().st_size)
