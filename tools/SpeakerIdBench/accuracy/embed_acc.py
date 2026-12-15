"""Accuracy study step 1: hybrid embeddings of the Common Voice probes under the new conditions (call codec, reverberation, babble,
overlap) and of coded enrolments, same clients / windows as embed_big.py (selected.json, speech-only frames, 3 s / 2 s windows k < 2).

Output <ACC>/emb/<lang>_<tag>_s<shard>.npz : keys  <client>|w3|<k>|<cond>  (384-d), <client>|w3|<k>|<cond>|q  (quality features),
<client>|a<j>|<cond> (long-probe chain: 3 s windows every 2.5 s, ru), <client>|enr|<cond> ([n, 384] enrolment clips).
Runs at idle priority, 1 ORT thread per process:   python embed_acc.py --lang ru --shard 0 --shards 4 --plan main
"""
import argparse, ctypes, json, os, sys, time
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import spkid_common as S

PLANS = {
    # kind -> conditions
    "main": dict(w3=["call_wb", "call_nb", "reverb", "reverb_snr10", "babble10", "ovl17", "ovl33"], w2=["call_wb", "reverb"], enr=["call_wb"], chain=[]),
    "chain": dict(w3=[], w2=[], enr=[], chain=["clean", "snr10", "call_wb"]),
    # what the live namer does: a 3 s window every second (hop 1 s, 6 windows = 8 s) and single-pass 5 s / 8 s windows for comparison
    "live": dict(w3=[], w2=[], enr=[], chain=[], hop=["clean", "snr10", "call_wb"], single=["clean", "snr10", "call_wb"]),
}
CODEC_CONDS = {"call_wb", "call_nb"}
CHUNK = 40


def degrade(cond, seg, key, lang):
    if cond == "clean": return seg
    if cond == "snr10": return A.pink10(seg, key)
    if cond == "reverb": return A.reverb(seg, key)
    if cond == "reverb_snr10": return A.pink10(A.reverb(seg, key), key)
    if cond == "babble10": return A.babble10(seg, key, lang)
    if cond == "ovl17": return A.overlap(seg, key, lang, 0.17)
    if cond == "ovl33": return A.overlap(seg, key, lang, 0.33)
    raise ValueError(cond)


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--lang", required=True); ap.add_argument("--shard", type=int, default=0); ap.add_argument("--shards", type=int, default=1)
    ap.add_argument("--plan", default="main"); ap.add_argument("--limit", type=int, default=0)
    a = ap.parse_args()
    try: ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)   # IDLE_PRIORITY_CLASS
    except Exception: pass
    plan = PLANS[a.plan]; lang = a.lang
    sel = json.load(open(A.BIG / "selected.json"))[lang]
    base = np.load(A.ROOT / "titanet" / "emb" / "fuse_campplus_titanet_small" / f"{lang}_s0.npz")
    have = {k.split("|")[0] for k in base.files if k.endswith("|enr")}
    clients = [c for i, c in enumerate(sorted(c for c in sel if c in have)) if i % a.shards == a.shard]
    if a.limit: clients = clients[: a.limit]
    out_dir = A.ACC / "emb"; out_dir.mkdir(parents=True, exist_ok=True)
    out = out_dir / f"{lang}_{a.plan}_s{a.shard}.npz"
    cache = dict(np.load(out)) if out.exists() else {}
    done = {k.split("|")[0] for k in cache if k.endswith("|done")}
    todo = [c for c in clients if c not in done]
    mod = A.Hybrid(1)
    t0 = time.time(); n_emb = 0
    for i in range(0, len(todo), CHUNK):
        batch = todo[i: i + CHUNK]
        items = []            # (key, cond, seg)
        for c in batch:
            v = sel[c]
            enr, probe = A.client_audio(lang, c, v)
            if len(probe) == 0 and not enr: continue
            for n in (2, 3):
                conds = plan[f"w{n}"]
                L = n * S.SR
                for k in range(min(2, len(probe) // L)):
                    seg = probe[k * L:(k + 1) * L]
                    for cond in conds: items.append((f"{c}|w{n}|{k}|{cond}", cond, seg, f"{c}|w{n}|{k}"))
            for cond in plan["enr"]:
                for j, e in enumerate(enr): items.append((f"{c}|enr|{cond}|{j}", cond, e, f"{c}|enr|{j}"))
            if plan["chain"] and v["kind"] == "elig":
                L = 3 * S.SR
                for j in range(3):
                    st = int(j * 2.5 * S.SR)
                    if st + L > len(probe): break
                    for cond in plan["chain"]: items.append((f"{c}|a{j}|{cond}", cond, probe[st: st + L], f"{c}|a{j}"))
            if v["kind"] == "elig" and (plan.get("hop") or plan.get("single")):
                for j in range(6):
                    st = int(j * S.SR)
                    if st + 3 * S.SR > len(probe): break
                    for cond in plan.get("hop", []): items.append((f"{c}|h{j}|{cond}", cond, probe[st: st + 3 * S.SR], f"{c}|h{j}"))
                for nm, sec in (("s5", 5), ("s8", 8)):
                    if len(probe) >= sec * S.SR:
                        for cond in plan.get("single", []): items.append((f"{c}|{nm}|{cond}", cond, probe[: sec * S.SR], f"{c}|{nm}"))
        # codec conditions in batches (one ffmpeg pair per ~100 segments)
        coded = {}
        for cond in CODEC_CONDS:
            sub = [it for it in items if it[1] == cond]
            for s in range(0, len(sub), 100):
                grp = sub[s: s + 100]
                for it, y in zip(grp, A.codec_batch([g[2] for g in grp], cond)): coded[it[0]] = y
        enr_acc = {}
        for key, cond, seg, base_key in items:
            y = coded[key] if key in coded else degrade(cond, seg, base_key, lang)
            vec = mod.embed(y); n_emb += 1
            if "|enr|" in key:
                c, _, cd, j = key.split("|"); enr_acc.setdefault(f"{c}|enr|{cd}", {})[int(j)] = vec
            else:
                cache[key] = vec; cache[key + "|q"] = A.quality(y)
        for k, d in enr_acc.items(): cache[k] = np.stack([d[j] for j in sorted(d)])
        for c in batch: cache[f"{c}|done"] = np.zeros(1, np.float32)
        np.savez(str(out) + '.tmp.npz', **cache); os.replace(str(out) + '.tmp.npz', out)
        print(f"{lang} shard {a.shard}: {i + len(batch)}/{len(todo)} clients, {n_emb} embeds, {(time.time() - t0) / 60:.1f} min", flush=True)
    print("done", lang, a.shard, flush=True)


if __name__ == "__main__":
    main()
