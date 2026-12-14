"""Recover the speaker id (client_id) of the Test-Audio/cv17/{en,ru} clips.

download_cv_test.py kept only the sentence. Rows were saved in dataset order
(rows without sentence/audio/decodable audio were skipped), so each NNNN.txt is
matched to the next dataset row with the same sentence. Metadata only; the audio
is not downloaded again. Output: <out>/<lang>_clients.json = {"0001": {"client": "<hash prefix>", "row": n}, ...}.
The client hash is reduced to a 12-hex-char prefix (pseudonymous, never leaves the machine).

  python fetch_cv_clients.py --audio E:/.../Test-Audio/cv17 --out F:/nemotron-speech/speaker-id/meta
"""
import argparse, json, time, urllib.parse, urllib.request
from pathlib import Path

ROWS = "https://datasets-server.huggingface.co/rows"
UA = {"User-Agent": "Mozilla/5.0 (voice-type-eval)"}

def get(url):
    for a in range(5):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
                return json.loads(r.read())
        except Exception:
            if a == 4: raise
            time.sleep(2 * (a + 1))

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--audio", required=True); ap.add_argument("--out", required=True)
    ap.add_argument("--langs", default="en,ru")
    a = ap.parse_args()
    out = Path(a.out); out.mkdir(parents=True, exist_ok=True)
    for lang in a.langs.split(","):
        d = Path(a.audio) / lang
        clips = sorted(d.glob("*.txt"))
        sentences = [c.read_text(encoding="utf-8").strip() for c in clips]
        rows, off = [], 0
        mapping, i = {}, 0
        while i < len(clips):
            p = get(ROWS + "?" + urllib.parse.urlencode({"dataset": "fixie-ai/common_voice_17_0", "config": lang, "split": "test", "offset": off, "length": 100}))
            rs = p.get("rows", [])
            if not rs: break
            for r in rs:
                row = r["row"]
                if i < len(clips) and (row.get("sentence") or "").strip() == sentences[i]:
                    mapping[clips[i].stem] = {"client": row["client_id"][:12], "row": r["row_idx"], "gender": row.get("gender", ""), "age": row.get("age", "")}
                    i += 1
            off += 100
        print(lang, "matched", len(mapping), "of", len(clips), "rows scanned", off)
        (out / f"{lang}_clients.json").write_text(json.dumps(mapping, indent=0), encoding="utf-8")

if __name__ == "__main__":
    main()
