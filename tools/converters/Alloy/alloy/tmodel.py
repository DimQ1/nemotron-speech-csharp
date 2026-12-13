"""NVIDIA Nemotron-3.5-Transcribe-30B-A4B (T): its speech encoder + word-timestamp CTC head from the range-fetched safetensors subset.

The encoder is a 32-layer pre-norm Transformer (d 1280, 10 heads, qk-norm, RoPE on half of each head, feature stacking x8 = 80 ms frames),
the CTC head is `ctc_timestamp.decoder` (upsample x2, 2 transformer layers, 1x1 conv to 23 863 classes, blank last).
Weights are renamed from the NeMo names with the same rules as transformers' conversion_mapping["nemo_speechlm"]; the modules are the
transformers implementation (reference code), only the weights come from `t_enc_ctc.safetensors`.  License of the weights: OpenMDW-1.1."""
from __future__ import annotations

import json
import os
import re

import numpy as np
import torch
from safetensors import safe_open

T_DIR = os.path.join(os.environ.get("ALLOY_WORK", r"E:\Learn\nemotron-speech-csharp\work\alloy"), "phase2", "dl", "transcribe30b")

_REN = [
    (r"^perception\.encoder\.asr_encoder\.", "asr."),
    (r"^ctc_timestamp\.decoder\.transformer\.", "wts."),
    (r"^ctc_timestamp\.decoder\.upsample\.", "wts.upsampler."),
    (r"^ctc_timestamp\.decoder\.decoder_layers\.0\.", "head."),
    (r"^perception\.encoder\.asr_norm\.", "asr_norm."),
    (r"\.pre_encode\.proj\.", ".embedder.projection."),
    (r"\.embed_norm\.", ".input_layer_norm."),
    (r"\.final_norm\.", ".layer_norm."),
    (r"\.norm1\.", ".layer_norm1."),
    (r"\.norm2\.", ".layer_norm2."),
    (r"\.attn\.out_proj\.", ".self_attn.o_proj."),
    (r"\.attn\.q_norm\.", ".self_attn.q_norm."),
    (r"\.attn\.k_norm\.", ".self_attn.k_norm."),
    (r"\.ffn\.net\.0\.", ".mlp.fc1."),
    (r"\.ffn\.net\.3\.", ".mlp.fc2."),
]


def load_t(t_dir: str = T_DIR, dtype=torch.float32, device="cpu"):
    from transformers.models.nemotron3_5_transcribe.configuration_nemotron3_5_transcribe import Nemotron3_5TranscribeConfig
    from transformers.models.nemotron3_5_transcribe.modeling_nemotron3_5_transcribe import (
        Nemotron3_5TranscribeAsrAudioModel, Nemotron3_5TranscribeWordTimestampModel)
    cfg = Nemotron3_5TranscribeConfig.from_pretrained(t_dir)
    asr = Nemotron3_5TranscribeAsrAudioModel(cfg.audio_config.asr_config)
    wts = Nemotron3_5TranscribeWordTimestampModel(cfg.word_timestamp_config)
    head = torch.nn.Conv1d(cfg.word_timestamp_config.hidden_size, cfg.word_timestamp_config.vocab_size, 1)
    asr_norm = torch.nn.LayerNorm(cfg.audio_config.hidden_size)
    sd = {"asr": {}, "wts": {}, "head": {}, "asr_norm": {}}
    with safe_open(os.path.join(t_dir, "t_enc_ctc.safetensors"), framework="pt") as f:
        raw = {k: f.get_tensor(k) for k in f.keys()}
    for k, v in raw.items():
        nk = k
        for pat, rep in _REN:
            nk = re.sub(pat, rep, nk)
        grp, _, rest = nk.partition(".")
        if grp not in sd:
            continue
        if rest.endswith(".attn.w_qkv.weight"):
            q, kk, vv = torch.chunk(v, 3, dim=0)
            base = rest[: -len(".attn.w_qkv.weight")]
            sd[grp][base + ".self_attn.q_proj.weight"] = q
            sd[grp][base + ".self_attn.k_proj.weight"] = kk
            sd[grp][base + ".self_attn.v_proj.weight"] = vv
        else:
            sd[grp][rest] = v
    for m, g in ((asr, "asr"), (wts, "wts"), (head, "head"), (asr_norm, "asr_norm")):
        missing, unexpected = m.load_state_dict({k: v.float() for k, v in sd[g].items()}, strict=False)
        missing = [x for x in missing if "rotary" not in x]
        assert not missing and not unexpected, (g, missing[:5], unexpected[:5])
    mods = [m.to(device=device, dtype=dtype).eval() for m in (asr, wts, head, asr_norm)]
    return cfg, *mods


def feature_extractor(t_dir: str = T_DIR):
    from transformers.models.nemotron_asr_streaming.feature_extraction_nemotron_asr_streaming import NemotronAsrStreamingFeatureExtractor
    pc = json.load(open(os.path.join(t_dir, "processor_config.json"), encoding="utf-8"))
    return NemotronAsrStreamingFeatureExtractor(**pc["feature_extractor"])
