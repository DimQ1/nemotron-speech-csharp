"""Find the tensor that carries the output of every Parakeet encoder layer (norm_out) and who consumes it."""
import onnx, re, sys
p = r"E:/Learn/nemotron-speech-csharp/work/parakeet-ultra/out/parakeet-ultra-onnx-fp32/encoder-model.onnx"
m = onnx.load(p, load_external_data=False)
cons = {}
for n in m.graph.node:
    for i in n.input:
        cons.setdefault(i, []).append(n)
for n in m.graph.node:
    if re.fullmatch(r"/layers\.(\d+)/norm_out/LayerNormalization", n.name) and int(re.search(r"\.(\d+)/", n.name).group(1)) in (0, 1, 7, 11, 22, 23):
        o = n.output[0]
        print(n.name, "->", o, [(c.op_type, c.name) for c in cons.get(o, [])])
print("graph outputs", [o.name for o in m.graph.output])
for n in m.graph.node:
    if n.name.startswith("/layers.0/") and n.op_type in ("LayerNormalization",):
        print(n.name, list(n.input), list(n.output))
# nodes feeding layer 0 input
for n in m.graph.node[:0]:
    pass
