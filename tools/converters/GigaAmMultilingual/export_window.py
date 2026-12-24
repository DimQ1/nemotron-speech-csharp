"""Export GigaAM-Multilingual-v2 in its full-context mode with a cached left context, as a folder ParakeetTdtRecognizer runs.

    python -I export_window.py --dl <download folder> --out <output folder> [--context 62] [--right 1.28] [--chunk 0.64]

The chunked mode of the model (export_streaming.py) sees at most 640 ms of future audio, on average half of it.  The model was trained
without chunks too, and in that mode a window works as it does for Parakeet: the frames after the committed boundary are encoded again on
every step with all the audio there is, the frames before it are read from a cache.  The files follow the Parakeet folder format:

  nemo128.onnx              waveforms [1,N], waveforms_lens [1] -> features / log_mel [1,64,N/160+1], features_lens
                            (frame k is centred on sample 160 k; the model's own frame j is row j+1)
  encoder-model.onnx        audio_signal [1,64,M] of the whole window, length [1], language_vector [1,32] (default: slot 0 = auto),
                            cache_kNN, cache_vNN, cache_cNN [1,Tc,W]: attention keys, gated values and convolution inputs of layer NN for the
                            first Tc rows of the window, one row per 80 ms (two 40 ms frames side by side, or one frame of the middle stage)
                            -> outputs [1,320,T] (40 ms frames, zero where they came from the cache), encoded_lengths [1], new_kNN, new_vNN, new_cNN
  decoder_joint-model.onnx  the RNN-T head in the shape of a TDT one: durations 0 (token) and 1 (blank)
  vocab.txt, config.json    model_type nemo-conformer-tdt, encoder_frame_samples 640, window_align_samples 1280, cached_left_frames, languages
"""
from __future__ import annotations

import argparse
import json
import shutil
import sys
import warnings
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import numpy as np
import onnx
import torch
import torch.nn.functional as F
from onnx import numpy_helper
from torch import nn

from upstream import load_model

FRAMES_PER_ROW = 2      # 40 ms frames in a cached row
LEAD_ROWS = 2           # cached rows the causal subsampling needs before the first new frame


class Rotate(torch.autograd.Function):
    """rotary positions of x [1, T, heads * D] with interleaved pairs, counted from position [1]: one operator of ONNX Runtime"""

    @staticmethod
    def forward(ctx, x, position, cos, sin, heads):
        y = x.unflatten(-1, (heads, cos.shape[1], 2))
        rows = torch.arange(x.shape[1]) + position
        a, b, c, s = y[..., 0], y[..., 1], cos[rows][:, None], sin[rows][:, None]
        return torch.stack((a * c - b * s, a * s + b * c), -1).flatten(-3)

    @staticmethod
    def symbolic(g, x, position, cos, sin, heads):
        return g.op("com.microsoft::RotaryEmbedding", x, position, cos, sin, interleaved_i=1, num_heads_i=heads).setType(x.type())


class RmsNorm(torch.autograd.Function):
    @staticmethod
    def forward(ctx, x, weight, eps):
        return x * torch.rsqrt((x * x).mean(-1, keepdim=True) + eps) * weight

    @staticmethod
    def symbolic(g, x, weight, eps):
        return g.op("SimplifiedLayerNormalization", x, weight, axis_i=-1, epsilon_f=eps, stash_type_i=1).setType(x.type())


class FeedForward(nn.Module):
    """
    in_proj, SwishR, out_proj with the constants of the activation moved into the matrices around it: silu(a x - b) - c x + d is, with z = a x - b,
    z (sigmoid(z) - c / a) + constant.  Three operators on the widest tensors of the network instead of six, the same function.
    """

    A, B, C, D = 0.683202862739563, 0.31602001190185547, 0.012898006476461887, 0.133248575988922

    def __init__(self, source):
        super().__init__()
        a, b, c, d = self.A, self.B, self.C, self.D
        probe = torch.linspace(-9, 9, 37)
        assert torch.allclose(source.activation(probe), F.silu(a * probe - b) - c * probe + d), "another activation"
        w = source.out_proj.weight
        self.register_buffer("w1", source.in_proj.weight * a)
        self.register_buffer("b1", source.in_proj.bias * a - b)
        self.register_buffer("w2", w.clone())
        self.register_buffer("b2", source.out_proj.bias + (w.double().sum(1) * (d - c * b / a)).to(w.dtype))

    def forward(self, x):
        z = F.linear(x, self.w1, self.b1)
        return F.linear(z * (z.sigmoid() - self.C / self.A), self.w2, self.b2)


class WindowEncoder(nn.Module):
    """Works on [T, C]; every size but T is a Python number, so that the graph carries no arithmetic on shapes."""

    def __init__(self, model, head="e2e"):
        super().__init__()
        enc = model.encoder
        self.frontend, self.stacks, self.ds = enc.encoder_embed, enc.encoder.encoders, [int(d) for d in enc.downsampling_factor]
        self.film, self.out_norm, self.language, self.fusion = enc.language_film, enc.encoder.out_norm, model.language_embedding, model.language_fusion
        self.project = model.heads[head].joint.enc
        self.dims = [stack.layers[0].norm.weight.shape[0] for stack in self.stacks]
        self.width = self.frontend.out.out_features            # of a 40 ms frame between the stages
        table = next(iter(enc.encoder.rope_bank.tables.values()))
        self.register_buffer("cos", table.cos[0, 0].clone(), persistent=False)
        self.register_buffer("sin", table.sin[0, 0].clone(), persistent=False)
        self.feed_forward = nn.ModuleList(FeedForward(f) for stack in self.stacks for layer in stack.layers for f in (layer.feed_forward1, layer.feed_forward2))
        self.widths = {}
        for number, (d, layer) in enumerate((d, layer) for d, stack in zip(self.ds, self.stacks) for layer in stack.layers):
            rows, attn = FRAMES_PER_ROW // d, layer.self_attn
            self.widths |= {f"k{number:02}": rows * attn.heads * attn.qdim, f"v{number:02}": rows * attn.heads * attn.vdim,
                            f"c{number:02}": rows * layer.norm.weight.shape[0]}

    def empty(self, rows=0):
        return [torch.zeros(1, rows, w) for w in self.widths.values()]

    @staticmethod
    def rows(x, axis=0):
        return torch._shape_as_tensor(x)[axis:axis + 1]

    def embed(self, mel, length, cached):
        """the new 40 ms frames [T, C] and how many of them hold audio"""
        lead = torch.clamp(cached, max=LEAD_ROWS)
        first = 8 * (cached - lead)
        mel = mel[:, :, 1:].transpose(1, 2)[:, first:]
        count = (length - 2 - first).clamp_min(0)                     # the last two centred frames reach over the end of the audio
        f = self.frontend
        ok = lambda n, x, axis: (torch.arange(self.rows(x, axis)[0]) < n).to(mel.dtype)
        x = (mel * ok(count, mel, 1)[None, :, None])[:, None]
        for i, conv in enumerate((f.conv1, f.conv2, f.conv3)):
            x = f.activation(F.conv2d(F.pad(x, (1, 1, 2, 0) if i == 0 else (0, 0, 1, 0)), conv.weight, conv.bias, conv.stride))
            if i:
                count = torch.div(count + 1, 2, rounding_mode="floor")
            x = x * ok(count, x, 2)[None, None, :, None]
        n = f.convnext
        y = F.conv2d(F.pad(x, (1, 1, 2, 0)), n.depthwise_conv.weight, n.depthwise_conv.bias, groups=n.depthwise_conv.groups).permute(0, 2, 3, 1)
        y = F.linear(y, n.pointwise_conv1.weight[:, :, 0, 0], n.pointwise_conv1.bias)       # 1x1 convolutions as matrix products
        y = F.linear(n.activation(y), n.pointwise_conv2.weight[:, :, 0, 0], n.pointwise_conv2.bias)
        x = f.out((x + y.permute(0, 3, 1, 2)).transpose(1, 2).reshape(-1, f.out.in_features)) * ok(count, x, 2)[:, None]
        return x[2 * lead:], count - 2 * lead

    def layer(self, layer, ff, x, cache, mask, row_ok, frames, start):
        """x [T, C]; cache [k, v, c] of the rows before it; mask [1, 1, H]; frames = frames of the window that hold audio"""
        original, width = x, layer.norm.weight.shape[0]
        x = x + ff[0](x)
        a = layer.self_attn
        inner = a.heads * a.qdim
        q, k = a.qk_in_proj(RmsNorm.apply(original, a.in_norm.weight, a.in_norm.eps)).split(inner, -1)
        v, gate_in, gate_out = a.vg_in_proj(x).split(a.heads * a.vdim, -1)
        v = v * gate_in.sigmoid()
        new = [k, v]
        k, v = torch.cat((cache[0], k)), torch.cat((cache[1], v))
        q = Rotate.apply(q[None], start, self.cos, self.sin, a.heads).reshape(-1, a.heads, a.qdim).transpose(0, 1) * a.qdim ** -0.5
        k = Rotate.apply(k[None], torch.zeros(1, dtype=torch.int64), self.cos, self.sin, a.heads).reshape(-1, a.heads, a.qdim).permute(1, 2, 0)
        w = (q @ k + mask).softmax(-1) @ v.reshape(-1, a.heads, a.vdim).transpose(0, 1)
        x = x + a.out_proj(w.transpose(0, 1).reshape(-1, a.heads * a.vdim) * gate_out.sigmoid())
        m = layer.conv_module
        y, gate = m.in_proj(x).split(width, -1)
        y = y * row_ok
        new.append(y)
        y = torch.cat((cache[2], y))
        mean = y.sum(0, keepdim=True) * frames * m.weighted_mean.weights
        r = m.context
        before = torch.clamp(start, max=r)[0]                         # the r rows before the new ones, zeros at the start and the end of the window
        y = F.pad(y[start - before:], (0, 0, r - before, r))
        y = F.conv1d(y.t()[None], m.depthwise_conv.weight, m.depthwise_conv.bias, groups=width).reshape(width, -1).t()
        x = x + m.out_proj((y + mean) * gate.sigmoid())
        x = x + ff[1](x)
        return RmsNorm.apply(original * 3 + x, layer.norm.weight, layer.norm.eps * 16), new      # the norm of original + (x - original) / 4

    def forward(self, audio_signal, length, language_vector, *caches):
        cached = self.rows(caches[0], 1)
        emb = self.language.forward_for_export(language_vector)
        x, count = self.embed(audio_signal, length, cached)
        frames = self.rows(x)
        x = torch.cat((x, x.new_zeros(1, self.width)))[:torch.div(frames + 1, 2, rounding_mode="floor") * 2]
        number, new = 0, []
        for d, stack, width in zip(self.ds, self.stacks, self.dims):
            rows = FRAMES_PER_ROW // d
            start = cached * rows
            here = torch.div(count + d - 1, d, rounding_mode="floor")
            if d > 1:
                x = x * (torch.arange(self.rows(x)[0]) < count).to(x.dtype)[:, None]
            x = x.reshape(-1, self.width * d)
            ok = (torch.arange((start + self.rows(x))[0]) < start + here).to(x.dtype)
            mask = ((ok - 1) * 1e4)[None, None]
            row_ok = ok[start:][:, None]
            share = 1 / (start + here).to(x.dtype).clamp_min(1.0)
            residual = x
            x = stack.proj(x)
            bypass = stack.residual_scales[0] * x
            x = stack.input_scale * x
            for i, layer in enumerate(stack.layers):
                names = list(self.widths.values())[3 * number:3 * number + 3]
                cache = [c.reshape(-1, w // rows) for c, w in zip(caches[3 * number:3 * number + 3], names)]
                x, rows_new = self.layer(layer, self.feed_forward[2 * number:2 * number + 2], x, cache, mask, row_ok, share, start)
                new += [r.reshape(1, -1, w) for r, w in zip(rows_new, names)]
                if str(number) in self.film.projections:
                    gamma, beta = self.film.projections[str(number)](emb).split(width, -1)
                    x = x * (1 + gamma) + beta
                bypass = bypass + stack.residual_scales[i + 1] * x
                number += 1
            x = residual + stack.proj(bypass, transpose=True)
            x = x.reshape(-1, self.width)
        x = self.out_norm(x[:frames])
        x = self.project(x + self.fusion.kernel(torch.cat((x, emb.expand(frames[0], -1)), -1)))
        x = torch.cat((x.new_zeros(cached[0] * FRAMES_PER_ROW, self.project.out_features), x))
        return (x.t()[None], cached * FRAMES_PER_ROW + count, *new)


class LogMel(nn.Module):
    """The model's log-mel features on frames centred on every 160th sample (zeros beyond the audio)."""

    def __init__(self, extractor):
        super().__init__()
        mel = extractor.featurizer[0]
        n = mel.spectrogram.window.shape[0]
        angle = 2 * np.pi * np.arange(n // 2 + 1)[:, None] * np.arange(n)[None] / n
        basis = np.concatenate((np.cos(angle), np.sin(angle))) * mel.spectrogram.window.double().numpy()[None]
        self.register_buffer("basis", torch.from_numpy(basis.astype(np.float32))[:, None])
        self.register_buffer("filters", mel.mel_scale.fb.clone())
        self.n = n

    def forward(self, waveforms, waveforms_lens):
        s = F.conv1d(F.pad(waveforms[:, None], (self.n // 2, self.n // 2)), self.basis, stride=160)
        re, im = s.chunk(2, 1)
        x = (re * re + im * im).transpose(1, 2) @ self.filters
        x = x.clamp(1e-9, 1e9).log().transpose(1, 2)
        return x, torch.div(waveforms_lens, 160, rounding_mode="floor") + 1, x * 1.0


class DecoderJoint(nn.Module):
    """RNN-T head behind the interface of a TDT one, several frames per run; states keep the recognizer's [2,1,640]"""

    def __init__(self, head):
        super().__init__()
        self.embed, self.lstm, self.pred, self.out, self.blank = head.decoder.embed, head.decoder.lstm, head.joint.pred, head.joint.joint_net[1], head.decoder.blank_id

    def forward(self, encoder_outputs, targets, target_length, input_states_1, input_states_2):
        n = self.lstm.hidden_size
        g, (h, c) = self.lstm(self.embed(targets.long()).transpose(0, 1), (input_states_1[:1, :, :n].contiguous(), input_states_2[:1, :, :n].contiguous()))
        logits = self.out(F.relu(encoder_outputs.transpose(1, 2) + self.pred(g)))
        blank = (logits.argmax(-1, keepdim=True) == self.blank).to(logits.dtype)
        pack = lambda s: F.pad(s, (0, 640 - n, 0, 0, 0, 1))
        return torch.cat((logits, 1 - blank, blank), -1)[:, :, None], target_length, pack(h), pack(c)


def matmul_linear(x, weight, bias=None):
    """torch.nn.functional.linear as MatMul + Add also for two dimensions: the 4-bit quantizer does not take a Gemm"""
    x = x @ weight.t()
    return x if bias is None else x + bias


def export(module, path, args, inputs, outputs, axes):
    path.parent.mkdir(parents=True, exist_ok=True)
    linear, F.linear = F.linear, matmul_linear
    try:
        with torch.no_grad(), warnings.catch_warnings():
            warnings.simplefilter("ignore")
            torch.onnx.export(module, args, str(path), input_names=inputs, output_names=outputs, dynamic_axes=axes, opset_version=17, dynamo=False, do_constant_folding=True)
    finally:
        F.linear = linear


def optional_inputs(model, defaults):
    """gives inputs a default value: an initializer of the same name"""
    for name, value in defaults.items():
        model.graph.initializer.append(numpy_helper.from_array(value, name))


def main():
    a = argparse.ArgumentParser()
    a.add_argument("--dl", required=True)
    a.add_argument("--out", required=True)
    a.add_argument("--head", default="e2e", choices=["e2e", "raw"])
    a.add_argument("--context", type=int, default=62, help="cached left context in rows of 80 ms")
    a.add_argument("--right", type=float, default=1.28, help="look-ahead before a token is final, in seconds")
    a.add_argument("--chunk", type=float, default=0.64, help="new audio per step, in seconds")
    a.add_argument("--warmup", type=float, default=0, help="audio a stream needs before its first token is final, besides the look-ahead, in seconds")
    a.add_argument("--onset", type=float, default=0, help="look-ahead of the first word of an utterance, when longer than --right, in seconds")
    o = a.parse_args()
    dl, out = Path(o.dl), Path(o.out)
    out.mkdir(parents=True, exist_ok=True)
    _, model, _ = load_model(dl)
    head = model.heads[o.head]

    export(LogMel(model.preprocessor), out / "nemo128.onnx", (torch.randn(1, 16000), torch.tensor([16000])), ["waveforms", "waveforms_lens"], ["features", "features_lens", "log_mel"],
           {"waveforms": {1: "N"}, "features": {2: "M"}, "log_mel": {2: "M"}})
    export(DecoderJoint(head).eval(), out / "decoder_joint-model.onnx",
           (torch.zeros(1, 320, 3), torch.zeros(1, 1, dtype=torch.int32), torch.ones(1, dtype=torch.int32), torch.zeros(2, 1, 640), torch.zeros(2, 1, 640)),
           ["encoder_outputs", "targets", "target_length", "input_states_1", "input_states_2"], ["outputs", "prednet_lengths", "output_states_1", "output_states_2"],
           {"encoder_outputs": {2: "T"}, "outputs": {1: "T"}})

    encoder = WindowEncoder(model, o.head).eval()
    names = list(encoder.widths)
    tmp = out / "_tmp"
    auto = torch.zeros(1, 32)
    auto[0, 0] = 1
    export(encoder, tmp / "e.onnx", (torch.randn(1, 64, 8 * 12 + 1) - 8, torch.tensor([8 * 12 + 1]), auto, *encoder.empty(4)),
           ["audio_signal", "length", "language_vector", *("cache_" + n for n in names)], ["outputs", "encoded_lengths", *("new_" + n for n in names)],
           {"audio_signal": {2: "M"}, "outputs": {2: "T"}} | {"cache_" + n: {1: "Tc"} for n in names} | {"new_" + n: {1: "Tq"} for n in names})
    m = onnx.load(str(tmp / "e.onnx"))
    shutil.rmtree(tmp)
    optional_inputs(m, {"language_vector": auto.numpy()} | {"cache_" + n: np.zeros((1, 0, w), np.float32) for n, w in encoder.widths.items()})
    for old in out.glob("encoder-model.onnx*"):
        old.unlink()
    onnx.save_model(m, str(out / "encoder-model.onnx"), save_as_external_data=True, all_tensors_to_one_file=True, location="encoder-model.onnx.data", size_threshold=1024)

    import sentencepiece as spm
    sp = spm.SentencePieceProcessor(model_file=str(dl / Path(model.cfg.decodings[o.head].model_path).name))
    assert sp.get_piece_size() == head.decoder.blank_id
    lines = [f"{sp.id_to_piece(i)} {i}" for i in range(sp.get_piece_size())] + [f"<blk> {head.decoder.blank_id}"]
    (out / "vocab.txt").write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    config = {
        "model_type": "nemo-conformer-tdt", "source": "ai-sage/GigaAM-Multilingual-v2", "license": "MIT", "head": o.head,
        "features_size": 64, "subsampling_factor": 4, "encoder_frame_samples": 640, "window_align_samples": 1280, "cached_left_frames": o.context,
        "max_tokens_per_step": int(model.cfg.decodings[o.head].max_symbols_per_step),
        "streaming_defaults": {"right_context_seconds": o.right, "chunk_seconds": o.chunk, "commit_warmup_seconds": o.warmup, "onset_context_seconds": o.onset},
        "fresh_context_after_pause": 1,   # trained on single utterances: after a finished sentence and a pause it says nothing more
        "word_timing": {"token_delay_seconds": 0.18},   # an RNN-T emits a token after its sound: word starts are moved back by this much
        "execution_provider": "cpu",
        "language": {"slots": 32, "auto": 0, "languages": list(model.cfg.language_conditioning.languages), "aliases": {"kz": "kk"}},
    }
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8", newline="\n")
    shutil.copyfile(dl / "LICENSE", out / "LICENSE")
    print("done", out, sum(f.stat().st_size for f in out.iterdir()) // 10**6, "MB")


if __name__ == "__main__":
    main()
