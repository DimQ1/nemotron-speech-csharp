"""Large-library study, step 3: open-set identification vs library size (CAM++ zh-en advanced, cosine on L2-normalised
192-d vectors). Needs the embeddings of embed_big.py. DEV and TEST are disjoint sets of CLIENTS (crc32 parity); every
threshold and every fitted rule is chosen on DEV only, every number reported comes from TEST.

Terms (per probe = one window of N seconds of speech, one person):
  library of L people drawn at random from the ELIGIBLE pool of a side; known probe = its owner is in the library,
  impostor probe = its owner is not (other eligible people plus single-clip people).
  accept  : best score >= T_acc (and best - second best >= margin, if a margin rule is on) -> a name is given
  maybe   : not accepted, best score >= T_sug (the name is only suggested)
  right / wrong : the named person is / is not the owner (known probes)
  unknown-named : an impostor probe that gets a name (accept)  <- the number that must stay near 1 %
  python large_library.py --out F:/nemotron-speech/speaker-id/big/results.json [--langs en,ru] [--quick]
"""
import argparse, json, sys, time, zlib
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S

LIBS = (20, 50, 100, 300, 1000)
LENS = (2, 3, 5)
CONDS = ("clean", "snr10")
DRAWS = {20: 150, 50: 150, 100: 150, 300: 100, 1000: 60}
RECENT = 10
KNORM = 100
FIXED = dict(acc=0.58, sug=0.50)


def l2n_f32(x): return S.l2n(x).astype(np.float32)


def side_of(c): return "dev" if zlib.crc32(c.encode()) % 2 == 0 else "test"


# ----------------------------------------------------------------------------------------------------- data
class Pool:
    """One side (dev or test) of one language."""

    def __init__(self, lang, side, sel, emb):
        self.lang, self.side = lang, side
        cl = [c for c in sorted(sel[lang]) if sel[lang][c]["side"] == side and f"{c}|enr" in emb and f"{c}|bad" not in emb]
        el = [c for c in cl if sel[lang][c]["kind"] == "elig" and len(emb[f"{c}|enr"]) >= 1]
        sg = [c for c in cl if sel[lang][c]["kind"] == "single"]
        # s-norm cohort: a slice of the DEV single-clip people is taken out of the impostor pool (never evaluated, never
        # in a library) and its 2 s windows are the cohort of BOTH sides; en 1/3 of the DEV singles, ru 1/2
        self.cohort = np.zeros((0, 0), np.float32)  # dimension-free (192 for one model, 384 for a fused pair)
        if side == "dev":
            m = 3 if lang == "en" else 2
            coh = [c for c in sg if (zlib.crc32(c.encode()) // 2) % m == 0]
            sg = [c for c in sg if c not in set(coh)]
            vs = [emb[f"{c}|w2|{k}|clean"] for c in coh for k in range(2) if f"{c}|w2|{k}|clean" in emb]
            self.cohort = l2n_f32(np.stack(vs))
        self.elig, self.single = el, sg
        self.idx = {c: i for i, c in enumerate(el + sg)}
        self.E1 = S.l2n(np.stack([emb[f"{c}|enr"][0] for c in el]))                     # [ne, 192] first clip
        self.E3 = None
        if lang == "ru":
            self.E3 = S.l2n(np.stack([S.l2n(emb[f"{c}|enr"][:3]) for c in el]))          # [ne, 3, 192] per-clip vectors
        self.eid = np.arange(len(el))
        self.probes = {}
        pos = {c: i for i, c in enumerate(el)}
        for n in LENS:
            for cond in CONDS:
                vs, own, pid = [], [], []
                for c in el + sg:
                    for k in range(2):
                        key = f"{c}|w{n}|{k}|{cond}"
                        if key in emb:
                            vs.append(emb[key]); pid.append(self.idx[c]); own.append(pos.get(c, -1))
                self.probes[(n, cond)] = (S.l2n(np.stack(vs)).astype(np.float32), np.array(own), np.array(pid))

    def n_probes(self, n, cond): return len(self.probes[(n, cond)][1])


def load(lang, big, emb_dir=None):
    sel = json.load(open(big / "selected.json"))
    emb = {}
    for f in sorted((Path(emb_dir) if emb_dir else big / "emb").glob(f"{lang}_s*.npz")):
        emb.update(dict(np.load(f)))
    return {s: Pool(lang, s, sel, emb) for s in ("dev", "test")}


# ----------------------------------------------------------------------------------------------------- scores
def asnorm(Sm, P, E, coh, k):
    """Adaptive s-norm of the raw score matrix Sm [n_probe, n_enrol]: each enrolment vector and each probe is scored against the
    COHORT (2 s windows of DEV single-clip people that appear nowhere else), the mean/std of its top-k scores normalise it:
    0.5 * ((s - mu_e) / sd_e + (s - mu_p) / sd_p)."""
    def stats(M):
        t = -np.partition(-M, k - 1, axis=1)[:, :k]
        return t.mean(1), t.std(1) + 1e-6
    mu_e, sd_e = stats(E @ coh.T)
    mu_p, sd_p = stats(P @ coh.T)
    return (0.5 * ((Sm - mu_e[None, :]) / sd_e[None, :] + (Sm - mu_p[:, None]) / sd_p[:, None])).astype(np.float32)


def score_matrices(pools, n, cond, variants):
    """{variant: {side: score matrix [n_probe, n_elig]}}"""
    out = {v: {} for v in variants}
    for side, pl in pools.items():
        P, own, pid = pl.probes[(n, cond)]
        raw = P @ pl.E1.T
        if "cos" in variants: out["cos"][side] = raw
        if "cent3" in variants and pl.E3 is not None: out["cent3"][side] = P @ S.l2n(pl.E3.mean(1)).T
        if "max3" in variants and pl.E3 is not None:
            out["max3"][side] = np.max(np.einsum("pd,ekd->pek", P, pl.E3), axis=2)
        if "asnorm" in variants:
            coh = pools["dev"].cohort
            out["asnorm"][side] = asnorm(raw, P, pl.E1, coh, min(KNORM, len(coh) // 8))
    return out


# ----------------------------------------------------------------------------------------------------- draws
def perms(pool_sizes, seed=0):
    rng = np.random.default_rng(seed)
    return {side: {L: [rng.permutation(ne)[:L] for _ in range(DRAWS[L])] for L in LIBS if L <= ne - 0}
            for side, ne in pool_sizes.items()}


def draw_stats(Sm, own, cols, recent=RECENT):
    sc = Sm[:, cols]
    arg = sc.argmax(1); top = sc[np.arange(len(sc)), arg]
    s2 = sc.copy(); s2[np.arange(len(sc)), arg] = -9.0
    second = s2.max(1)
    ismem = np.zeros(Sm.shape[1] + 1, bool); ismem[cols] = True
    known = ismem[np.where(own >= 0, own, Sm.shape[1])]
    ok = cols[arg] == own
    rank = np.full(Sm.shape[1] + 1, -1); rank[cols] = np.arange(len(cols))
    r = rank[np.where(own >= 0, own, Sm.shape[1])]
    d = dict(top=top, second=second, known=known, ok=ok, recent_owner=known & (r < recent))
    if len(cols) > recent:
        a_r = sc[:, :recent].argmax(1); d["top_r"] = sc[np.arange(len(sc)), a_r]; d["ok_r"] = cols[a_r] == own
        a_o = sc[:, recent:].argmax(1) + recent; d["top_o"] = sc[np.arange(len(sc)), a_o]; d["ok_o"] = cols[a_o] == own
    return d


def run_draws(Sm, own, perm_list):
    return [draw_stats(Sm, own, cols) for cols in perm_list]


# ----------------------------------------------------------------------------------------------------- metrics
def metrics(draws, t_acc, t_sug, margin=0.0):
    keys = ("right", "wrong", "maybe", "maybe_right", "unknown", "named", "imp_maybe", "imp_unknown")
    acc_l = {k: [] for k in keys}
    for d in draws:
        k, imp = d["known"], ~d["known"]
        acc = (d["top"] >= t_acc) & ((d["top"] - d["second"]) >= margin)
        sug = (d["top"] >= t_sug) & ~acc
        nk, ni = max(k.sum(), 1), max(imp.sum(), 1)
        acc_l["right"].append((acc & d["ok"] & k).sum() / nk); acc_l["wrong"].append((acc & ~d["ok"] & k).sum() / nk)
        acc_l["maybe"].append((sug & k).sum() / nk); acc_l["maybe_right"].append((sug & d["ok"] & k).sum() / nk)
        acc_l["unknown"].append((~acc & ~sug & k).sum() / nk)
        acc_l["named"].append((acc & imp).sum() / ni); acc_l["imp_maybe"].append((sug & imp).sum() / ni); acc_l["imp_unknown"].append((~acc & ~sug & imp).sum() / ni)
    m = {k: float(np.mean(v)) for k, v in acc_l.items()}
    m["right_sd"] = float(np.std(acc_l["right"])); m["named_sd"] = float(np.std(acc_l["named"]))
    m["n_known"] = int(np.mean([d["known"].sum() for d in draws])); m["n_imp"] = int(np.mean([(~d["known"]).sum() for d in draws]))
    return m


def pick_threshold(draws, target, margin=0.0, key="top"):
    """Smallest T such that the share of impostor probes with a NAME (score >= T and margin ok) is <= target, pooled over draws."""
    tops = np.concatenate([d[key][~d["known"] & ((d["top"] - d["second"]) >= margin)] for d in draws])
    n_imp = sum(int((~d["known"]).sum()) for d in draws)
    k = int(np.floor(target * n_imp))
    tops = np.sort(tops)[::-1]
    if k >= len(tops): return float(tops[-1]) if len(tops) else 0.0
    return float(tops[k]) + 1e-6


def pooled(draw_lists):
    return [d for dl in draw_lists for d in dl]
