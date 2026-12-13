import sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, torch
from alloy.common import *
from alloy.gigaam import GigaAM
G = GigaAM(4)
enc = G.model.encoder
print(type(enc).__name__, [type(s).__name__ for s in enc.encoder.encoders], [len(s.layers) for s in enc.encoder.encoders])
shapes = {}
def mk(name):
    def hook(m, i, o):
        shapes[name] = tuple(o.shape)
    return hook
for si, s in enumerate(enc.encoder.encoders):
    s.register_forward_hook(mk(f"stack{si}"))
    for li, l in enumerate(s.layers):
        l.register_forward_hook(mk(f"s{si}l{li}"))
c = next(clips("dev", "ru", 1))
h = G.encode(c.wav, None)
print("final", h.shape, len(c.wav) / 640)
for k, v in shapes.items(): print(k, v)
