"""Compact size recipe for a hybrid folder: rewrite the 1x1 pointwise convolutions (the Conformer conv modules, ~250 MB of fp32 that the stock INT4 recipe leaves
alone because it only sees MatMul nodes) as Transpose + MatMul + Transpose, then run the catalog INT4 recipe (onnxruntime MatMulNBitsQuantizer, block 32, symmetric).
usage: compact_hybrid.py <fp32 folder> <out folder> [--part both|trunk] [--bits 4|8] [--block 32] [--asym] [--no-pw] [--pw-prefix p_]
  --no-pw : skip the pointwise rewrite (= the old recipe)
  --pw-prefix : only rewrite pointwise convs whose node name starts with this prefix (default p_ = Parakeet trunk)"""
import argparse, os, shutil
import numpy as np
import onnx
from onnx import helper, numpy_helper
from onnxruntime.quantization.matmul_nbits_quantizer import MatMulNBitsQuantizer

ap = argparse.ArgumentParser()
ap.add_argument("src"); ap.add_argument("dst")
ap.add_argument("--part", default="trunk", choices=["both", "trunk"])
ap.add_argument("--g-bits", type=int, default=0, help="bits of the GigaAM MatMuls when --part both (0 = same as --bits)")
ap.add_argument("--g-block", type=int, default=0)
ap.add_argument("--bits", type=int, default=4)
ap.add_argument("--block", type=int, default=32)
ap.add_argument("--asym", action="store_true")
ap.add_argument("--g-ffn-bits", type=int, default=0, help="bits of the GigaAM feed_forward MatMuls (mixed precision inside the GigaAM part; the rest uses --g-bits)")
ap.add_argument("--g-ffn-block", type=int, default=32)
ap.add_argument("--acc", type=int, default=0, help="MatMulNBits accuracy_level of the trunk (4 = int8 activations, VNNI dot products; 0 = not set)")
ap.add_argument("--g-acc", type=int, default=-1, help="accuracy_level of the GigaAM MatMuls (-1 = same as --acc)")
ap.add_argument("--no-pw", action="store_true")
ap.add_argument("--pw-prefix", default="p_")
a = ap.parse_args()
os.makedirs(a.dst, exist_ok=True)
model = onnx.load(os.path.join(a.src, "encoder-model.onnx"), load_external_data=True)
g = model.graph
inits = {t.name: t for t in g.initializer}
uses = {}
for n in g.node:
    for i in n.input: uses[i] = uses.get(i, 0) + 1

new_nodes, dead, converted = [], set(), 0
for n in g.node:
    if (not a.no_pw and n.op_type == "Conv" and n.name.startswith(a.pw_prefix) and "pointwise_conv" in n.name
            and n.input[1] in inits and uses.get(n.input[1], 0) == 1):
        w = numpy_helper.to_array(inits[n.input[1]])
        attrs = {x.name: helper.get_attribute_value(x) for x in n.attribute}
        if w.ndim != 3 or w.shape[2] != 1 or attrs.get("group", 1) != 1:
            new_nodes.append(n); continue
        base = n.name[:-len("/Conv")] if n.name.endswith("/Conv") else n.name
        wt_name = base + "/MatMul_weight"
        g.initializer.append(numpy_helper.from_array(np.ascontiguousarray(w[:, :, 0].T), wt_name))   # [C_in, C_out]
        dead.add(n.input[1])
        t_in, t_mm = base + "/tin_out", base + "/mm_out"
        new_nodes.append(helper.make_node("Transpose", [n.input[0]], [t_in], name=base + "/TransposeIn", perm=[0, 2, 1]))
        new_nodes.append(helper.make_node("MatMul", [t_in, wt_name], [t_mm], name=base + "/MatMul"))
        last = t_mm
        if len(n.input) > 2 and n.input[2]:
            new_nodes.append(helper.make_node("Add", [t_mm, n.input[2]], [base + "/bias_out"], name=base + "/AddBias")); last = base + "/bias_out"
        new_nodes.append(helper.make_node("Transpose", [last], [n.output[0]], name=base + "/TransposeOut", perm=[0, 2, 1]))
        converted += 1
    else:
        new_nodes.append(n)
del g.node[:]; g.node.extend(new_nodes)
keep = [t for t in g.initializer if t.name not in dead]
del g.initializer[:]; g.initializer.extend(keep)
print("pointwise convs rewritten:", converted, flush=True)

def run(model, bits, block, exclude, acc=None):
    acc = a.acc if acc is None else acc
    kw = {"accuracy_level": acc} if acc else {}
    q = MatMulNBitsQuantizer(model, block_size=block, is_symmetric=not a.asym, bits=bits, nodes_to_exclude=exclude, **kw)
    q.process()
    return q.model.model

names = [n.name for n in g.node]
small = [n for n in names if n.startswith(("h_", "m_"))]      # gate and language-id matmuls stay float
if a.part == "trunk":
    out = run(model, a.bits, a.block, small + [n for n in names if n.startswith("g_")])
elif a.g_bits and (a.g_bits != a.bits or (a.g_block and a.g_block != a.block)):
    out = run(model, a.bits, a.block, small + [n for n in names if n.startswith("g_")])      # trunk first
    if a.g_ffn_bits:
        out = run(out, a.g_ffn_bits, a.g_ffn_block, small + [n for n in names if n.startswith("p_") or "feed_forward" not in n], a.g_acc if a.g_acc >= 0 else a.acc)   # GigaAM FFNs first
    out = run(out, a.g_bits, a.g_block or a.block, small + [n for n in names if n.startswith("p_")], a.g_acc if a.g_acc >= 0 else a.acc)  # then the GigaAM part
else:
    out = run(model, a.bits, a.block, small)
print("encoder-model.onnx", round(out.ByteSize() / 1e6), "MB", flush=True)
onnx.save_model(out, os.path.join(a.dst, "encoder-model.onnx"))
for f in ("nemo128.onnx", "decoder_joint-model.onnx", "vocab.txt", "config.json"):
    if os.path.exists(os.path.join(a.src, f)):
        shutil.copy2(os.path.join(a.src, f), os.path.join(a.dst, f))
print(sorted(os.listdir(a.dst)))
