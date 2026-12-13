import sys, onnx, re, collections
m = onnx.load(sys.argv[1], load_external_data=False)
def shp(t): return [d.dim_param or d.dim_value for d in t.type.tensor_type.shape.dim]
print("nodes", len(m.graph.node), "inits", len(m.graph.initializer), "opset", [(o.domain, o.version) for o in m.opset_import])
for i in m.graph.input: print("in ", i.name, shp(i), i.type.tensor_type.elem_type)
for o in m.graph.output: print("out", o.name, shp(o))
if len(sys.argv) > 2:
    pat = re.compile(sys.argv[2])
    for n in m.graph.node:
        if pat.search(n.name) or any(pat.search(x) for x in n.output):
            print(n.op_type, n.name, list(n.input)[:4], list(n.output)[:2])
