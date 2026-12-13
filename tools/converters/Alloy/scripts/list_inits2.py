import sys, onnx, re
m = onnx.load(sys.argv[1], load_external_data=False)
for i in m.graph.initializer:
    if re.search(r"layers\.1\.|^(?!enc\.layers)", i.name) and not i.name.startswith("val_") :
        print(i.name, list(i.dims))
