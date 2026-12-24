"""Fits the classifier that takes Ukrainian and Bulgarian back from the Russian branch of the hybrid (cached_encoder.py --language).

Linear discriminant analysis in closed form over the output frames of Parakeet layer 19, the features the hybrid's own language id
reads: one class per language and one for silence, a common covariance.  Every clip gives one window of 3 to 7 s; half of them start
with 0.6 to 3.6 s of digital silence or room noise, because a stream decides in the pauses as well.

usage: python fit_language_veto.py <hybrid folder> <audio folder> <out.npz> [--clips 60]
  audio folder   one sub-folder per language (bg, de, en, ..., uk) with 16 kHz mono *.wav; do not use clips you evaluate on
"""
import argparse
import glob
import os
import tempfile

import numpy as np
import onnx
import onnxruntime as ort
import soundfile as sf

FRAME = 1280


def trunk_session(folder):
    """the encoder up to the input of the language id"""
    path = os.path.join(folder, "encoder-model.onnx")
    model = onnx.load(path, load_external_data=False)
    tap = next(n for n in model.graph.node if n.name.startswith("m_lang") and n.op_type == "MatMul").input[0]
    nodes, need = [], {tap}
    for n in reversed(model.graph.node):
        if need & set(n.output):
            nodes.append(n)
            need |= set(n.input) | {i for a in n.attribute if a.type == onnx.AttributeProto.GRAPH for m in a.g.node for i in m.input}
    del model.graph.node[:], model.graph.output[:]
    model.graph.node.extend(reversed(nodes))
    model.graph.output.append(onnx.helper.make_tensor_value_info(tap, onnx.TensorProto.FLOAT, None))
    options = ort.SessionOptions()
    options.log_severity_level = 3
    handle, cut = tempfile.mkstemp(suffix=".onnx", dir=folder)           # next to the external data
    os.close(handle)
    try:
        onnx.save(model, cut)
        return ort.InferenceSession(cut, options)
    finally:
        os.remove(cut)


def windows(files, rng):
    for f in files:
        w = sf.read(f, dtype="float32")[0][4000:]                          # past the silence many clips start with
        w = w[:int(16000 * rng.uniform(3, 7))]
        silent = 0
        if rng.random() < 0.5:
            silent = int(rng.integers(8, 45))
            level = 0 if rng.random() < 0.3 else 10 ** (rng.uniform(-75, -48) / 20)
            w = np.concatenate([(rng.normal(0, 1, silent * FRAME) * level).astype(np.float32), w])
        if len(w) >= 16000:
            yield silent, w[:len(w) // FRAME * FRAME]


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("model"), a.add_argument("audio"), a.add_argument("target"), a.add_argument("--clips", type=int, default=60)
    o = a.parse_args()
    trunk, mel = trunk_session(o.model), ort.InferenceSession(os.path.join(o.model, "nemo128.onnx"))
    languages = [l for l in sorted(os.listdir(o.audio)) if glob.glob(os.path.join(o.audio, l, "*.wav"))]
    classes, rng = languages + ["sil"], np.random.default_rng(1)
    count, mean, S = np.zeros(len(classes)), np.zeros((len(classes), 1024)), np.zeros((1024, 1024))
    for i, l in enumerate(languages):
        for silent, w in windows(sorted(glob.glob(os.path.join(o.audio, l, "*.wav")))[:o.clips], rng):
            features, length = mel.run(["features", "features_lens"], {"waveforms": w[None], "waveforms_lens": np.array([len(w)])})
            x = trunk.run(None, {"audio_signal": features, "length": length})[0][0].astype(np.float64)
            db = 10 * np.log10((w.reshape(-1, FRAME) ** 2).mean(1) + 1e-12)
            x, at = x[:len(db)], np.arange(min(len(x), len(db)))
            db = db[:len(x)]
            top = db[silent:].max()
            speech, quiet = (at >= silent) & (db > top - 32), (at < silent - 1) | ((at >= silent) & (db < top - 50))
            for c, rows in ((i, speech), (len(languages), quiet)):
                count[c] += rows.sum()
                mean[c] += x[rows].sum(0)
                S += x[rows].T @ x[rows]
        print(f"{l}: {int(count[i])} frames", flush=True)
    mean /= count[:, None]
    S = (S - (mean * count[:, None]).T @ mean) / (count.sum() - len(classes))
    W = np.linalg.solve(S + 0.03 * np.trace(S) / 1024 * np.eye(1024), mean.T)
    np.savez(o.target, W=W.astype(np.float32), b=(-0.5 * np.einsum("ij,ji->i", mean, W)).astype(np.float32), classes=np.array(classes))
    print(f"{o.target}: {len(classes)} classes, {int(count.sum())} frames, {int(count[-1])} of silence")


if __name__ == "__main__":
    main()
