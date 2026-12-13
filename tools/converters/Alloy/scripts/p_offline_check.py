"""Python P pipeline check: offline Parakeet Ultra fp32 on N clips vs the C# offline report (en 9.72 / ru 5.56 on 250)."""
import sys, time, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.common import *
from alloy.parakeet import Parakeet
which, lang, lim = sys.argv[1], sys.argv[2], int(sys.argv[3])
P = Parakeet(r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32", threads=10)
refs, hyps = [], []
t0 = time.time(); dur = 0
for c in clips(which, lang, lim):
    h = P.encode(c.wav)
    hyps.append(P.decode(h)); refs.append(c.ref); dur += len(c.wav) / 16000
print(which, lang, lim, wer(refs, hyps), "rtf", (time.time() - t0) / dur)
print(refs[0], "|", hyps[0])
# the z round trip must reproduce the decoding
c = next(iter(clips(which, lang, 1)))
h = P.encode(c.wav)
print(P.decode(h) == P.decode(P.h_from_z(P.to_z(h))), P.decode(P.h_from_z(P.to_z(h))))
