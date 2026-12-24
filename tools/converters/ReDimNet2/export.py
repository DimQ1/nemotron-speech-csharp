"""ReDimNet2 (github.com/PalabraAI/redimnet2, MIT) -> one ONNX file: 16 kHz mono waveform [1, n] in, speaker vector out, any length.

    python export.py --source <clone of redimnet2> --checkpoint b3-vb2_vox2_cnc2_v0-lm.pt --output <folder>
    python export.py ... --reference <folder with 16 kHz wav files> <expected.json>     vectors of PyTorch for the C# test

What the export changes, and nothing else: the mel front end of torchaudio becomes one convolution inside the graph (the same spectrum), and weights
under 1e-15 (denormal numbers, a hundred times slower on a processor) become zero. Both are checked here against PyTorch: cosine 1.000000.
"""
import argparse, json, math, sys, types, wave
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch
from onnx import numpy_helper


class MelSpec(torch.nn.Module):
    """torchaudio.transforms.MelSpectrogram with its defaults (power 2, centred, reflect, HTK mel), so torchaudio is not needed."""

    def __init__(self, sample_rate=16000, n_fft=512, win_length=400, hop_length=160, f_min=20, f_max=7600, n_mels=80, window_fn=torch.hamming_window):
        super().__init__()
        self.n_fft, self.win, self.hop = n_fft, win_length, hop_length
        mel = lambda f: 2595.0 * math.log10(1.0 + f / 700.0)
        m = torch.linspace(mel(f_min), mel(f_max), n_mels + 2)
        f = 700.0 * (10.0 ** (m / 2595.0) - 1.0)
        fr = torch.linspace(0, sample_rate // 2, n_fft // 2 + 1)
        d = f[1:] - f[:-1]
        s = f[None] - fr[:, None]
        fb = torch.clamp(torch.minimum(-s[:, :-2] / d[:-1], s[:, 2:] / d[1:]), min=0)
        self.spectrogram = torch.nn.Module()
        self.spectrogram.register_buffer("window", window_fn(win_length))
        self.mel_scale = torch.nn.Module()
        self.mel_scale.register_buffer("fb", fb)

    def forward(self, x):
        z = torch.stft(x, self.n_fft, self.hop, self.win, self.spectrogram.window, center=True, pad_mode="reflect", return_complex=True)
        return ((z.real ** 2 + z.imag ** 2).transpose(-1, -2) @ self.mel_scale.fb).transpose(-1, -2)


class ConvMel(torch.nn.Module):
    """The same mel spectrum with the STFT as one convolution: ONNX Runtime runs it everywhere."""

    def __init__(self, m):
        super().__init__()
        n = m.n_fft
        w = torch.zeros(n)
        p = (n - m.win) // 2
        w[p:p + m.win] = m.spectrogram.window
        k = torch.arange(n // 2 + 1)[:, None] * torch.arange(n)[None] * (2 * math.pi / n)
        self.register_buffer("k", torch.cat([torch.cos(k.double()) * w, -torch.sin(k.double()) * w]).float()[:, None])
        self.register_buffer("fb", m.mel_scale.fb)
        self.hop, self.p = m.hop, n // 2

    def forward(self, x):
        y = torch.nn.functional.conv1d(torch.nn.functional.pad(x[:, None], (self.p, self.p), "reflect"), self.k, stride=self.hop)
        a, b = y.chunk(2, 1)
        return torch.matmul((a * a + b * b).transpose(1, 2), self.fb).transpose(1, 2)


# ReDimNet2+ (github.com/lab260ai/redimnet2-plus): b6 trained for telephone and codecs. The file has the weights only; the shape is b6 without group norms between the stages.
PLUS_PREFIX = "_orig_mod.encoder.model."
PLUS_CONFIG = dict(C=64, F=72, agg_gnorm=False, block_1d_type="conv+att", block_2d_type="basic_resnet", causal="none", compress_tconvs=True, dual_agg=False, emb_bn=False,
                   embed_dim=192, feat_type="tf", fm_weigthing_type="NC", global_context_att=True, group_divisor=1, hop_length=160, out_channels=224, pooling_func="ASTP",
                   return_2d_output=True, spec_in_channels=1, spec_params=dict(do_preemph=True, do_spec_aug=False, norm_signal=True),
                   stages_setup=[[[1, 1], 3, 3, [[3, 3]], 64], [[2, 1], 4, 2, [[3, 3]], 64], [[1, 2], 5, 2, [[3, 3]], 48], [[2, 1], 5, 1, [[3, 3]], 48], [[1, 2], 4, 0.75, [[3, 3]], 32],
                                 [[2, 1], 3, 0.5, [[3, 3]], 24]])


def load(source, checkpoint):
    ta = types.ModuleType("torchaudio")
    ta.transforms = types.ModuleType("torchaudio.transforms")
    ta.transforms.MelSpectrogram = MelSpec
    sys.modules["torchaudio"], sys.modules["torchaudio.transforms"] = ta, ta.transforms
    sys.path.append(str(source))
    from redimnet2.redimnet2 import ReDimNet2Wrap
    d = torch.load(checkpoint, map_location="cpu", weights_only=True)          # never unpickle a foreign checkpoint
    if any(k.startswith(PLUS_PREFIX) for k in d):
        d = {"model_config": PLUS_CONFIG, "state_dict": {k[len(PLUS_PREFIX):]: v for k, v in d.items() if k.startswith(PLUS_PREFIX)}}
    m = ReDimNet2Wrap(**d["model_config"])
    r = m.load_state_dict(d["state_dict"], strict=False)
    assert not r.missing_keys and not r.unexpected_keys, r
    return m.eval()


def test_audio(sec, seed):
    r = np.random.default_rng(seed)
    t = np.arange(int(sec * 16000)) / 16000
    f = 120 + 30 * np.sin(2 * np.pi * .7 * t + seed)
    voice = sum(np.sin(2 * np.pi * np.cumsum(f) / 16000 * k) / k for k in range(1, 20)) * (np.sin(2 * np.pi * 3 * t) > -.3)
    return (voice * .05 + r.normal(0, .002, len(t))).astype(np.float32)[None]


def zero_tiny_weights(path):
    """Denormal weights make a processor crawl: b3 has a few, b6 281,485 of them (4 to 9 s per 3 s of speech, 0.45 s without)."""
    m = onnx.load(path)
    count = 0
    tensors = list(m.graph.initializer) + [a.t for n in m.graph.node for a in n.attribute if a.type == onnx.AttributeProto.TENSOR]
    for i in tensors:
        if i.data_type != onnx.TensorProto.FLOAT:
            continue
        w = numpy_helper.to_array(i)
        tiny = (w != 0) & (np.abs(w) < 1e-15)
        if tiny.any():
            count += int(tiny.sum())
            w = w.copy()
            w[tiny] = 0
            i.CopyFrom(numpy_helper.from_array(w, i.name))
    onnx.save(m, path)
    return count


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--source", type=Path, required=True)
    p.add_argument("--checkpoint", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--id", default="redimnet2-b3")
    p.add_argument("--reference", nargs=2, type=Path, metavar=("WAVS", "JSON"))
    a = p.parse_args()
    torch.set_grad_enabled(False)
    model = load(a.source, a.checkpoint)
    if a.reference:
        out = {}
        for f in sorted(a.reference[0].glob("*.wav")):
            with wave.open(str(f)) as w:
                assert w.getframerate() == 16000 and w.getnchannels() == 1
                x = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(np.float32) / 32768
            e = model(torch.from_numpy(x[None])).numpy()[0]
            out[f.stem] = [round(float(v), 7) for v in e / np.linalg.norm(e)]
        a.reference[1].write_text(json.dumps(out), encoding="utf-8")
        print(len(out), "reference vectors")
        return

    reference = {s: model(torch.from_numpy(test_audio(s, s))).numpy()[0] for s in (1, 2, 3, 5)}
    front = model.spec.torchfbank
    for i, c in enumerate(front):
        if isinstance(c, MelSpec):
            front[i] = ConvMel(c).eval()
    a.output.mkdir(parents=True, exist_ok=True)
    path = a.output / "model.onnx"
    torch.onnx.export(model, (torch.from_numpy(test_audio(3, 0)),), str(path), input_names=["audio"], output_names=["embedding"],
                      dynamic_axes={"audio": {1: "n"}}, opset_version=17, dynamo=False, do_constant_folding=True)
    print("tiny weights set to zero:", zero_tiny_weights(path))
    session = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    for s, u in reference.items():
        v = session.run(None, {"audio": test_audio(s, s)})[0][0]
        c = float(u @ v / np.linalg.norm(u) / np.linalg.norm(v))
        print(f"{s} s: cosine to PyTorch {c:.7f}")
        assert c > 0.999999
    dim = len(next(iter(reference.values())))
    (a.output / "speaker_model.json").write_text(json.dumps({"id": a.id, "dim": dim, "features": "waveform"}, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
