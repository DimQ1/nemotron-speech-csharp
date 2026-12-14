"""Cache-aware streaming step of GigaAM-Multilingual-v2 as an exportable torch module.

The reviewed upstream code (``modeling_gigaam.py`` of ai-sage/GigaAM-Multilingual-v2, MIT) offers a streaming ONNX export whose
encoder keeps, per layer, the *inputs* of the last 32 frames and recomputes their attention keys and values on every step. This
module computes the same function but caches the keys and (gated) values themselves, so that every step projects only the new
frames, and it works on the weights of the upstream modules (no copy, no re-training).

Frame bookkeeping (all derived from the upstream encoder, see ``ZapformerEncoder._stream_geometry``):

* a step consumes exactly one chunk of ``chunk`` encoder frames (4, 8 or 16 = 160, 320, 640 ms of future context) and the
  matching ``4 * chunk`` mel frames; chunks are aligned to the stream start;
* a query sees every frame of its own chunk (also the later ones) and the cached frames of the last 32 stage-1 frames; with
  ``j`` the index of a cached key (oldest first) and ``i`` the index of the query in its chunk, that is ``j >= i``;
* the depthwise convolution sees the cached left neighbours and, inside the chunk, the right ones, never the next chunk;
* RoPE is relative, so positions are counted from the start of the cached window; cached keys are stored un-rotated.
"""
from __future__ import annotations

import torch
from torch import nn
import torch.nn.functional as F

LEFT_CONTEXT = 32


def _rope(x: torch.Tensor, cos: torch.Tensor, sin: torch.Tensor) -> torch.Tensor:
    """Interleaved-pair rotary embedding of ``x`` [B, H, S, D] with cos/sin [1, 1, S, D/2]."""
    b, h, s, d = x.shape
    pair = x.reshape(b, h, s, d // 2, 2)
    x0, x1 = pair[..., 0], pair[..., 1]
    return torch.stack((x0 * cos - x1 * sin, x0 * sin + x1 * cos), dim=-1).reshape(b, h, s, d)


class StepEncoder(nn.Module):
    """Frontend + 25 zapformer layers + language fusion + RNN-T encoder projections for one chunk.

    Inputs:  mel [1, 4*chunk, 64], mel_len [1], cache_valid [1], language_vector [1, 32], caches...
    Outputs: enc_<head> [1, chunk, 320] for every head, encoded_len [1], next caches...
    Caches (in this order): 4 frontend tensors, then per layer key, value, mean, conv.
    """

    def __init__(self, model, heads=("e2e", "raw"), native_conv: bool = True):
        super().__init__()
        enc = model.encoder
        self.frontend = enc.encoder_embed
        self.frontend._export_native_conv = native_conv
        self.stacks = enc.encoder.encoders
        self.downsampling = tuple(int(d) for d in enc.downsampling_factor)
        self.film = enc.language_film
        self.out_norm = enc.encoder.out_norm
        self.language_embedding = model.language_embedding
        self.fusion = model.language_fusion
        self.head_names = tuple(heads)
        self.head_enc = nn.ModuleDict({name: model.heads[name].joint.enc for name in heads})
        # RoPE tables by query dimension (all stages use 64)
        self.rope = enc.encoder.rope_bank.tables
        self.max_seq_len = enc.max_seq_len
        self.qdims = tuple(int(q) for q in enc.qdims)
        self.layer_count = sum(len(s.layers) for s in self.stacks)
        self.cache_names, self.cache_shapes = self._describe_caches(model)

    # ------------------------------------------------------------------ cache description
    def _describe_caches(self, model):
        names, shapes = [], []
        fe = self.frontend
        c1, c2, c3 = fe.conv1.out_channels, fe.conv2.out_channels, fe.conv3.out_channels
        feat = int(model.cfg.preprocessor.features)
        f1 = feat                          # conv1 keeps the 64 frequency bins (pad 1)
        f2 = (f1 - 3) // 2 + 1             # conv2 stride 2, no frequency padding
        f3 = (f2 - 3) // 2 + 1
        names += [f"front_{i}" for i in range(4)]
        shapes += [[1, 1, 2, feat], [1, c1, 1, f1], [1, c2, 1, f2], [1, c3, 2, f3]]
        idx = 0
        for ds, stack in zip(self.downsampling, self.stacks):
            left = LEFT_CONTEXT // ds
            for layer in stack.layers:
                attn = layer.self_attn
                dim = layer.norm.weight.shape[0]
                r = layer.conv_module.context
                names += [f"key_{idx}", f"value_{idx}", f"mean_{idx}", f"conv_{idx}"]
                shapes += [[1, left, attn.heads * attn.qdim], [1, left, attn.heads * attn.vdim], [1, left, dim], [1, dim, r]]
                idx += 1
        return names, shapes

    def zero_caches(self, device="cpu", dtype=torch.float32):
        return [torch.zeros(s, device=device, dtype=dtype) for s in self.cache_shapes]

    # ------------------------------------------------------------------ one layer
    def _layer(self, layer, x, kc, vc, mc, cc, ctx, ctx_f, ctx_cnt, cos, sin, valid, left):
        original = x
        t = x.shape[1]
        x = x + layer.feed_forward1(x)

        attn = layer.self_attn
        heads, qd, vd = attn.heads, attn.qdim, attn.vdim
        q, k_new = attn.qk_in_proj(attn.in_norm(original)).chunk(2, -1)
        v_new, gate_in, gate_out = attn.vg_in_proj(x).chunk(3, -1)
        v_new = v_new * gate_in.sigmoid()
        keys = torch.cat((kc, k_new), dim=1)
        values = torch.cat((vc, v_new), dim=1)
        h = keys.shape[1]
        nk, nv = keys[:, -left:], values[:, -left:]

        q = _rope(q.reshape(1, t, heads, qd).transpose(1, 2), cos[:, :, left:], sin[:, :, left:])
        k = _rope(keys.reshape(1, h, heads, qd).transpose(1, 2), cos, sin)
        v = values.reshape(1, h, heads, vd).transpose(1, 2)
        scores = (q * (qd ** -0.5)) @ k.transpose(-1, -2)
        scores = scores.masked_fill(~ctx[None, None], -10000.0)
        weights = F.softmax(scores, dim=-1)
        out = (weights @ v).transpose(1, 2).reshape(1, t, heads * vd)
        x = x + attn.out_proj(out * gate_out.sigmoid())

        conv = layer.conv_module
        xc, gate = conv.in_proj(x).chunk(2, -1)
        xc = xc * valid.unsqueeze(-1)
        history = torch.cat((mc, xc), dim=1)
        mean = (ctx_f @ history) / ctx_cnt
        mean = mean * conv.weighted_mean.weights
        nm = history[:, -left:]
        r = conv.context
        y = xc.transpose(1, 2)
        joined = torch.cat((cc, y), dim=-1)
        ncc = joined[..., -r:]
        padded = torch.cat((joined, torch.zeros_like(cc)), dim=-1)
        yc = F.conv1d(padded, conv.depthwise_conv.weight, conv.depthwise_conv.bias, groups=y.shape[1])
        x = x + conv.out_proj((yc.transpose(1, 2) + mean) * gate.sigmoid())

        x = x + layer.feed_forward2(x)
        return layer.norm(original + 0.25 * (x - original)), nk, nv, nm, ncc

    # ------------------------------------------------------------------ forward
    def forward(self, mel, mel_len, cache_valid, language_vector, *caches):
        front = list(caches[:4])
        layer_caches = caches[4:]
        emb = self.language_embedding.forward_for_export(language_vector)

        class _S:  # the upstream frontend reads and writes ``state.frontend``
            pass
        state = _S()
        state.frontend = front
        x, enc_len = self.frontend(mel, mel_len, state)
        out_front = list(state.frontend)

        frames = x.shape[1]
        valid_full = torch.arange(frames, device=x.device)[None] < enc_len[:, None]
        out_layers = []
        layer_index = 0
        for ds, stack in zip(self.downsampling, self.stacks):
            left = LEFT_CONTEXT // ds
            if ds > 1:
                x = x * valid_full.unsqueeze(-1)
            x = x.reshape(1, -1, x.shape[-1] * ds)
            ts = x.shape[1]
            valid = valid_full[:, ::ds]
            cv = cache_valid // ds                                     # valid cached frames of this stage
            past_valid = torch.arange(left, device=x.device)[None] >= (left - cv)[:, None]       # [1, left]
            key_valid = torch.cat((past_valid, valid), dim=1)                                    # [1, H]
            qi = torch.arange(ts, device=x.device)[:, None]
            kj = torch.arange(left + ts, device=x.device)[None]
            allowed = (kj >= qi) | (kj >= left)                                                  # [ts, H]
            ctx = allowed & key_valid                                                            # [ts, H]
            ctx_f = ctx.to(x.dtype)[None]
            ctx_cnt = ctx_f.sum(-1, keepdim=True).clamp_min(1.0)
            pos = (torch.arange(left + ts, device=x.device) - left + cv).clamp_min(0)            # [H]
            table = self.rope[f"ed{self.qdims[0]}_S{self.max_seq_len}_b10000"]
            cos = table.cos[0, 0][pos][None, None]
            sin = table.sin[0, 0][pos][None, None]

            original = x
            x = stack.proj(x)
            bypass = stack.residual_scales[0] * x
            x = stack.input_scale * x
            for i, layer in enumerate(stack.layers):
                kc, vc, mc, cc = layer_caches[4 * layer_index: 4 * layer_index + 4]
                x, nk, nv, nm, ncc = self._layer(layer, x, kc, vc, mc, cc, ctx, ctx_f, ctx_cnt, cos, sin, valid, left)
                out_layers += [nk, nv, nm, ncc]
                if self.film is not None:
                    x = self.film(x, layer_index, emb)
                bypass = bypass + stack.residual_scales[i + 1] * x
                layer_index += 1
            x = original + stack.proj(bypass, transpose=True)
            x = x.reshape(1, -1, x.shape[-1] // ds)

        encoded = self.out_norm(x)                                    # [1, T, C]
        if self.fusion is not None:
            encoded = self.fusion(encoded.transpose(1, 2), emb).transpose(1, 2)
        outputs = [self.head_enc[name](encoded) for name in self.head_names]
        return (*outputs, enc_len, *out_front, *out_layers)


class DecoderStep(nn.Module):
    """Prediction network of one head with the joint's prediction projection folded in."""

    def __init__(self, head):
        super().__init__()
        self.embed = head.decoder.embed
        self.lstm = head.decoder.lstm
        self.pred = head.joint.pred

    def forward(self, token, h, c):
        emb = self.embed(token)                                       # [1, 1, 320]
        g, (h, c) = self.lstm(emb.transpose(0, 1), (h, c))
        return self.pred(g.transpose(0, 1)), h, c


class JointStep(nn.Module):
    """relu(enc + pred) -> vocabulary logits, for T encoder frames at one prediction output."""

    def __init__(self, head):
        super().__init__()
        self.out = head.joint.joint_net[1]

    def forward(self, enc, pred):
        return self.out(F.relu(enc + pred))
