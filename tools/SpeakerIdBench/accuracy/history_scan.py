"""Stage 0, ru cross-session set from the maintainer's History (READ-ONLY, audio never copied, no real names printed).
Ground truth = persons the maintainer NAMED in the recording manifests (speakers.people[].name) or linked to a voice-library
person (voiceId); the same name / voiceId in different recordings = the same person. Union-find over both keys.
Outputs (pseudonyms P1.., R1..): a plan JSON with, per (person, recording), the exclusive-speech ranges of that person's channels
(no overlap, like VoiceProbeBuilder / VoiceSpeech.ExclusiveRanges). The private name mapping goes to <out>/private/.
  python history_scan.py --root "%LOCALAPPDATA%/VoiceType/sessions" --out F:/.../accuracy/history
"""
import argparse, base64, json, sys, glob, os
from pathlib import Path
import numpy as np

FRAME = 0.01; BRIDGE = 0.2; MIN_RANGE = 0.4; ACTIVE = 0.5


def exclusive_ranges(act, mine):
    """act [frames, 8] bool at 10 ms; the ranges where one of `mine` speaks and no other channel does (VoiceSpeech.ExclusiveRanges)."""
    own = act[:, mine].any(1); other = act[:, [k for k in range(8) if k not in mine]].any(1)
    good = own & ~other
    out = []; start = None; last = 0; bridge = int(round(BRIDGE / FRAME))
    for f in range(len(good)):
        if good[f]:
            if start is None: start = f
            last = f
        elif start is not None and f - last > bridge:
            if (last + 1 - start) * FRAME >= MIN_RANGE: out.append((start * FRAME, (last + 1) * FRAME))
            start = None
    if start is not None and (last + 1 - start) * FRAME >= MIN_RANGE: out.append((start * FRAME, (last + 1) * FRAME))
    return out


def load_activity(run):
    p = run["probs"]; n = p["speakers"]; b = np.frombuffer(base64.b64decode(p["data"]), np.uint8).reshape(-1, n) / 255.0
    rep = max(1, int(round(p["frameSec"] / FRAME)))
    return np.repeat(b, rep, axis=0) >= ACTIVE


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--root", required=True); ap.add_argument("--out", required=True)
    a = ap.parse_args(); root = Path(a.root); out = Path(a.out); (out / "private").mkdir(parents=True, exist_ok=True)
    parent = {}
    def find(x):
        parent.setdefault(x, x)
        while parent[x] != x: parent[x] = parent[parent[x]]; x = parent[x]
        return x
    def union(x, y): parent[find(x)] = find(y)
    recs = []
    for m in sorted(root.glob("*/manifest.json")):
        j = json.load(open(m, encoding="utf-8")); rid = m.parent.name
        people = j.get("speakers", {}).get("people", []); mp = j.get("speakers", {}).get("map", {})
        entries = []
        for p in people:
            keys = []
            if (p.get("name") or "").strip(): keys.append("n:" + p["name"].strip().lower())
            if p.get("voiceId"): keys.append("v:" + p["voiceId"])
            for k in keys: find(k)
            for k in keys[1:]: union(keys[0], k)
            if keys: entries.append((p["id"], keys[0]))
        recs.append((rid, j, entries, mp))
    persons = {}; plan = {}
    n_rec_named = 0
    for rid, j, entries, mp in recs:
        if not entries: continue
        n_rec_named += 1
        # the diarization run the person map refers to (the newest run with a mapping)
        runs = [r for r in mp if (Path(root) / rid / "diarization" / f"{r}.json").exists()]
        if not runs: continue
        run = sorted(runs)[-1]
        d = json.load(open(root / rid / "diarization" / f"{run}.json", encoding="utf-8"))
        if not d.get("probs"): continue
        act = load_activity(d)
        for pid, key in entries:
            chans = [int(c) for c, v in mp[run].items() if v == pid]
            if not chans: continue
            rg = exclusive_ranges(act, chans)
            sec = sum(e - s for s, e in rg)
            g = find(key)
            plan.setdefault(g, {})[rid] = dict(run=run, channels=chans, ranges=rg, seconds=sec, audio=j["audio"]["file"], rate=j["audio"]["sampleRate"], dur=j["audio"]["durationSec"])
    # pseudonyms
    P = {g: f"P{i+1}" for i, g in enumerate(sorted(plan, key=lambda g: -len(plan[g])))}
    R = {}
    def rp(r): return R.setdefault(r, f"R{len(R)+1}")
    pub = {}
    for g, recsd in plan.items():
        pub[P[g]] = {rp(r): v for r, v in recsd.items()}
    json.dump(pub, open(out / "history_plan.json", "w"), indent=0)
    json.dump(dict(persons={P[g]: g for g in P}, recordings=R), open(out / "private" / "mapping.json", "w"), indent=0)
    print("manifests", len(recs), "recordings with a named/linked person", n_rec_named, "persons", len(pub))
    for p, rr in sorted(pub.items(), key=lambda kv: int(kv[0][1:])):
        print(p, "recordings", len(rr), "exclusive seconds per recording", [round(v["seconds"]) for v in rr.values()])
    ok = [p for p, rr in pub.items() if sum(v["seconds"] >= 12 for v in rr.values()) >= 2]
    print("persons with >=2 recordings of >=12 s exclusive speech:", len(ok))

if __name__ == "__main__": main()
