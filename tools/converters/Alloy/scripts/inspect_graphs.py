import sys, onnx
M = r"E:/Learn/nemotron-speech-csharp/models/asr/"
paths = [M + "parakeet-tdt-0.6b-v3-onnx-fp32/encoder-model.onnx", M + "parakeet-tdt-0.6b-v3-onnx-fp32/decoder_joint-model.onnx",
         M + "parakeet-tdt-0.6b-v3-onnx-fp32/nemo128.onnx", M + "nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu/encoder.onnx",
         M + "nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu/decoder.onnx", M + "nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu/joint.onnx"]
def shp(t): return [d.dim_param or d.dim_value for d in t.type.tensor_type.shape.dim]
for p in paths:
    m = onnx.load(p, load_external_data=False)
    print(p.split("/")[-2:], len(m.graph.node), "nodes", len(m.graph.initializer), "inits")
    for i in m.graph.input:
        if "cache" not in i.name: print("  in", i.name, shp(i), i.type.tensor_type.elem_type)
    ci = [i for i in m.graph.input if "cache" in i.name]
    print("  cache inputs", len(ci), [(i.name, shp(i)) for i in ci[:3]])
    for o in m.graph.output:
        if "cache" not in o.name: print("  out", o.name, shp(o))
