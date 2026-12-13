import sys, onnx, re, collections
p = sys.argv[1]
m = onnx.load(p, load_external_data=False)
print(len(m.graph.initializer))
seen = collections.OrderedDict()
for i in m.graph.initializer:
    k = re.sub(r"\.\d+\.", ".N.", i.name)
    seen.setdefault(k, []).append((i.name, list(i.dims)))
for k, v in seen.items():
    print(len(v), k, v[0][1], v[0][0] if len(v) > 1 else "")
