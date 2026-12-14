"""ONNX (Python ORT) streaming vs PyTorch reference streaming, text-level, on DEV clips.

usage: parity_onnx.py <onnx folder> <clipdir> <chunk_frames> <limit> [threads]
"""
import sys, os, json, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import torch, numpy as np
import gcommon, wercommon
from ort_stream import OrtStream

folder, clipdir, chunk, limit = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
threads = int(sys.argv[5]) if len(sys.argv) > 5 else 4
mg, model, _ = gcommon.load_model("cuda")
pre = model.preprocessor
ms = chunk * 40
stream = OrtStream(folder, chunk, "e2e", threads)
same = 0
rows = []
tot_audio = 0.0
tot_t = 0.0
for name, wav, ref in wercommon.clips(clipdir, limit):
    x = torch.from_numpy(wav).cuda()
    with torch.inference_mode():
        feats, _ = pre(x[None], torch.tensor([len(wav)], device="cuda"))
        st = mg.GigaAMStreaming(model, ms)
        parts = []
        for i in range(0, len(wav), 8000):
            parts.append(st.transcribe_partial(x[i:i + 8000])["e2e"].text)
        parts.append(st.flush()["e2e"].text)
        ref_text = "".join(parts)
    stream.reset()
    stream.step_times.clear()
    t0 = time.perf_counter()
    stream.feed_mel(feats[0].T.cpu().numpy(), final=True)
    dt = time.perf_counter() - t0
    tot_audio += len(wav) / 16000
    tot_t += dt
    onnx_text = stream.text_now()
    ok = onnx_text.strip() == ref_text.strip()
    same += ok
    rows.append((name, ok, ref_text, onnx_text))
    if not ok:
        print(name, "DIFF\n  torch:", ref_text, "\n  onnx :", onnx_text)
print(f"identical {same}/{len(rows)}  encoder+decode RTF {tot_t / tot_audio:.3f} (python ORT, {threads} threads, chunk {chunk})")
