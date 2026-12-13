"""GigaAM-v4 offline (full-context) WER on a Test-Audio language folder; reuses the paused evaluation's pickle-free loader."""
import sys, time, json, os
sys.path.insert(0, r"E:\Learn\nemotron-speech-csharp\work\gigaam-eval\scripts")
from gcommon import *
torch.set_num_threads(int(os.environ.get("NT", "10")))
lang = sys.argv[1]; limit = int(sys.argv[2]) if len(sys.argv) > 2 else None
model = load_gigaam_dual()
refs, hyp, rows = [], {"e2e": [], "raw": []}, []
dur = comp = 0.0
with torch.inference_mode():
    for i, (n, wav, ref) in enumerate(clips(lang, limit)):
        x = torch.from_numpy(wav)[None]; L = torch.tensor([x.shape[1]])
        t = time.perf_counter(); enc, el = model.forward(x, L); out = model._decode(enc, el, L)
        if i > 0: comp += time.perf_counter() - t; dur += len(wav) / 16000
        refs.append(ref)
        for h in hyp: hyp[h].append(out[h][0][0])
        rows.append({"n": n, "ref": ref, "e2e": out["e2e"][0][0], "raw": out["raw"][0][0]})
res = {"lang": lang, "clips": len(refs), "rtf": comp / dur}
for h in hyp: res[h] = wer(refs, hyp[h]); res[h + "_yofold"] = wer(refs, hyp[h], True)
print(json.dumps(res, ensure_ascii=False))
json.dump(rows, open(rf"E:\Learn\nemotron-speech-csharp\work\alloy\out\g_offline_{lang}.json", "w", encoding="utf-8"), ensure_ascii=False)
