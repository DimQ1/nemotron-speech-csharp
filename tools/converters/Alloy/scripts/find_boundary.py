import sys, onnx
m = onnx.load(sys.argv[1], load_external_data=False)
prefix = "/" + sys.argv[2]
S = [n for n in m.graph.node if n.name.startswith(prefix)]
outs = {o for n in S for o in n.output}
users = {}
for n in m.graph.node:
    for i in n.input:
        users.setdefault(i, []).append(n)
print("nodes in prefix", len(S))
for o in sorted(outs):
    ext = [u for u in users.get(o, []) if not u.name.startswith(prefix)]
    if ext:
        print(o, "->", [(u.op_type, u.name) for u in ext][:4])
# inputs from outside
ins = {i for n in S for i in n.input} - outs
prod = {o: n for n in m.graph.node for o in n.output}
for i in sorted(ins):
    p = prod.get(i)
    if p is not None and p.op_type != "Constant":
        print("IN", i, "from", p.op_type, p.name)
