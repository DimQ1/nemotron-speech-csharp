"""Identification after N seconds of speech (N = 1, 2, 3, 5) and thresholds, per model.

Enrollment: ru = the first 3 clips of a client (about 15 s of speech), en = its first clip. The enrollment vector is
the mean of the L2-normalised clip embeddings. Probes: windows of exactly N seconds of SPEECH (energy-VAD frames only)
cut from the concatenation of the client's remaining clips (never an enrollment clip), at most 6 windows per client
and N. A window shorter than N is not used.
DEV clients choose the thresholds, TEST clients are reported (same split as eval_verification.py).

Reported per model, language and N:
  closed-set top-1 among all test clients (library of 70 ru / 300 en) and among random libraries of 8 people,
  open-set at thresholds picked on DEV at FA = 1 % ("accept") and 5 % ("suggest"):
      known probe  -> accepted right / accepted WRONG name / suggested / unknown
      unknown probe-> accepted (false name) / suggested / unknown
  python eval_ident.py [--models a,b] [--out ident.json] [--centre]
"""
import argparse, json, sys, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S
from eval_verification import split_of, load_clips

NS = (1, 2, 3, 5)
MAXW = 6


def client_clips(lang):
    d = {}
    for f in sorted((S.ROOT / "cv" / lang).glob("*.wav"), key=lambda p: (p.stem.split("_")[0], int(p.stem.split("_")[1]))):
        d.setdefault(f.stem.split("_")[0], []).append(f)
    return d


def pink_noise(n, rng):
    spec = np.fft.rfft(rng.standard_normal(n))
    spec /= np.sqrt(np.maximum(np.arange(len(spec)), 1))
    x = np.fft.irfft(spec, n).astype(np.float32)
    return x / (np.sqrt(np.mean(x ** 2)) + 1e-9)


def windows_for(lang, client, files, n_enrol):
    """Probe windows {N: [audio...]} from the clips after the enrollment clips."""
    sp = [S.speech_only(S.load_wav(f)) for f in files[n_enrol:]]
    a = np.concatenate(sp) if sp else np.zeros(0, np.float32)
    out = {}
    for n in NS:
        L = n * S.SR
        out[n] = [a[k * L:(k + 1) * L] for k in range(min(MAXW, len(a) // L))]
    return out


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--models", default=",".join(S.MODELS)); ap.add_argument("--out", default=str(S.ROOT / "ident.json"))
    ap.add_argument("--centre", action="store_true"); ap.add_argument("--langs", default="ru,en"); ap.add_argument("--snr", type=float, default=None, help="add pink noise at this SNR (dB) to the PROBES only (enrollment stays clean)"); ap.add_argument("--threads", type=int, default=4)
    a = ap.parse_args()
    sel = json.load(open(S.ROOT / "cv" / "selected.json")); cross = set(sel["cross"])
    data = {}
    for lang, n_enrol in ((l, {"ru": 3, "en": 1}[l]) for l in a.langs.split(",")):
        cc = client_clips(lang)
        data[lang] = {c: f for c, f in cc.items() if c not in cross and len(f) >= n_enrol + 1 and (lang == "en" or len(f) >= 8)}
    out = {}
    for name in a.models.split(","):
        mod = S.SpeakerModel(name, a.threads)
        z = np.load(S.ROOT / "emb" / f"{name}.npz")
        wcache_path = S.ROOT / "emb" / f"win_{name}.npz"
        wc = dict(np.load(wcache_path)) if wcache_path.exists() else {}
        # dev mean for optional centring (clip embeddings of dev clients)
        dev_keys = [k for k in z.files if split_of(k.split("/")[1].split("_")[0]) == "dev" and k.split("/")[1].split("_")[0] not in cross]
        mu = S.l2n(np.stack([z[k] for k in dev_keys])).mean(0) if a.centre else 0.0
        norm = (lambda v: S.l2n(v - mu))
        out[name] = {}
        built = {}
        for lang, n_enrol in ((l, {"ru": 3, "en": 1}[l]) for l in a.langs.split(",")):
            enrol, probes = {}, {n: {} for n in NS}
            for c, files in data[lang].items():
                enrol[c] = S.l2n(norm(np.stack([z[f"{lang}/{f.stem}"] for f in files[:n_enrol]])).mean(0))
                w = windows_for(lang, c, files, n_enrol)
                for n in NS:
                    embs = []
                    for k, seg in enumerate(w[n]):
                        key = f"{lang}/{c}/{n}/{k}" + (f"/snr{a.snr:g}" if a.snr is not None else "")
                        if key not in wc:
                            if a.snr is not None:
                                nz = pink_noise(len(seg), np.random.default_rng(zlib.crc32(key.encode())))
                                seg = seg + nz * np.sqrt(np.mean(seg ** 2)) * 10 ** (-a.snr / 20)
                            wc[key] = mod.embed(seg)
                        embs.append(norm(wc[key]))
                    if embs: probes[n][c] = np.stack(embs)
            np.savez(wcache_path, **wc)
            built[lang] = (enrol, probes)
        # thresholds from DEV clients of ALL languages pooled (half of the dev clients enrolled, the other half unknown)
        rng = np.random.default_rng(1)
        fa_pool = {n: [] for n in NS}
        for lang, (enrol, probes) in built.items():
            devc = sorted(c for c in enrol if split_of(c) == "dev")
            for n in NS:
                dc = [c for c in devc if c in probes[n]]
                if len(dc) < 10: continue
                for _ in range(50):
                    perm = rng.permutation(len(dc)); known = [dc[i] for i in perm[: len(dc) // 2]]; unk = [dc[i] for i in perm[len(dc) // 2:]]
                    fa_pool[n].append((np.concatenate([probes[n][c] for c in unk]) @ np.stack([enrol[c] for c in known]).T).max(1))
        thr_pool = {n: dict(accept=float(np.quantile(np.concatenate(v), 0.99)), suggest=float(np.quantile(np.concatenate(v), 0.95))) for n, v in fa_pool.items() if v}
        for lang, (enrol, probes) in built.items():
            clients = sorted(c for c in enrol if split_of(c) == "test")
            devc = sorted(c for c in enrol if split_of(c) == "dev")
            res = {}
            for n in NS:
                pc = [c for c in clients if c in probes[n]]
                if len(pc) < 10: continue
                lib = np.stack([enrol[c] for c in pc])
                P = np.concatenate([probes[n][c] for c in pc]); y = np.concatenate([[i] * len(probes[n][c]) for i, c in enumerate(pc)])
                sc = P @ lib.T
                acc_all = float((sc.argmax(1) == y).mean())
                accs = []
                for _ in range(300):  # random meeting-sized libraries
                    s = rng.choice(len(pc), 8, replace=False)
                    m = np.isin(y, s)
                    sub = sc[m][:, s]
                    accs.append(float((s[sub.argmax(1)] == y[m]).mean()))
                thr = thr_pool.get(n, {})
                op = {"known_right": [], "known_wrong": [], "known_suggest_right": [], "known_suggest_wrong": [], "known_unknown": [],
                      "unk_accept": [], "unk_suggest": [], "unk_unknown": []}
                if thr:
                    for _ in range(100):
                        perm = rng.permutation(len(pc)); kn = perm[: len(pc) // 2]; un = perm[len(pc) // 2:]
                        L = lib[kn]
                        m = np.isin(y, kn); Kp = P[m]; Ky = y[m]
                        s = Kp @ L.T; top = s.max(1); who = kn[s.argmax(1)]
                        acc = top >= thr["accept"]; sug = (top >= thr["suggest"]) & ~acc
                        op["known_right"].append(np.mean(acc & (who == Ky))); op["known_wrong"].append(np.mean(acc & (who != Ky)))
                        op["known_suggest_right"].append(np.mean(sug & (who == Ky))); op["known_suggest_wrong"].append(np.mean(sug & (who != Ky)))
                        op["known_unknown"].append(np.mean(top < thr["suggest"]))
                        Ut = (P[np.isin(y, un)] @ L.T).max(1)
                        op["unk_accept"].append(np.mean(Ut >= thr["accept"])); op["unk_suggest"].append(np.mean((Ut >= thr["suggest"]) & (Ut < thr["accept"])))
                        op["unk_unknown"].append(np.mean(Ut < thr["suggest"]))
                res[str(n)] = dict(speakers=len(pc), probes=int(len(y)), acc_closed_all=round(acc_all, 4), acc_closed_8=round(float(np.mean(accs)), 4),
                                   thr={k: round(v, 3) for k, v in thr.items()}, open={k: round(float(np.mean(v)), 4) for k, v in op.items() if v})
            out[name][lang] = res
            print(name, lang, {n: (r["acc_closed_all"], r["acc_closed_8"]) for n, r in res.items()}, flush=True)
    json.dump(out, open(a.out, "w"), indent=1)


if __name__ == "__main__":
    main()
