import sys, onnx
m = onnx.load(sys.argv[1], load_external_data=False)
N = len(m.graph.node)
print(N)
step = int(sys.argv[2]) if len(sys.argv) > 2 else 100
for i in range(0, N, step):
    n = m.graph.node[i]
    print(i, n.op_type, n.name, list(n.output)[:1])
