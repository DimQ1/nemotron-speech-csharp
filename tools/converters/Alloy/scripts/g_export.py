"""Export GigaAM-v4 (full-attention encoder with both heads) to ONNX with the package's own exporter. usage: g_export.py <out dir>"""
import sys, os, time
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.gigaam import GigaAM
G = GigaAM(10)
t0 = time.time()
G.model.to_onnx(sys.argv[1])
print("exported", sys.argv[1], round(time.time() - t0), "s")
for f in sorted(os.listdir(sys.argv[1])):
    print(f, os.path.getsize(os.path.join(sys.argv[1], f)))
