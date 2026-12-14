"""PyTorch reference (GPU): offline full-context and streaming decoding of a directory of clips.

usage: torch_ref.py <clipdir> <mode: off|s160|s320|s640> <limit> <out.json> [lang]
Language is 'auto' unless given.
"""
import sys, os, json, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import torch, numpy as np
import gcommon, wercommon

clipdir, mode, limit, out = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4]
lang = sys.argv[5] if len(sys.argv) > 5 else None
dev = "cuda"
mg, model, res = gcommon.load_model(dev)
model.default_language = lang
rows = []
t0 = time.time()
for name, wav, ref in wercommon.clips(clipdir, limit or None):
    x = torch.from_numpy(wav).to(dev)
    with torch.inference_mode():
        if mode == "off":
            enc, el = model.forward(x[None], torch.tensor([len(wav)], device=dev), lang)
            d = model._decode(enc, el, None)
            e2e, raw = d["e2e"][0][0], d["raw"][0][0]
        else:
            ms = int(mode[1:])
            st = mg.GigaAMStreaming(model, ms, language=lang)
            e2e_parts, raw_parts = [], []
            for i in range(0, len(wav), 16000 // 2):
                r = st.transcribe_partial(x[i:i + 8000])
                e2e_parts.append(r["e2e"].text); raw_parts.append(r["raw"].text)
            r = st.flush()
            e2e_parts.append(r["e2e"].text); raw_parts.append(r["raw"].text)
            e2e, raw = "".join(e2e_parts), "".join(raw_parts)
    rows.append(dict(name=name, ref=ref, e2e=e2e, raw=raw))
print("time", time.time() - t0, file=sys.stderr)
for h in ("e2e", "raw"):
    w, e, n = wercommon.wer([r["ref"] for r in rows], [r[h] for r in rows])
    print(f"{mode} {h} WER {w:.2f} ({e}/{n}) clips {len(rows)}")
json.dump(rows, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=0)
