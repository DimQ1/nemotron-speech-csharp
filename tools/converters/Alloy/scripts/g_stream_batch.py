"""GigaAM-v4 WER in the block-attention streaming modes, computed as a batch forward with future_context_ms (equivalent to the
cache-based streaming step by construction of the model code; checked against the paused evaluation's incremental output).
usage: g_stream_batch.py <test|dev> <lang> <future_ms,...>   (future_ms 0 = full attention)"""
import sys, time, json, os
sys.path.insert(0, r"E:\Learn\nemotron-speech-csharp\work\gigaam-eval\scripts")
import gcommon
from gcommon import *
torch.set_num_threads(int(os.environ.get("NT", "10")))
which, lang, fcs = sys.argv[1], sys.argv[2], [int(x) for x in sys.argv[3].split(",")]
if which == "dev":
    gcommon.AUDIO = r"E:\Learn\nemotron-speech-csharp\work\alloy\data\dev"
model = load_gigaam_dual()
lst = list(clips(lang))
for fc in fcs:
    refs, hyp, rows = [], {"e2e": [], "raw": []}, []
    dur = comp = 0.0
    with torch.inference_mode():
        for i, (n, wav, ref) in enumerate(lst):
            x = torch.from_numpy(wav)[None]; L = torch.tensor([x.shape[1]])
            t = time.perf_counter()
            enc, el = model.forward(x, L, future_context_ms=fc if fc else None)
            out = model._decode(enc, el, L)
            if i > 0: comp += time.perf_counter() - t; dur += len(wav) / 16000
            refs.append(ref)
            for h in hyp: hyp[h].append(out[h][0][0])
            rows.append({"n": n, "ref": ref, "e2e": out["e2e"][0][0], "raw": out["raw"][0][0]})
    res = {"set": which, "lang": lang, "future_ms": fc, "clips": len(refs), "rtf_batch": comp / dur}
    for h in hyp: res[h] = wer(refs, hyp[h]); res[h + "_yofold"] = wer(refs, hyp[h], True)
    print(json.dumps(res, ensure_ascii=False), flush=True)
    json.dump(rows, open(rf"E:\Learn\nemotron-speech-csharp\work\alloy\out\g_{which}_{lang}_{fc}.json", "w", encoding="utf-8"), ensure_ascii=False)
