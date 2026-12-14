"""Writes the Python reference embedding of one clip as JSON, the parity target of the C# SpeakerEmbedder test
(libraries/SpeechLib/tests/SpeechLib.Diarization.Tests/Data). Reference = kaldi-native-fbank + onnxruntime (spkid_common.SpeakerModel),
L2-normalised, the same pipeline the speaker-id spike measured.
  PYTHONPATH=F:/nemotron-speech/speaker-id/pylib python make_reference_embedding.py <model name> <wav> <out.json>
e.g. campplus_zh_en_adv Test-Audio/cv17/en/0001.wav ...\\Data\\campplus_ref_cv17_en_0001.json"""
import json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

name, wav, out = sys.argv[1], sys.argv[2], sys.argv[3]
m = S.SpeakerModel(name, 1)
a = S.load_wav(wav)
f = m.features(a)
e = m.embed(a).astype(np.float64)
e = e / np.linalg.norm(e)
json.dump({"model": name, "wav": Path(wav).as_posix(), "samples": int(len(a)), "frames": int(f.shape[0]),
           "feature_checksum": [float(f.mean()), float(f.std()), float(f[0, :4].sum())],
           "embedding": [float(x) for x in e]}, open(out, "w"))
print(name, len(a), f.shape, e.shape)
