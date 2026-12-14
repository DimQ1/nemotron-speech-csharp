"""Download a speaker-verification subset of Common Voice 17 test (clients with several clips).

Test-Audio/cv17 has ~1 clip per client (rows sorted by client_id, first 250 rows only), so it cannot give
same-speaker trials. This selects clients from the metadata scan (scan_cv_clients.py) and downloads ONLY those
clips (a few hundred MB at most) to <root>/cv/<lang>/<client16>_<row>.wav (16 kHz mono PCM16) plus
<root>/cv/selected.json. Selection (seed 0):
  ru : 100 random clients with >= 8 clips, their first 8 rows
  en : all 43 clients with 3 clips + 357 random clients with 2 clips
  cross : the clients present in BOTH languages: all their en clips and up to 8 ru clips
Client ids are pseudonymous CV hashes, kept as 16-hex prefixes, never exported.
"""
import argparse, collections, io, json, random, sys, time, urllib.parse, urllib.request
from pathlib import Path
import soundfile as sf
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "eval"))
from download_cv_test import decode_to_16k_mono, UA  # noqa: E402

ROWS = "https://datasets-server.huggingface.co/rows"

def get(url, binary=False):
    for a in range(8):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=90) as r:
                d = r.read()
                return d if binary else json.loads(d)
        except Exception:
            if a == 7: raise
            time.sleep(8 * (a + 1))

ap = argparse.ArgumentParser(); ap.add_argument("--root", required=True); a = ap.parse_args()
root = Path(a.root); rng = random.Random(0)
scan = {l: json.load(open(root / "meta" / f"{l}_scan.json")) for l in ("en", "ru")}
by = {l: collections.defaultdict(list) for l in scan}
for l, v in scan.items():
    for row, client, gender, _ in v: by[l][client].append(row)
both = sorted(set(by["en"]) & set(by["ru"]))
sel = {"en": {}, "ru": {}}
ru_c = sorted(c for c, r in by["ru"].items() if len(r) >= 8 and c not in both)
for c in rng.sample(ru_c, 100): sel["ru"][c] = sorted(by["ru"][c])[:8]
en3 = sorted(c for c, r in by["en"].items() if len(r) == 3 and c not in both)
en2 = sorted(c for c, r in by["en"].items() if len(r) == 2 and c not in both)
for c in en3 + rng.sample(en2, 400 - len(en3)): sel["en"][c] = sorted(by["en"][c])
for c in both:
    sel["en"][c] = sorted(by["en"][c]); sel["ru"][c] = sorted(by["ru"][c])[:8]
want = {l: {row: c for c, rows in sel[l].items() for row in rows} for l in sel}
for l in sel: print(l, "clients", len(sel[l]), "clips", len(want[l]))
(root / "cv").mkdir(parents=True, exist_ok=True)
json.dump({"cross": both, **{l: {c: r for c, r in sel[l].items()} for l in sel}}, open(root / "cv" / "selected.json", "w"))
for l in ("ru", "en"):
    out = root / "cv" / l; out.mkdir(parents=True, exist_ok=True)
    pages = sorted({row // 100 for row in want[l]})
    done = 0
    for pg in pages:
        p = get(ROWS + "?" + urllib.parse.urlencode({"dataset": "fixie-ai/common_voice_17_0", "config": l, "split": "test", "offset": pg * 100, "length": 100}))
        for r in p["rows"]:
            idx = r["row_idx"]
            if idx not in want[l]: continue
            f = out / f"{want[l][idx]}_{idx}.wav"
            if f.exists(): continue
            try:
                audio = decode_to_16k_mono(get(r["row"]["audio"][0]["src"], binary=True))
                sf.write(f, audio, 16000, subtype="PCM_16"); done += 1
            except Exception as e:
                print("skip", idx, e, flush=True)
            time.sleep(0.25)
        time.sleep(1.0)
        if pg % 10 == 0: print(l, "page", pg, "saved", done, flush=True)
    print("done", l, done, flush=True)
