"""Fits the language classifier of the hybrid (cached_encoder.py --language): Russian goes to the GigaAM branch, everything else to the Parakeet top.

Linear discriminant analysis in closed form over the output frames of Parakeet layer 11, behind which the graph forks: one class per language and one
for silence, a common covariance.  Every clip gives one window of 1.5 to 6 s; two of five start with 0.5 to 2 s of silence, because a stream decides in
the pauses as well, and every second one gets pink noise 8 to 20 dB below the speech.  Russian needs many voices: with 60 clips the classifier lost
twice as many short Russian windows as with 500.

usage: python fit_fork_language.py <hybrid folder> <audio folder> <out.npz> [--clips 60] [--russian 500]
  hybrid folder  the export (tools/converters/Alloy) or any build of cached_encoder.py; only its first 12 layers run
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

RATE, FRAME, WIDTH = 16000, 1280, 1024
TAPS = ("l11_out", "p_/layers.11/norm_out/LayerNormalization_output_0")          # in a build of cached_encoder.py, in the export
SHRINK = 0.1


def trunk_session(folder):
    """the encoder up to the fork"""
    model = onnx.load(os.path.join(folder, "encoder-model.onnx"), load_external_data=False)
    made = {o for n in model.graph.node for o in n.output}
    tap = next(t for t in TAPS if t in made)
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


def pink(rng, count):
    f = np.fft.rfftfreq(count, 1 / RATE)
    x = np.fft.irfft((rng.normal(size=len(f)) + 1j * rng.normal(size=len(f))) / np.sqrt(np.maximum(f, 40)), count)
    return x / np.sqrt((x ** 2).mean())


def windows(files, rng):
    """the window and, per frame of 80 ms, the level of its speech alone in dB"""
    for i, f in enumerate(files):
        speech = sf.read(f)[0][RATE // 4:][:int(RATE * rng.uniform(1.5, 6))]         # past the silence many clips start with
        silent = int(rng.integers(6, 25)) * FRAME if rng.random() < 0.4 else 0
        w = np.concatenate([rng.normal(0, 1, silent) * 10 ** (rng.uniform(-75, -48) / 20), speech])
        if i % 2:
            w = w + pink(rng, len(w)) * np.sqrt((w ** 2).mean()) * 10 ** (-rng.uniform(8, 20) / 20)
        if len(w) >= RATE:
            whole = len(w) // FRAME * FRAME
            alone = np.concatenate([np.zeros(silent), speech])[:whole].reshape(-1, FRAME)
            yield w[:whole].astype(np.float32), 10 * np.log10((alone ** 2).mean(1) + 1e-12)


def main():
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("model"), a.add_argument("audio"), a.add_argument("target")
    a.add_argument("--clips", type=int, default=60), a.add_argument("--russian", type=int, default=500)
    o = a.parse_args()
    trunk, mel = trunk_session(o.model), ort.InferenceSession(os.path.join(o.model, "nemo128.onnx"))
    languages = [l for l in sorted(os.listdir(o.audio)) if glob.glob(os.path.join(o.audio, l, "*.wav"))]
    classes, rng = languages + ["sil"], np.random.default_rng(3)
    count, mean, S = np.zeros(len(classes)), np.zeros((len(classes), WIDTH)), np.zeros((WIDTH, WIDTH))
    for i, l in enumerate(languages):
        for w, level in windows(sorted(glob.glob(os.path.join(o.audio, l, "*.wav")))[:o.russian if l == "ru" else o.clips], rng):
            features, length = mel.run(["features", "features_lens"], {"waveforms": w[None], "waveforms_lens": np.array([len(w)])})
            x = trunk.run(None, {"audio_signal": features, "length": length})[0][0].astype(np.float64)
            level = level[:len(x)]
            x = x[:len(level)]
            top = np.sort(level)[-max(1, len(level) // 10)]
            for c, rows in ((i, level > top - 30), (len(languages), level < top - 50)):
                count[c] += rows.sum()
                mean[c] += x[rows].sum(0)
                S += x[rows].T @ x[rows]
        print(f"{l}: {int(count[i])} frames", flush=True)
    mean /= count[:, None]
    S = (S - (mean * count[:, None]).T @ mean) / count.sum()
    W = np.linalg.solve(S + SHRINK * np.trace(S) / WIDTH * np.eye(WIDTH), mean.T)
    np.savez(o.target, W=W.astype(np.float32), b=(-0.5 * np.einsum("ij,ji->i", mean, W)).astype(np.float32), classes=np.array(classes))
    print(f"{o.target}: {len(classes)} classes, {int(count.sum())} frames, {int(count[-1])} of silence")


if __name__ == "__main__":
    main()
