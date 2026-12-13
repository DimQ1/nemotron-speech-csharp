import sys, onnx, re
m = onnx.load(sys.argv[1], load_external_data=False)
inits = {i.name: list(i.dims) for i in m.graph.initializer}
n = 0
for node in m.graph.node:
    if node.op_type in ("MatMul", "Conv", "Gemm") and re.search(r"layers\.(0|1)[./]", node.name):
        w = [i for i in node.input if i in inits]
        print(node.op_type, node.name, w, [inits[x] for x in w])
