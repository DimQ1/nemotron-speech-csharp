"""Python Nemotron check vs the C# catalog (fp32 c112: en 19.31 / ru 12.86 streaming on 250 clips)."""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.common import *
from alloy.nemotron import Nemotron
which, lang, lim, variant = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4]
N = Nemotron(os.path.join(MODELS, f"nemotron-3.5-asr-streaming-0.6b-onnx-fp32-{variant}-cpu"), threads=6, lang_id={"en": 0, "ru": 11}[lang])
refs, hyps = [], []
t0 = time.time(); dur = 0
for c in clips(which, lang, lim):
    h = N.encode(c.wav)
    hyps.append(N.decode(h)); refs.append(c.ref); dur += len(c.wav) / 16000
print(which, lang, lim, variant, wer(refs, hyps), "rtf", (time.time() - t0) / dur)
print(refs[0], "|", hyps[0])
