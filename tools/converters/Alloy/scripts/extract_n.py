"""Extract Nemotron (c112 fp32 streaming, chunked caches) encoder outputs. usage: extract_n.py <cal|dev|test> <lang> [variant c112|c056]"""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.common import *
from alloy import acts
from alloy.nemotron import Nemotron

which, lang = sys.argv[1], sys.argv[2]
variant = sys.argv[3] if len(sys.argv) > 3 else "c112"
N = Nemotron(os.path.join(MODELS, f"nemotron-3.5-asr-streaming-0.6b-onnx-fp32-{variant}-cpu"), threads=int(os.environ.get("NT", "10")), lang_id={"en": 0, "ru": 11}[lang])
names = clip_names(which, lang)
t0 = time.time()
mats = [N.encode(load_clip(which, lang, n).wav) for n in names]
acts.save(which, lang, "N" + variant[1:], names, mats)
print("n", which, lang, len(names), round(time.time() - t0), "s")
