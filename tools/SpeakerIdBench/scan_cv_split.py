"""Metadata scan (no audio) of any Common Voice 17 split via the datasets-server (large-library study).
Writes <out>/<lang>_<split>_scan.json = [[row_idx, client16, gender], ...]. Sequential, 1.5 s pause, backs off on 429.
  python scan_cv_split.py --lang ru --split validation --out F:/nemotron-speech/speaker-id/big/meta
"""
import argparse, json, time, urllib.parse, urllib.request
from pathlib import Path
ROWS = "https://datasets-server.huggingface.co/rows"
UA = {"User-Agent": "Mozilla/5.0 (voice-type-eval)"}


def get(url):
    for a in range(10):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
                return json.loads(r.read())
        except Exception as e:
            if a == 9: raise
            time.sleep(10 * (a + 1))  # 429: back off


ap = argparse.ArgumentParser(); ap.add_argument("--lang", required=True); ap.add_argument("--split", required=True); ap.add_argument("--out", required=True)
a = ap.parse_args()
out, off, total = [], 0, None
while total is None or off < total:
    p = get(ROWS + "?" + urllib.parse.urlencode({"dataset": "fixie-ai/common_voice_17_0", "config": a.lang, "split": a.split, "offset": off, "length": 100}))
    total = p["num_rows_total"]
    out += [[r["row_idx"], r["row"]["client_id"][:16], r["row"].get("gender", "")] for r in p["rows"]]
    off += 100
    time.sleep(1.5)
    if off % 2000 == 0: print(a.lang, a.split, off, total, flush=True)
Path(a.out).mkdir(parents=True, exist_ok=True)
(Path(a.out) / f"{a.lang}_{a.split}_scan.json").write_text(json.dumps(out), encoding="utf-8")
print("done", a.lang, a.split, len(out), flush=True)
