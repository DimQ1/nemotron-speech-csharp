import sys, onnx
m = onnx.load(sys.argv[1], load_external_data=False)
inits = {i.name: list(i.dims) for i in m.graph.initializer}
k = int(sys.argv[2]) if len(sys.argv) > 2 else 60
for node in list(m.graph.node)[:k]:
    print(node.op_type, node.name, list(node.input)[:3], list(node.output)[:1])
print([n for n in inits][:30])
