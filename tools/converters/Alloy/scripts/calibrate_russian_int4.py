"""The feed-forward matrices of the Russian (GigaAM) branch of the hybrid in 4 bits instead of 8.

They are 168 of the 237 MB of the branch.  Codes and block scales are chosen on the inputs the matrices really get, with the closed form of
ParakeetTdt/calibrate_int4.py (GPTQ, least squares, coordinate descent); the constant part of the error goes into the bias.  Plain rounding is not
good enough here: it cost about one point of word error rate when the whole branch was rounded.  Attention, convolution and the joint stay in 8 bits.

usage: python calibrate_russian_int4.py <hybrid folder> <new folder> --audio <folder with Russian *.wav, 16 kHz mono> [--clips 240] [--work <folder>]
  Two steps: the statistics on the processor (ONNX Runtime 1.32; 240 clips: 5 minutes, 1.4 GB), then the codes on a CUDA GPU (torch; 2 minutes, 3 GB).
  With --work the statistics stay in that folder and are used again: the first step runs alone with --statistics-only, so the two can use different
  Python environments.  ONNX Runtime 1.24 crashes on the graph.
  Do not use clips the result is evaluated on.  Every second clip gets pink noise 8 to 20 dB below the speech, a third a pause in front.
"""
import argparse
import glob
import importlib.util
import json
import os
import shutil
import sys
import tempfile

import numpy as np
import onnx
from onnx import helper as h
from onnx import numpy_helper as nh

RATE, FRAME, LONGEST = 16000, 1280, 12
DONE = "statistics.npz"                    # written last: the folder is complete
SMALL = ("decoder_joint-model.onnx", "nemo128.onnx", "vocab.txt", "config.json")


def attributes(node):
    return {a.name: h.get_attribute_value(a) for a in node.attribute}


def branches(model):
    fork = next(n for n in model.graph.node if n.op_type == "If" and n.name == "m_if")
    graphs = {a.name: a.g for a in fork.attribute}
    return fork, graphs["then_branch"], graphs["else_branch"]


def feed_forward(russian):
    """matrices between a layer and its four times wider inside"""
    wide = {3072, 4096}
    return [n for n in russian.node if n.op_type == "MatMulNBits" and wide & {attributes(n)["K"], attributes(n)["N"]}]


def pink(rng, count):
    f = np.fft.rfftfreq(count, 1 / RATE)
    x = np.fft.irfft((rng.normal(size=len(f)) + 1j * rng.normal(size=len(f))) / np.sqrt(np.maximum(f, 40)), count)
    return x / np.sqrt((x ** 2).mean())


def clips(folder, count):
    import soundfile as sf
    files = sorted(glob.glob(os.path.join(folder, "**", "*.wav"), recursive=True))
    if not files:
        sys.exit(f"no *.wav in {folder}")
    rng = np.random.default_rng(5)
    for i, f in enumerate(files[::max(1, len(files) // count)][:count]):
        x, rate = sf.read(f)
        if rate != RATE or x.ndim != 1:
            sys.exit(f"{f}: 16 kHz mono expected")
        x = x[:LONGEST * RATE]
        if rng.random() < 0.3:
            x = np.concatenate([rng.normal(0, 1, int(RATE * rng.uniform(0.3, 1.5))) * 10 ** (rng.uniform(-75, -50) / 20), x])
        if i % 2:
            x = x + pink(rng, len(x)) * np.sqrt((x ** 2).mean()) * 10 ** (-rng.uniform(8, 20) / 20)
        x = (x * 10 ** (rng.uniform(-15, 3) / 20)).clip(-1, 1)
        if len(x) >= RATE:
            yield f, x[:len(x) // FRAME * FRAME].astype(np.float32)


def statistics(source, work, audio, count):
    """second moments H<i>.npy of the inputs; their means, the frames seen and which matrix reads which input in DONE"""
    import onnxruntime as ort
    model = onnx.load(os.path.join(source, "encoder-model.onnx"), load_external_data=False)
    fork, other, russian = branches(model)
    matrices = feed_forward(russian)
    width = {n.input[0]: attributes(n)["K"] for n in matrices}
    names, f32 = list(width), onnx.TensorProto.FLOAT
    model.graph.initializer.append(nh.from_array(np.zeros(1, np.float32), "stat_none"))
    for i, name in enumerate(names):                                            # both bodies of an If have the same outputs
        for graph, value, suffix in ((russian, name, "ru"), (other, "stat_none", "rest")):
            graph.node.append(h.make_node("Identity", [value], [f"stat{i}_{suffix}"]))
            graph.output.append(h.make_tensor_value_info(f"stat{i}_{suffix}", f32, None))
        fork.output.append(f"stat{i}")
        model.graph.output.append(h.make_tensor_value_info(f"stat{i}", f32, None))
    options = ort.SessionOptions()
    options.log_severity_level, options.enable_cpu_mem_arena = 3, False
    handle, path = tempfile.mkstemp(suffix=".onnx", dir=source)                   # next to the external data
    os.close(handle)
    try:
        onnx.save(model, path)
        encoder = ort.InferenceSession(path, options)
    finally:
        os.remove(path)
    mel = ort.InferenceSession(os.path.join(source, "nemo128.onnx"), options)
    with open(os.path.join(source, "config.json"), encoding="utf-8") as f:
        language = json.load(f)["language"]
    told = np.zeros((1, language["slots"]), np.float32)
    told[0, language["languages"].index("ru") + 1] = 1
    moments = [np.lib.format.open_memmap(os.path.join(work, f"H{i}.npy"), "w+", np.float32, (width[n], width[n])) for i, n in enumerate(names)]
    sums, frames, waiting = [np.zeros(width[n]) for n in names], np.zeros(len(names)), [[] for _ in names]

    def add_up():
        for total, rows in zip(moments, waiting):
            if rows:
                x = np.concatenate(rows)
                total += x.T @ x
                rows.clear()

    for k, (f, x) in enumerate(clips(audio, count)):
        features, length = mel.run(["features", "features_lens"], {"waveforms": x[None], "waveforms_lens": np.array([len(x)])})
        rows = encoder.run([f"stat{i}" for i in range(len(names))], {"audio_signal": features, "length": length, "language_vector": told})
        if rows[0].ndim < 2:
            print(f"left out, not taken for Russian: {f}")
            continue
        for i, y in enumerate(rows):
            y = y.reshape(-1, width[names[i]])
            waiting[i].append(y), np.add(sums[i], y.sum(0), out=sums[i])
            frames[i] += len(y)
        if k % 12 == 11:
            add_up()
    add_up()
    for m in moments:
        m.flush()
    np.savez(os.path.join(work, DONE), matrices=np.array([n.name for n in matrices]), inputs=np.array([names.index(n.input[0]) for n in matrices]),
             frames=frames, **{f"mean{i}": x / f for i, (x, f) in enumerate(zip(sums, frames))})
    print(f"{len(matrices)} matrices, {int(frames[0])} frames")


def quantise(source, target, work):
    import torch
    seen = np.load(os.path.join(work, DONE))
    frames = seen["frames"]
    where = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "ParakeetTdt", "calibrate_int4.py")
    spec = importlib.util.spec_from_file_location("calibrate_int4", where)
    calibrate = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(calibrate)

    model = onnx.load(os.path.join(source, "encoder-model.onnx"), load_external_data=False)
    init = {i.name: i for i in model.graph.initializer}
    data = np.memmap(os.path.join(source, "encoder-model.onnx.data"), np.uint8, "r")

    def value(name):
        i = init[name]
        place = {e.key: e.value for e in i.external_data}
        if not place:
            return nh.to_array(i)
        start = int(place["offset"])
        raw = data[start:start + int(place["length"])].tobytes()
        return np.frombuffer(raw, h.tensor_dtype_to_np_dtype(i.data_type)).reshape(tuple(i.dims))

    nodes, new, gpu, errors = {n.name: n for n in branches(model)[2].node}, [], {"device": "cuda", "dtype": torch.float64}, []
    for name, s in zip(seen["matrices"].tolist(), seen["inputs"].tolist()):
        n = nodes[name]
        a = attributes(n)
        k, rows = a["K"], a["N"]
        zero = value(n.input[3]).reshape(rows, -1, 1).astype(np.float32) if len(n.input) > 3 and n.input[3] else 128
        w = (value(n.input[1]).astype(np.float32) - zero) * value(n.input[2]).reshape(rows, -1, 1)
        w = torch.tensor(w.reshape(rows, -1)[:, :k], device="cuda")
        mean = torch.tensor(seen[f"mean{s}"], **gpu)
        cov = torch.tensor(np.load(os.path.join(work, f"H{s}.npy")), **gpu) / frames[s] - torch.outer(mean, mean)
        q, scale = calibrate.quantise(w, cov, 32)
        error = (w - (q - 8) * scale[:, torch.arange(k, device="cuda") // 32]).double()
        errors.append(float(((error @ cov) * error).sum() / ((w.double() @ cov) * w.double()).sum()))
        bias = (error @ mean).float().cpu().numpy()
        if len(n.input) > 5 and n.input[5]:
            bias = bias + value(n.input[5])
        codes = q.byte().cpu().numpy().reshape(rows, -1, 32)
        new += [nh.from_array(codes[..., 0::2] | (codes[..., 1::2] << 4), name + "_Q4"),
                nh.from_array(scale.cpu().numpy().astype(np.float32), name + "_scales"), nh.from_array(bias.astype(np.float32), name + "_bias")]
        n.CopyFrom(h.make_node("MatMulNBits", [n.input[0], name + "_Q4", name + "_scales", "", "", name + "_bias"], list(n.output), name=name,
                               domain="com.microsoft", K=k, N=rows, bits=4, block_size=32, accuracy_level=4))
    print(f"error at the output of a matrix: {np.mean(errors):.2%} of its power on average, {np.max(errors):.2%} at most")

    used = {i.name for i in model.graph.input}

    def visit(graph):
        for n in graph.node:
            used.update(n.input)
            for x in n.attribute:
                if x.type == onnx.AttributeProto.GRAPH:
                    visit(x.g)
    visit(model.graph)
    kept = [nh.from_array(np.array(value(i.name)), i.name) for i in model.graph.initializer if i.name in used]
    del model.graph.initializer[:]
    model.graph.initializer.extend(kept + new)
    os.makedirs(target, exist_ok=True)
    for f in ("encoder-model.onnx", "encoder-model.onnx.data"):
        if os.path.exists(os.path.join(target, f)):
            os.remove(os.path.join(target, f))
    onnx.save(model, os.path.join(target, "encoder-model.onnx"), save_as_external_data=True, location="encoder-model.onnx.data", size_threshold=1024)
    for f in SMALL:
        shutil.copy2(os.path.join(source, f), os.path.join(target, f))
    print(f"{target}: weights {len(data) / 1e6:.0f} -> {os.path.getsize(os.path.join(target, 'encoder-model.onnx.data')) / 1e6:.0f} MB")


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("source"), a.add_argument("target"), a.add_argument("--audio"), a.add_argument("--clips", type=int, default=240)
    a.add_argument("--work", help="folder the statistics stay in; default: a temporary one"), a.add_argument("--statistics-only", action="store_true")
    o = a.parse_args()
    if os.path.abspath(o.source) == os.path.abspath(o.target):
        sys.exit("the target folder must not be the source folder")
    if o.statistics_only and not o.work:
        sys.exit("--statistics-only needs --work")
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
        work = o.work or temporary
        os.makedirs(work, exist_ok=True)
        if not os.path.exists(os.path.join(work, DONE)):
            if not o.audio:
                sys.exit("--audio is needed: there are no statistics yet")
            statistics(o.source, work, o.audio, o.clips)
        if not o.statistics_only:
            quantise(o.source, o.target, work)


if __name__ == "__main__":
    main()
