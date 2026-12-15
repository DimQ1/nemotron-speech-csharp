"""Accuracy study, cross-session en: experiments on the VoxCeleb1-O embeddings of embed_vox.py (40 speakers, one video = one session).

A library = KV vox speakers (enrolled from 1, 2 or 3 SESSIONS) + CV-en TEST people as fillers up to L (a filler is enrolled from its one Common Voice clip,
so fillers are easier impostors than same-domain people: read that as optimistic). Probes come from OTHER sessions than the enrolment ones. Impostors
= the vox speakers that are not in the library. 3 / 5.5 / 8 s probes = the mean of 1 / 2 / 3 window embeddings of one stretch of one session.
Thresholds are NEVER fitted on this set: the shipped rule T(L) = 0.455 + 0.062 log10 L, and the Common Voice DEV threshold of the matching condition;
`T_in` (the 1 % threshold of the vox draws themselves) is reported as information (how far the cross-session scores sit from the CV ones).
  python acc_exp_vox.py
"""
import json, sys
from collections import defaultdict
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import acc_data as D
import large_library_core as LL

RES = A.ACC / "results"
KV = 20
SHIPPED = lambda L: 0.455 + 0.062 * np.log10(max(L, 20))


class Vox:
    def __init__(self):
        z = D.load_npz_dir(A.ACC / "emb", "vox_*s[0-9].npz")
        self.z = z
        self.spk = sorted({k.split("|")[0] for k in z})
        self.idx = {s: i for i, s in enumerate(self.spk)}

    def enrol(self, cond):
        """[n_spk, 3, 384] session vectors (centroid of the session's enrolment windows)."""
        V = np.zeros((len(self.spk), 3, 768 // 2), np.float32)
        for s in self.spk:
            for j in range(3):
                w = [self.z[k] for k in self.z if k.startswith(f"{s}|e{j}|") and k.endswith(f"|{cond}")]
                if w: V[self.idx[s], j] = D.l2n(D.l2n(np.stack(w)).mean(0))
        return V

    def chains(self, cond, m):
        """Probes of cond: window vectors [n, m, 384] of the chains that have all 3 windows, own, session ids, quality [n, m, 3]."""
        W, own, sess, Q = [], [], [], []
        for s in self.spk:
            keys = sorted({tuple(k.split("|")[1:3]) for k in self.z if k.startswith(s + "|p") and "|a" in k})
            for (p, ch) in keys:
                ks = [f"{s}|{p}|{ch}|a{j}|{cond}" for j in range(3)]
                if all(k in self.z for k in ks):
                    W.append(np.stack([self.z[k] for k in ks])); own.append(self.idx[s]); sess.append(p)
                    Q.append(np.stack([self.z.get(k + "|q", np.full(3, np.nan, np.float32)) for k in ks]))
        return D.l2n(np.stack(W)), np.array(own), np.array(sess), np.stack(Q)

    def live(self, cond):
        """Chains that have the live windows (hop 1 s: h0..h5) and the one-pass 5 s / 8 s windows: (H [n,6,384], S5 [n,384], S8 [n,384], own)."""
        H, S5, S8, own = [], [], [], []
        for s in self.spk:
            keys = sorted({tuple(k.split("|")[1:3]) for k in self.z if k.startswith(s + "|p") and "|h" in k})
            for (p, ch) in keys:
                ks = [f"{s}|{p}|{ch}|h{j}|{cond}" for j in range(6)] + [f"{s}|{p}|{ch}|s5|{cond}", f"{s}|{p}|{ch}|s8|{cond}"]
                if all(k in self.z for k in ks):
                    H.append(np.stack([self.z[k] for k in ks[:6]])); S5.append(self.z[ks[6]]); S8.append(self.z[ks[7]]); own.append(self.idx[s])
        return D.l2n(np.stack(H)), D.l2n(np.stack(S5)), D.l2n(np.stack(S8)), np.array(own)

    def short(self, cond):
        """2 s probes of the chains that have all 3 windows: [n, 384], own."""
        P, own = [], []
        for s in self.spk:
            keys = sorted({tuple(k.split("|")[1:3]) for k in self.z if k.startswith(s + "|p") and "|a" in k})
            for (p, ch) in keys:
                k = f"{s}|{p}|{ch}|b|{cond}"
                if k in self.z and all(f"{s}|{p}|{ch}|a{j}|{cond}" in self.z for j in range(3)):
                    P.append(self.z[k]); own.append(self.idx[s])
        return D.l2n(np.stack(P)), np.array(own)


def fillers(n_max=1100):
    cv = D.CV("en")
    s = cv.sides["test"]
    return s.E[:, :1], cv  # [nf, 1, 384]


def run(P, own, V, F, *, ne=1, mode="cent", k=1, w=None, asn=None, asn_k=100, rule_fn=None, libs=(20, 100, 300), draws=200, seed=0, cv_t=None, extra=None):
    """P [n,384] probes, own [n] vox speaker index, V [40, M, 384] enrolment sessions, F [nf, 1, 384] fillers."""
    S_v = D.score_matrix(P, V, mode, m=ne, k=k, w=w)
    S_f = D.score_matrix(P, F, "cent", m=1, w=w)
    if asn is not None:                                 # adaptive s-norm with the CV-en DEV cohort (centroid scoring only)
        coh = asn
        Cv = D.centroid_of(V[:, :ne])[:, 0]; Cf = F[:, 0]
        S0 = np.concatenate([P @ Cv.T, P @ Cf.T], axis=1)
        S_all = D.asnorm_scores(S0, P, np.concatenate([Cv, Cf]), coh, w=None, k=asn_k)
    else:
        S_all = np.concatenate([S_v, S_f], axis=1)
    nv = V.shape[0]; rng = np.random.default_rng(seed); out = {}
    for L in libs:
        dr = []
        for _ in range(draws):
            vox = rng.permutation(nv)[:KV]
            fill = rng.permutation(F.shape[0])[: L - KV] + nv if L > KV else np.array([], int)
            cols = np.concatenate([vox, fill]); cols = rng.permutation(cols)
            # probes of speakers outside the library are impostors: own -> -1 is handled by draw_stats (own not in cols)
            dr.append(LL.draw_stats(S_all, own, cols, recent=10))
        r = {}
        for name, t in (("shipped", (rule_fn or SHIPPED)(L)), ("cv", None if cv_t is None else cv_t(L))):
            if t is None: continue
            m = LL.metrics(dr, t, t - 0.05); r[name] = dict(T=round(float(t), 4), right=round(100 * m["right"], 1), wrong=round(100 * m["wrong"], 1), named=round(100 * m["named"], 1))
        t_in = LL.pick_threshold(dr, 0.01); m = LL.metrics(dr, t_in, t_in - 0.05)
        r["in_sample"] = dict(T=round(float(t_in), 4), right=round(100 * m["right"], 1), named=round(100 * m["named"], 1))
        r["n_known"], r["n_imp"] = m["n_known"], m["n_imp"]
        out[L] = r
    return out


def main():
    vx = Vox(); F, cv = fillers(); P0 = {}
    base = json.load(open(RES / "stage0_cv.json"))["en"] if (RES / "stage0_cv.json").exists() else {}

    def cv_t(key):
        if key not in base: return None
        tt = base[key]["hybrid"]
        return lambda L: tt[str(L)]["T"] if str(L) in tt else tt[min(tt, key=lambda x: abs(int(x) - L))]["T"]

    res = {}
    coh_clean = cv.sides["dev"].cohort(("clean",)); coh_mix = cv.sides["dev"].cohort(("clean", "snr10", "call_wb"))
    print("speakers", len(vx.spk), "sessions per speaker (good/total) median", np.median([vx.z[f"{s}|sessions"][0] for s in vx.spk]))
    for pc, ec, label in (("clean", "clean", "clean"), ("snr10", "clean", "10 dB"), ("call_wb", "clean", "call"), ("call_wb", "call_wb", "call both coded")):
        W, own, sess, Q = vx.chains(pc, 3); V = vx.enrol(ec)
        key3 = {"clean": "w3|clean", "snr10": "w3|snr10", "call_wb": "w3|call_wb" if ec == "clean" else "w3|call_wb_both"}[pc]
        key5 = {"clean": "w5|clean", "snr10": "w5|snr10"}.get(pc, key3)
        r = {}
        for m, tag, ckey in ((1, "3 s", key3), (2, "5.5 s", key5), (3, "8 s", key5)):
            P = D.l2n(W[:, :m].mean(1))
            r[f"probe {tag}"] = run(P, own, V, F, ne=1, cv_t=cv_t(ckey))
        P3 = D.l2n(W[:, :1].mean(1))
        for ne in (1, 2, 3):
            for mode, k in (("cent", 1), ("max", 1), ("topk", 2)):
                if ne == 1 and mode != "cent": continue
                if mode == "topk" and ne < 2: continue
                r[f"enrol {ne} sessions {mode}{k if mode == 'topk' else ''} (3 s)"] = run(P3, own, V, F, ne=ne, mode=mode, k=k, cv_t=cv_t(key3))
        for w in (0.0, 0.3, 0.7, 1.0):
            r[f"w={w} (3 s)"] = run(P3, own, V, F, ne=1, w=w, cv_t=cv_t(key3))
        r["asnorm clean cohort (3 s)"] = run(P3, own, V, F, ne=1, asn=coh_clean, cv_t=None)
        r["asnorm mixed cohort (3 s)"] = run(P3, own, V, F, ne=1, asn=coh_mix, cv_t=None)
        if pc != "snr10":
            Ps, owns = vx.short(pc); r["probe 2 s"] = run(Ps, owns, V, F, ne=1, cv_t=cv_t({"clean": "w2|clean", "snr10": "w2|snr10", "call_wb": "w2|call_wb"}[pc]))
        if label != "call both coded":
            H, S5, S8, ownl = vx.live(pc)
            ck = cv_t(key5)
            r["live 3 s (h0)"] = run(H[:, 0], ownl, V, F, ne=1, cv_t=cv_t(key3))
            r["live hop 1 s, 5 s (3 windows)"] = run(D.l2n(H[:, :3].mean(1)), ownl, V, F, ne=1, cv_t=ck)
            r["live hop 1 s, 8 s (6 windows)"] = run(D.l2n(H.mean(1)), ownl, V, F, ne=1, cv_t=ck)
            r["one pass 5 s"] = run(S5, ownl, V, F, ne=1, cv_t=ck)
            r["one pass 8 s"] = run(S8, ownl, V, F, ne=1, cv_t=ck)
            r["live 8 s, enrol 3 sessions"] = run(D.l2n(H.mean(1)), ownl, V, F, ne=3, cv_t=ck)
        # the recommended scoring: adaptive s-norm with the shipped cohort (k = 200) and the en rule of the CV DEV fit (+0.3 z from 5 s of speech)
        coh_ship = np.load(A.ACC / "cohort_shipped.npy"); zr = lambda bonus: (lambda L: 2.627 + 1.318 * np.log10(max(L, 20)) + bonus)
        if label != "call both coded":
            H, S5, S8, ownl = vx.live(pc)
            for ne in (1, 3):
                r[f"asnorm shipped cohort, 3 s, enrol {ne} sessions"] = run(H[:, 0], ownl, V, F, ne=ne, asn=coh_ship, asn_k=200, rule_fn=zr(0.0))
                r[f"asnorm shipped cohort, live 8 s, enrol {ne} sessions"] = run(D.l2n(H.mean(1)), ownl, V, F, ne=ne, asn=coh_ship, asn_k=200, rule_fn=zr(0.3))
        res[label] = r
        print(label, {k: {L: (v["shipped"]["right"], v["shipped"]["named"]) for L, v in x.items()} for k, x in list(r.items())[:3]}, flush=True)
    json.dump(res, open(RES / "vox.json", "w"), indent=1)
    print("n probes", {c: len(vx.chains(c, 3)[1]) for c in ("clean",)})


if __name__ == "__main__":
    main()
