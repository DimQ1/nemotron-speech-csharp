"""Scan the metadata (no audio) of a Common Voice 17 test split via the datasets-server and write
<out>/<lang>_scan.json = [[row_idx, client_prefix16, gender], ...]. Used to find clients with several clips
(Test-Audio/cv17 holds ~1 clip per client, useless for speaker verification).
  python scan_cv_clients.py --lang en --out F:/nemotron-speech/speaker-id/meta
"""
import argparse, json, time, urllib.parse, urllib.request
from pathlib import Path
ROWS = "https://datasets-server.huggingface.co/rows"
UA = {"User-Agent": "Mozilla/5.0 (voice-type-eval)"}
def get(url):
    for a in range(8):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
                return json.loads(r.read())
        except Exception:
            if a == 7: raise
            time.sleep(10 * (a + 1))  # 429 from the datasets-server: back off
ap = argparse.ArgumentParser(); ap.add_argument("--lang", required=True); ap.add_argument("--out", required=True)
a = ap.parse_args()
out, off, total = [], 0, None
while total is None or off < total:
    p = get(ROWS + "?" + urllib.parse.urlencode({"dataset": "fixie-ai/common_voice_17_0", "config": a.lang, "split": "test", "offset": off, "length": 100}))
    total = p["num_rows_total"]
    for r in p["rows"]:
        out.append([r["row_idx"], r["row"]["client_id"][:16], r["row"].get("gender", ""), (r["row"].get("sentence") or "")[:0]])
    off += 100
    time.sleep(1.5)
    if off % 1000 == 0: print(a.lang, off, total, flush=True)
Path(a.out).mkdir(parents=True, exist_ok=True)
(Path(a.out) / f"{a.lang}_scan.json").write_text(json.dumps(out), encoding="utf-8")
print("done", a.lang, len(out))
