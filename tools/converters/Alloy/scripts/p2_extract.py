"""Phase 2: activation taps of Cohere Transcribe 2 Nano (C) and of the T encoder on CV17 sets, into the alloy activation store.
usage: python -I p2_extract.py <c|t> <set> <lang> <layers e.g. 12,18,22> [--limit N] [--device cuda]
Tag = <C|T><layer>: output of encoder layer `layer` (0-based, after the residual), 80 ms frames, whole clip with full attention (offline).
Same clip order as alloy.common.clip_names, so the store lines up with the P / G taps."""
import os, sys, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import clip_names, load_clip
from alloy import acts

ap = argparse.ArgumentParser()
ap.add_argument("model"); ap.add_argument("set"); ap.add_argument("lang"); ap.add_argument("layers")
ap.add_argument("--limit", type=int, default=None); ap.add_argument("--device", default="cuda")
ap.add_argument("--cdir", default=os.path.join(os.environ.get("ALLOY_WORK", r"E:\Learn\nemotron-speech-csharp\work\alloy"), "phase2", "dl", "cohere-nano"))
a = ap.parse_args()
layers = [int(x) for x in a.layers.split(",")]
names = clip_names(a.set, a.lang, a.limit)
store = {l: [] for l in layers}

if a.model == "c":
    from transformers import AutoModelForSpeechSeq2Seq, AutoProcessor
    proc = AutoProcessor.from_pretrained(a.cdir)
    model = AutoModelForSpeechSeq2Seq.from_pretrained(a.cdir, dtype=torch.float32).to(a.device).eval()
    for n in names:
        c = load_clip(a.set, a.lang, n)
        inp = proc.apply_transcription_request([c.wav], language=[a.lang]).to(a.device, dtype=torch.float32)
        with torch.inference_mode():
            eo = model.model.encoder(inp["input_features"], attention_mask=inp["attention_mask"], output_hidden_states=True)
        hs = eo.hidden_states                      # [emb, layer0, layer1, ...]
        T = int(eo.attention_mask.sum()) if getattr(eo, "attention_mask", None) is not None else hs[0].shape[1]
        for l in layers:
            store[l].append(hs[l + 1][0, :T].float().cpu().numpy())
    tag = "C"
else:
    from alloy import tmodel
    from transformers.models.nemotron3_5_transcribe.modeling_nemotron3_5_transcribe import normalize_per_feature
    cfg, asr, wts, head, asr_norm = tmodel.load_t(device=a.device)
    fe = tmodel.feature_extractor()
    cur = {}
    for l in layers:
        asr.layers[l].register_forward_hook(lambda m, i, o, l=l: cur.__setitem__(l, (o[0] if isinstance(o, tuple) else o)[0].float().cpu().numpy()))
    for n in names:
        c = load_clip(a.set, a.lang, n)
        f = fe([c.wav], sampling_rate=16000, return_tensors="pt", return_attention_mask=True)
        x, m = f["input_features"], f["attention_mask"]
        pad = -x.shape[1] % 8
        if pad:
            x = torch.nn.functional.pad(x, (0, 0, 0, pad)); m = torch.nn.functional.pad(m, (0, pad))
        x = normalize_per_feature(x, m).to(a.device)
        with torch.inference_mode():
            asr(x, m.to(a.device))
        for l in layers:
            store[l].append(cur[l])
    tag = "T"
for l in layers:
    acts.save(a.set, a.lang, f"{tag}{l}", names, store[l])
    print(f"saved {a.set}_{a.lang}_{tag}{l}: {sum(len(x) for x in store[l])} frames, dim {store[l][0].shape[1]}", flush=True)
