"""Accuracy study, cross-session en: hybrid embeddings from VoxCeleb1-O (the 40 test speakers of VoxCeleb1; one YouTube video = one session).
Data: the parquet files of the HF mirror asahi417/voxceleb1-test-split (test part only, 1.3 GB, under <ACC>/vox, not in git). Research use only.

Per speaker: sessions (videos) with at least 12 s of speech, order shuffled by a fixed seed. The first three sessions are ENROLMENT sessions
(<= 15 s each, 3 s windows), the others give PROBE chains (3 s windows every 2.5 s: 3 / 5.5 / 8 s of speech from ONE stretch of ONE session,
up to 3 chains per session, up to 6 sessions per speaker). Keys:
  <spk>|e<s>|<w>|<cond>            enrolment window w of enrolment session s         (cond clean, call_wb)
  <spk>|p<s>|<chain>|a<j>|<cond>   probe window j of a chain                          (cond clean, snr10, call_wb)
  <spk>|p<s>|<chain>|b|<cond>      the first 2 s of the chain (the 2 s probe)
  ...|q                            quality features of the window
  python embed_vox.py --shard 0 --shards 2
"""
import argparse, ctypes, io, os, sys, time, zlib
from collections import defaultdict
from pathlib import Path
import numpy as np
import soundfile as sf
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import spkid_common as S
import pyarrow.parquet as pq

VOX = A.ACC / "vox"
MIN_SESSION = 12 * S.SR


def sessions_of(shard, shards):
    """{speaker: {video: speech-only int16 audio}} for this shard's speakers."""
    meta = []
    for f in sorted(VOX.glob("test-*.parquet")):
        pf = pq.ParquetFile(f)
        for g in range(pf.num_row_groups):
            ids = pf.read_row_group(g, columns=["id", "speaker_id"]).to_pandas()
            for i, (uid, spk) in enumerate(zip(ids["id"], ids["speaker_id"])):
                meta.append((f, g, i, uid, spk))
    spks = sorted({m[4] for m in meta}); mine = {s for k, s in enumerate(spks) if k % shards == shard}
    out = defaultdict(lambda: defaultdict(list))
    by_rg = defaultdict(list)
    for f, g, i, uid, spk in meta:
        if spk in mine: by_rg[(f, g)].append((i, uid, spk))
    for (f, g), rows in by_rg.items():
        t = pq.ParquetFile(f).read_row_group(g, columns=["audio"]).column("audio").to_pylist()
        for i, uid, spk in rows:
            a, sr = sf.read(io.BytesIO(t[i]["bytes"]), dtype="float32")
            assert sr == S.SR, sr
            video = uid.split("+")[1]
            out[spk][video].append((uid, S.speech_only(a)))
    res = {}
    for spk, vids in out.items():
        res[spk] = {v: np.concatenate([x for _, x in sorted(u)]) for v, u in vids.items()}
    return res


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--shard", type=int, default=0); ap.add_argument("--shards", type=int, default=2); ap.add_argument("--limit", type=int, default=0); ap.add_argument("--plan", default="main")
    a = ap.parse_args()
    try: ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)
    except Exception: pass
    data = sessions_of(a.shard, a.shards)
    mod = A.Hybrid(1)
    out = A.ACC / "emb" / (f"vox_s{a.shard}.npz" if a.plan == "main" else f"vox_{a.plan}_s{a.shard}.npz"); out.parent.mkdir(exist_ok=True, parents=True)
    cache = {}; t0 = time.time(); n = 0
    L3, L2 = 3 * S.SR, 2 * S.SR
    for si, (spk, vids) in enumerate(sorted(data.items())):
        if a.limit and si >= a.limit: break
        good = sorted(v for v, x in vids.items() if len(x) >= MIN_SESSION)
        rng = np.random.default_rng(zlib.crc32(spk.encode()))
        rng.shuffle(good)
        cache[f"{spk}|sessions"] = np.array([len(good), len(vids)], np.int32)
        items = []                                          # (key, cond, seg, base_key)
        for s, v in enumerate(good[:3] if a.plan == "main" else []):
            x = vids[v]
            for w in range(min(5, len(x) // L3)):
                for cond in ("clean", "call_wb"):
                    items.append((f"{spk}|e{s}|{w}|{cond}", cond, x[w * L3:(w + 1) * L3], f"{spk}|e{s}|{w}"))
        probe_sessions = good[3:9]
        for s, v in enumerate(probe_sessions):
            x = vids[v]
            for ch in range(3):
                if a.plan == "live":      # what the live namer does (a 3 s window every second) and one-pass 5 s / 8 s windows of the same stretch
                    st0 = int(ch * 9 * S.SR)
                    if st0 + 8 * S.SR > len(x): break
                    for j in range(6):
                        for cond in ("clean", "snr10", "call_wb"):
                            items.append((f"{spk}|p{s}|{ch}|h{j}|{cond}", cond, x[st0 + j * S.SR: st0 + j * S.SR + L3], f"{spk}|p{s}|{ch}|h{j}"))
                    for nm, sec in (("s5", 5), ("s8", 8)):
                        for cond in ("clean", "snr10", "call_wb"):
                            items.append((f"{spk}|p{s}|{ch}|{nm}|{cond}", cond, x[st0: st0 + sec * S.SR], f"{spk}|p{s}|{ch}|{nm}"))
                    continue
                st0 = int(ch * 9 * S.SR)
                if st0 + L3 > len(x): break
                for j in range(3):
                    st = st0 + int(j * 2.5 * S.SR)
                    if st + L3 > len(x): break
                    for cond in ("clean", "snr10", "call_wb"):
                        items.append((f"{spk}|p{s}|{ch}|a{j}|{cond}", cond, x[st: st + L3], f"{spk}|p{s}|{ch}|a{j}"))
                for cond in ("clean", "call_wb"):
                    items.append((f"{spk}|p{s}|{ch}|b|{cond}", cond, x[st0: st0 + L2], f"{spk}|p{s}|{ch}|b"))
        coded = {}
        sub = [it for it in items if it[1] == "call_wb"]
        for k in range(0, len(sub), 100):
            grp = sub[k: k + 100]
            for it, y in zip(grp, A.codec_batch([g[2] for g in grp], "call_wb")): coded[it[0]] = y
        for key, cond, seg, base in items:
            y = coded[key] if key in coded else (seg if cond == "clean" else A.pink10(seg, base))
            cache[key] = mod.embed(y); cache[key + "|q"] = A.quality(y); n += 1
        np.savez(str(out) + '.tmp.npz', **cache); os.replace(str(out) + '.tmp.npz', out)
        print(f"{spk} sessions {len(good)}/{len(vids)} items {len(items)} total {n} {(time.time() - t0) / 60:.1f} min", flush=True)
    print("done", flush=True)


if __name__ == "__main__":
    main()
