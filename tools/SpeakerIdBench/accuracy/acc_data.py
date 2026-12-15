"""Accuracy study: data model and scoring (sections 14 of the spike document).

CV pools as in large_library_core.Pool (DEV / TEST disjoint by client, singles = impostor-only, a slice of the DEV singles = AS-norm cohort),
but over the HYBRID 384-d vectors of every condition, and with scoring variants that work on the two halves (CAM++ a, TitaNet-small b).
"""
from __future__ import annotations
import json, sys, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import acc_common as A
import large_library_core as LL      # noqa: E402  (tools/SpeakerIdBench, added by acc_common)

H = 192


def l2n(x, axis=-1):
    return (x / (np.linalg.norm(x, axis=axis, keepdims=True) + 1e-12)).astype(np.float32)


def halves(x):
    return l2n(x[..., :H]), l2n(x[..., H:])


def load_npz_dir(pattern_dir: Path, pattern: str) -> dict:
    out = {}
    import time
    for f in sorted(pattern_dir.glob(pattern)):
        if '.tmp' in f.name: continue
        for attempt in range(8):                 # a writer may be replacing the file right now
            try:
                z = np.load(f); d = {k: z[k] for k in z.files}; break
            except Exception:
                time.sleep(3); d = {}
        out.update(d)
    return out


class CV:
    """One language of the Common Voice large-library data with every embedding that exists."""

    def __init__(self, lang: str):
        self.lang = lang
        self.sel = json.load(open(A.BIG / "selected.json"))[lang]
        base = dict(np.load(A.ROOT / "titanet" / "emb" / "fuse_campplus_titanet_small" / f"{lang}_s0.npz"))
        acc = load_npz_dir(A.ACC / "emb", f"{lang}_*_s*.npz")
        self.emb = {**base, **acc}
        self.sides = {s: Side(self, s) for s in ("dev", "test")}

    def perms(self, libs=(20, 50, 100, 300, 1000), draws=None):
        """The same random libraries as large_library_core.perms (same seed and draw order, so the CAM++ / hybrid tables of section 12 are reproduced)."""
        sizes = {s: len(self.sides[s].el) for s in self.sides}
        d = draws or {20: 150, 50: 150, 100: 150, 300: 100, 1000: 60}
        rng = np.random.default_rng(0)
        return {side: {L: [rng.permutation(ne)[:L] for _ in range(d[L])] for L in libs if L <= ne} for side, ne in sizes.items()}


class Side:
    def __init__(self, cv: CV, side: str):
        self.cv, self.side = cv, side
        sel, emb = cv.sel, cv.emb
        cl = [c for c in sorted(sel) if sel[c]["side"] == side and f"{c}|enr" in emb and f"{c}|bad" not in emb]
        el = [c for c in cl if sel[c]["kind"] == "elig" and len(emb[f"{c}|enr"]) >= 1]
        sg = [c for c in cl if sel[c]["kind"] == "single"]
        self.cohort_clients = []
        if side == "dev":
            m = 3 if cv.lang == "en" else 2
            self.cohort_clients = [c for c in sg if (zlib.crc32(c.encode()) // 2) % m == 0]
            cs = set(self.cohort_clients); sg = [c for c in sg if c not in cs]
        self.el, self.sg = el, sg
        self.pos = {c: i for i, c in enumerate(el)}
        self.idx = {c: i for i, c in enumerate(el + sg)}
        m = 3 if cv.lang == "ru" else 1
        self.m = m
        # enrolment clips (clean): [ne, m, 384]
        self.E = np.stack([l2n(emb[f"{c}|enr"][:m]) for c in el])
        self._call_enr = None

    def enr_call(self):
        """Enrolment clips through the call codec (condition 'call, both sides coded'), first clip only: [ne, 1, 384] (en and ru)."""
        emb = self.cv.emb
        ok = all(f"{c}|enr|call_wb" in emb for c in self.el)
        if not ok: return None
        return np.stack([l2n(emb[f"{c}|enr|call_wb"][:self.m]) for c in self.el])

    def probes(self, kind: str, cond: str, q=False):
        """Window probes ('w2', 'w3', 'w5') of one condition for the people in el + sg: (P [n,384], own [n] (-1 impostor-only), pid [n])."""
        emb = self.cv.emb; P, own, pid, Q = [], [], [], []
        for c in self.el + self.sg:
            for k in range(2):
                key = f"{c}|{kind}|{k}|{cond}"
                if key in emb:
                    P.append(emb[key]); pid.append(self.idx[c]); own.append(self.pos.get(c, -1))
                    if q: Q.append(emb.get(key + "|q", np.full(3, np.nan, np.float32)))
        out = (l2n(np.stack(P)), np.array(own), np.array(pid))
        return out + (np.stack(Q),) if q else out

    def chain(self, cond: str, m: int):
        """Long probes of eligible people only: windows a0..a{m-1} of the 2.5 s-hop chain: (W [n, m, 384], own [n], Q [n, m, 3])."""
        emb = self.cv.emb; W, own, Q = [], [], []
        for c in self.el:
            keys = [f"{c}|a{j}|{cond}" for j in range(m)]
            if all(k in emb for k in keys):
                W.append(np.stack([emb[k] for k in keys])); own.append(self.pos[c]); Q.append(np.stack([emb[k + "|q"] if k + "|q" in emb else np.full(3, np.nan, np.float32) for k in keys]))
        return l2n(np.stack(W)), np.array(own), np.stack(Q)

    def cohort(self, conds=("clean",), kinds=("w2", "w3")):
        """Windows of the cohort people (DEV singles, never evaluated): the s-norm cohort of the given conditions, [n, 384]."""
        emb = self.cv.emb; v = []
        for c in self.cohort_clients:
            for kd in kinds:
                for cond in conds:
                    for k in range(2):
                        key = f"{c}|{kd}|{k}|{cond}"
                        if key in emb: v.append(emb[key])
        return l2n(np.stack(v)) if v else np.zeros((0, 2 * H), np.float32)


# ----------------------------------------------------------------------------------------------------- scoring
def _sim(P, V, w):
    """Cosine of probes [n,384] to vectors [ne,m,384] -> [n, ne, m]; w = None: dot product of the unit hybrid vectors (= mean of the two cosines),
    else w * cos(CAM++ half) + (1 - w) * cos(TitaNet-small half) with each half normalised separately."""
    if w is None:
        return np.einsum("nd,emd->nem", P, V, optimize=True)
    Pa, Pb = halves(P); Va, Vb = halves(V)
    return w * np.einsum("nd,emd->nem", Pa, Va, optimize=True) + (1 - w) * np.einsum("nd,emd->nem", Pb, Vb, optimize=True)


def centroid_of(V, m=None):
    """[ne, m, 384] -> [ne, 1, 384] centroid of the first m vectors, as the library stores it (mean, then unit length of the whole 384-d vector)."""
    x = V[:, : (m or V.shape[1])].mean(axis=1, keepdims=True)
    return l2n(x)


def score_matrix(P, V, mode="cent", m=None, k=1, w=None):
    """Score matrix [n, ne]. V [ne, M, 384] unit vectors of every person; m = how many of them are used.
    mode cent: cosine to the centroid; max: best single vector; topk: mean of the k best vectors."""
    Vm = V[:, : (m or V.shape[1])]
    if mode == "cent":
        c = centroid_of(Vm)
        if w is not None:                                   # split at scoring time: normalise each half of the centroid
            Pa, Pb = halves(P); Ca, Cb = halves(c[:, 0])
            return (w * (Pa @ Ca.T) + (1 - w) * (Pb @ Cb.T)).astype(np.float32)
        return (P @ c[:, 0].T).astype(np.float32)
    s = _sim(P, Vm, w)                                       # [n, ne, m]
    if mode == "max": return s.max(axis=2).astype(np.float32)
    ss = -np.sort(-s, axis=2)[:, :, :k]
    return ss.mean(axis=2).astype(np.float32)


def asnorm_scores(S0, P, C, coh, w=None, k=100):
    """Adaptive s-norm of S0 [n, ne]: C [ne, 384] enrolment centroid vectors, coh [nc, 384]; top-k cohort cosines give mean / std of each side."""
    if len(coh) == 0: return S0
    k = max(5, min(k, len(coh) // 2))

    def cs(X):
        if w is None: return X @ coh.T
        Xa, Xb = halves(X); Ca, Cb = halves(coh)
        return w * (Xa @ Ca.T) + (1 - w) * (Xb @ Cb.T)

    def stats(M):
        t = -np.partition(-M, k - 1, axis=1)[:, :k]
        return t.mean(1), t.std(1) + 1e-6
    mu_e, sd_e = stats(cs(C)); mu_p, sd_p = stats(cs(P))
    return (0.5 * ((S0 - mu_e[None]) / sd_e[None] + (S0 - mu_p[:, None]) / sd_p[:, None])).astype(np.float32)


# ----------------------------------------------------------------------------------------------------- evaluation
def evaluate(D, T, perms, libs=(20, 100, 300), target=0.01, extra_t=None):
    """D / T = (score matrix, own) on DEV / TEST. The threshold per L is the DEV threshold for `target` unknown-named; the result is TEST
    (right, wrong, named in %), plus dev_right (the DEV side at its own threshold, for choosing parameters on DEV) and `extra`: the TEST result
    at other thresholds {name: fn(L) -> T}, e.g. the shipped rule."""
    res = {}
    for L in libs:
        if L not in perms["dev"]: continue
        dd = LL.run_draws(D[0], D[1], perms["dev"][L]); t = LL.pick_threshold(dd, target)
        dt = LL.run_draws(T[0], T[1], perms["test"][L])
        m = LL.metrics(dt, t, t - 0.05); md = LL.metrics(dd, t, t - 0.05)
        r = dict(T=round(float(t), 4), right=round(100 * m["right"], 2), wrong=round(100 * m["wrong"], 2), named=round(100 * m["named"], 2),
                 dev_right=round(100 * md["right"], 2), n_known=m["n_known"], n_imp=m["n_imp"], extra={})
        for name, fn in (extra_t or {}).items():
            e = LL.metrics(dt, fn(L), fn(L) - 0.05)
            r["extra"][name] = dict(T=round(float(fn(L)), 4), right=round(100 * e["right"], 2), named=round(100 * e["named"], 2))
        res[L] = r
    return res


def dev_draws(D, perms, libs):
    return {L: LL.run_draws(D[0], D[1], perms["dev"][L]) for L in libs if L in perms["dev"]}


def evaluate_pooled(conds: dict, perms, libs=(20, 100, 300), target=0.01):
    """ONE threshold per L from the pooled DEV impostors of several conditions ({name: (D, T)}), reported per condition on TEST."""
    out = {n: {} for n in conds}
    for L in libs:
        if L not in perms["dev"]: continue
        pooled = []
        for n, (D, T) in conds.items(): pooled += LL.run_draws(D[0], D[1], perms["dev"][L])
        t = LL.pick_threshold(pooled, target)
        for n, (D, T) in conds.items():
            m = LL.metrics(LL.run_draws(T[0], T[1], perms["test"][L]), t, t - 0.05)
            out[n][L] = dict(T=round(float(t), 4), right=round(100 * m["right"], 2), named=round(100 * m["named"], 2), wrong=round(100 * m["wrong"], 2))
    return out


def fit_rule(dev_thresholds: dict):
    """T(L) = a + b log10 L by least squares over {L: T}."""
    Ls = np.array(sorted(dev_thresholds)); T = np.array([dev_thresholds[L] for L in Ls])
    b, a = np.polyfit(np.log10(Ls), T, 1)
    return float(a), float(b)
