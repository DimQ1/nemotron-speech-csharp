"""Large-library study, step 1: choose clients and download ONLY their audio from Common Voice 17 (datasets-server).

Reads  <root>/meta/{en,ru}_scan.json (test, from scan_cv_clients.py) and <root>/big/meta/ru_validation_scan.json
(scan_cv_split.py), writes <root>/big/selected.json and <root>/big/cv/<lang>/<client16>_<split><row>.flac (16 kHz mono,
lossless). Everything resumable; audio is skipped when the file exists. Seed 0.

Selection (the split into DEV / TEST is by client, crc32 parity, so a person is never on both sides):
  en (test split): ELIGIBLE = clients with 2-3 clips (1 enrolment clip + 1-2 probe clips), --en-elig per side;
                   SINGLE   = clients with 1 clip (impostors only), --en-single per side.
  ru (test + validation): ELIGIBLE = clients with >= 5 clips (first 5: clips 1-3 enrolment, 4-5 probes), --ru-elig per side.
Be gentle: one page request at a time, 2 audio downloads at a time, back off on HTTP 429.
"""
import argparse, collections, concurrent.futures as cf, json, random, sys, time, urllib.error, urllib.parse, urllib.request, zlib
from pathlib import Path
import soundfile as sf
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "eval"))
from download_cv_test import decode_to_16k_mono, UA  # noqa: E402

ROWS = "https://datasets-server.huggingface.co/rows"


def get(url, binary=False):
    for a in range(10):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=90) as r:
                d = r.read()
                return d if binary else json.loads(d)
        except urllib.error.HTTPError as e:
            if a == 9: raise
            time.sleep(min(120, 10 * 2 ** a) if e.code == 429 else 5 * (a + 1))
        except Exception:
            if a == 9: raise
            time.sleep(5 * (a + 1))


def side(c): return "dev" if zlib.crc32(c.encode()) % 2 == 0 else "test"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", default="F:/nemotron-speech/speaker-id")
    ap.add_argument("--en-elig", type=int, default=1100); ap.add_argument("--en-single", type=int, default=700)
    ap.add_argument("--ru-elig", type=int, default=500)
    ap.add_argument("--select-only", action="store_true")
    ap.add_argument("--extra-ru-single", type=int, default=0, help="ADD this many ru impostors per side (clients with 1-4 clips, first clip only) to an existing selected.json (seed 2)")
    ap.add_argument("--extra-en-single", type=int, default=0, help="ADD this many more single-clip en impostors per side to an existing selected.json (seed 1)")
    a = ap.parse_args()
    root = Path(a.root); big = root / "big"; rng = random.Random(0)
    rows = {"en": collections.defaultdict(list), "ru": collections.defaultdict(list)}  # client -> [(split, row)]
    for lang, split, f in (("en", "test", root / "meta/en_scan.json"), ("ru", "test", root / "meta/ru_scan.json"),
                           ("ru", "validation", big / "meta/ru_validation_scan.json")):
        if not f.exists(): print("missing", f); continue
        for r in json.load(open(f)): rows[lang][r[1]].append((split, r[0]))
    # clients seen in several splits are dropped (a person must not leak across DEV/TEST by another route)
    for lang in rows:
        for c in [c for c, v in rows[lang].items() if len({s for s, _ in v}) > 1]:
            del rows[lang][c]
    sel = {"en": {}, "ru": {}}
    extra = a.extra_en_single or a.extra_ru_single
    if extra:
        sel = json.load(open(big / "selected.json")); r2 = random.Random(1); r3 = random.Random(2)
        for sd in ("dev", "test"):
            if a.extra_en_single:
                pool = sorted(c for c, v in rows["en"].items() if len(v) == 1 and side(c) == sd and c not in sel["en"])
                for c in r2.sample(pool, a.extra_en_single): sel["en"][c] = dict(side=sd, kind="single", rows=sorted(rows["en"][c]))
            if a.extra_ru_single:
                pool = sorted(c for c, v in rows["ru"].items() if len(v) < 5 and side(c) == sd and c not in sel["ru"])
                for c in r3.sample(pool, a.extra_ru_single): sel["ru"][c] = dict(side=sd, kind="single", rows=sorted(rows["ru"][c])[:1])
    for sd in (() if extra else ("dev", "test")):
        en_e = sorted(c for c, v in rows["en"].items() if 2 <= len(v) <= 3 and side(c) == sd)
        en_s = sorted(c for c, v in rows["en"].items() if len(v) == 1 and side(c) == sd)
        ru_e = sorted(c for c, v in rows["ru"].items() if len(v) >= 5 and side(c) == sd)
        print(sd, "available en elig", len(en_e), "en single", len(en_s), "ru elig", len(ru_e))
        for c in rng.sample(en_e, min(a.en_elig, len(en_e))): sel["en"][c] = dict(side=sd, kind="elig", rows=sorted(rows["en"][c]))
        for c in rng.sample(en_s, min(a.en_single, len(en_s))): sel["en"][c] = dict(side=sd, kind="single", rows=sorted(rows["en"][c]))
        for c in rng.sample(ru_e, min(a.ru_elig, len(ru_e))): sel["ru"][c] = dict(side=sd, kind="elig", rows=sorted(rows["ru"][c])[:5])
    (big).mkdir(parents=True, exist_ok=True)
    json.dump(sel, open(big / "selected.json", "w"))
    for lang in sel:
        print(lang, "clients", len(sel[lang]), "clips", sum(len(v["rows"]) for v in sel[lang].values()))
    if a.select_only: return
    for lang in ("en", "ru"):
        out = big / "cv" / lang; out.mkdir(parents=True, exist_ok=True)
        want = collections.defaultdict(dict)  # split -> row -> client
        for c, v in sel[lang].items():
            for s, r in v["rows"]: want[s][r] = c
        for split, w in want.items():
            pages = sorted({r // 100 for r in w}); done = skipped = 0
            for k, pg in enumerate(pages):
                todo = [r for r in w if r // 100 == pg and not (out / f"{w[r]}_{split[0]}{r}.flac").exists()]
                if not todo: continue
                p = get(ROWS + "?" + urllib.parse.urlencode({"dataset": "fixie-ai/common_voice_17_0", "config": lang, "split": split, "offset": pg * 100, "length": 100}))
                jobs = [(r["row_idx"], r["row"]["audio"][0]["src"]) for r in p["rows"] if r["row_idx"] in todo]

                def one(j):
                    idx, src = j
                    try:
                        audio = decode_to_16k_mono(get(src, binary=True))
                        sf.write(out / f"{w[idx]}_{split[0]}{idx}.flac", audio, 16000, format="FLAC", subtype="PCM_16")
                        time.sleep(0.2)
                        return 1
                    except Exception as e:
                        print("skip", lang, split, idx, repr(e)[:100], flush=True); return 0
                with cf.ThreadPoolExecutor(2) as ex:
                    n = sum(ex.map(one, jobs))
                done += n; skipped += len(jobs) - n
                time.sleep(1.0)
                if k % 10 == 0: print(lang, split, "page", k, "/", len(pages), "saved", done, "skipped", skipped, flush=True)
            print("done", lang, split, done, flush=True)


if __name__ == "__main__":
    main()
