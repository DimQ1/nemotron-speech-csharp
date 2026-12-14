"""Large-library study, step 2: embed the downloaded clients with CAM++ zh-en advanced (1 ORT thread per process, run N shards).

Per client (selected.json order, shard = index % --shards):
  enr   : per-clip embeddings of the ENROLMENT clips (speech-only frames): en = clip 1, ru = clips 1-3
  probes: windows of exactly N s of speech (N = 2, 3, 5; at most 2 per N, non-overlapping from the start) cut from the
          concatenation of the speech-only PROBE audio (en: clips 2-3, ru: clips 4-5, single: its only clip),
          each embedded clean and with 10 dB pink noise (same recipe and seeding as eval_ident.py).
Output <emb-dir>/<lang>_s<shard>.npz (default <root>/big/emb; the TitaNet study uses <root>/titanet/emb/<model>) with keys  <client>|enr  and  <client>|w<N>|<k>|clean|snr10 .
A client whose audio is not all there yet is retried until <root>/big/dl.done exists (download finished).
  python embed_big.py --shard 0 --shards 3
"""
import argparse, json, sys, time, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from eval_ident import pink_noise

NS = (2, 3, 5); MAXW = 2; SNR = 10.0   # --ns overrides


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--shard", type=int, default=0); ap.add_argument("--shards", type=int, default=1)
    ap.add_argument("--root", default=str(S.ROOT)); ap.add_argument("--threads", type=int, default=1)
    ap.add_argument("--model", default="campplus_zh_en_adv", help="a key of spkid_common.MODELS (phase 2: an INT8 file)")
    ap.add_argument("--emb-dir", default="emb", help="embeddings folder: relative = under <root>/big (default: the fp32 reference set), absolute = as given (TitaNet study)")
    ap.add_argument("--ns", default="2,3,5", help="probe lengths in seconds")
    a = ap.parse_args()
    NS = tuple(int(x) for x in a.ns.split(","))
    big = Path(a.root) / "big"; sel = json.load(open(big / "selected.json"))
    mod = S.SpeakerModel(a.model, a.threads)
    (big / a.emb_dir).mkdir(parents=True, exist_ok=True)
    for lang in ("en", "ru"):
        out = big / a.emb_dir / f"{lang}_s{a.shard}.npz"
        cache = dict(np.load(out)) if out.exists() else {}
        clients = [c for i, c in enumerate(sorted(sel[lang])) if i % a.shards == a.shard]
        done = set()  # clients finished in ANY shard file (other shards may be writing: a half-written file is ignored)
        for f in (big / a.emb_dir).glob(f"{lang}_s*.npz"):
            try: done |= {k.split("|")[0] for k in np.load(f).files if k.endswith("|enr") or k.endswith("|bad")}
            except Exception: pass
        pending = [c for c in clients if c not in done and f"{c}|enr" not in cache and f"{c}|bad" not in cache]
        last_save = 0
        while pending:
            progressed = False
            for c in list(pending):
                v = sel[lang][c]
                files = [big / "cv" / lang / f"{c}_{s[0]}{r}.flac" for s, r in v["rows"]]
                have = [f for f in files if f.exists()]
                complete = len(have) == len(files)
                if not complete and not (big / "dl.done").exists(): continue
                need = {"en": 2, "ru": 4}[lang] if v["kind"] == "elig" else 1
                if len(have) < need:
                    cache[f"{c}|bad"] = np.zeros(1, np.float32); pending.remove(c); continue
                clips = [S.speech_only(S.load_wav(f)) for f in have]
                if v["kind"] == "single": enr_n, probe = 0, clips[0]
                else:
                    enr_n = 1 if lang == "en" else 3
                    probe = np.concatenate(clips[enr_n:])
                if enr_n: cache[f"{c}|enr"] = np.stack([mod.embed(x) for x in clips[:enr_n]])
                else: cache[f"{c}|enr"] = np.zeros((0, 192), np.float32)
                for n in NS:
                    L = n * S.SR
                    for k in range(min(MAXW, len(probe) // L)):
                        seg = probe[k * L:(k + 1) * L]
                        key = f"{c}|w{n}|{k}"
                        cache[key + "|clean"] = mod.embed(seg)
                        nz = pink_noise(len(seg), np.random.default_rng(zlib.crc32(key.encode())))
                        cache[key + "|snr10"] = mod.embed(seg + nz * np.sqrt(np.mean(seg ** 2)) * 10 ** (-SNR / 20))
                pending.remove(c); progressed = True
                if len(cache) - last_save > 120:
                    np.savez(out, **cache); last_save = len(cache); print(lang, a.shard, "left", len(pending), flush=True)
            if pending and not progressed: time.sleep(60)
        np.savez(out, **cache)
        print("done", lang, a.shard, len(clients), flush=True)


if __name__ == "__main__":
    main()
