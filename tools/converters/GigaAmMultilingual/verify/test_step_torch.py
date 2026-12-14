"""Parity of StepEncoder (cached K/V) vs the upstream streaming encoder, chunk by chunk, in PyTorch."""
import sys, os, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import torch, numpy as np
import gcommon, wercommon
from gigaam_step import StepEncoder, LEFT_CONTEXT

dev = "cuda" if len(sys.argv) > 2 and sys.argv[2] == "cuda" else "cpu"
chunk = int(sys.argv[1]) if len(sys.argv) > 1 else 4
clipdir = sys.argv[3] if len(sys.argv) > 3 else os.environ["GIGAAM_CLIPS"]   # a folder of NNNN.wav + NNNN.txt
mg, model, res = gcommon.load_model(dev)
step = StepEncoder(model, native_conv=True).eval()
name, wav, ref = next(wercommon.clips(clipdir, 3))
for name, wav, ref in wercommon.clips(clipdir, 3):
    x = torch.from_numpy(wav).to(dev)
    with torch.inference_mode():
        feats, _ = model.preprocessor(x[None], torch.tensor([len(wav)], device=dev))
        lang = torch.zeros(1, 32, device=dev); lang[0, 0] = 1.0
        emb = model.language_embedding.forward_for_export(lang)
        F = feats.shape[-1]
        size = 4 * chunk
        ref_state = model.encoder.create_stream_state(chunk, LEFT_CONTEXT)
        caches = step.zero_caches(dev)
        valid = torch.tensor([0], device=dev)
        worst = 0.0
        n = 0
        pos = 0
        while pos < F:
            part = feats[:, :, pos:pos + size]
            final = part.shape[-1] < size
            ref_enc, ref_len, ref_state = model.encoder(part, torch.tensor([part.shape[-1]], device=dev), state=ref_state, final=final, lang_embedding=emb)
            if ref_enc.shape[-1] == 0:
                break
            ref_enc = model.language_fusion(ref_enc, emb)
            ref_proj = model.heads["e2e"].joint.enc(ref_enc.transpose(1, 2))
            m = torch.zeros(1, size, 64, device=dev)
            m[:, :part.shape[-1]] = part.transpose(1, 2)
            outs = step(m, torch.tensor([part.shape[-1]], device=dev), valid, lang, *caches)
            enc_e2e, enc_len = outs[0], outs[2]
            caches = list(outs[3:])
            valid = (valid + enc_len).clamp_max(LEFT_CONTEXT)
            L = int(enc_len[0])
            assert L == ref_proj.shape[1], (L, ref_proj.shape)
            d = (enc_e2e[:, :L] - ref_proj).abs().max().item()
            worst = max(worst, d)
            n += 1
            pos += size
        print(f"{name} chunk={chunk} steps={n} max|diff|={worst:.3e} ref_scale={ref_proj.abs().max().item():.2f}")
